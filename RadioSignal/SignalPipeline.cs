using MathNet.Numerics.IntegralTransforms;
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
        private FftDataPoint[] fftDataPoints = Array.Empty<FftDataPoint>();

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
                fftPipelines[Fft].FftDataPoints = fftDataPoints.Select(x => new FftDataPoint { Frequency = x.Frequency, Magnitude = x.Magnitude}).ToArray();
                fftPipelines[Fft].NeedsUpdate = false;
            }
            return fftPipelines[Fft];
        }

        public FftDataPoint[] ComputeFft()
        {
            if (PipelinesConnected == false)
                return Array.Empty<FftDataPoint>();

            var copy = IqSamples.Clone() as Complex[];

            int n = copy.Length;

            // Perform the FFT in place
            Fourier.Forward(copy, FourierOptions.Matlab);
            // Convert to magnitude and frequency bins
            fftDataPoints = new FftDataPoint[n];
            for (int i = 0; i < copy.Length; i++)
            {
                double frequency = i * n;
                double magnitude = copy[i].Magnitude;
                double powerDb = 10 * Math.Log10(magnitude * magnitude + 1e-12); // Avoid log(0)
                fftDataPoints[i] = new FftDataPoint
                {
                    Frequency = frequency,
                    Magnitude = powerDb
                };
            }

            fftDataPoints = FftShift(fftDataPoints, n);

            fftNeedsUpdate = false;
            return fftDataPoints;
        }

        private FftDataPoint[] FftShift(FftDataPoint[] fftData, int n)
        {
            var shiftedData = new FftDataPoint[n];
            int h = n / 2;

            Array.Copy(fftData, h, shiftedData, 0, n - h);
            Array.Copy(fftData, 0, shiftedData, n - h, h);

            double freqResolution = ParentRadioPipeline.SampleRateMHz * 1_000_000 / n;
            for (int i = 0; i < n; i++)
            {
                shiftedData[i].Frequency = (i - h) * freqResolution / 1e6 + ParentRadioPipeline.CenterFrequencyMHz;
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
        public SignalPipeline ApplyFIRBandpass(double? bandwidthMHz = null, double? centerMHz = null, int taps = 101)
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

        /// <summary>
        /// Apply a time-domain FIR bandpass filter using the DesignBandpassFIR helper.
        /// - bandwidthMHz defaults to ParentRadioPipeline.FilterBandwidthMHz when null
        /// - centerMHz defaults to ParentRadioPipeline.CenterFrequencyMHz when null
        /// This method designs a real, symmetric FIR on the absolute frequency axis and
        /// convolves it with the complex baseband samples (applied to I and Q separately).
        /// The result replaces IqSamples. The function compensates for the integer group delay
        /// by left-shifting the filtered output by delay samples (zero-filling the tail).
        /// This is generally less ringing than a hard FFT mask and preserves the input length.
        /// </summary>
        public SignalPipeline ApplyTimeDomainFIRBandpass(double? bandwidthMHz = null, double? centerMHz = null, int taps = 101)
        {
            if (IqSamples == null || IqSamples.Length == 0)
                return this;

            double sampleRateHz = ParentRadioPipeline.SampleRateMHz * 1_000_000.0;
            double parentCenterHz = ParentRadioPipeline.CenterFrequencyMHz * 1_000_000.0;
            double designCenterHz = (centerMHz ?? ParentRadioPipeline.CenterFrequencyMHz) * 1_000_000.0;
            double bandwidthHz = (bandwidthMHz ?? ParentRadioPipeline.FilterBandwidthMHz) * 1_000_000.0;

            // For complex baseband the desired behaviour is usually a baseband lowpass
            // (center at 0). If the requested center equals the capture center we design
            // a lowpass with cutoff = BW/2. Otherwise we shift to baseband first.
            var lowpassCoeffs = DesignLowpassFIR(sampleRateHz, bandwidthHz / 2.0, taps);
            if (lowpassCoeffs == null || lowpassCoeffs.Length == 0)
                return this;

            int N = IqSamples.Length;
            int M = lowpassCoeffs.Length;
            int convLen = N + M - 1;
            int P = 1;
            while (P < convLen) P <<= 1;

            // Work buffer for convolution (will hold FFT of input * FFT of coeffs)
            var a = new Complex[P];
            var b = new Complex[P];

            // If center differs from capture center, shift signal to baseband first
            bool needShift = Math.Abs(designCenterHz - parentCenterHz) > 1e-6;
            double freqOffset = designCenterHz - parentCenterHz;
            if (needShift)
            {
                for (int n = 0; n < N; n++)
                {
                    double phase = -2.0 * Math.PI * freqOffset * (double)n / sampleRateHz;
                    a[n] = IqSamples[n] * Complex.Exp(new Complex(0, phase));
                }
            }
            else
            {
                for (int n = 0; n < N; n++)
                    a[n] = IqSamples[n];
            }
            for (int n = N; n < P; n++) a[n] = Complex.Zero;

            // copy real coeffs into b
            for (int k = 0; k < M; k++)
                b[k] = new Complex(lowpassCoeffs[k], 0.0);
            for (int k = M; k < P; k++)
                b[k] = Complex.Zero;

            // FFT conv via MathNet
            Fourier.Forward(a, FourierOptions.Matlab);
            Fourier.Forward(b, FourierOptions.Matlab);
            for (int i = 0; i < P; i++)
                a[i] *= b[i];
            Fourier.Inverse(a, FourierOptions.Matlab);

            double scale = 1.0 / (double)P; // compensate MathNet scaling

            // Compensate integer group delay for symmetric FIR
            int delay = (M - 1) / 2;
            var output = new Complex[N];
            for (int n = 0; n < N; n++)
            {
                int src = n + delay;
                var val = (src < convLen) ? a[src] * scale : Complex.Zero;

                // If we shifted to baseband before filtering, shift back now
                if (needShift)
                {
                    double phaseBack = 2.0 * Math.PI * freqOffset * (double)n / sampleRateHz;
                    val *= Complex.Exp(new Complex(0, phaseBack));
                }

                output[n] = val;
            }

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
