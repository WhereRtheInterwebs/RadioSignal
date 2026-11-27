using System;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// Renders Mode S messages as 8-bit interleaved IQ, the way the radio would hand them over. It handles any
    /// sample rate, pulses that start between samples, a carrier offset, Gaussian noise and 8-bit clipping. Feeds
    /// the simulator and the demodulator tests.
    /// <para>
    /// The output is a continuous stream cut into chunks: <see cref="Begin"/> a chunk, <see cref="Add"/> messages by
    /// absolute sample time (one may run past the chunk's end; add it again to the next chunk), then
    /// <see cref="End"/>.
    /// </para>
    /// </summary>
    public sealed class ModeSSignalSynth
    {
        private readonly double _rateHz;
        private readonly double _sps;
        private readonly Random _rng;
        private float[] _i = Array.Empty<float>();
        private float[] _q = Array.Empty<float>();
        private int _count;

        /// <param name="sampleRateHz">Output sample rate.</param>
        /// <param name="noiseRms">Gaussian noise per component, in 8-bit counts.</param>
        /// <param name="seed">Noise and phase seed.</param>
        public ModeSSignalSynth(double sampleRateHz, double noiseRms = 3, int seed = 1)
        {
            _rateHz = sampleRateHz;
            _sps = sampleRateHz / 1e6;
            NoiseRms = noiseRms;
            _rng = new Random(seed);
        }

        /// <summary>Noise per component, 8-bit counts.</summary>
        public double NoiseRms { get; set; }

        /// <summary>The transmitter's offset from the tuned frequency, Hz.</summary>
        public double CarrierOffsetHz { get; set; }

        /// <summary>Absolute sample index of the current chunk's first sample.</summary>
        public long ChunkStart { get; private set; }

        /// <summary>Samples in the current chunk.</summary>
        public int ChunkLength => _count;

        /// <summary>Starts a chunk of <paramref name="samples"/> complex samples.</summary>
        public void Begin(int samples)
        {
            if (_i.Length < samples) { _i = new float[samples]; _q = new float[samples]; }
            Array.Clear(_i, 0, samples);
            Array.Clear(_q, 0, samples);
            _count = samples;
        }

        /// <summary>
        /// Adds a message whose preamble starts at absolute sample <paramref name="startSample"/>, with
        /// <paramref name="amplitude"/> in 8-bit counts. Returns true if it runs past the end of this chunk.
        /// </summary>
        public bool Add(byte[] message, double startSample, double amplitude, double phase = double.NaN)
        {
            if (double.IsNaN(phase)) phase = _rng.NextDouble() * 2 * Math.PI;
            Pulse(startSample, 0, amplitude, phase);
            Pulse(startSample, 1.0, amplitude, phase);
            Pulse(startSample, 3.5, amplitude, phase);
            Pulse(startSample, 4.5, amplitude, phase);
            int bits = message.Length * 8;
            for (int k = 0; k < bits; k++)
            {
                bool one = (message[k >> 3] & (0x80 >> (k & 7))) != 0;
                Pulse(startSample, 8 + k + (one ? 0 : 0.5), amplitude, phase);
            }
            return startSample + (8 + bits) * _sps > ChunkStart + _count;
        }

        /// <summary>A 0.5 µs pulse at <paramref name="atUs"/> after <paramref name="startSample"/>, split across the samples it overlaps.</summary>
        private void Pulse(double startSample, double atUs, double amplitude, double phase)
        {
            double a = startSample + atUs * _sps - ChunkStart, b = a + 0.5 * _sps;
            int k0 = Math.Max((int)Math.Floor(a), 0), k1 = Math.Min((int)Math.Ceiling(b), _count);
            double w = 2 * Math.PI * CarrierOffsetHz / _rateHz;
            for (int k = k0; k < k1; k++)
            {
                double overlap = Math.Min(b, k + 1) - Math.Max(a, k);
                if (overlap <= 0) continue;
                double ph = phase + w * (ChunkStart + k);
                _i[k] += (float)(amplitude * overlap * Math.Cos(ph));
                _q[k] += (float)(amplitude * overlap * Math.Sin(ph));
            }
        }

        /// <summary>Adds noise, quantizes the chunk into <paramref name="iq"/> (2 bytes per sample) and moves on.</summary>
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
