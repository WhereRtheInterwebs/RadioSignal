using System;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.ListeningPost
{
    /// <summary>
    /// Synthetic wideband air for Listening Post: any number of FM stations, each carrying one audio tone, plus
    /// noise, as the radio's interleaved signed 8-bit I/Q. Continuous from one <see cref="Fill"/> call to the next.
    /// Stands in for the radio in tests, benchmarks and when no hardware is connected.
    /// </summary>
    public sealed class FmBandSynthesizer
    {
        /// <param name="OffsetHz">Carrier, relative to the centre frequency.</param>
        /// <param name="Amplitude">Carrier amplitude in 8-bit units (full scale is 127 for all stations together).</param>
        /// <param name="ToneHz">Audio tone the station carries.</param>
        /// <param name="DeviationHz">Peak deviation of that tone.</param>
        public sealed record Station(double OffsetHz, double Amplitude, double ToneHz, double DeviationHz = 50_000);

        private const int TableBits = 12, TableSize = 1 << TableBits;
        private static readonly float[] SinTable = Enumerable.Range(0, TableSize)
            .Select(i => (float)Math.Sin(2 * Math.PI * i / TableSize)).ToArray();

        private readonly Station[] _stations;
        private readonly uint[] _carrierPhase, _carrierStep, _tonePhase, _toneStep;
        private readonly float[] _deviationStep;
        private readonly float _noiseScale;
        private uint _random;

        public FmBandSynthesizer(double sampleRateHz, IEnumerable<Station> stations, double noiseStdDev = 3.0, int seed = 1)
        {
            if (!(sampleRateHz > 0))
                throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
            _stations = stations.ToArray();
            int n = _stations.Length;
            _carrierPhase = new uint[n];
            _tonePhase = new uint[n];
            // Phases are 32-bit fractions of a turn, so wrapping is free and exact
            const double turn = 4294967296.0;
            _carrierStep = _stations.Select(s => unchecked((uint)(long)Math.Round(s.OffsetHz / sampleRateHz * turn))).ToArray();
            _toneStep = _stations.Select(s => unchecked((uint)(long)Math.Round(s.ToneHz / sampleRateHz * turn))).ToArray();
            _deviationStep = _stations.Select(s => (float)(s.DeviationHz / sampleRateHz * turn)).ToArray();
            // Noise is the sum of four uniform bytes (close to Gaussian), whose standard deviation is 147.8
            _noiseScale = (float)(noiseStdDev / 147.8);
            _random = unchecked((uint)seed) * 2654435761u + 1u;
        }

        public IReadOnlyList<Station> Stations => _stations;

        /// <summary>Writes the next <c>iq.Length / 2</c> samples.</summary>
        public void Fill(Span<byte> iq)
        {
            int n = _stations.Length;
            for (int t = 0; t + 1 < iq.Length; t += 2)
            {
                float i = Noise(), q = Noise();
                for (int s = 0; s < n; s++)
                {
                    uint tone = _tonePhase[s] += _toneStep[s];
                    float modulation = SinTable[tone >> (32 - TableBits)];
                    uint phase = _carrierPhase[s] += _carrierStep[s] + unchecked((uint)(int)(_deviationStep[s] * modulation));
                    uint index = phase >> (32 - TableBits);
                    float amplitude = (float)_stations[s].Amplitude;
                    i += amplitude * SinTable[(index + TableSize / 4) & (TableSize - 1)];
                    q += amplitude * SinTable[index];
                }
                iq[t] = unchecked((byte)(sbyte)Math.Clamp(MathF.Round(i), -128f, 127f));
                iq[t + 1] = unchecked((byte)(sbyte)Math.Clamp(MathF.Round(q), -128f, 127f));
            }
        }

        private float Noise()
        {
            uint x = _random;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _random = x;
            int sum = (int)(x & 0xFF) + (int)((x >> 8) & 0xFF) + (int)((x >> 16) & 0xFF) + (int)(x >> 24);
            return (sum - 510) * _noiseScale;
        }
    }
}
