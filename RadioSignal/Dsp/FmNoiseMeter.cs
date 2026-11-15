using System;
using System.Numerics;
using MathNet.Numerics.IntegralTransforms;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Measures a broadcast FM station's noise in its multiplex, where no programme is: the guard band between the
    /// audio (which ends at 15 kHz) and the 19 kHz stereo pilot. Above the FM threshold the discriminator's noise rises
    /// with frequency as f² (one-sided density <c>k·f²</c>), so its level there gives the noise at every frequency:
    /// in the sum (left + right) / 2 below 15 kHz, and in the difference brought down from around 38 kHz. Unlike an
    /// estimate taken from the audio, it is not fooled by music that never goes quiet.
    /// <para>
    /// One window of the multiplex is analysed out of every <see cref="Every"/> (the noise changes slowly; this keeps
    /// the cost per station small). A 4-term Blackman-Harris window keeps the pilot's and the programme's leakage out
    /// of the guard band.
    /// </para>
    /// </summary>
    public sealed class FmNoiseMeter
    {
        /// <summary>The guard band measured: clear of the audio's upper edge and of the pilot.</summary>
        public const double LowHz = 16_500, HighHz = 18_300;

        private const int Size = 2048;
        private const int Every = 6;

        /// <summary>Time constant over which the measurement settles.</summary>
        private const double SmoothingSeconds = 0.6;

        /// <summary>
        /// The demodulated audio carries about 0.8 dB more noise than the pure f² law gives from the guard band
        /// (measured through <see cref="WfmDemodulator"/>, 4-14 kHz, in the sum and the difference): this brings the
        /// measurement in line with what is heard.
        /// </summary>
        private const double Calibration = 1.2;

        private readonly int _rate;
        private readonly int _firstBin, _lastBin;
        private readonly double _windowPower;  // Σ w²
        private readonly float[] _window = new float[Size];
        private readonly float[] _held = new float[Size];
        private readonly Complex[] _fft = new Complex[Size];
        private int _fill, _skip;
        private double _density = double.NaN;

        public FmNoiseMeter(int multiplexSampleRateHz)
        {
            if (multiplexSampleRateHz < 2 * HighHz + 4_000)
                throw new ArgumentOutOfRangeException(nameof(multiplexSampleRateHz));
            _rate = multiplexSampleRateHz;
            for (int i = 0; i < Size; i++)
            {
                double x = 2 * Math.PI * i / Size;
                double w = 0.35875 - 0.48829 * Math.Cos(x) + 0.14128 * Math.Cos(2 * x) - 0.01168 * Math.Cos(3 * x);
                _window[i] = (float)w;
                _windowPower += w * w;
            }
            double binHz = (double)_rate / Size;
            _firstBin = (int)Math.Ceiling(LowHz / binHz);
            _lastBin = (int)Math.Floor(HighHz / binHz);
        }

        /// <summary>
        /// The noise slope k: the multiplex's one-sided noise density at f is <c>k·f²</c>, in (units)² per Hz, where
        /// ±1.0 is full deviation. NaN until the first measurement.
        /// </summary>
        public double Density => _density;

        /// <summary>Takes the next multiplex samples.</summary>
        public void Process(ReadOnlySpan<float> multiplex)
        {
            int i = 0;
            while (i < multiplex.Length)
            {
                if (_skip > 0)
                {
                    // Not measured: skip whole windows' worth
                    int pass = Math.Min(_skip, multiplex.Length - i);
                    _skip -= pass;
                    i += pass;
                    continue;
                }
                int take = Math.Min(Size - _fill, multiplex.Length - i);
                multiplex.Slice(i, take).CopyTo(_held.AsSpan(_fill));
                _fill += take;
                i += take;
                if (_fill == Size)
                {
                    Measure();
                    _fill = 0;
                    _skip = (Every - 1) * Size;
                }
            }
        }

        private void Measure()
        {
            for (int i = 0; i < Size; i++)
                _fft[i] = new Complex(_held[i] * _window[i], 0);
            Fourier.Forward(_fft, FourierOptions.NoScaling);
            // One-sided density at bin k: 2·|X_k|² / (rate · Σw²); k = density / f², averaged over the band
            double sum = 0;
            double binHz = (double)_rate / Size;
            for (int b = _firstBin; b <= _lastBin; b++)
            {
                double f = b * binHz;
                double magnitude = _fft[b].Real * _fft[b].Real + _fft[b].Imaginary * _fft[b].Imaginary;
                sum += 2 * magnitude / (_rate * _windowPower) / (f * f);
            }
            double k = Calibration * sum / (_lastBin - _firstBin + 1);
            if (double.IsNaN(_density))
                _density = k;
            else
            {
                double alpha = 1 - Math.Exp(-(double)Size * Every / _rate / SmoothingSeconds);
                _density += (k - _density) * alpha;
            }
        }

        /// <summary>Forgets the measurement (the station went off the air).</summary>
        public void Reset()
        {
            _density = double.NaN;
            _fill = 0;
            _skip = 0;
        }
    }
}
