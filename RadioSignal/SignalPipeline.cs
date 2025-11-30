using MathNet.Numerics.IntegralTransforms;
using MathNet.Filtering.Windowing;
using MathNet.Filtering.FIR;
using RadioSignal.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;

namespace RadioSignal
{
    public class SignalPipeline
    {
        bool needsUpdate = true;
        public bool NeedsUpdate 
        {
            get => needsUpdate;
            set
            {
                if (value)
                {
                    needsUpdate = true;
                    fftNeedsUpdate = true;
                    foreach (var fft in fftPipelines.Values)
                        fft.NeedsUpdate = true;
                }
                else
                    needsUpdate = false;
            }
        }
        bool fftNeedsUpdate = true;

        public readonly RadioPipeline ParentRadioPipeline;
        public Complex[] IqSamples { get; set; } = new Complex[RadioPipeline.NumSamples];
        private ChartData[] fftDataPoints = Array.Empty<ChartData>();
        public List<ChartData> ookDataPoints = new List<ChartData>();
        /// <summary>
        /// Decimation will change sample rate of this signal
        /// </summary>
        double? signalSampleRateMHz = null;

        public SignalPipeline(RadioPipeline parentPipeline)
        {
            ParentRadioPipeline = parentPipeline;
        }

        private Dictionary<int, FftPipeline> fftPipelines = new Dictionary<int, FftPipeline>();
        public bool PipelinesConnected => fftPipelines.Any();
        public FftPipeline UseFft(int Fft)
        {
            if (!fftPipelines.ContainsKey(Fft))
                fftPipelines.Add(Fft, new FftPipeline(this));
            if (fftNeedsUpdate)
                fftDataPoints = ComputeFft();
            if (fftPipelines[Fft].NeedsUpdate)
            {
                fftPipelines[Fft].FftDataPoints = fftDataPoints.Select(x => new ChartData { x = x.x, y = x.y}).ToArray();
                fftPipelines[Fft].NeedsUpdate = false;
            }
            return fftPipelines[Fft];
        }

        public ChartData[] ComputeFft()
        {
            if (PipelinesConnected == false)
                return Array.Empty<ChartData>();

            var copy = IqSamples.Take(512).ToArray();

            int n = copy.Length;

            ApplyHammingWindow(copy, n);

            // Perform the FFT in place
            Fourier.Forward(copy, FourierOptions.Matlab);
            // Convert to magnitude and frequency bins
            fftDataPoints = new ChartData[n];
            for (int i = 0; i < copy.Length; i++)
            {
                double frequency = i * ((signalSampleRateMHz ?? ParentRadioPipeline.SampleRateMHz) * 1e6 / n);
                double magnitude = copy[i].Magnitude;
                double powerDb = 10 * Math.Log10(magnitude * magnitude + 1e-12); // Avoid log(0)
                fftDataPoints[i] = new ChartData
                {
                    x = frequency,
                    y = powerDb
                };
            }

            fftDataPoints = FftShift(fftDataPoints, n);

            fftNeedsUpdate = false;
            return fftDataPoints;
        }

        /// <summary>
        /// Applies the Hamming window function to the complex IQ sample array.
        /// </summary>
        private static void ApplyHammingWindow(Complex[] samples, int n)
        {
            var window = new HammingWindow()
            {
                Width = n
            };

            // Generate the Hamming window coefficients for length 'n'
            double[] windowCoefficients = window.CopyToArray();

            // Multiply each complex sample by the corresponding real-valued window coefficient
            for (int i = 0; i < n; i++)
            {
                // Multiply: Complex * Real = Complex
                samples[i] *= windowCoefficients[i];
            }
        }

        private ChartData[] FftShift(ChartData[] fftData, int n)
        {
            var shiftedData = new ChartData[n];
            int h = n / 2;

            Array.Copy(fftData, h, shiftedData, 0, n - h);
            Array.Copy(fftData, 0, shiftedData, n - h, h);

            double freqResolution = (signalSampleRateMHz ?? ParentRadioPipeline.SampleRateMHz) * 1_000_000 / n;
            for (int i = 0; i < n; i++)
            {
                shiftedData[i].x = (i - h) * freqResolution / 1e6 + ParentRadioPipeline.CenterFrequencyMHz;
            }

            return shiftedData;
        }

