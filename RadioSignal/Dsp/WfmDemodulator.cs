using System;
using System.Collections.Concurrent;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Streaming broadcast-FM demodulator for one channel: phase discriminator, stereo decoder, 15 kHz audio
    /// low-pass and resampling to the audio rate in one polyphase pass (the 19 kHz pilot is rejected), DC removal and
    /// de-emphasis.
    /// <para>
    /// Stereo: a station that broadcasts in stereo adds a 19 kHz pilot tone and sends left − right on a suppressed
    /// 38 kHz carrier locked to twice the pilot. A phase-locked loop follows the pilot; once it holds
    /// (<see cref="PilotDetected"/>), the difference signal is brought down with the doubled pilot, filtered like the
    /// sum, and left and right come out separately (<see cref="IsStereo"/>). Without a pilot both outputs carry the
    /// same mono signal, and the second filter is not run.
    /// </para>
    /// <para>
    /// All state carries from one <see cref="Process(ReadOnlySpan{ComplexF}, Span{float}, Span{float})"/> call to the
    /// next, so chunking the channel's samples changes nothing. The discriminator output of the last call (the FM
    /// multiplex, with the pilot, the stereo difference and the 57 kHz RDS subcarrier still in it) stays available
    /// in <see cref="Multiplex"/>.
    /// </para>
    /// Not thread-safe: one producer feeds one instance. Different instances can run on different threads.
    /// </summary>
    public sealed class WfmDemodulator
    {
        /// <summary>The audio band of broadcast FM ends at 15 kHz and the stereo pilot sits at 19 kHz.</summary>
        private const double AudioPassHz = 15_000, AudioStopHz = 19_000;
        private const double PilotHz = 19_000;

        /// <summary>The pilot loop's filter is updated once per this many samples (about 0.1 ms).</summary>
        private const int PilotBlock = 32;

        /// <summary>
        /// The pilot is sent at 8-10% of full deviation. It counts as present above the first level and as gone
        /// below the second, each for <see cref="PilotHoldBlocks"/> loop updates in a row (about 100 ms).
        /// </summary>
        private const double PilotOnLevel = 0.04, PilotOffLevel = 0.025;
        private const int PilotHoldBlocks = 1000;

        // One coefficient table per rate pair, shared by every station
        private static readonly ConcurrentDictionary<(int ChannelRate, int AudioRate), RationalResampler.Design> Designs = new();

        private readonly RationalResampler _sumResampler, _differenceResampler;
        private readonly float _radiansToUnits;   // discriminator output of 1.0 = full deviation
        private readonly float _deemphasis;       // one-pole low-pass coefficient at the audio rate
        private readonly float _dcPole;
        private float[] _multiplex = Array.Empty<float>();
        private float[] _difference = Array.Empty<float>();
        private float[] _monoScratch = Array.Empty<float>();
        private int _multiplexCount;
        private ComplexF _previous;
        private AudioChannelState _left, _right;
        private double _carrierOffsetUnits;
        private bool _haveOffset;

        // Pilot loop: an oscillator (cos, sin) turned by a fixed rotation per sample between loop updates
        private readonly double _pilotNominalStep, _pilotMaxStepError, _pilotAlpha, _pilotBeta;
        private double _pilotCos = 1, _pilotSin, _pilotStep, _rotationCos, _rotationSin;
        private double _pilotErrorSum, _pilotLevelSum, _pilotLevel, _pilotError;
        private int _pilotBlockCount, _pilotHold;
        private bool _differenceRunning;

        // Stereo blend: the target set from outside and the eased value applied per audio sample
        private readonly float _blendStep;
        private float _blendTarget = 1f, _blend = 1f;

        /// <summary>De-emphasis and DC removal state of one audio channel.</summary>
        private struct AudioChannelState
        {
            public float Deemphasis, DcInput, DcOutput;
        }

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
            _sumResampler = new RationalResampler(design);
            _differenceResampler = new RationalResampler(design);

            _radiansToUnits = (float)(channelRate / (2.0 * Math.PI * deviationHz));
            _deemphasis = deemphasisSeconds > 0 ? (float)(1.0 - Math.Exp(-1.0 / (audioSampleRateHz * deemphasisSeconds))) : 1f;
            _dcPole = (float)(1.0 - 2.0 * Math.PI * 5.0 / audioSampleRateHz); // 5 Hz high-pass
            _blendStep = (float)(1.0 - Math.Exp(-1.0 / (audioSampleRateHz * BlendSeconds)));
            DeemphasisSeconds = Math.Max(0, deemphasisSeconds);
            _noise = new FmNoiseMeter(channelRate);

            // About 30 Hz of loop bandwidth, critically damped, updated once per PilotBlock samples. The pilot is
            // within 2 Hz of 19 kHz at the transmitter; the receiver's clock error adds a fraction of a Hz.
            _pilotNominalStep = 2.0 * Math.PI * PilotHz / channelRate;
            _pilotMaxStepError = 2.0 * Math.PI * 20.0 / channelRate;
            double natural = 2.0 * Math.PI * 30.0 * PilotBlock / channelRate;
            _pilotAlpha = 2 * 0.707 * natural;
            _pilotBeta = natural * natural;
            _pilotStep = _pilotNominalStep;
            (_rotationSin, _rotationCos) = Math.SinCos(_pilotStep);
        }

        public int ChannelSampleRateHz { get; }

        public int AudioSampleRateHz { get; }

        public double DeviationHz { get; }

        /// <summary>The de-emphasis time constant applied to the audio (0 for none).</summary>
        public double DeemphasisSeconds { get; }

        private readonly FmNoiseMeter _noise;

        /// <summary>
        /// The station's noise as measured in its multiplex (<see cref="FmNoiseMeter.Density"/>): the multiplex's
        /// one-sided noise density at f is this times f². With <see cref="StereoWidth"/> and
        /// <see cref="DeemphasisSeconds"/> it gives the noise in the audio at every frequency: k·f² in the sum,
        /// 2k·(38 kHz² + f²)·width² in the difference, both times the de-emphasis. NaN until measured.
        /// </summary>
        public double NoiseDensity => _noise.Density;

        /// <summary>The discriminator output of the last call, at the channel rate; ±1.0 is full deviation.</summary>
        public ReadOnlySpan<float> Multiplex => _multiplex.AsSpan(0, _multiplexCount);

        /// <summary>Mean power (I² + Q²) of the channel samples in the last call.</summary>
        public double ChannelPower { get; private set; }

        /// <summary>How far the carrier sits from the channel centre (smoothed over about a second): the tuning error.</summary>
        public double CarrierOffsetHz => _carrierOffsetUnits * DeviationHz;

        /// <summary>True while the station's 19 kHz stereo pilot is present and the loop is locked to it.</summary>
        public bool PilotDetected { get; private set; }

        /// <summary>The pilot's level as a fraction of full deviation (stations send 0.08 to 0.10); near 0 without one.</summary>
        public double PilotLevel => _pilotLevel;

        /// <summary>
        /// Whether to decode stereo when the pilot is there. Turn it off for a weak station: the difference signal
        /// sits where FM noise is strongest, so stereo adds far more hiss than mono carries.
        /// </summary>
        public bool StereoEnabled { get; set; } = true;

        /// <summary>True while left and right come out separately.</summary>
        public bool IsStereo => PilotDetected && StereoEnabled;

        /// <summary>
        /// How much of the stereo difference to keep while <see cref="IsStereo"/>: 1 for full separation, 0 for mono,
        /// in between for a narrower stereo image. A receiver blends a middling station this way: the difference
        /// carries most of the hiss, so turning it down quiets the audio far more than it narrows the sound.
        /// Changes are eased in over about <see cref="BlendSeconds"/> so the image never jumps.
        /// </summary>
        public double StereoBlend
        {
            get => _blendTarget;
            set => _blendTarget = (float)Math.Clamp(double.IsNaN(value) ? 1.0 : value, 0.0, 1.0);
        }

        /// <summary>The stereo width actually applied to the last sample: 0 while mono, else <see cref="StereoBlend"/> eased in.</summary>
        public double StereoWidth => _differenceRunning ? _blend : 0.0;

        /// <summary>Time constant over which a change of <see cref="StereoBlend"/> is eased in.</summary>
        private const double BlendSeconds = 0.15;

        /// <summary>Most audio samples a call can produce (per output) from <paramref name="channelSamples"/> more samples.</summary>
        public int MaxAudioCount(int channelSamples) => _sumResampler.MaxOutputCount(channelSamples);

        /// <summary>
        /// Mono form: demodulates <paramref name="channel"/> and writes left + right (halved) to
        /// <paramref name="audio"/>. Returns how many audio samples were written.
        /// </summary>
        public int Process(ReadOnlySpan<ComplexF> channel, Span<float> audio)
        {
            if (_monoScratch.Length < audio.Length)
                _monoScratch = new float[audio.Length];
            int count = Process(channel, audio, _monoScratch.AsSpan(0, audio.Length));
            if (IsStereo)
            {
                for (int i = 0; i < count; i++)
                    audio[i] = 0.5f * (audio[i] + _monoScratch[i]);
            }
            return count;
        }

        /// <summary>
        /// Demodulates <paramref name="channel"/> and writes the audio that is now complete to <paramref name="left"/>
        /// and <paramref name="right"/> (size both with <see cref="MaxAudioCount"/>). Returns how many audio samples
        /// were written to each. While <see cref="IsStereo"/> is false both get the same mono signal.
        /// </summary>
        public int Process(ReadOnlySpan<ComplexF> channel, Span<float> left, Span<float> right)
        {
            int n = channel.Length;
            if (_multiplex.Length < n)
            {
                _multiplex = new float[Math.Max(n, _multiplex.Length * 2)];
                _difference = new float[_multiplex.Length];
            }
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

            TrackPilot(n);
            _noise.Process(_multiplex.AsSpan(0, n));

            // Below 15 kHz the multiplex is (left + right) / 2
            int count = _sumResampler.Process(_multiplex.AsSpan(0, n), left);
            if (IsStereo)
            {
                if (!_differenceRunning)
                {
                    // Joins in step with the sum filter, so both give the same number of samples from here on
                    _differenceResampler.AlignWith(_sumResampler);
                    // AlignWith copied the state after this call's input; this call's difference is skipped
                    _differenceRunning = true;
                    // Stereo starts at the width asked for; only later changes are eased
                    _blend = _blendTarget;
                    left.Slice(0, count).CopyTo(right);
                }
                else
                {
                    _differenceResampler.Process(_difference.AsSpan(0, n), right.Slice(0, count));
                    float blend = _blend, target = _blendTarget, step = _blendStep;
                    for (int i = 0; i < count; i++)
                    {
                        blend += step * (target - blend);
                        float half = left[i], difference = right[i] * blend;
                        left[i] = half + difference;
                        right[i] = half - difference;
                    }
                    // Snap once close enough, so a full or zero blend is exact
                    _blend = Math.Abs(target - blend) < 2e-3f ? target : blend;
                }
            }
            else
            {
                _differenceRunning = false;
            }

            Finish(left.Slice(0, count), ref _left);
            if (_differenceRunning)
                Finish(right.Slice(0, count), ref _right);
            else
            {
                left.Slice(0, count).CopyTo(right);
                _right = _left;
            }
            return count;
        }

        /// <summary>
        /// Follows the 19 kHz pilot through the multiplex and writes the stereo difference signal, the multiplex
        /// times twice the doubled pilot, to <c>_difference</c>.
        /// </summary>
        private void TrackPilot(int n)
        {
            double cos = _pilotCos, sin = _pilotSin, rotationCos = _rotationCos, rotationSin = _rotationSin;
            double errorSum = _pilotErrorSum, levelSum = _pilotLevelSum;
            int blockCount = _pilotBlockCount;
            for (int i = 0; i < n; i++)
            {
                float x = _multiplex[i];
                // With the oscillator's sine in phase with the pilot, sin(2θ) = 2·sin·cos is the 38 kHz carrier;
                // times 2 again because mixing a double-sideband signal down halves it
                _difference[i] = (float)(4.0 * x * sin * cos);
                errorSum += x * cos;   // the pilot against the oscillator's cosine: zero when in phase
                levelSum += x * sin;   // and against its sine: the pilot's level

                double next = cos * rotationCos - sin * rotationSin;
                sin = sin * rotationCos + cos * rotationSin;
                cos = next;

                if (++blockCount < PilotBlock)
                    continue;
                blockCount = 0;
                double error = errorSum * 2.0 / PilotBlock, level = levelSum * 2.0 / PilotBlock;
                errorSum = levelSum = 0;
                _pilotLevel += (level - _pilotLevel) * 0.01;
                _pilotError += (error - _pilotError) * 0.01;

                // The error is the pilot's level times the sine of the phase difference: divide the level out
                double phaseError = Math.Clamp(error / Math.Max(_pilotLevel, 0.02), -1.0, 1.0);
                _pilotStep = Math.Clamp(_pilotStep + _pilotBeta * phaseError / PilotBlock,
                    _pilotNominalStep - _pilotMaxStepError, _pilotNominalStep + _pilotMaxStepError);
                (rotationSin, rotationCos) = Math.SinCos(_pilotStep);
                var (nudgeSin, nudgeCos) = Math.SinCos(_pilotAlpha * phaseError);
                next = cos * nudgeCos - sin * nudgeSin;
                sin = sin * nudgeCos + cos * nudgeSin;
                cos = next;
                double length = Math.Sqrt(cos * cos + sin * sin); // rounding would let it drift from 1
                cos /= length;
                sin /= length;

                // Present: a steady level with the loop settled on it. Each state must hold before it is believed.
                bool locked = _pilotLevel > PilotOnLevel && Math.Abs(_pilotError) < 0.3 * _pilotLevel;
                bool gone = _pilotLevel < PilotOffLevel;
                if (!PilotDetected)
                {
                    _pilotHold = locked ? _pilotHold + 1 : 0;
                    if (_pilotHold >= PilotHoldBlocks)
                    {
                        PilotDetected = true;
                        _pilotHold = 0;
                    }
                }
                else
                {
                    _pilotHold = gone ? _pilotHold + 1 : 0;
                    if (_pilotHold >= PilotHoldBlocks)
                    {
                        PilotDetected = false;
                        _pilotHold = 0;
                    }
                }
            }
            _pilotCos = cos;
            _pilotSin = sin;
            _rotationCos = rotationCos;
            _rotationSin = rotationSin;
            _pilotErrorSum = errorSum;
            _pilotLevelSum = levelSum;
            _pilotBlockCount = blockCount;
        }

        /// <summary>DC removal and de-emphasis of one audio channel, in place.</summary>
        private void Finish(Span<float> audio, ref AudioChannelState state)
        {
            float deemphasis = state.Deemphasis, dcIn = state.DcInput, dcOut = state.DcOutput;
            for (int i = 0; i < audio.Length; i++)
            {
                float x = audio[i];
                dcOut = x - dcIn + _dcPole * dcOut;
                dcIn = x;
                deemphasis += _deemphasis * (dcOut - deemphasis);
                audio[i] = deemphasis;
            }
            state.Deemphasis = deemphasis;
            state.DcInput = dcIn;
            state.DcOutput = dcOut;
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
