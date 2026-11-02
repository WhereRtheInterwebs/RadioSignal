using System;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Simulated over-the-air channel for loopback: shifts the clean TX I/Q by a carrier offset (so the burst
    /// sits clear of DC like a real off-tuned receiver would see it) and adds Gaussian noise.
    /// Stateful so phase stays continuous across consecutive blocks.
    /// </summary>
    public sealed class TxChannelModel
    {
        private const int NoiseTableSize = 1 << 16;

        private readonly double _rotRe;
        private readonly double _rotIm;
        private readonly float[]? _noise;
        private readonly Random _rng;
        private double _phRe = 1.0;
        private double _phIm = 0.0;
        private int _noiseIdx;

        public TxChannelModel(double sampleRateHz, double offsetKHz, double noiseStdDev, int seed = 1234)
        {
            double w = 2.0 * Math.PI * offsetKHz * 1000.0 / sampleRateHz;
            _rotRe = Math.Cos(w);
            _rotIm = Math.Sin(w);
            _rng = new Random(seed);
            IsPassthrough = offsetKHz == 0.0 && noiseStdDev <= 0.0;

            if (noiseStdDev > 0.0)
            {
                // Pre-computed table keeps 16 MB/s of noise cheap; random start offsets per block avoid visible repetition
                _noise = new float[NoiseTableSize];
                for (int i = 0; i < NoiseTableSize; i += 2)
                {
                    double u1 = 1.0 - _rng.NextDouble();
                    double u2 = _rng.NextDouble();
                    double r = Math.Sqrt(-2.0 * Math.Log(u1)) * noiseStdDev;
                    _noise[i] = (float)(r * Math.Cos(2.0 * Math.PI * u2));
                    _noise[i + 1] = (float)(r * Math.Sin(2.0 * Math.PI * u2));
                }
            }
        }

        public bool IsPassthrough { get; }

        public void Process(Span<byte> iq)
        {
            if (IsPassthrough) return;

            if (_noise != null)
                _noiseIdx = _rng.Next(NoiseTableSize / 2) * 2;

            for (int k = 0; k + 1 < iq.Length; k += 2)
            {
                double i = (sbyte)iq[k];
                double q = (sbyte)iq[k + 1];

                double outI = i * _phRe - q * _phIm;
                double outQ = i * _phIm + q * _phRe;

                if (_noise != null)
                {
                    outI += _noise[_noiseIdx];
                    outQ += _noise[_noiseIdx + 1];
                    _noiseIdx = (_noiseIdx + 2) & (NoiseTableSize - 1);
                }

                iq[k] = (byte)(sbyte)Math.Clamp(Math.Round(outI), -127, 127);
                iq[k + 1] = (byte)(sbyte)Math.Clamp(Math.Round(outQ), -127, 127);

                double re = _phRe * _rotRe - _phIm * _rotIm;
                _phIm = _phRe * _rotIm + _phIm * _rotRe;
                _phRe = re;
            }

            // Renormalise the phasor once per block so rounding drift never changes the amplitude
            double mag = Math.Sqrt(_phRe * _phRe + _phIm * _phIm);
            _phRe /= mag;
            _phIm /= mag;
        }
    }
}
