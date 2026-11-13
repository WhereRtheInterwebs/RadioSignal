// Listening Post audio mixer (AudioWorklet): plays every station the page listens to, mixed to one stereo output.
// Each station has its own rings of samples (left and right) fed from the audio socket in 50 ms bursts. A station
// starts once TARGET seconds are buffered and re-buffers after an underrun. The radio's clock and the sound card's
// clock are never quite the same, so the read rate follows the (smoothed) buffer level by up to ±0.5%: the buffer
// neither drains nor grows, with no clicks.
const RING_SECONDS = 2;
const TARGET_SECONDS = 0.2;
const SOURCE_RATE = 48000;
const GAIN = 0.8;

class ListeningPostMixer extends AudioWorkletProcessor {
    constructor() {
        super();
        this.stations = new Map();
        this.ringSize = SOURCE_RATE * RING_SECONDS;
        this.target = SOURCE_RATE * TARGET_SECONDS;
        this.mono = new Set(); // stations played in mono: both channels averaged
        this.volumes = new Map();
        this.master = 1;
        this.muted = false;
        this.port.onmessage = (e) => {
            const m = e.data;
            if (m.mono !== undefined) {
                this.mono = new Set(m.mono);
                return;
            }
            if (m.volumes !== undefined) {
                this.volumes = new Map(m.volumes); // per-station gain, 0..1; stations not listed play at full
                return;
            }
            if (m.muted !== undefined) {
                this.muted = m.muted; // master mute: silence, while every station keeps its own state and keeps being read
                return;
            }
            if (m.master !== undefined) {
                this.master = m.master; // overall gain, 0..1, on top of each station's
                return;
            }
            if (m.remove !== undefined) {
                this.stations.delete(m.remove);
                return;
            }
            let s = this.stations.get(m.khz);
            if (!s) {
                s = {
                    left: new Float32Array(this.ringSize), right: new Float32Array(this.ringSize),
                    written: 0, read: 0, playing: false, level: this.target
                };
                this.stations.set(m.khz, s);
            }
            const left = m.left, right = m.right;
            for (let i = 0; i < left.length; i++) {
                const at = s.written % this.ringSize;
                s.left[at] = left[i];
                s.right[at] = right[i];
                s.written++;
            }
            // The page was in the background or the socket stalled and then caught up: skip to the newest audio
            if (s.written - s.read > this.ringSize - SOURCE_RATE / 4) {
                s.read = s.written - this.target;
                s.level = this.target;
            }
        };
    }

    process(inputs, outputs) {
        const out = outputs[0];
        const outLeft = out[0];
        const outRight = out.length > 1 ? out[1] : null;
        const frames = outLeft.length;
        const base = SOURCE_RATE / sampleRate;

        for (const [khz, s] of this.stations) {
            const mono = this.mono.has(khz);
            const gain = GAIN * (this.muted ? 0 : this.master) * (this.volumes.has(khz) ? this.volumes.get(khz) : 1);
            const fill = s.written - s.read;
            if (!s.playing) {
                if (fill < this.target) continue;
                s.playing = true;
                s.level = fill;
            }
            s.level += (fill - s.level) * 0.002;
            const error = Math.max(-1, Math.min(1, (s.level - this.target) / this.target));
            const step = base * (1 + error * 0.005);
            for (let i = 0; i < frames; i++) {
                if (s.read + 1 >= s.written) {
                    s.playing = false; // underrun: wait for the buffer to fill again
                    break;
                }
                const whole = Math.floor(s.read);
                const frac = s.read - whole;
                const a = whole % this.ringSize, b = (whole + 1) % this.ringSize;
                let l = s.left[a] + (s.left[b] - s.left[a]) * frac;
                let r = s.right[a] + (s.right[b] - s.right[a]) * frac;
                if (mono) l = r = (l + r) * 0.5;
                if (outRight) {
                    outLeft[i] += l * gain;
                    outRight[i] += r * gain;
                } else {
                    outLeft[i] += (l + r) * 0.5 * gain;
                }
                s.read += step;
            }
        }
        return true;
    }
}

registerProcessor('listening-post-mixer', ListeningPostMixer);