        /// <summary>
        /// Apply a bandpass to the current complex baseband buffer using an FFT-domain mask.
        /// - bandwidthMHz defaults to ParentRadioPipeline.FilterBandwidthMHz when null
        /// - taps parameter is ignored for FFT masking (kept for API compatibility)
        /// The method zeroes out frequency bins outside the requested absolute band
        /// (centered at ParentRadioPipeline.CenterFrequencyMHz) and returns the filtered samples.
        /// The pipeline's IqSamples are replaced with the filtered result.
        /// </summary>
        public SignalPipeline ApplyFFTBandpass(double? bandwidthMHz = null, double? centerMHz = null)
        {
            if (IqSamples == null || IqSamples.Length == 0)
                return this;

            double sampleRateHz = ParentRadioPipeline.SampleRateMHz * 1_000_000.0;
            double requestedCenterHz = (centerMHz ?? ParentRadioPipeline.CenterFrequencyMHz) * 1_000_000.0;
            double parentCenterHz = ParentRadioPipeline.CenterFrequencyMHz * 1_000_000.0;
            double bandwidthHz = (bandwidthMHz ?? ParentRadioPipeline.FilterBandwidthMHz) * 1_000_000.0;

            double fl = requestedCenterHz - bandwidthHz / 2.0;
            double fh = requestedCenterHz + bandwidthHz / 2.0;

            int n = IqSamples.Length;
            int N = 1;
            while (N < n) N <<= 1;

            var buffer = new Complex[N];
            Array.Copy(IqSamples, buffer, n);
            for (int i = n; i < N; i++) buffer[i] = Complex.Zero;

            Fourier.Forward(buffer, FourierOptions.Matlab);

            double binHz = sampleRateHz / (double)N;

            // Smooth transition width (absolute Hz). Use small fraction of bandwidth to reduce ringing.
            double transitionHz = Math.Max(1.0, bandwidthHz * 0.02); // 2% of BW or at least 1 Hz

            for (int i = 0; i < N; i++)
            {
                int idx = (i < N / 2) ? i : i - N;
                double absFreq = parentCenterHz + idx * binHz;

                double mask = 0.0;
                if (absFreq >= fl && absFreq <= fh)
                {
                    mask = 1.0; // inside passband
                }
                else
                {
                    // distance from nearest passband edge
                    double dist = absFreq < fl ? fl - absFreq : absFreq - fh;
                    if (dist < transitionHz)
                    {
                        // raised-cosine rolloff: mask goes from 1 -> 0 over transitionHz
                        mask = 0.5 * (1.0 + Math.Cos(Math.PI * (dist / transitionHz)));
                    }
                    else
                    {
                        mask = 0.0;
                    }
                }

                buffer[i] *= mask;
            }

            Fourier.Inverse(buffer, FourierOptions.Matlab);

            var filtered = new Complex[n];
            Array.Copy(buffer, filtered, n);
            IqSamples = filtered;

            fftNeedsUpdate = true;
            return this;
        }

