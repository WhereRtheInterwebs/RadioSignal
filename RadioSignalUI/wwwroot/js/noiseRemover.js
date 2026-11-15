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
// Broadcast FM: the server measures each station's noise where its multiplex carries no programme (between the audio
// and the 19 kHz pilot; FmNoiseMeter.cs) and sends it with the audio (setFmNoise). FM noise rises as f², so that one
// level gives the hiss in every band of the sum and the difference, after the stereo width and the de-emphasis. With
// it, the noise is known rather than guessed: minimum statistics over-reads it under music that never goes quiet,
// which is what made Music watery. The minimum still caps it (at twice its reading), in case something other than
// noise reaches the guard band.
//
// Music also turns a band down only by as much of the noise as can be heard: music hides (masks) sound near it in
// frequency, so noise under the masking threshold is left alone. The threshold is worked out per slice from the
// music itself, in critical bands (Bark), spread across bands as the ear does.
//
// 'ai' adds RNNoise (Xiph's small recurrent network for speech, built to WebAssembly by Jitsi: lib/rnnoise) on the
// sum. It knows what speech sounds like, so it takes out noise that changes too, not just steady hiss. Its output is
// blended with Voice's: strength 0 is half and half, 100 all RNNoise; the difference is cleaned by Voice as before. The
// page hands the compiled module in (NoiseRemover.useRnnoise); until it has, or if it fails, 'ai' is Voice.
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
    // masking: [offset at strength 0, at 1] in dB below the spread music energy where noise stops being heard; a
    // larger offset hides less, so more is taken out. Only Music uses it.
    const PRESETS = {
        music: { windowSeconds: 3.0, bias: 4.2, beta: 0.98, over: [0.8, 2.5], floorDb: [-5, -22], sideOver: 1.6, sideFloorDb: -8, masking: [6, 16] },
        voice: { windowSeconds: 1.2, bias: 3.5, beta: 0.96, over: [1.0, 3.5], floorDb: [-7, -30], sideOver: 2.0, sideFloorDb: -10, masking: null },
    };
    const MODEL_CAP = 2;                // the measured noise is held to at most this times the minimum statistics' reading

    // ---- Masking (Music) ----
    // Critical bands of the ear (Bark, Zwicker's formula); each bin belongs to one. The spreading function (Schroeder)
    // is how far a sound in one band masks the others: steeply downwards, more gently upwards in frequency.

    function bark(hz) { return 13 * Math.atan(0.00076 * hz) + 3.5 * Math.atan((hz / 7500) * (hz / 7500)); }

    class Masker {
        constructor(sampleRate) {
            this.bandOf = new Uint8Array(BINS);
            let bands = 0;
            for (let k = 0; k < BINS; k++) {
                const b = Math.floor(bark(k * sampleRate / SIZE));
                this.bandOf[k] = b;
                if (b + 1 > bands) bands = b + 1;
            }
            this.bands = bands;
            this.binsIn = new Float64Array(bands);
            for (let k = 0; k < BINS; k++) this.binsIn[this.bandOf[k]]++;
            this.spread = new Float64Array(bands * bands);   // [maskee * bands + masker]
            for (let to = 0; to < bands; to++) {
                for (let from = 0; from < bands; from++) {
                    const dz = to - from + 0.474;
                    const db = 15.81 + 7.5 * dz - 17.5 * Math.sqrt(1 + dz * dz);
                    this.spread[to * bands + from] = Math.pow(10, db / 10);
                }
            }
            this.energy = new Float64Array(bands);
            this.threshold = new Float64Array(bands);
            this.perBin = new Float64Array(BINS);
        }

        /** The masking threshold per bin (in bin power) from the music's power less its noise; fills this.perBin. */
        compute(power, noise, offsetDb) {
            const bands = this.bands, energy = this.energy, threshold = this.threshold, bandOf = this.bandOf;
            energy.fill(0);
            for (let k = 0; k < BINS; k++) {
                const clean = power[k] - noise[k];
                if (clean > 0) energy[bandOf[k]] += clean;
            }
            const scale = Math.pow(10, -offsetDb / 10);
            for (let to = 0, row = 0; to < bands; to++, row += bands) {
                let sum = 0;
                for (let from = 0; from < bands; from++) sum += energy[from] * this.spread[row + from];
                threshold[to] = sum * scale / this.binsIn[to];
            }
            for (let k = 0; k < BINS; k++) this.perBin[k] = threshold[bandOf[k]];
            return this.perBin;
        }
    }

    // ---- RNNoise ('ai') ----
    // One WebAssembly instance for the whole worklet scope; each remover has its own network state in it. RNNoise
    // takes 480-sample frames (10 ms at 48 kHz) at 16-bit scale, and gives each one back 480 samples later.

    const RNN_FRAME = 480;
    const RNN_DELAY = 2 * RNN_FRAME;            // collecting a frame, then RNNoise's own frame of delay
    const RNN_RING = 2048;                      // ≥ LATENCY + RNN_FRAME, a power of two
    const RNN_RAMP = 1 / (0.06 * 48000);        // the blend fades over 60 ms
    let rnn = null;                             // { exports, memory, heap }

    /** Takes RNNoise's compiled module (or its bytes); true once it can be used. */
    function useRnnoise(module) {
        if (rnn) return true;
        try {
            if (!(module instanceof WebAssembly.Module)) module = new WebAssembly.Module(module);
            let memory = null;
            // The two functions this Emscripten build imports: grow the heap, and copy within it
            const instance = new WebAssembly.Instance(module, {
                a: {
                    a: (size) => {
                        try { memory.grow(((size >>> 0) - memory.buffer.byteLength + 65535) >>> 16); return 1; } catch (e) { return 0; }
                    },
                    b: (dest, src, n) => { new Uint8Array(memory.buffer).copyWithin(dest, src, src + n); },
                },
            });
            const x = instance.exports;
            // Its exports by name in this build: c memory, d constructors, f create, g malloc, h destroy, j process_frame
            if (!(x.c instanceof WebAssembly.Memory) || ['d', 'f', 'g', 'h', 'j'].some((k) => typeof x[k] !== 'function')) return false;
            memory = x.c;
            x.d();
            rnn = { exports: x, memory: memory };
            return true;
        } catch (e) {
            console.warn('Noise remover: RNNoise did not load; Voice AI works as Voice', e);
            rnn = null;
            return false;
        }
    }

    /** One remover's RNNoise: its network state, the frame being collected, and what came out, by input sample. */
    class RnnStage {
        constructor() {
            const x = this.x = rnn.exports;
            this.memory = rnn.memory;
            this.state = x.f(0);
            this.inPtr = x.g(RNN_FRAME * 4);
            this.outPtr = x.g(RNN_FRAME * 4);
            this.frame = new Float32Array(RNN_FRAME);
            this.fill = 0;
            this.out = new Float32Array(RNN_RING);
            this.validFrom = Infinity;          // the first input sample cleaned with a settled network
        }

        /** Starts again from input sample n: what it gives back before n + RNN_DELAY is not used. */
        start(n) {
            this.fill = 0;
            this.validFrom = n + RNN_DELAY;
        }

        /** Restarts the network (another recording). */
        reset(n) {
            const x = this.x;
            x.h(this.state);
            this.state = x.f(0);
            this.start(n);
        }

        /** Takes input sample n of the sum; when a frame is full, cleans it into `out`. */
        push(value, n) {
            this.frame[this.fill++] = value * 32768;
            if (this.fill < RNN_FRAME) return;
            this.fill = 0;
            new Float32Array(this.memory.buffer, this.inPtr, RNN_FRAME).set(this.frame);
            this.x.j(this.state, this.outPtr, this.inPtr);
            // A fresh view: the call may have grown the memory
            const cleaned = new Float32Array(this.memory.buffer, this.outPtr, RNN_FRAME);
            // The frame just taken ends at n; what comes out is the frame before it
            for (let j = 0, at = n - RNN_DELAY + 1; j < RNN_FRAME; j++, at++) this.out[at & (RNN_RING - 1)] = cleaned[j] / 32768;
        }

        at(n) { return this.out[n & (RNN_RING - 1)]; }
    }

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

        /**
         * Takes one slice's band powers and fills this.noise: the measured noise (model, bin powers) where there is
         * one, held to MODEL_CAP times the minimum statistics; else the minimum statistics alone.
         */
        track(pw, sliceLength, preset, model) {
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
                const stats = m * bias;
                noise[k] = model ? Math.min(model[k], MODEL_CAP * stats) : stats;
            }
            if (++this.count >= sliceLength) {
                // The oldest part of the window goes; this part joins it
                this.mins.copyWithin(BINS, 0, BINS * (SUBWINDOWS - 1));
                this.mins.set(subMin, 0);
                subMin.fill(Infinity);
                this.count = 0;
            }
        }

        /**
         * Fills this.gain from the slice's band powers and this.noise. mask: per-bin noise the music hides (null for
         * none): only the noise above it is taken out.
         */
        gains(pw, preset, over, floor, mask) {
            const noise = this.noise;
            const beta = preset.beta, gain = this.gain, prevGain = this.prevGain, prevGamma = this.prevGamma;
            for (let k = 0; k < BINS; k++) {
                let n = noise[k] * over;
                if (mask) n = Math.max(n - mask[k], 0.02 * n);
                n += 1e-20;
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
            // 'ai': RNNoise on the sum, blended in by `wet` (0..1), which follows `wetTarget` a sample at a time
            this.n = 0;                 // the next input sample's number
            this.ai = null;
            this.aiRunning = false;
            this.wet = 0;
            this.wetTarget = 0;
            this.masker = new Masker(this.sampleRate);
            // Broadcast FM: the noise measured on the server, as bin powers of the sum and the difference (null: none)
            this.modelM = null;
            this.modelS = null;
            this.fmNoise = { density: NaN, width: NaN, tau: NaN };
        }

        /**
         * Broadcast FM: the noise the server measured in the station's multiplex (one-sided density k·f², NaN for
         * none), the stereo width applied to the difference (0 for mono) and the de-emphasis time constant (s).
         */
        setFmNoise(density, width, tau) {
            const last = this.fmNoise;
            if (!(density > 0) || !isFinite(density)) {
                this.modelM = this.modelS = null;
                last.density = NaN;
                return;
            }
            // Rebuilt only when it has moved by more than 2% (a tenth of a dB)
            if (Math.abs(density - last.density) <= 0.02 * last.density && Math.abs(width - last.width) < 0.01 && tau === last.tau) return;
            last.density = density;
            last.width = width;
            last.tau = tau;
            const modelM = this.modelM || (this.modelM = new Float64Array(BINS));
            const keepS = width > 0;
            const modelS = keepS ? (this.modelS || (this.modelS = new Float64Array(BINS))) : null;
            this.modelS = modelS;
            // A bin's expected power for a one-sided density D through these windows: D · rate · SIZE / 4
            const toBin = this.sampleRate * SIZE / 4;
            const w2 = width * width, carrier2 = 38000 * 38000;
            for (let k = 0; k < BINS; k++) {
                const f = k * this.sampleRate / SIZE;
                const x = 2 * Math.PI * f * tau;
                let shape = tau > 0 ? 1 / (1 + x * x) : 1;
                // The demodulator's audio filter: flat to 15 kHz, gone by 19 kHz
                if (f > 19000) shape = 0;
                else if (f > 15000) { const c = Math.cos(Math.PI / 2 * (f - 15000) / 4000); shape *= c * c; }
                modelM[k] = density * f * f * shape * toBin;
                if (modelS) modelS[k] = 2 * density * (carrier2 + f * f) * w2 * shape * toBin;
            }
        }

        /** on: bool; engine: 'music' | 'voice' | 'ai'; strength: 0..1. Takes effect from the next slice. */
        set(on, engine, strength) {
            this.on = !!on;
            if (engine === 'music' || engine === 'voice' || engine === 'ai') this.engine = engine;
            if (typeof strength === 'number' && isFinite(strength)) this.strength = Math.max(0, Math.min(1, strength));
        }

        /** Forgets the noise learned (another recording). */
        reset() {
            this.mid.reset();
            this.side.reset();
            if (this.ai) this.ai.reset(this.n);
        }

        /** Whether 'ai' is cleaning with RNNoise now (not working as Voice). */
        get usingRnnoise() { return this.aiRunning && this.wetTarget > 0; }

        /** Whether the FFT work is running (on, or still fading out). */
        get active() { return this.idleSlices <= RAMP_SLICES + 3; }

        /**
         * Takes n samples of left and right and writes n samples out, delayed by LATENCY. In and out may be the same
         * arrays. inRight may be null for mono (then both outputs carry it).
         */
        process(inLeft, inRight, outLeft, outRight, n) {
            const histM = this.histM, histS = this.histS, readyM = this.readyM, readyS = this.readyS;
            let pos = this.pos, at = this.n, wet = this.wet, wetTarget = this.wetTarget;
            let ai = this.aiRunning ? this.ai : null;
            for (let i = 0; i < n; i++) {
                const l = inLeft[i], r = inRight ? inRight[i] : l;
                const mid = (l + r) * 0.5;
                histM[LATENCY - HOP + pos] = mid;
                histS[LATENCY - HOP + pos] = (l - r) * 0.5;
                if (ai) ai.push(mid, at);
                let m = readyM[pos];
                const s = readyS[pos];
                if (wet !== wetTarget) wet = wet < wetTarget ? Math.min(wetTarget, wet + RNN_RAMP) : Math.max(wetTarget, wet - RNN_RAMP);
                // What goes out now is input sample at − LATENCY; RNNoise gave it back 64 samples ago
                if (wet > 0) m += wet * (ai.at(at - LATENCY) - m);
                at++;
                outLeft[i] = m + s;
                if (outRight) outRight[i] = m - s;
                if (++pos === HOP) {
                    this.n = at;
                    this.wet = wet;
                    this.slice();
                    pos = 0;
                    ai = this.aiRunning ? this.ai : null;
                    wetTarget = this.wetTarget;
                }
            }
            this.pos = pos;
            this.n = at;
            this.wet = wet;
        }

        /** Starts or stops RNNoise for 'ai', and sets how much of it is heard. */
        steerAi() {
            let want = this.on && this.engine === 'ai' && rnn !== null;
            if (want && !this.ai) {
                try { this.ai = new RnnStage(); } catch (e) { console.warn('Noise remover: RNNoise failed; Voice AI works as Voice', e); rnn = null; want = false; }
            }
            if (want && !this.aiRunning) {
                this.ai.start(this.n);
                this.aiRunning = true;
            }
            // Heard once what goes out was cleaned by a settled network
            this.wetTarget = want && this.n - LATENCY >= this.ai.validFrom ? 0.5 + 0.5 * this.strength : 0;
            if (!want && this.wet === 0) this.aiRunning = false;
        }

        slice() {
            if (this.ai || this.engine === 'ai') this.steerAi();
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

            const preset = PRESETS[this.engine === 'ai' ? 'voice' : this.engine];
            const s = this.strength;
            const over = preset.over[0] + (preset.over[1] - preset.over[0]) * s;
            const floorDb = preset.floorDb[0] + (preset.floorDb[1] - preset.floorDb[0]) * s;
            const sliceLength = Math.max(4, Math.round(preset.windowSeconds * this.sampleRate / HOP / SUBWINDOWS));
            const offsetDb = preset.masking ? preset.masking[0] + (preset.masking[1] - preset.masking[0]) * s : 0;
            const mid = this.mid, side = this.side;
            mid.track(pm, sliceLength, preset, this.modelM);
            mid.gains(pm, preset, over, Math.pow(10, floorDb / 20), preset.masking ? this.masker.compute(mid.power, mid.noise, offsetDb) : null);
            const mono = sideEnergy < 1e-12;
            if (!mono) {
                side.track(ps, sliceLength, preset, this.modelS);
                side.gains(ps, preset, over * preset.sideOver, Math.pow(10, (floorDb + preset.sideFloorDb) / 20),
                    preset.masking ? this.masker.compute(side.power, side.noise, offsetDb) : null);
            }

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
    NoiseRemover.useRnnoise = useRnnoise;
    Object.defineProperty(NoiseRemover, 'hasRnnoise', { get: () => rnn !== null });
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
                    if (m.rnnoise) NoiseRemover.useRnnoise(m.rnnoise);
                    // Broadcast FM: the noise measured while recording, at the playhead
                    if (m.fmNoise) this.remover.setFmNoise(m.fmNoise.density, m.fmNoise.width, m.fmNoise.tau);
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
