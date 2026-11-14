// Noise remover: takes the steady hiss out of a station's audio, for what is heard only. Recordings keep the audio
// as received; the Audio Library player applies the same remover when it plays them back.
//
// Loaded into an AudioWorklet (the Listening Post mixer runs one per station; the Audio Library player runs it as its
// own node) and, for checking, into a page. It defines globalThis.NoiseRemover and, inside a worklet, registers the
// 'noise-remover' processor.
//
// How it works: the audio is cut into overlapping slices (1024 samples, a new one every 256: 75% overlap,
// square-root Hann windows on the way in and out). Each slice is taken to frequencies; in each frequency band the
// noise is the lowest level the band has sat at over the last few seconds (minimum statistics: speech and music come
// and go, noise is always there). Each band is then turned down by how far it stands above that noise (a Wiener gain
// from the decision-directed estimate of the signal-to-noise ratio, which keeps the "musical noise" warble down),
// never below a floor, and the slices are put back together.
//
// Stereo is worked on as sum and difference (M = (L+R)/2, S = (L−R)/2). On FM the hiss of a weak station is mostly in
// the difference, so S is cleaned harder. Both are carried through one complex FFT (M real, S imaginary).
//
// Engines: 'music' learns the noise over 3 s and cuts gently; 'voice' learns it over 1.2 s and cuts deeper, as speech
// leaves gaps the noise shows through. Both use the same slices, so switching keeps what was learned.
//
// The output is the input delayed by NoiseRemover.LATENCY samples (21 ms at 48 kHz), always: switched off it passes
// the delayed input through without any FFT work, and switching on or off fades over about 60 ms, so neither clicks.
(function (scope) {
    'use strict';

    const SIZE = 1024, HOP = 256, BINS = SIZE / 2 + 1;
    const LATENCY = SIZE;
    const SUBWINDOWS = 8;               // minimum statistics: the noise window in this many parts
    const SMOOTH = 0.8;                 // power smoothing per slice before the minimum is taken
    const XI_MIN = 1e-3;                // a priori SNR floor (−30 dB)
    const RAMP_SLICES = 12;             // on/off fade: 12 slices, 64 ms at 48 kHz

    // Strength 0..1 sets how much noise is assumed (over-subtraction) and how far a band may be turned down.
    // bias: the lowest smoothed level over the window under-reads the mean noise by this much (measured on white
    // noise: the longer the window, the lower its minimum), so the estimate is the true noise level.
    const PRESETS = {
        music: { windowSeconds: 3.0, bias: 4.2, beta: 0.98, over: [0.8, 2.5], floorDb: [-5, -22], sideOver: 1.6, sideFloorDb: -8 },
        voice: { windowSeconds: 1.2, bias: 3.5, beta: 0.96, over: [1.0, 3.5], floorDb: [-7, -30], sideOver: 2.0, sideFloorDb: -10 },
    };

    // ---- FFT (radix 2, in place) ----

    const bitrev = new Uint16Array(SIZE);
    for (let i = 0, bits = Math.log2(SIZE); i < SIZE; i++) {
        let r = 0;
        for (let b = 0; b < bits; b++) r |= ((i >> b) & 1) << (bits - 1 - b);
        bitrev[i] = r;
    }
    const cosT = new Float64Array(SIZE / 2), sinT = new Float64Array(SIZE / 2);
    for (let i = 0; i < SIZE / 2; i++) {
        cosT[i] = Math.cos(2 * Math.PI * i / SIZE);
        sinT[i] = -Math.sin(2 * Math.PI * i / SIZE);
    }

    function fft(re, im) {
        for (let i = 0; i < SIZE; i++) {
            const j = bitrev[i];
            if (j > i) {
                let t = re[i]; re[i] = re[j]; re[j] = t;
                t = im[i]; im[i] = im[j]; im[j] = t;
            }
        }
        for (let len = 2; len <= SIZE; len <<= 1) {
            const half = len >> 1, step = SIZE / len;
            for (let i = 0; i < SIZE; i += len) {
                for (let k = 0, t = 0; k < half; k++, t += step) {
                    const a = i + k, b = a + half;
                    const wr = cosT[t], wi = sinT[t];
                    const xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - xr; im[b] = im[a] - xi;
                    re[a] += xr; im[a] += xi;
                }
            }
        }
    }

    // Square-root periodic Hann in and out: their product, a Hann, sums to 2 at 75% overlap
    const win = new Float64Array(SIZE);
    for (let i = 0; i < SIZE; i++) win[i] = Math.sqrt(0.5 - 0.5 * Math.cos(2 * Math.PI * i / SIZE));
    const OLA_SCALE = 0.5 / SIZE;      // the overlap sum, and the inverse FFT's 1/N
    // What the slices before a given one add at each position, had they passed the audio unchanged: used to pick up
    // seamlessly when switching on from the bypass
    const tail = new Float64Array(SIZE);
    for (let j = 0; j < SIZE; j++) {
        let sum = 0;
        for (let k = 1; j + k * HOP < SIZE; k++) sum += win[j + k * HOP] * win[j + k * HOP];
        tail[j] = 0.5 * sum;
    }

    /** One channel's noise estimate and gain memory (minimum statistics + decision-directed SNR). */
    class Estimator {
        constructor() {
            this.power = new Float64Array(BINS);
            this.noise = new Float64Array(BINS);
            this.subMin = new Float64Array(BINS);
            this.mins = new Float64Array(BINS * SUBWINDOWS);
            this.prevGain = new Float64Array(BINS);
            this.prevGamma = new Float64Array(BINS);
            this.gain = new Float64Array(BINS);
            this.reset();
        }

        reset() {
            this.started = false;
            this.count = 0;
            this.subMin.fill(Infinity);
            this.mins.fill(Infinity);
            this.prevGain.fill(1);
            this.prevGamma.fill(1);
            this.gain.fill(1);
        }

        /** Takes one slice's band powers; fills this.gain. */
        update(pw, sliceLength, preset, over, floor) {
            const power = this.power, noise = this.noise, subMin = this.subMin, mins = this.mins, bias = preset.bias;
            if (!this.started) {
                power.set(pw);
                this.started = true;
            }
            for (let k = 0; k < BINS; k++) {
                const p = power[k] = SMOOTH * power[k] + (1 - SMOOTH) * pw[k];
                if (p < subMin[k]) subMin[k] = p;
                let m = subMin[k];
                for (let u = 0, at = k; u < SUBWINDOWS; u++, at += BINS) if (mins[at] < m) m = mins[at];
                noise[k] = m * bias;
            }
            if (++this.count >= sliceLength) {
                // The oldest part of the window goes; this part joins it
                this.mins.copyWithin(BINS, 0, BINS * (SUBWINDOWS - 1));
                this.mins.set(subMin, 0);
                subMin.fill(Infinity);
                this.count = 0;
            }

            const beta = preset.beta, gain = this.gain, prevGain = this.prevGain, prevGamma = this.prevGamma;
            for (let k = 0; k < BINS; k++) {
                const n = noise[k] * over + 1e-20;
                const gamma = pw[k] / n;
                const xi = Math.max(XI_MIN, beta * prevGain[k] * prevGain[k] * prevGamma[k] + (1 - beta) * Math.max(gamma - 1, 0));
                const g = xi / (1 + xi);
                prevGain[k] = g;
                prevGamma[k] = Math.min(gamma, 1e4);
                gain[k] = g;
            }
            // A light smoothing across neighbouring bands: a lone band let through is what warbles
            let before = gain[0];
            for (let k = 1; k < BINS - 1; k++) {
                const here = gain[k];
                gain[k] = 0.25 * before + 0.5 * here + 0.25 * gain[k + 1];
                before = here;
            }
            for (let k = 0; k < BINS; k++) if (gain[k] < floor) gain[k] = floor;
        }
    }

    class NoiseRemover {
        /** @param {number} sampleRate the rate of the audio it is given (it works at any; the noise window is in seconds). */
        constructor(sampleRate) {
            this.sampleRate = sampleRate || 48000;
            this.histM = new Float64Array(SIZE);
            this.histS = new Float64Array(SIZE);
            this.accM = new Float64Array(SIZE);
            this.accS = new Float64Array(SIZE);
            this.readyM = new Float64Array(HOP);
            this.readyS = new Float64Array(HOP);
            this.re = new Float64Array(SIZE);
            this.im = new Float64Array(SIZE);
            this.pm = new Float64Array(BINS);
            this.ps = new Float64Array(BINS);
            this.mid = new Estimator();
            this.side = new Estimator();
            this.pos = 0;
            this.on = false;
            this.amount = 0;            // 0 = unchanged, 1 = fully cleaned; follows `on` a slice at a time
            this.idleSlices = RAMP_SLICES + 4;
            this.engine = 'music';
            this.strength = 0.5;
        }

        /** on: bool; engine: 'music' | 'voice'; strength: 0..1. Takes effect from the next slice. */
        set(on, engine, strength) {
            this.on = !!on;
            if (engine === 'music' || engine === 'voice') this.engine = engine;
            if (typeof strength === 'number' && isFinite(strength)) this.strength = Math.max(0, Math.min(1, strength));
        }

        /** Forgets the noise learned (another recording). */
        reset() {
            this.mid.reset();
            this.side.reset();
        }

        /** Whether the FFT work is running (on, or still fading out). */
        get active() { return this.idleSlices <= RAMP_SLICES + 3; }

        /**
         * Takes n samples of left and right and writes n samples out, delayed by LATENCY. In and out may be the same
         * arrays. inRight may be null for mono (then both outputs carry it).
         */
        process(inLeft, inRight, outLeft, outRight, n) {
            const histM = this.histM, histS = this.histS, readyM = this.readyM, readyS = this.readyS;
            let pos = this.pos;
            for (let i = 0; i < n; i++) {
                const l = inLeft[i], r = inRight ? inRight[i] : l;
                histM[LATENCY - HOP + pos] = (l + r) * 0.5;
                histS[LATENCY - HOP + pos] = (l - r) * 0.5;
                const m = readyM[pos], s = readyS[pos];
                outLeft[i] = m + s;
                if (outRight) outRight[i] = m - s;
                if (++pos === HOP) {
                    this.slice();
                    pos = 0;
                }
            }
            this.pos = pos;
        }

        slice() {
            const target = this.on ? 1 : 0;
            if (this.amount !== target) {
                this.amount = target > this.amount ? Math.min(1, this.amount + 1 / RAMP_SLICES) : Math.max(0, this.amount - 1 / RAMP_SLICES);
            }
            const wasActive = this.active;
            this.idleSlices = this.amount === 0 && target === 0 ? this.idleSlices + 1 : 0;
            if (!this.active) {
                // Off: what the slices would give back unchanged is the input itself
                this.readyM.set(this.histM.subarray(0, HOP));
                this.readyS.set(this.histS.subarray(0, HOP));
            } else {
                if (!wasActive) {
                    // Switching on: set up the overlap as if every slice so far had passed the audio unchanged
                    for (let j = 0; j < SIZE; j++) {
                        this.accM[j] = this.histM[j] * tail[j];
                        this.accS[j] = this.histS[j] * tail[j];
                    }
                }
                this.work();
            }
            this.histM.copyWithin(0, HOP);
            this.histS.copyWithin(0, HOP);
        }

        work() {
            const re = this.re, im = this.im, histM = this.histM, histS = this.histS, pm = this.pm, ps = this.ps;
            let sideEnergy = 0;
            for (let i = 0; i < SIZE; i++) {
                re[i] = histM[i] * win[i];
                im[i] = histS[i] * win[i];
                sideEnergy += histS[i] * histS[i];
            }
            fft(re, im);

            // The two real spectra out of the one complex one: M_k = (X_k + X*_{N−k})/2, S_k = (X_k − X*_{N−k})/2i
            for (let k = 0; k < BINS; k++) {
                const nk = (SIZE - k) & (SIZE - 1);
                const mr = (re[k] + re[nk]) * 0.5, mi = (im[k] - im[nk]) * 0.5;
                const sr = (im[k] + im[nk]) * 0.5, si = (re[nk] - re[k]) * 0.5;
                pm[k] = mr * mr + mi * mi;
                ps[k] = sr * sr + si * si;
            }

            const preset = PRESETS[this.engine];
            const s = this.strength;
            const over = preset.over[0] + (preset.over[1] - preset.over[0]) * s;
            const floorDb = preset.floorDb[0] + (preset.floorDb[1] - preset.floorDb[0]) * s;
            const sliceLength = Math.max(4, Math.round(preset.windowSeconds * this.sampleRate / HOP / SUBWINDOWS));
            this.mid.update(pm, sliceLength, preset, over, Math.pow(10, floorDb / 20));
            const mono = sideEnergy < 1e-12;
            if (!mono) this.side.update(ps, sliceLength, preset, over * preset.sideOver, Math.pow(10, (floorDb + preset.sideFloorDb) / 20));

            // Each band turned down, faded in or out by `amount`; both halves of the spectrum at once
            const a = this.amount, gm = this.mid.gain, gs = this.side.gain;
            for (let k = 0; k < BINS; k++) {
                const nk = (SIZE - k) & (SIZE - 1);
                const mr = (re[k] + re[nk]) * 0.5, mi = (im[k] - im[nk]) * 0.5;
                const sr = (im[k] + im[nk]) * 0.5, si = (re[nk] - re[k]) * 0.5;
                const g = 1 - a * (1 - gm[k]);
                const h = mono ? 1 : 1 - a * (1 - gs[k]);
                // Y_k = g·M_k + i·h·S_k, and its mirror from the conjugates
                re[k] = g * mr - h * si; im[k] = g * mi + h * sr;
                if (nk !== k) { re[nk] = g * mr + h * si; im[nk] = h * sr - g * mi; }
            }

            // Inverse FFT by conjugation: ifft(x) = conj(fft(conj(x)))/N (the 1/N is in OLA_SCALE)
            for (let i = 0; i < SIZE; i++) im[i] = -im[i];
            fft(re, im);
            const accM = this.accM, accS = this.accS;
            for (let i = 0; i < SIZE; i++) {
                const w = win[i] * OLA_SCALE;
                accM[i] += re[i] * w;
                accS[i] -= im[i] * w;
            }
            this.readyM.set(accM.subarray(0, HOP));
            this.readyS.set(accS.subarray(0, HOP));
            accM.copyWithin(0, HOP);
            accS.copyWithin(0, HOP);
            accM.fill(0, SIZE - HOP);
            accS.fill(0, SIZE - HOP);
        }
    }

    NoiseRemover.LATENCY = LATENCY;
    NoiseRemover.PRESETS = PRESETS;
    scope.NoiseRemover = NoiseRemover;

    // The Audio Library player's node: stereo in, stereo out, the remover between
    if (typeof registerProcessor === 'function' && typeof AudioWorkletProcessor === 'function') {
        class NoiseRemoverProcessor extends AudioWorkletProcessor {
            constructor() {
                super();
                this.remover = new NoiseRemover(sampleRate);
                this.silence = new Float32Array(128);
                this.port.onmessage = (e) => {
                    const m = e.data;
                    if (m.reset) this.remover.reset();
                    if (m.on !== undefined) this.remover.set(m.on, m.engine, m.strength);
                };
            }

            process(inputs, outputs) {
                const input = inputs[0], output = outputs[0];
                const n = output[0].length;
                if (this.silence.length < n) this.silence = new Float32Array(n);
                const left = input && input.length > 0 ? input[0] : this.silence;
                const right = input && input.length > 1 ? input[1] : null;
                this.remover.process(left, right, output[0], output.length > 1 ? output[1] : null, n);
                return true;
            }
        }
        registerProcessor('noise-remover', NoiseRemoverProcessor);
    }
})(typeof globalThis !== 'undefined' ? globalThis : this);