        public SignalPipeline ApplyFFTBandpass2(double? bandwidthMHz = null, double? centerMHz = null)
        {
            if (IqSamples == null || IqSamples.Length == 0)
                return this;

            double sampleRateHz = ParentRadioPipeline.SampleRateMHz * 1_000_000.0;

            // 1. Determine Frequencies
            double requestedCenterHz = (centerMHz ?? ParentRadioPipeline.CenterFrequencyMHz) * 1_000_000.0;
            double parentCenterHz = ParentRadioPipeline.CenterFrequencyMHz * 1_000_000.0;
            double bandwidthHz = (bandwidthMHz ?? ParentRadioPipeline.FilterBandwidthMHz) * 1_000_000.0;

            // Calculate the necessary shift (relative to the capture center)
            double frequencyShiftHz = requestedCenterHz - parentCenterHz;

            // 2. FFT Setup
            int n = IqSamples.Length;
            int N = 1;
            while (N < n) N <<= 1;

            var buffer = new Complex[N];
            Array.Copy(IqSamples, buffer, n);
            for (int i = n; i < N; i++) buffer[i] = Complex.Zero;

            Fourier.Forward(buffer, FourierOptions.Matlab);

            double binHz = sampleRateHz / (double)N;

            // 3. Calculate Shift Amount in Bins
            int bin_shift = (int)Math.Round(frequencyShiftHz / binHz);

            // Apply circular shift to move the target signal to the DC bin (index 0)
            // The Shift method assumes a standard FFT output (DC at index 0)
            CircularShift(buffer, -bin_shift); // Assuming this is available, if not, you need to implement a manual circular shift

            // 4. Define Filter Edges (Symmetric around the new DC/0 Hz)
            double fl_baseband = -bandwidthHz / 2.0;
            double fh_baseband = bandwidthHz / 2.0;

            // Smooth transition width (absolute Hz).
            double transitionHz = Math.Max(1.0, bandwidthHz * 0.02);

            // 5. Apply the Baseband Mask (Filter)
            for (int i = 0; i < N; i++)
            {
                // Get the BASEBAND frequency for the current (now shifted) FFT bin
                int idx = (i < N / 2) ? i : i - N;
                double basebandFreq = idx * binHz;

                double mask = 0.0;
                if (basebandFreq >= fl_baseband && basebandFreq <= fh_baseband)
                {
                    mask = 1.0; // inside passband
                }
                else
                {
                    // distance from nearest passband edge
                    double dist = basebandFreq < fl_baseband ? fl_baseband - basebandFreq : basebandFreq - fh_baseband;
                    if (dist < transitionHz)
                    {
                        mask = 0.5 * (1.0 + Math.Cos(Math.PI * (dist / transitionHz)));
                    }
                    // else mask = 0.0 (already initialized)
                }

                buffer[i] *= mask;
            }

            // 6. Inverse Shift and Inverse FFT
            CircularShift(buffer, bin_shift); // Shift the spectrum back before Inverse FFT

            Fourier.Inverse(buffer, FourierOptions.Matlab);

            // 7. Store Result
            var filtered = new Complex[n];
            Array.Copy(buffer, filtered, n);
            IqSamples = filtered;

            fftNeedsUpdate = true;
            return this;
        }

        /// <summary>
        /// Performs a circular shift (rotation) on a Complex array.
        /// </summary>
        /// <param name="array">The array to shift (modified in place).</param>
        /// <param name="shift">The number of positions to shift. Positive shifts right/down in index (towards positive frequencies in un-shifted FFTs). Negative shifts left/up.</param>
        private static void CircularShift(Complex[] array, int shift)
        {
            int N = array.Length;
            if (N == 0) return;

            // Use the modulus operator to ensure the shift is within the array bounds
            // The '+ N) % N' handles negative shifts correctly in C#'s modulus definition.
            int k = shift % N;
            if (k < 0) k += N; // k is now the effective *positive* shift amount (0 to N-1)

            if (k == 0) return;

            // 1. Create a temporary array to hold the shifted result
            var temp = new Complex[N];

            // 2. Copy the last N - k elements from the start to the new array starting at index k
            // These are the elements that wrap around to the end.
            // E.g., for shift k=2: copy array[0..N-3] to temp[2..N-1]
            System.Array.Copy(array, 0, temp, k, N - k);

            // 3. Copy the first k elements to the new array starting at index 0
            // These are the elements that wrap around from the end to the start.
            // E.g., for shift k=2: copy array[N-2..N-1] to temp[0..1]
            System.Array.Copy(array, N - k, temp, 0, k);

            // 4. Copy the result back into the original array
            System.Array.Copy(temp, array, N);
        }

