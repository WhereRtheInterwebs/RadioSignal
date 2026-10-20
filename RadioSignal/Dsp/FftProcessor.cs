using System;
using System.Buffers;
using System.Numerics;
using MathNet.Numerics.IntegralTransforms;
using RadioSignal.Models;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// High-speed FFT spectrum analyzer using segmented Welch max-hold/averaging across the capture buffer.
    /// Unlike taking only the first 512 samples (which misses bursts occurring later in the capture),
    /// this scans segments across the buffer so transient OOK/FSK packets always appear in the spectrum.
    /// </summary>
    public sealed class FftProcessor
    {
        private int _fftSize;
        private float[] _window = Array.Empty<float>();
        private double[] _persistentPeakDb = Array.Empty<double>();
        private double _cachedCenterFreqMHz;
        private double _cachedSampleRateMHz;

        public FftProcessor(int fftSize = 1024)
        {
            ConfigureWindow(fftSize);
        }

        private void ConfigureWindow(int fftSize)
        {
            if (fftSize < 64) fftSize = 64;
            // Ensure power of 2
            int p = 1;
            while (p < fftSize) p <<= 1;
            fftSize = p;

            if (_fftSize == fftSize && _window.Length == fftSize)
                return;

            _fftSize = fftSize;
            _window = new float[fftSize];
            _persistentPeakDb = new double[fftSize];
            Array.Fill(_persistentPeakDb, -120.0);

            // Hann window with coherent gain compensation
            double twoPi = 2.0 * Math.PI;
            double sum = 0;
            for (int i = 0; i < fftSize; i++)
            {
                double w = 0.5 * (1.0 - Math.Cos(twoPi * i / (fftSize - 1)));
                _window[i] = (float)w;
                sum += w;
            }
            float scale = (float)(1.0 / sum);
            for (int i = 0; i < fftSize; i++)
            {
                _window[i] *= scale;
            }
        }

        public void ResetPeakHold()
        {
            if (_persistentPeakDb.Length > 0)
                Array.Fill(_persistentPeakDb, -120.0);
        }

        /// <summary>
        /// Computes the frequency spectrum in dBFS across the capture buffer.
        /// Scans up to <paramref name="maxSegments"/> evenly-spaced windows across the buffer and holds the peak
        /// power per bin so short packet bursts anywhere in the capture window are captured.
        /// </summary>
        public ChartData[] ComputeSpectrum(
            ReadOnlySpan<ComplexF> samples,
            double centerFrequencyMHz,
            double sampleRateMHz,
            int fftSize = 512,
            int maxSegments = 16,
            bool usePeakHold = false)
        {
            if (samples.IsEmpty)
                return Array.Empty<ChartData>();

            ConfigureWindow(fftSize);
            int n = _fftSize;

            if (Math.Abs(_cachedCenterFreqMHz - centerFrequencyMHz) > 1e-6 ||
                Math.Abs(_cachedSampleRateMHz - sampleRateMHz) > 1e-6)
            {
                ResetPeakHold();
                _cachedCenterFreqMHz = centerFrequencyMHz;
                _cachedSampleRateMHz = sampleRateMHz;
            }

            var magSqMax = ArrayPool<double>.Shared.Rent(n);
            var fftBuf = ArrayPool<Complex>.Shared.Rent(n);

            try
            {
                Array.Fill(magSqMax, 0.0, 0, n);

                int totalSamples = samples.Length;
                int segments = Math.Max(1, Math.Min(maxSegments, totalSamples / n));
                int stride = segments > 1 ? (totalSamples - n) / (segments - 1) : 0;

                for (int s = 0; s < segments; s++)
                {
                    int offset = s * stride;
                    if (offset + n > totalSamples)
                        offset = Math.Max(0, totalSamples - n);

                    int copyCount = Math.Min(n, totalSamples - offset);
                    for (int i = 0; i < copyCount; i++)
                    {
                        var c = samples[offset + i];
                        float w = _window[i];
                        fftBuf[i] = new Complex(c.Real * w, c.Imag * w);
                    }
                    for (int i = copyCount; i < n; i++)
                    {
                        fftBuf[i] = Complex.Zero;
                    }

                    // MathNet Fourier.Forward requires exact length array if not power-of-2, so use exact n-array
                    var exactBuf = new Complex[n];
                    Array.Copy(fftBuf, 0, exactBuf, 0, n);
                    Fourier.Forward(exactBuf, FourierOptions.NoScaling);

                    for (int i = 0; i < n; i++)
                    {
                        double re = exactBuf[i].Real;
                        double im = exactBuf[i].Imaginary;
                        double magSq = re * re + im * im;
                        if (magSq > magSqMax[i])
                            magSqMax[i] = magSq;
                    }
                }

                var result = new ChartData[n];
                int half = n / 2;
                double binWidthMHz = sampleRateMHz / n;

                for (int i = 0; i < n; i++)
                {
                    // FFT shift: index 0..n-1 maps from -Fs/2 to +Fs/2
                    int srcIdx = (i + half) % n;
                    double freqMHz = centerFrequencyMHz + (i - half) * binWidthMHz;

                    // Convert power to dB (normalized so HackRF noise floor sits at ~20-35 dB and signals peak at ~65-85 dB)
                    double db = 10.0 * Math.Log10(magSqMax[srcIdx] + 1e-12) + 55.0;

                    double liveDb = db;
                    if (db > _persistentPeakDb[i])
                        _persistentPeakDb[i] = db;
                    else
                        _persistentPeakDb[i] = _persistentPeakDb[i] * 0.98 + db * 0.02; // Slow decay

                    if (usePeakHold)
                    {
                        db = _persistentPeakDb[i];
                    }

                    result[i] = new ChartData
                    {
                        x = Math.Round(freqMHz, 4),
                        y = Math.Round(db, 2),
                        z = Math.Round(_persistentPeakDb[i], 2)
                    };
                }

                return result;
            }
            finally
            {
                ArrayPool<double>.Shared.Return(magSqMax);
                ArrayPool<Complex>.Shared.Return(fftBuf);
            }
        }
    }
}
