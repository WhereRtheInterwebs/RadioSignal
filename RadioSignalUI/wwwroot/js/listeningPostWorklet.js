// Listening Post audio mixer (AudioWorklet): plays every station the page listens to, mixed to one output.
// Each station has its own ring of samples fed from the audio socket in 50 ms bursts. A station starts once
// TARGET seconds are buffered and re-buffers after an underrun. The radio's clock and the sound card's clock are
// never quite the same, so the read rate follows the (smoothed) buffer level by up to ±0.5%: the buffer neither
// drains nor grows, with no clicks.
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
        this.port.onmessage = (e) => {
            const m = e.data;
            if (m.remove !== undefined) {
                this.stations.delete(m.remove);
                return;
            }
            let s = this.stations.get(m.khz);
            if (!s) {
                s = { ring: new Float32Array(this.ringSize), written: 0, read: 0, playing: false, level: this.target };
                this.stations.set(m.khz, s);
            }
            const samples = m.samples;
            for (let i = 0; i < samples.length; i++) {
                s.ring[s.written % this.ringSize] = samples[i];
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
        const left = out[0];
        const frames = left.length;
        const base = SOURCE_RATE / sampleRate;

        for (const s of this.stations.values()) {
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
                const a = s.ring[whole % this.ringSize];
                const b = s.ring[(whole + 1) % this.ringSize];
                left[i] += (a + (b - a) * frac) * GAIN;
                s.read += step;
            }
        }

        for (let ch = 1; ch < out.length; ch++) out[ch].set(left);
        return true;
    }
}

registerProcessor('listening-post-mixer', ListeningPostMixer);