        private long _samplesProcessedTotal = 0;
        private double[]? lowpassCoeffs;
        public SignalPipeline ApplyTimeDomainFIRBandpass(double? bandwidthMHz = null, double? centerMHz = null, int taps = 101, int fftChunkSize = 4096)
        {
            if (IqSamples == null || IqSamples.Length == 0)
                return this;

            double sampleRateHz = ParentRadioPipeline.SampleRateMHz * 1_000_000.0;
            double parentCenterHz = ParentRadioPipeline.CenterFrequencyMHz * 1_000_000.0;
            double designCenterHz = (centerMHz ?? ParentRadioPipeline.CenterFrequencyMHz) * 1_000_000.0;
            double bandwidthHz = (bandwidthMHz ?? ParentRadioPipeline.FilterBandwidthMHz) * 1_000_000.0;

            // --- 1. Filter Design (Only run once) ---
            if (lowpassCoeffs == null)
                lowpassCoeffs = DesignLowpassFIR(sampleRateHz, bandwidthHz / 2.0, taps);

            int N = IqSamples.Length; // 65536
            int M = lowpassCoeffs.Length; // 101
            int delay = (M - 1) / 2;
            var output = new Complex[N]; // Final output buffer

            // --- 2. Determine Optimal FFT Size (P) for Chunking ---
            // P must be the next power of 2 >= (L + M - 1), where L is the chunk length.
            // L (fftChunkSize) should be large (e.g., 4096 or 8192) for speed.
            int L = fftChunkSize;
            int convLen = L + M - 1;
            int P = 1;
            while (P < convLen) P <<= 1; // P will be 8192 if L=4096, M=101

            // Work buffers are now sized for the chunk (P)
            var a = new Complex[P]; // Input chunk + zero padding
            var b = new Complex[P]; // Filter coeffs + zero padding

            // Copy and FFT filter coefficients (can be done once outside the loop if needed)
            for (int k = 0; k < M; k++) b[k] = new Complex(lowpassCoeffs[k], 0.0);
            for (int k = M; k < P; k++) b[k] = Complex.Zero;
            Fourier.Forward(b, FourierOptions.Matlab);

            // --- 3. Chunking Loop (Processes the 65k block in smaller FFTs) ---
            int numChunks = (N + L - 1) / L; // Ceiling division
            double freqOffset = designCenterHz - parentCenterHz;
            bool needShift = Math.Abs(freqOffset) > 1e-6;

            for (int chunk = 0; chunk < numChunks; chunk++)
            {
                int startN = chunk * L;
                int endN = Math.Min(startN + L, N); // Chunk length (L) or remainder
                int currentL = endN - startN; // Actual length of this chunk

                // Reset and copy input chunk
                Array.Clear(a, 0, P);

                // --- Inner Loop: Shift and Copy (Fix for discontinuous phase!) ---
                for (int n_local = 0; n_local < currentL; n_local++)
                {
                    int n_global = startN + n_local; // Index in the large 65k buffer

                    // ⭐️ FIX: Use the Total Stream Index for Continuous Phase ⭐️
                    long streamIndex = _samplesProcessedTotal + n_global;

                    Complex shiftedSample = IqSamples[n_global];

                    if (needShift)
                    {
                        // Forward Shift (Mix to Baseband)
                        double phase = -2.0 * Math.PI * freqOffset * (double)streamIndex / sampleRateHz;
                        shiftedSample *= Complex.Exp(new Complex(0, phase));
                    }
                    a[n_local] = shiftedSample;
                }

                // --- 4. FFT Convolution (Fast Filtering) ---
                Fourier.Forward(a, FourierOptions.Matlab);
                for (int i = 0; i < P; i++)
                    a[i] *= b[i]; // Multiply in frequency domain
                Fourier.Inverse(a, FourierOptions.Matlab);

                double scale = 1.0 / (double)P; // MathNet scaling compensation

                // --- 5. Copy Output (Delay Compensation & Shift Back) ---
                for (int n_local = 0; n_local < currentL; n_local++)
                {
                    int n_global = startN + n_local;
                    long streamIndex = _samplesProcessedTotal + n_global; // Total stream index

                    // Get filtered value, compensating for convolution length (convLen) and delay
                    int src = n_local + delay;
                    var val = (src < convLen) ? a[src] * scale : Complex.Zero;

                    // Shift back from Baseband
                    if (needShift)
                    {
                        double phaseBack = 2.0 * Math.PI * freqOffset * (double)streamIndex / sampleRateHz;
                        val *= Complex.Exp(new Complex(0, phaseBack));
                    }

                    output[n_global] = val;
                }
            }

            // --- 6. Update State and Output ---
            _samplesProcessedTotal += N; // ⭐️ Crucial: Update the total processed count ⭐️
            IqSamples = output;
            fftNeedsUpdate = true;
            return this;
        }

