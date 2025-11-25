using MathNet.Numerics.IntegralTransforms;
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
                    fftNeedsUpdate = true;
                    foreach (var fft in fftPipelines.Values)
                        fft.NeedsUpdate = true;
                }
            }
        }
        bool fftNeedsUpdate = true;

        public readonly RadioPipeline ParentRadioPipeline;
        public Complex[] IqSamples { get; set; } = Array.Empty<Complex>();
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

            int n = IqSamples.Length;

            // Perform the FFT in place
            Fourier.Forward(IqSamples, FourierOptions.Matlab);
            // Convert to magnitude and frequency bins
            fftDataPoints = new FftDataPoint[n];
            for (int i = 0; i < IqSamples.Length; i++)
            {
                double frequency = i * n;
                double magnitude = IqSamples[i].Magnitude;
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
        /// Apply a real-coefficient FIR bandpass filter to a complex array.
        /// The filter is designed using a windowed-sinc approach (difference of lowpass).
        /// - centerFrequencyMHz is absolute (MHz)
        /// - bandwidthMHz defaults to ParentRadioPipeline.FilterBandwidthMHz when null
        /// - taps: number of coefficients (odd preferred)
        /// If overwrite==true the pipeline's IqSamples will be replaced with the filtered samples.
        /// Returns the filtered Complex[].
        /// </summary>
        public SignalPipeline ApplyFIRBandpass(double? bandwidthMHz = null, int taps = 101)
        {
            if (IqSamples == null || IqSamples.Length == 0)
                return this;

            int n = IqSamples.Length;
            double sampleRateHz = ParentRadioPipeline.SampleRateMHz * 1_000_000.0;
            double centerHz = ParentRadioPipeline.CenterFrequencyMHz * 1_000_000.0;
            double bwHz = (bandwidthMHz ?? ParentRadioPipeline.FilterBandwidthMHz) * 1_000_000.0;

            if (sampleRateHz <= 0 || bwHz <= 0)
                return this;

            // ensure taps odd for symmetric linear-phase response
            if (taps % 2 == 0) taps++;

            var coeffs = DesignBandpassFIR(sampleRateHz, centerHz, bwHz, taps);

            var result = new Complex[n];
            int half = (taps - 1) / 2;

            // Convolution (simple zero-padded)
            for (int i = 0; i < n; i++)
            {
                Complex acc = Complex.Zero;
                for (int k = 0; k < taps; k++)
                {
                    int idx = i - k + half;
                    if (idx < 0 || idx >= n) continue; // zero padding
                    acc += IqSamples[idx] * coeffs[k];
                }
                result[i] = acc;
            }

            IqSamples = result;

            return this;
        }

        /// <summary>
        /// Design a real FIR bandpass filter (windowed sinc).
        /// Returns coefficients length = taps.
        /// centerHz and bwHz are absolute frequencies in Hz.
        /// </summary>
        private static double[] DesignBandpassFIR(double sampleRateHz, double centerHz, double bwHz, int taps)
        {
            var h = new double[taps];
            int m = (taps - 1) / 2;

            // Normalized edge frequencies (0..0.5)
            double f1 = (centerHz - bwHz / 2.0) / sampleRateHz; // lower edge (in cycles/sample)
            double f2 = (centerHz + bwHz / 2.0) / sampleRateHz; // upper edge
            // clamp
            f1 = Math.Max(0.0, f1);
            f2 = Math.Min(0.5, f2);
            if (f2 <= 0 || f1 >= 0.5 || f2 <= f1)
            {
                // fallback to very narrow pass around center (approximate)
                f1 = Math.Max(0.0, (centerHz - bwHz / 2.0) / sampleRateHz);
                f2 = Math.Min(0.5, (centerHz + bwHz / 2.0) / sampleRateHz);
            }

            for (int n = 0; n < taps; n++)
            {
                int k = n - m;
                // ideal bandpass impulse from difference of two lowpass sinc responses
                double val;
                if (k == 0)
                {
                    val = 2.0 * (f2 - f1);
                }
                else
                {
                    val = (Math.Sin(2.0 * Math.PI * f2 * k) - Math.Sin(2.0 * Math.PI * f1 * k)) / (Math.PI * k);
                }

                // Hamming window
                double window = 0.54 - 0.46 * Math.Cos(2.0 * Math.PI * n / (taps - 1));
                h[n] = val * window;
            }

            // normalize gain at DC of the passband center (optional)
            double sum = h.Sum();
            if (Math.Abs(sum) > 1e-12)
            {
                for (int i = 0; i < h.Length; i++)
                    h[i] /= sum;
            }

            return h;
        }
    }
}
