using System;
using System.Collections.Concurrent;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Streaming broadcast-FM demodulator for one channel: phase discriminator, 15 kHz audio low-pass and resampling
    /// to the audio rate in one polyphase pass (the 19 kHz stereo pilot is rejected), DC removal and de-emphasis.
    /// Mono: the sum of left and right, which is what the baseband below 15 kHz carries.
    /// <para>
    /// All state carries from one <see cref="Process"/> call to the next, so chunking the channel's samples changes
    /// nothing. The discriminator output of the last call (the FM multiplex, with the pilot, the stereo difference
    /// and the 57 kHz RDS subcarrier still in it) stays available in <see cref="Multiplex"/>.
    /// </para>
    /// Not thread-safe: one producer feeds one instance. Different instances can run on different threads.
    /// </summary>
    public sealed class WfmDemodulator
    {
        /// <summary>The audio band of broadcast FM ends at 15 kHz and the stereo pilot sits at 19 kHz.</summary>
        private const double AudioPassHz = 15_000, AudioStopHz = 19_000;

        // One coefficient table per rate pair, shared by every station
        private static readonly ConcurrentDictionary<(int ChannelRate, int AudioRate), RationalResampler.Design> Designs = new();

        private readonly RationalResampler _resampler;
        private readonly float _radiansToUnits;   // discriminator output of 1.0 = full deviation
        private readonly float _deemphasis;       // one-pole low-pass coefficient at the audio rate
        private readonly float _dcPole;
        private float[] _multiplex = Array.Empty<float>();
        private int _multiplexCount;
        private ComplexF _previous;
        private float _deemphasisState, _dcInput, _dcOutput;
        private double _carrierOffsetUnits;
        private bool _haveOffset;

        /// <param name="channelSampleRateHz">Rate of the channel's samples (a whole number of Hz).</param>
        /// <param name="audioSampleRateHz">Rate of the audio produced.</param>
        /// <param name="deviationHz">Peak deviation that comes out as ±1.0 (75 kHz for broadcast FM).</param>
        /// <param name="deemphasisSeconds">De-emphasis time constant: 75 µs in the Americas and South Korea, 50 µs elsewhere; 0 for none.</param>
        public WfmDemodulator(double channelSampleRateHz, int audioSampleRateHz = 48_000, double deviationHz = 75_000, double deemphasisSeconds = 75e-6)
        {
            int channelRate = (int)Math.Round(channelSampleRateHz);
            if (channelRate < 2 * 53_000 || Math.Abs(channelRate - channelSampleRateHz) > 1e-6)
                throw new ArgumentOutOfRangeException(nameof(channelSampleRateHz), "The channel rate must be a whole number of Hz, at least 106 kHz.");
            ArgumentOutOfRangeException.ThrowIfLessThan(audioSampleRateHz, 32_000);
            if (!(deviationHz > 0))
                throw new ArgumentOutOfRangeException(nameof(deviationHz));

            ChannelSampleRateHz = channelRate;
            AudioSampleRateHz = audioSampleRateHz;
            DeviationHz = deviationHz;

            var design = Designs.GetOrAdd((channelRate, audioSampleRateHz), static key =>
            {
                int gcd = (int)System.Numerics.BigInteger.GreatestCommonDivisor(key.ChannelRate, key.AudioRate);
                return RationalResampler.CreateLowpass(key.ChannelRate, key.AudioRate / gcd, key.ChannelRate / gcd, AudioPassHz, AudioStopHz);
            });
            _resampler = new RationalResampler(design);

            _radiansToUnits = (float)(channelRate / (2.0 * Math.PI * deviationHz));
            _deemphasis = deemphasisSeconds > 0 ? (float)(1.0 - Math.Exp(-1.0 / (audioSampleRateHz * deemphasisSeconds))) : 1f;
            _dcPole = (float)(1.0 - 2.0 * Math.PI * 5.0 / audioSampleRateHz); // 5 Hz high-pass
        }

        public int ChannelSampleRateHz { get; }

        public int AudioSampleRateHz { get; }

        public double DeviationHz { get; }

        /// <summary>The discriminator output of the last <see cref="Process"/> call, at the channel rate; ±1.0 is full deviation.</summary>
        public ReadOnlySpan<float> Multiplex => _multiplex.AsSpan(0, _multiplexCount);

        /// <summary>Mean power (I² + Q²) of the channel samples in the last <see cref="Process"/> call.</summary>
        public double ChannelPower { get; private set; }

        /// <summary>How far the carrier sits from the channel centre (smoothed over about a second): the tuning error.</summary>
        public double CarrierOffsetHz => _carrierOffsetUnits * DeviationHz;

        /// <summary>Most audio samples <see cref="Process"/> can produce from <paramref name="channelSamples"/> more samples.</summary>
        public int MaxAudioCount(int channelSamples) => _resampler.MaxOutputCount(channelSamples);

        /// <summary>
        /// Demodulates <paramref name="channel"/> and writes the audio that is now complete to <paramref name="audio"/>
        /// (size it with <see cref="MaxAudioCount"/>). Returns how many audio samples were written.
        /// </summary>
        public int Process(ReadOnlySpan<ComplexF> channel, Span<float> audio)
        {
            int n = channel.Length;
            if (_multiplex.Length < n)
                _multiplex = new float[Math.Max(n, _multiplex.Length * 2)];
            _multiplexCount = n;
            if (n == 0)
                return 0;

            // Phase step from each sample to the next: the angle of x[n]·conj(x[n−1])
            var previous = _previous;
            double sum = 0;
            for (int i = 0; i < n; i++)
            {
                var x = channel[i];
                float re = x.Real * previous.Real + x.Imag * previous.Imag;
                float im = x.Imag * previous.Real - x.Real * previous.Imag;
                float value = FastAtan2(im, re) * _radiansToUnits;
                _multiplex[i] = value;
                sum += value;
                previous = x;
            }
            _previous = previous;
            ChannelPower = SimdKernels.SumMagnitudeSquared(channel) / n;

            // The multiplex's mean is the carrier's offset from the channel centre
            double mean = sum / n;
            if (!_haveOffset)
            {
                _carrierOffsetUnits = mean;
                _haveOffset = true;
            }
            else
            {
                double blend = Math.Min(1.0, (double)n / ChannelSampleRateHz); // ~1 s time constant
                _carrierOffsetUnits += (mean - _carrierOffsetUnits) * blend;
            }

            int count = _resampler.Process(_multiplex.AsSpan(0, n), audio);
            float deemphasis = _deemphasisState, dcIn = _dcInput, dcOut = _dcOutput;
            for (int i = 0; i < count; i++)
            {
                float x = audio[i];
                dcOut = x - dcIn + _dcPole * dcOut;
                dcIn = x;
                deemphasis += _deemphasis * (dcOut - deemphasis);
                audio[i] = deemphasis;
            }
            _deemphasisState = deemphasis;
            _dcInput = dcIn;
            _dcOutput = dcOut;
            return count;
        }

        /// <summary>atan2 to within about 2e-5 rad, several times faster than <see cref="MathF.Atan2"/>.</summary>
        internal static float FastAtan2(float y, float x)
        {
            float ax = MathF.Abs(x), ay = MathF.Abs(y);
            float max = MathF.Max(ax, ay);
            if (max == 0f)
                return 0f;
            float z = MathF.Min(ax, ay) / max;
            float z2 = z * z;
            // Odd minimax polynomial for atan on [0, 1]
            float r = z * (0.99997726f + z2 * (-0.33262347f + z2 * (0.19354346f + z2 * (-0.11643287f + z2 * (0.05265332f + z2 * -0.01172120f)))));
            if (ay > ax) r = MathF.PI / 2 - r;
            if (x < 0f) r = MathF.PI - r;
            return y < 0f ? -r : r;
        }
    }
}