        private static double[] DesignLowpassFIR(double sampleRateHz, double cutoffHz, int taps)
        {
            if (taps < 3) taps = 3;
            if (taps % 2 == 0) taps++;

            double fc = cutoffHz / sampleRateHz; // cycles/sample
            double[] h = new double[taps];
            int M = taps - 1;
            int mid = M / 2;
            double twoPi = 2.0 * Math.PI;

            for (int n = 0; n <= M; n++)
            {
                int m = n - mid;
                double ideal;
                if (m == 0)
                    ideal = 2.0 * fc;
                else
                    ideal = Math.Sin(twoPi * fc * m) / (Math.PI * m);

                // Hamming window
                double window = 0.54 - 0.46 * Math.Cos(twoPi * n / M);
                h[n] = ideal * window;
            }

            // normalize to unity gain at DC
            double sum = 0.0;
            foreach (var v in h) sum += v;
            if (Math.Abs(sum) > 1e-12)
                for (int i = 0; i < h.Length; i++) h[i] /= sum;

            return h;
        }

        /// <summary>
        /// Design a real FIR bandpass filter (windowed sinc).
        /// Returns coefficients length = taps.
        /// centerHz and bwHz are absolute frequencies in Hz.
        /// NOTE: This routine designs a real-coefficient bandpass on the *absolute* frequency axis.
        /// To use it on complex baseband data the caller should set centerHz equal to the
        /// ParentRadioPipeline.CenterFrequencyHz (so the passband is placed correctly
        /// relative to the sampled spectrum).
        /// </summary>
        double[]? coeffs;
        private double[] DesignBandpassFIR(double sampleRateHz, double centerHz, double bwHz, int taps)
        {
            if (coeffs != null)
                return coeffs;
            if (taps < 3) taps = 3;
            if (taps % 2 == 0) taps++; // prefer odd length for symmetric linear-phase
            double[] h = new double[taps];
            int M = taps - 1;
            int mid = M / 2;

            // Convert absolute edges to normalized frequency (cycles/sample)
            double f1 = (centerHz - bwHz / 2.0) / sampleRateHz; // lower edge (cycles/sample)
            double f2 = (centerHz + bwHz / 2.0) / sampleRateHz; // upper edge
            // We only need the positive representation inside [0, 0.5] for real FIR bandpass design.
            // Wrap into [0, 0.5] where possible; design may be approximate if edges sit outside baseband.
            Func<double, double> wrapToNyquist = (f) =>
            {
                // Map frequency in cycles/sample to [0, 0.5]
                double ff = f - Math.Floor(f); // now in [0,1)
                if (ff > 0.5) ff = 1.0 - ff; // mirror frequencies > 0.5
                return ff;
            };
            double nf1 = wrapToNyquist(f1);
            double nf2 = wrapToNyquist(f2);

            // Ensure nf1 < nf2
            if (nf2 < nf1)
            {
                var tmp = nf1;
                nf1 = nf2;
                nf2 = tmp;
            }

            double twoPi = 2.0 * Math.PI;
            for (int n = 0; n <= M; n++)
            {
                int m = n - mid;
                double h_lp_f2, h_lp_f1;
                if (m == 0)
                {
                    h_lp_f2 = 2.0 * nf2;
                    h_lp_f1 = 2.0 * nf1;
                }
                else
                {
                    h_lp_f2 = Math.Sin(twoPi * nf2 * m) / (Math.PI * m);
                    h_lp_f1 = Math.Sin(twoPi * nf1 * m) / (Math.PI * m);
                }
                // Ideal bandpass impulse response is difference of two lowpass responses
                double ideal = h_lp_f2 - h_lp_f1;

                // Apply a Hamming window for sidelobe suppression
                double window = 0.54 - 0.46 * Math.Cos(twoPi * n / M);

                h[n] = ideal * window;
            }

            // Normalize gain at DC (or at passband center). For bandpass normalize such that peak response ~= 1
            double sum = 0.0;
            foreach (var val in h) sum += val;
            if (Math.Abs(sum) > 1e-12)
            {
                for (int i = 0; i < h.Length; i++)
                    h[i] /= Math.Abs(sum);
            }

            return h;
        }

