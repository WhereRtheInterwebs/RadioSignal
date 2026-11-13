using System;
using System.Collections.Concurrent;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Streaming voice demodulator for one narrow channel: narrowband FM (two-way radio, marine, weather) or AM
    /// (aviation). The channel is demodulated at its own rate, filtered to the 300 Hz – 3 kHz voice band and resampled
    /// to the audio rate in one polyphase pass. The high-pass takes out the sub-audible CTCSS tones that FM radios send
    /// under the voice, and for AM the hum of the carrier's level changing.
    /// <para>
    /// FM: a phase discriminator; ±1.0 is the deviation given. AM: the envelope over its own slow average (a fast
    /// automatic gain control), so a carrier modulated 100% swings ±1.0 whatever its strength.
    /// </para>
    /// Not thread-safe: one producer feeds one instance. Different instances can run on different threads.
    /// </summary>
    public sealed class NarrowbandDemodulator
    {
        public enum Mode { Fm, Am }

        /// <summary>The voice band: flat to 3 kHz, gone by 4 kHz; the high-pass corner sits at 300 Hz.</summary>
        private const double AudioPassHz = 3_000, AudioStopHz = 4_000, HighPassHz = 300;

        /// <summary>Time constant of the AM gain control: slow next to speech, quick next to a carrier coming up.</summary>
        private const double AmLevelSeconds = 0.25;

        private static readonly ConcurrentDictionary<(long Numerator, int Denominator, int AudioRate), RationalResampler.Design> Designs = new();

        private readonly RationalResampler _resampler;
        private readonly float _radiansToUnits;
        private readonly float _levelAlpha;
        private readonly double _offsetBlendPerSample;
        private readonly float _b0, _b1, _b2, _a1, _a2;  // 2nd-order Butterworth high-pass at the audio rate
        private float _x1, _x2, _y1, _y2;
        private float[] _baseband = Array.Empty<float>();
        private ComplexF _previous;
        private float _level;
        private double _carrierOffsetHz;
        private bool _haveOffset;

        // Squelch: the last four demodulated samples (for the fourth difference across calls), the noise index, the
        // gate and its gain (eased, so opening and closing make no click)
        private float _p1, _p2, _p3, _p4;
        private double _noiseIndex = double.NaN;
        private float _gain;
        private readonly float _gainStep;

        /// <param name="channelSampleRateHz">Rate of the channel's samples. It need not be a whole number of Hz, only a ratio with a small denominator (19531.25, say).</param>
        /// <param name="mode">FM or AM.</param>
        /// <param name="audioSampleRateHz">Rate of the audio produced.</param>
        /// <param name="deviationHz">FM only: peak deviation that comes out as ±1.0 (5 kHz for marine and weather, 2.5 kHz for FRS).</param>
        public NarrowbandDemodulator(double channelSampleRateHz, Mode mode, int audioSampleRateHz = 48_000, double deviationHz = 5_000)
        {
            if (!(channelSampleRateHz >= 2 * AudioStopHz))
                throw new ArgumentOutOfRangeException(nameof(channelSampleRateHz), "The channel rate must be at least 8 kHz.");
            ArgumentOutOfRangeException.ThrowIfLessThan(audioSampleRateHz, 8_000);
            if (!(deviationHz > 0))
                throw new ArgumentOutOfRangeException(nameof(deviationHz));

            // The channel rate as a fraction: an FFT channel bank gives rates like 20 MHz × 16 / 16384 = 19531.25 Hz
            int denominator = 1;
            while (Math.Abs(channelSampleRateHz * denominator - Math.Round(channelSampleRateHz * denominator)) > 1e-6)
            {
                denominator *= 2;
                if (denominator > 1 << 16)
                    throw new ArgumentOutOfRangeException(nameof(channelSampleRateHz), "The channel rate must be a simple fraction of a Hz.");
            }
            long numerator = (long)Math.Round(channelSampleRateHz * denominator);

            ChannelSampleRateHz = channelSampleRateHz;
            AudioSampleRateHz = audioSampleRateHz;
            DeviationHz = deviationHz;
            Demodulation = mode;

            var design = Designs.GetOrAdd((numerator, denominator, audioSampleRateHz), static key =>
            {
                // audio / channel = audio × denominator / numerator, in lowest terms
                long up = (long)key.AudioRate * key.Denominator, down = key.Numerator;
                long gcd = (long)System.Numerics.BigInteger.GreatestCommonDivisor(up, down);
                double rate = (double)key.Numerator / key.Denominator;
                return RationalResampler.CreateLowpass(rate, checked((int)(up / gcd)), checked((int)(down / gcd)), AudioPassHz, AudioStopHz);
            });
            _resampler = new RationalResampler(design);

            _radiansToUnits = (float)(channelSampleRateHz / (2.0 * Math.PI * deviationHz));
            _levelAlpha = (float)(1.0 - Math.Exp(-1.0 / (channelSampleRateHz * AmLevelSeconds)));
            _offsetBlendPerSample = 1.0 / channelSampleRateHz; // about a second
            _gainStep = (float)(1.0 / (audioSampleRateHz * 0.005)); // 5 ms to open or close

            // FM opens at about 10 dB SINAD and AM at about 8 (real interference on the airband reached 0.02, a
            // little more carrier-like than noise). Noise alone gives about 1.7 (FM) and 0.18 (AM): the scales differ.
            if (mode == Mode.Am)
            {
                SquelchOpenBelow = 0.01;
                SquelchCloseAbove = 0.02;
            }

            // RBJ high-pass, Q = 1/√2
            double w = 2 * Math.PI * HighPassHz / audioSampleRateHz;
            double alpha = Math.Sin(w) / (2 * Math.Sqrt(0.5));
            double cos = Math.Cos(w), a0 = 1 + alpha;
            _b0 = (float)((1 + cos) / 2 / a0);
            _b1 = (float)(-(1 + cos) / a0);
            _b2 = _b0;
            _a1 = (float)(-2 * cos / a0);
            _a2 = (float)((1 - alpha) / a0);
        }

        public double ChannelSampleRateHz { get; }

        public int AudioSampleRateHz { get; }

        public double DeviationHz { get; }

        public Mode Demodulation { get; }

        /// <summary>How far the carrier sits from the channel centre (smoothed over about a second): the tuning error.</summary>
        public double CarrierOffsetHz => _carrierOffsetHz;

        /// <summary>
        /// How noisy the last call's signal was, from the demodulated signal's energy far above the voice band, where
        /// a real signal leaves almost nothing and noise fills it: a receiver's noise squelch. FM in radians² per
        /// sample, AM as the envelope's relative variance. Roughly 1 / (the channel's signal-to-noise ratio); about
        /// 1 or more for noise alone. NaN before the first call.
        /// </summary>
        public double NoiseIndex => _noiseIndex;

        /// <summary>The squelch opens when <see cref="NoiseIndex"/> falls below this...</summary>
        public double SquelchOpenBelow { get; set; } = 0.1;

        /// <summary>...and closes again when it rises above this.</summary>
        public double SquelchCloseAbove { get; set; } = 0.2;

        /// <summary>When off, the audio always plays, noise or not.</summary>
        public bool SquelchEnabled { get; set; } = true;

        /// <summary>True while a clean enough signal is there to be heard; otherwise the audio is silence.</summary>
        public bool SquelchOpen { get; private set; }

        /// <summary>True once the squelch has opened at least once: a real signal has been on this channel.</summary>
        public bool HasOpened { get; private set; }

        /// <summary>Most audio samples a call can produce from <paramref name="channelSamples"/> more samples.</summary>
        public int MaxAudioCount(int channelSamples) => _resampler.MaxOutputCount(channelSamples);

        /// <summary>
        /// Demodulates <paramref name="channel"/> and writes the audio that is now complete to <paramref name="audio"/>
        /// (size it with <see cref="MaxAudioCount"/>). Returns how many audio samples were written.
        /// </summary>
        public int Process(ReadOnlySpan<ComplexF> channel, Span<float> audio)
        {
            int n = channel.Length;
            if (n == 0)
                return 0;
            Measure(channel);
            return MakeAudio(n, audio);
        }

        /// <summary>
        /// Demodulates <paramref name="channel"/> only as far as the squelch needs (<see cref="NoiseIndex"/>,
        /// <see cref="SquelchOpen"/>, <see cref="CarrierOffsetHz"/>), without making audio: a fraction of the cost,
        /// for a channel nobody is hearing yet.
        /// </summary>
        public void Measure(ReadOnlySpan<ComplexF> channel)
        {
            int n = channel.Length;
            if (n == 0)
                return;
            if (_baseband.Length < n)
                _baseband = new float[Math.Max(n, _baseband.Length * 2)];

            // The carrier's offset, from the mean phase step (both modes)
            var previous = _previous;
            double sumRe = 0, sumIm = 0, amNoiseScale = 1.0;
            if (Demodulation == Mode.Fm)
            {
                for (int i = 0; i < n; i++)
                {
                    var x = channel[i];
                    float re = x.Real * previous.Real + x.Imag * previous.Imag;
                    float im = x.Imag * previous.Real - x.Real * previous.Imag;
                    sumRe += re;
                    sumIm += im;
                    _baseband[i] = MathF.Atan2(im, re) * _radiansToUnits;
                    previous = x;
                }
            }
            else
            {
                float level = _level;
                float alpha = _levelAlpha;
                if (level == 0)
                {
                    // The first call sets the level from its mean, not its first sample (which may be anywhere on
                    // the modulation's swing and would take a few time constants to forget)
                    double sum = 0;
                    for (int i = 0; i < n; i++)
                        sum += MathF.Sqrt(channel[i].Real * channel[i].Real + channel[i].Imag * channel[i].Imag);
                    level = (float)(sum / n);
                }
                double sumMagnitude = 0, sumLevel = 0;
                for (int i = 0; i < n; i++)
                {
                    var x = channel[i];
                    sumRe += x.Real * previous.Real + x.Imag * previous.Imag;
                    sumIm += x.Imag * previous.Real - x.Real * previous.Imag;
                    previous = x;
                    float magnitude = MathF.Sqrt(x.Real * x.Real + x.Imag * x.Imag);
                    level += alpha * (magnitude - level);
                    _baseband[i] = level > 1e-9f ? magnitude / level - 1f : 0f;
                    sumMagnitude += magnitude;
                    sumLevel += level;
                }
                _level = level;
                // The squelch measures the noise against this call's own level, not the gain control's slower one:
                // when a carrier drops, the gain control still remembers it for a while and the noise left behind
                // would look tiny beside it
                amNoiseScale = sumMagnitude > 0 ? Math.Pow(sumLevel / sumMagnitude, 2) : 1.0;
            }
            _previous = previous;

            double offset = Math.Atan2(sumIm, sumRe) * ChannelSampleRateHz / (2 * Math.PI);
            if (!_haveOffset)
            {
                _carrierOffsetHz = offset;
                _haveOffset = true;
            }
            else
            {
                _carrierOffsetHz += (offset - _carrierOffsetHz) * Math.Min(1.0, n * _offsetBlendPerSample);
            }

            // Noise squelch: the fourth difference passes little below a quarter of the channel rate (voice is down
            // 40 dB at 1 kHz) and white noise at 70 times its power, so this is the noise's power per sample
            float p1 = _p1, p2 = _p2, p3 = _p3, p4 = _p4;
            double high = 0;
            for (int i = 0; i < n; i++)
            {
                float x = _baseband[i];
                float d = x - 4 * p1 + 6 * p2 - 4 * p3 + p4;
                high += d * d;
                p4 = p3; p3 = p2; p2 = p1; p1 = x;
            }
            _p1 = p1; _p2 = p2; _p3 = p3; _p4 = p4;
            double index = high / (70.0 * n);
            if (Demodulation == Mode.Fm)
                index /= (double)_radiansToUnits * _radiansToUnits;
            else
                index *= amNoiseScale;
            _noiseIndex = index;
            if (!SquelchEnabled)
                SquelchOpen = true;
            else if (index < SquelchOpenBelow)
                SquelchOpen = true;
            else if (index > SquelchCloseAbove)
                SquelchOpen = false;
            if (SquelchOpen && SquelchEnabled)
                HasOpened = true;
        }

        /// <summary>The audio of the <paramref name="n"/> samples <see cref="Measure"/> just demodulated.</summary>
        private int MakeAudio(int n, Span<float> audio)
        {
            int count = _resampler.Process(_baseband.AsSpan(0, n), audio);

            // High-pass: the FM carrier's offset (DC), CTCSS tones and AM level changes go
            float x1 = _x1, x2 = _x2, y1 = _y1, y2 = _y2;
            float gain = _gain, target = SquelchOpen ? 1f : 0f;
            for (int i = 0; i < count; i++)
            {
                float x0 = audio[i];
                float y0 = _b0 * x0 + _b1 * x1 + _b2 * x2 - _a1 * y1 - _a2 * y2;
                x2 = x1; x1 = x0;
                y2 = y1; y1 = y0;
                gain = gain < target ? MathF.Min(target, gain + _gainStep) : MathF.Max(target, gain - _gainStep);
                audio[i] = Math.Clamp(y0 * gain, -1f, 1f);
            }
            _gain = gain;
            // Keep the filter from carrying denormals through silence
            _x1 = x1; _x2 = x2;
            _y1 = MathF.Abs(y1) < 1e-20f ? 0 : y1;
            _y2 = MathF.Abs(y2) < 1e-20f ? 0 : y2;
            return count;
        }
    }
}
