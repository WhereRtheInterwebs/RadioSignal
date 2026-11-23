using System;
using System.Collections.Concurrent;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Streaming voice demodulator for one narrow channel: narrowband FM (two-way radio, marine, weather), AM
    /// (aviation, broadcast) or single sideband (HF voice). The channel is demodulated at its own rate, filtered to the 300 Hz – 3 kHz voice band and resampled
    /// to the audio rate in one polyphase pass. The high-pass takes out the sub-audible CTCSS tones that FM radios send
    /// under the voice, and for AM the hum of the carrier's level changing.
    /// <para>
    /// FM: a phase discriminator; ±1.0 is the deviation given. AM: the envelope over its own slow average (a fast
    /// automatic gain control), so a carrier modulated 100% swings ±1.0 whatever its strength.
    /// </para>
    /// <para>
    /// SSB: the channel is centred on the sideband, <see cref="SidebandCentreHz"/> above the dial frequency for USB or
    /// below it for LSB. The sideband is filtered to ±1.2 kHz around that centre (I and Q separately, on the way to the
    /// audio rate), mixed back so the dial frequency is 0 Hz, and its real part is the audio: 300 Hz to 2.7 kHz, with
    /// the other sideband rejected. There is no carrier, so a fast-attack, slow-release gain control sets the level and
    /// the squelch opens on in-channel power well above the channel's own tracked noise floor.
    /// </para>
    /// Not thread-safe: one producer feeds one instance. Different instances can run on different threads.
    /// </summary>
    public sealed class NarrowbandDemodulator
    {
        public enum Mode { Fm, Am, Usb, Lsb }

        /// <summary>The voice band: flat to 3 kHz, gone by 4 kHz; the high-pass corner sits at 300 Hz.</summary>
        private const double AudioPassHz = 3_000, AudioStopHz = 4_000, HighPassHz = 300;

        /// <summary>
        /// SSB: the middle of the 300 Hz – 2.7 kHz voice sideband, from the dial frequency. A receiver centres an SSB
        /// channel here (above the dial for USB, below it for LSB).
        /// </summary>
        public const double SidebandCentreHz = 1_500;

        /// <summary>SSB: the sideband filter, flat to ±1.2 kHz around its centre and gone by ±1.5 kHz.</summary>
        private const double SidebandPassHz = 1_200, SidebandStopHz = 1_500;

        /// <summary>SSB gain control: how fast the level falls after a peak, so speech holds its level across syllables.</summary>
        private const double SsbReleaseSeconds = 0.6;

        /// <summary>SSB squelch: the noise floor is tracked over pieces of the channel this long.</summary>
        private const double SsbPieceSeconds = 0.02;

        /// <summary>SSB squelch: how long the noise floor takes to rise to a signal that stays (it falls to a lower one quickly).</summary>
        private const double SsbFloorRiseSeconds = 10.0;

        /// <summary>Time constant of the AM gain control: slow next to speech, quick next to a carrier coming up.</summary>
        private const double AmLevelSeconds = 0.25;

        private static readonly ConcurrentDictionary<(long Numerator, int Denominator, int AudioRate, double PassHz, double StopHz), RationalResampler.Design> Designs = new();

        private readonly RationalResampler _resampler;
        private readonly RationalResampler? _resamplerQ; // SSB: the quadrature half, through the same filter
        private float[] _basebandQ = Array.Empty<float>(), _audioQ = Array.Empty<float>();
        private readonly double _sidebandStep;           // SSB: radians per audio sample of the mix back to the dial
        private double _sidebandPhase;
        private readonly float _agcRelease;
        private float _agcLevel;
        private double _noiseFloor;                      // SSB: the channel's quietest power lately
        private readonly int _pieceSamples;
        private readonly double _floorRise;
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
        /// <param name="audioBandwidthHz">
        /// FM and AM: the top of the audio, flat to here and gone 1 kHz above (3 kHz for voice; 4.5 kHz suits AM
        /// broadcast). The channel rate must be at least twice where it is gone. SSB is always 300 Hz to 2.7 kHz.
        /// </param>
        public NarrowbandDemodulator(double channelSampleRateHz, Mode mode, int audioSampleRateHz = 48_000, double deviationHz = 5_000,
            double audioBandwidthHz = AudioPassHz)
        {
            if (!(audioBandwidthHz >= 1_000))
                throw new ArgumentOutOfRangeException(nameof(audioBandwidthHz), "The audio must reach at least 1 kHz.");
            bool ssb = mode is Mode.Usb or Mode.Lsb;
            double passHz = ssb ? SidebandPassHz : audioBandwidthHz;
            double stopHz = ssb ? SidebandStopHz : audioBandwidthHz + (AudioStopHz - AudioPassHz);
            double minimumRateHz = Math.Max(2 * AudioStopHz, 2 * stopHz);
            if (!(channelSampleRateHz >= minimumRateHz))
                throw new ArgumentOutOfRangeException(nameof(channelSampleRateHz), $"The channel rate must be at least {minimumRateHz / 1000:0.#} kHz.");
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

            var design = Designs.GetOrAdd((numerator, denominator, audioSampleRateHz, passHz, stopHz), static key =>
            {
                // audio / channel = audio × denominator / numerator, in lowest terms
                long up = (long)key.AudioRate * key.Denominator, down = key.Numerator;
                long gcd = (long)System.Numerics.BigInteger.GreatestCommonDivisor(up, down);
                double rate = (double)key.Numerator / key.Denominator;
                return RationalResampler.CreateLowpass(rate, checked((int)(up / gcd)), checked((int)(down / gcd)), key.PassHz, key.StopHz);
            });
            _resampler = new RationalResampler(design);
            if (ssb)
            {
                _resamplerQ = new RationalResampler(design);
                // Back from the sideband's centre to the dial: up for USB (the voice is above the dial), down for LSB
                _sidebandStep = (mode == Mode.Usb ? 1 : -1) * 2 * Math.PI * SidebandCentreHz / audioSampleRateHz;
                _agcRelease = (float)Math.Exp(-1.0 / (audioSampleRateHz * SsbReleaseSeconds));
                _pieceSamples = Math.Max(1, (int)Math.Round(channelSampleRateHz * SsbPieceSeconds));
                _floorRise = Math.Min(1.0, SsbPieceSeconds / SsbFloorRiseSeconds);
                _carrierOffsetHz = double.NaN; // no carrier to measure
                // Power 4× (6 dB) over the floor opens it, under 2× closes it
                SquelchOpenBelow = 0.25;
                SquelchCloseAbove = 0.5;
            }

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

        /// <summary>How far the carrier sits from the channel centre (smoothed over about a second): the tuning error. NaN for SSB, which has no carrier.</summary>
        public double CarrierOffsetHz => _carrierOffsetHz;

        /// <summary>
        /// How noisy the last call's signal was, from the demodulated signal's energy far above the voice band, where
        /// a real signal leaves almost nothing and noise fills it: a receiver's noise squelch. FM in radians² per
        /// sample, AM as the envelope's relative variance, SSB as the channel's noise floor over its power. Roughly
        /// 1 / (the channel's signal-to-noise ratio); about 1 or more for noise alone. NaN before the first call.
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
            if (_resamplerQ != null)
            {
                MeasureSideband(channel);
                return;
            }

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

        /// <summary>
        /// SSB: keeps the channel's I and Q for the audio and runs the squelch on its power against the channel's
        /// noise floor (its quietest 20 ms lately: speech leaves gaps, so the floor finds the noise between words).
        /// </summary>
        private void MeasureSideband(ReadOnlySpan<ComplexF> channel)
        {
            int n = channel.Length;
            if (_basebandQ.Length < _baseband.Length)
                _basebandQ = new float[_baseband.Length];
            double total = 0, floor = _noiseFloor;
            for (int start = 0; start < n; start += _pieceSamples)
            {
                int end = Math.Min(n, start + _pieceSamples);
                double sum = 0;
                for (int i = start; i < end; i++)
                {
                    var x = channel[i];
                    _baseband[i] = x.Real;
                    _basebandQ[i] = x.Imag;
                    sum += x.Real * x.Real + x.Imag * x.Imag;
                }
                total += sum;
                // A short last piece is too rough a measure of the floor
                if (end - start < _pieceSamples / 2)
                    continue;
                double piece = sum / (end - start);
                if (!(floor > 0))
                    floor = piece;
                else if (piece < floor)
                    floor += (piece - floor) * 0.5;
                else
                    floor += (piece - floor) * _floorRise;
            }
            _noiseFloor = floor;

            double power = total / n;
            double index = power > 0 && floor > 0 ? floor / power : double.PositiveInfinity;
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

        /// <summary>
        /// SSB: the sideband's I and Q, filtered and brought to the audio rate, mixed back so the dial frequency is
        /// 0 Hz; the real part is the audio, levelled by a fast-attack, slow-release gain control.
        /// </summary>
        private int MakeSidebandAudio(int n, Span<float> audio)
        {
            if (_audioQ.Length < audio.Length)
                _audioQ = new float[audio.Length];
            int count = _resampler.Process(_baseband.AsSpan(0, n), audio);
            int countQ = _resamplerQ!.Process(_basebandQ.AsSpan(0, n), _audioQ);
            count = Math.Min(count, countQ); // the same filter on the same counts: they agree
            double phase = _sidebandPhase, step = _sidebandStep;
            float level = _agcLevel, release = _agcRelease;
            for (int i = 0; i < count; i++)
            {
                var (sin, cos) = Math.SinCos(phase);
                phase += step;
                float y = (float)(audio[i] * cos - _audioQ[i] * sin);
                float magnitude = MathF.Abs(y);
                level = magnitude > level ? magnitude : level * release;
                audio[i] = level > 1e-9f ? 0.5f * y / level : 0f;
            }
            _sidebandPhase = phase % (2 * Math.PI);
            _agcLevel = level;
            return count;
        }

        /// <summary>The audio of the <paramref name="n"/> samples <see cref="Measure"/> just demodulated.</summary>
        private int MakeAudio(int n, Span<float> audio)
        {
            int count = _resamplerQ != null ? MakeSidebandAudio(n, audio) : _resampler.Process(_baseband.AsSpan(0, n), audio);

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
