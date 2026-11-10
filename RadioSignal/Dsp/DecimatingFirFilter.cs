using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// High-speed Frequency-Translating Polyphase FIR Decimator.
    /// Performs three core SDR operations in a single pass:
    /// 1. Mixes an offset RF signal to DC baseband (optional NCO frequency shift).
    /// 2. Applies an anti-aliasing Blackman-Harris windowed-sinc low-pass FIR filter.
    /// 3. Downsamples by an integer factor M, computing the FIR convolution ONLY on the kept output samples
    ///    (giving an M-fold speedup over filtering then decimating).
    /// </summary>
    public sealed class DecimatingFirFilter
    {
        private float[] _taps = Array.Empty<float>();
        private ComplexF[] _ComplexTaps = Array.Empty<ComplexF>();
        // SIMD layouts (see SimdKernels): real taps duplicated per I/Q lane, complex taps lane-swapped (hI, hR).
        private float[] _tapPairs = Array.Empty<float>();
        private float[] _complexTapsSwapped = Array.Empty<float>();
        private double _cachedSampleRateHz;
        private double _cachedCutoffHz;
        private double _cachedFreqOffsetHz;
        private int _cachedTapCount;

        /// <summary>
        /// Designs a Blackman-Harris 4-term windowed-sinc low-pass FIR filter (~92 dB stopband attenuation).
        /// </summary>
        public static float[] DesignLowpassTaps(double sampleRateHz, double cutoffHz, int numTaps)
        {
            if (numTaps < 5) numTaps = 5;
            if (numTaps % 2 == 0) numTaps++; // Odd length for symmetric Type-I FIR

            if (sampleRateHz < 500.0) sampleRateHz = 500.0;
            // Clamp cutoff safely below Nyquist
            double maxCutoff = Math.Max(100.0, sampleRateHz * 0.48);
            cutoffHz = Math.Clamp(cutoffHz, 100.0, maxCutoff);

            double fc = cutoffHz / sampleRateHz; // Normalized cutoff in [0, 0.5]
            var taps = new float[numTaps];
            int M = numTaps - 1;
            int mid = M / 2;
            double twoPi = 2.0 * Math.PI;

            // Blackman-Harris 4-term window coefficients (92 dB sidelobe suppression)
            const double a0 = 0.35875;
            const double a1 = 0.48829;
            const double a2 = 0.14128;
            const double a3 = 0.01168;

            double sum = 0.0;
            for (int n = 0; n <= M; n++)
            {
                int k = n - mid;
                double sinc = (k == 0)
                    ? 2.0 * fc
                    : Math.Sin(twoPi * fc * k) / (Math.PI * k);

                double w = a0
                         - a1 * Math.Cos(twoPi * n / M)
                         + a2 * Math.Cos(2.0 * twoPi * n / M)
                         - a3 * Math.Cos(3.0 * twoPi * n / M);

                double val = sinc * w;
                taps[n] = (float)val;
                sum += val;
            }

            // Normalize for unity gain (0 dB) in passband
            if (Math.Abs(sum) > 1e-12)
            {
                float invSum = (float)(1.0 / sum);
                for (int i = 0; i < taps.Length; i++)
                    taps[i] *= invSum;
            }

            return taps;
        }

        /// <summary>Low-pass cutoff for a channel: half its bandwidth, kept below 0.45 × the decimated rate.</summary>
        internal static double ChannelCutoffHz(double inputSampleRateHz, double channelBandwidthHz, int decimationFactor)
        {
            double postDecimationNyquistHz = (inputSampleRateHz / Math.Max(1, decimationFactor)) * 0.45;
            return Math.Min(channelBandwidthHz * 0.5, postDecimationNyquistHz);
        }

        /// <summary>
        /// Dynamic tap sizing (always odd): sharp skirts for narrow channels at high sample rates. The target
        /// transition width is ~35% of the channel bandwidth (minimum 15 kHz), clamped to [max(31, 3M+1), 511].
        /// </summary>
        internal static int ChannelTapCount(double inputSampleRateHz, double channelBandwidthHz, int decimationFactor)
        {
            double targetTransitionHz = Math.Max(15_000.0, channelBandwidthHz * 0.35);
            int requiredTaps = (int)Math.Ceiling(3.3 * inputSampleRateHz / targetTransitionHz);
            return Math.Clamp(requiredTaps, Math.Max(31, decimationFactor * 3 + 1), 511) | 1;
        }

        private void EnsureFilterConfigured(double sampleRateHz, double cutoffHz, double freqOffsetHz, int numTaps)
        {
            if (numTaps % 2 == 0) numTaps++;
            if (_taps.Length == numTaps &&
                Math.Abs(_cachedSampleRateHz - sampleRateHz) < 1.0 &&
                Math.Abs(_cachedCutoffHz - cutoffHz) < 1.0 &&
                Math.Abs(_cachedFreqOffsetHz - freqOffsetHz) < 1.0 &&
                _cachedTapCount == numTaps)
            {
                return;
            }

            _taps = DesignLowpassTaps(sampleRateHz, cutoffHz, numTaps);
            _ComplexTaps = new ComplexF[numTaps];
            _tapPairs = new float[numTaps * 2];
            for (int k = 0; k < numTaps; k++)
            {
                _tapPairs[2 * k] = _taps[k];
                _tapPairs[2 * k + 1] = _taps[k];
            }

            bool hasFreqShift = Math.Abs(freqOffsetHz) > 1.0;
            if (hasFreqShift)
            {
                int halfTaps = numTaps / 2;
                double omega = -2.0 * Math.PI * freqOffsetHz / sampleRateHz;
                for (int k = 0; k < numTaps; k++)
                {
                    float tapPhase = (float)(omega * (k - halfTaps));
                    var (s, c) = MathF.SinCos(tapPhase);
                    _ComplexTaps[k] = new ComplexF(_taps[k] * c, _taps[k] * s);
                }
                _complexTapsSwapped = new float[numTaps * 2];
                for (int k = 0; k < numTaps; k++)
                {
                    _complexTapsSwapped[2 * k] = _ComplexTaps[k].Imag;
                    _complexTapsSwapped[2 * k + 1] = _ComplexTaps[k].Real;
                }
            }

            _cachedSampleRateHz = sampleRateHz;
            _cachedCutoffHz = cutoffHz;
            _cachedFreqOffsetHz = freqOffsetHz;
            _cachedTapCount = numTaps;
        }

        /// <summary>
        /// Filters and decimates the input complex baseband signal in a single polyphase pass.
        /// Returns the number of output samples written to <paramref name="output"/>.
        /// </summary>
        /// <param name="input">Raw input ComplexF samples at <paramref name="inputSampleRateHz"/>.</param>
        /// <param name="output">Output buffer (must have length >= input.Length / decimationFactor).</param>
        /// <param name="inputSampleRateHz">Input sample rate in Hz (e.g. 8_000_000 or 20_000_000).</param>
        /// <param name="channelBandwidthHz">Passband bandwidth in Hz (e.g. 200_000 for 200 kHz OOK channel).</param>
        /// <param name="decimationFactor">Integer downsampling factor M >= 1.</param>
        /// <param name="frequencyOffsetHz">Offset from center frequency in Hz (targetFreq - centerFreq).</param>
        /// <param name="numTaps">Number of FIR filter taps (automatically scaled with decimation factor if 0).</param>
        public int Process(
            ReadOnlySpan<ComplexF> input,
            Span<ComplexF> output,
            double inputSampleRateHz,
            double channelBandwidthHz,
            int decimationFactor,
            double frequencyOffsetHz = 0.0,
            int numTaps = 0)
        {
            if (input.IsEmpty) return 0;
            var inArr = System.Buffers.ArrayPool<ComplexF>.Shared.Rent(input.Length);
            var outArr = System.Buffers.ArrayPool<ComplexF>.Shared.Rent(Math.Max(1, input.Length / Math.Max(1, decimationFactor)));
            try
            {
                input.CopyTo(inArr);
                int count = Process(inArr, input.Length, outArr, inputSampleRateHz, channelBandwidthHz, decimationFactor, frequencyOffsetHz, numTaps);
                count = Math.Min(count, output.Length);
                outArr.AsSpan(0, count).CopyTo(output);
                return count;
            }
            finally
            {
                System.Buffers.ArrayPool<ComplexF>.Shared.Return(inArr);
                System.Buffers.ArrayPool<ComplexF>.Shared.Return(outArr);
            }
        }

        /// <summary>
        /// Zero-allocation multi-threaded polyphase FIR filter &amp; decimator operating directly on pooled arrays.
        /// </summary>
        public int Process(
            ComplexF[] inputArray,
            int inputLen,
            ComplexF[] outputArray,
            double inputSampleRateHz,
            double channelBandwidthHz,
            int decimationFactor,
            double frequencyOffsetHz = 0.0,
            int numTaps = 0)
        {
            if (inputLen <= 0) return 0;
            if (decimationFactor < 1) decimationFactor = 1;

            bool hasFreqShift = Math.Abs(frequencyOffsetHz) > 1.0;
            if (decimationFactor == 1 && !hasFreqShift && channelBandwidthHz >= inputSampleRateHz * 0.45)
            {
                int copyCount = Math.Min(inputLen, outputArray.Length);
                Array.Copy(inputArray, 0, outputArray, 0, copyCount);
                return copyCount;
            }

            double cutoffHz = ChannelCutoffHz(inputSampleRateHz, channelBandwidthHz, decimationFactor);
            if (numTaps <= 0)
                numTaps = ChannelTapCount(inputSampleRateHz, channelBandwidthHz, decimationFactor);
            if (numTaps % 2 == 0) numTaps++;

            EnsureFilterConfigured(inputSampleRateHz, cutoffHz, frequencyOffsetHz, numTaps);

            int outCount = Math.Min(inputLen / decimationFactor, outputArray.Length);
            if (outCount == 0) return 0;

            FilterCentres(inputArray, inputLen, 0, decimationFactor, outCount, outputArray, inputSampleRateHz, frequencyOffsetHz, 0.0);
            return outCount;
        }

        /// <summary>Designs (or reuses) the taps for a channel, exactly as <see cref="Process(ComplexF[], int, ComplexF[], double, double, int, double, int)"/> would.</summary>
        internal int Configure(double inputSampleRateHz, double channelBandwidthHz, int decimationFactor, double frequencyOffsetHz, int numTaps = 0)
        {
            if (numTaps <= 0)
                numTaps = ChannelTapCount(inputSampleRateHz, channelBandwidthHz, decimationFactor);
            if (numTaps % 2 == 0) numTaps++;
            EnsureFilterConfigured(inputSampleRateHz, ChannelCutoffHz(inputSampleRateHz, channelBandwidthHz, decimationFactor),
                                   frequencyOffsetHz, numTaps);
            return _taps.Length;
        }

        /// <summary>The configured low-pass prototype.</summary>
        internal float[] ConfiguredTaps => _taps;

        /// <summary>
        /// The filter loop shared by <see cref="Process(ComplexF[], int, ComplexF[], double, double, int, double, int)"/> and
        /// <see cref="StreamingChannelizer"/>: output j is centred on <c>input[firstCentre + j·decimation]</c>, windows that
        /// run off either end of <paramref name="inputLen"/> are truncated, and the mixer rotation is
        /// e^{j(phaseOrigin + ω·centre)} with ω = −2π·offset/rate, so a caller filtering part of a longer stream passes
        /// ω × (stream index of input[0]) as <paramref name="phaseOriginRad"/>. Uses the taps from the last
        /// <see cref="Configure"/> / Process call.
        /// </summary>
        internal void FilterCentres(ComplexF[] inputArray, int inputLen, int firstCentre, int decimationFactor, int outCount,
                                    ComplexF[] outputArray, double inputSampleRateHz, double frequencyOffsetHz, double phaseOriginRad)
        {
            bool hasFreqShift = Math.Abs(frequencyOffsetHz) > 1.0;
            float[] tapPairs = _tapPairs;
            ComplexF[] cTaps = _ComplexTaps;
            float[] cTapsSwapped = _complexTapsSwapped;
            int tapLen = _taps.Length;
            int halfTaps = tapLen / 2;
            double omegaPerSample = -2.0 * Math.PI * frequencyOffsetHz / inputSampleRateHz;

            Parallel.For(0, outCount, outIdx =>
            {
                int centerSampleIdx = firstCentre + outIdx * decimationFactor;

                int startTap = 0;
                int endTap = tapLen - 1;

                if (centerSampleIdx - halfTaps < 0)
                    startTap = halfTaps - centerSampleIdx;
                if (centerSampleIdx - halfTaps + endTap >= inputLen)
                    endTap = inputLen - 1 - (centerSampleIdx - halfTaps);

                int count = endTap - startTap + 1;
                var window = new ReadOnlySpan<ComplexF>(inputArray, centerSampleIdx - halfTaps + startTap, count);

                if (!hasFreqShift)
                {
                    outputArray[outIdx] = SimdKernels.DotRealTaps(window, tapPairs.AsSpan(2 * startTap, 2 * count));
                }
                else
                {
                    var flatTaps = MemoryMarshal.Cast<ComplexF, float>(cTaps.AsSpan(startTap, count));
                    var acc = SimdKernels.DotComplexTaps(window, flatTaps, cTapsSwapped.AsSpan(2 * startTap, 2 * count));
                    // Double precision, reduced mod 2π: as a float, ω·centre loses ~ulp(|ω·centre|) radians, which
                    // reaches ~1 rad by 1 s into a 20 MSPS buffer at a few MHz offset and scrambles the output phase
                    var (sinD, cosD) = Math.SinCos(Math.IEEERemainder(phaseOriginRad + omegaPerSample * centerSampleIdx, 2.0 * Math.PI));
                    float outSin = (float)sinD, outCos = (float)cosD;
                    outputArray[outIdx] = new ComplexF(acc.Real * outCos - acc.Imag * outSin, acc.Real * outSin + acc.Imag * outCos);
                }
            });
        }
    }
}
