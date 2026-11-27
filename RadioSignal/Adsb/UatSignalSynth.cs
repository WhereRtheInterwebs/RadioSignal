using System;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// Renders UAT ADS-B frames as 8-bit interleaved IQ: the sync word then the sealed frame, as continuous-phase FSK
    /// with modulation index 0.6, at any sample rate, with a carrier offset, noise and clipping. It is chunked like
    /// <see cref="ModeSSignalSynth"/>, so a frame can straddle chunks (add it to each with the same phase).
    /// </summary>
    public sealed class UatSignalSynth
    {
        private const double ModulationIndex = 0.6;
        private readonly double _rateHz;
        private readonly double _samplesPerBit;
        private readonly Random _rng;
        private float[] _i = Array.Empty<float>();
        private float[] _q = Array.Empty<float>();
        private int _count;

        public UatSignalSynth(double sampleRateHz, double noiseRms = 3, int seed = 1)
        {
            _rateHz = sampleRateHz;
            _samplesPerBit = sampleRateHz / UatDemodulator.BitRate;
            NoiseRms = noiseRms;
            _rng = new Random(seed);
        }

        public double NoiseRms { get; set; }

        /// <summary>The transmitter's offset from the tuned frequency, Hz.</summary>
        public double CarrierOffsetHz { get; set; }

        /// <summary>Absolute sample index of the chunk's first sample.</summary>
        public long ChunkStart { get; private set; }

        /// <summary>Samples a frame of <paramref name="frameBytes"/> bytes takes, sync included.</summary>
        public double DurationSamples(int frameBytes) => (36 + frameBytes * 8) * _samplesPerBit;

        public void Begin(int samples)
        {
            if (_i.Length < samples) { _i = new float[samples]; _q = new float[samples]; }
            Array.Clear(_i, 0, samples);
            Array.Clear(_q, 0, samples);
            _count = samples;
        }

        /// <summary>Adds a sealed frame (<see cref="UatFrame.Seal"/>) starting at absolute sample <paramref name="startSample"/>. True if it runs past this chunk.</summary>
        public bool Add(byte[] frame, double startSample, double amplitude, double phase0)
        {
            int nBits = 36 + frame.Length * 8;
            Span<sbyte> sym = stackalloc sbyte[nBits];
            for (int k = 0; k < 36; k++) sym[k] = (sbyte)(((UatFrame.SyncWord >> (35 - k)) & 1) != 0 ? 1 : -1);
            for (int k = 0; k < frame.Length * 8; k++) sym[36 + k] = (sbyte)((frame[k >> 3] & (0x80 >> (k & 7))) != 0 ? 1 : -1);

            double end = startSample + nBits * _samplesPerBit;
            int k0 = Math.Max((int)Math.Ceiling(startSample - ChunkStart), 0);
            int k1 = Math.Min((int)Math.Ceiling(end - ChunkStart), _count);
            double step = Math.PI * ModulationIndex;
            double w = 2 * Math.PI * CarrierOffsetHz / _rateHz;
            // Phase at the start of each bit, accumulated as far as needed
            int bit = 0;
            double bitPhase = phase0;
            for (int k = k0; k < k1; k++)
            {
                double tau = (ChunkStart + k - startSample) / _samplesPerBit;
                int b = Math.Min((int)tau, nBits - 1);
                while (bit < b) { bitPhase += step * sym[bit]; bit++; }
                double ph = bitPhase + step * sym[b] * (tau - b) + w * (ChunkStart + k);
                _i[k] += (float)(amplitude * Math.Cos(ph));
                _q[k] += (float)(amplitude * Math.Sin(ph));
            }
            return end > ChunkStart + _count;
        }

        public void End(Span<byte> iq)
        {
            for (int k = 0; k < _count; k++)
            {
                iq[2 * k] = Quantize(_i[k] + Gaussian() * NoiseRms);
                iq[2 * k + 1] = Quantize(_q[k] + Gaussian() * NoiseRms);
            }
            ChunkStart += _count;
            _count = 0;
        }

        private static byte Quantize(double v) => (byte)(sbyte)Math.Clamp((int)Math.Round(v), -128, 127);

        private double Gaussian()
        {
            double u1 = 1.0 - _rng.NextDouble(), u2 = _rng.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
        }
    }
}