        public SignalPipeline CombineAdd(SignalPipeline Other, double gainA = 1.0, double gainB = 1.0, bool padToLonger = true)
        {
            var a = this.IqSamples;
            var b = Other.IqSamples;

            int len = padToLonger ? Math.Max(a.Length, b.Length) : Math.Min(a.Length, b.Length);
            var outBuf = new Complex[len];
            for (int i = 0; i < len; i++)
            {
                var va = i < a.Length ? a[i] * gainA : Complex.Zero;
                var vb = i < b.Length ? b[i] * gainB : Complex.Zero;
                outBuf[i] = va + vb;
            }
            IqSamples = outBuf;
            fftNeedsUpdate = true;
            return this;
        }

        public SignalPipeline DecimateNoFilter(int factor, int startOffset = 0)
        {
            if (factor <= 1) return this;
            if (IqSamples == null || IqSamples.Length == 0) return this;

            // Normalize offset into [0, factor-1]
            if (startOffset < 0) startOffset = 0;
            startOffset %= factor;

            int N = IqSamples.Length;
            int outLen = Math.Max(0, (N - startOffset + factor - 1) / factor);
            var decimated = new Complex[outLen];

            int outIdx = 0;
            for (int i = startOffset; i < N; i += factor)
                decimated[outIdx++] = IqSamples[i];

            IqSamples = decimated;
            if (signalSampleRateMHz == null)
                signalSampleRateMHz = ParentRadioPipeline.SampleRateMHz / factor;

            fftNeedsUpdate = true;
            return this;
        }

        public SignalPipeline GenerateTimeSeriesAutoDecimate(int maxChartPoints = 512)
        {
            if (IqSamples == null || IqSamples.Length == 0)
                return this;

            int inputLength = IqSamples.Length;

            // 1. Calculate the required Decimation Factor (K)
            // We want the output length (inputLength / K) to be close to maxChartPoints.
            // If inputLength is less than maxChartPoints, K will be 1 (no decimation).
            int graphDecimationFactor = (int)Math.Max(1, Math.Ceiling((double)inputLength / maxChartPoints));

            // Calculate the actual output length after decimation
            int outputLength = inputLength / graphDecimationFactor;

            ookDataPoints = new List<ChartData>(outputLength);

            // Ensure SampleRateMHz is not null and convert to Hz
            double effectiveSampleRateHz = (signalSampleRateMHz ?? ParentRadioPipeline.SampleRateMHz) * 1e6;

            for (int i = 0; i < outputLength; i++)
            {
                double magnitudeSum = 0;
                int startIndex = i * graphDecimationFactor;

                // 2. Block Averaging Loop
                // Sum the magnitudes of all samples in the block
                for (int j = 0; j < graphDecimationFactor; j++)
                {
                    magnitudeSum += IqSamples[startIndex + j].Magnitude;
                }

                // Calculate the average magnitude for the block
                double averageMagnitude = magnitudeSum / graphDecimationFactor;

                // Handle log(0)
                if (averageMagnitude < 1e-12)
                    averageMagnitude = 1e-12;

                // 3. Calculate Time Index (using the start of the block)
                // Time = SampleIndex / SampleRate
                double timeInSeconds = (double)startIndex / effectiveSampleRateHz;

                // 4. Calculate Signal Power (using base-10 log for dB)
                double signalPower_dB = 20 * Math.Log10(averageMagnitude);

                ookDataPoints.Add(new ChartData
                {
                    x = timeInSeconds,
                    y = signalPower_dB
                });
            }

            return this;
        }

        //public SignalPipeline Clone(int Signal)
        //{
        //    var clone = new SignalPipeline(ParentRadioPipeline)
        //    {
        //        IqSamples = (Complex[])IqSamples.Clone(),
        //        needsUpdate = needsUpdate
        //    };

        //    ParentRadioPipeline.Attach(Signal, clone);
        //    return clone;
        //}
    }
}
