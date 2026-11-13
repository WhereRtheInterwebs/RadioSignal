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
        /// <param name="RdsChips">RDS data to send on the 57 kHz subcarrier, looped (<see cref="Dsp.RdsEncoder.Chips"/>); null for none.</param>
        /// <param name="RdsDeviationHz">Peak deviation of the RDS subcarrier.</param>
        /// <param name="RightToneHz">
        /// Makes the station stereo: <paramref name="ToneHz"/> is then the left channel's tone and this the right's,
        /// sent as a standard stereo multiplex (sum, 19 kHz pilot at 10%, difference on 38 kHz). Null for mono.
        /// </param>
        /// <param name="AmDepth">
        /// Makes the station AM instead (as aviation is): the tone modulates the carrier's amplitude this deep (0 to 1)
        /// and the deviation, RDS and stereo settings are ignored. Null for FM.
        /// </param>
        public sealed record Station(double OffsetHz, double Amplitude, double ToneHz, double DeviationHz = 50_000,
            sbyte[]? RdsChips = null, double RdsDeviationHz = 2_500, double? RightToneHz = null, double? AmDepth = null);

        private const int TableBits = 12, TableSize = 1 << TableBits;
        private static readonly float[] SinTable = Enumerable.Range(0, TableSize)
            .Select(i => (float)Math.Sin(2 * Math.PI * i / TableSize)).ToArray();

        private readonly Station[] _stations;
        private readonly uint[] _carrierPhase, _carrierStep, _tonePhase, _toneStep;
        private readonly float[] _deviationStep, _rdsStep;
        private readonly uint[] _rightPhase, _rightStep, _chipPhase;
        private readonly int[] _chipIndex;
        private readonly uint _pilotStep, _chipStep;
        private uint _pilotPhase; // 19 kHz; the stereo carrier is twice it and the RDS subcarrier three times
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
            _rdsStep = _stations.Select(s => (float)(s.RdsDeviationHz / sampleRateHz * turn)).ToArray();
            _rightPhase = new uint[n];
            _rightStep = _stations.Select(s => unchecked((uint)(long)Math.Round((s.RightToneHz ?? 0) / sampleRateHz * turn))).ToArray();
            _chipPhase = new uint[n];
            _chipIndex = new int[n];
            _pilotStep = (uint)Math.Round(19_000.0 / sampleRateHz * turn);
            _chipStep = (uint)Math.Round(Dsp.RdsEncoder.ChipRateHz / sampleRateHz * turn);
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
                uint pilot = _pilotPhase += _pilotStep;
                for (int s = 0; s < n; s++)
                {
                    uint tone = _tonePhase[s] += _toneStep[s];
                    float modulation = SinTable[tone >> (32 - TableBits)];
                    if (_stations[s].AmDepth is double depth)
                    {
                        uint carrier = _carrierPhase[s] += _carrierStep[s];
                        uint at = carrier >> (32 - TableBits);
                        float envelope = (float)_stations[s].Amplitude * (1f + (float)depth * modulation);
                        i += envelope * SinTable[(at + TableSize / 4) & (TableSize - 1)];
                        q += envelope * SinTable[at];
                        continue;
                    }
                    if (_stations[s].RightToneHz != null)
                    {
                        // Stereo multiplex: (L + R) / 2, the pilot, and (L − R) / 2 on the doubled pilot
                        uint rightTone = _rightPhase[s] += _rightStep[s];
                        float right = SinTable[rightTone >> (32 - TableBits)];
                        modulation = 0.45f * (modulation + right)
                                   + 0.45f * (modulation - right) * SinTable[(pilot * 2) >> (32 - TableBits)]
                                   + 0.1f * SinTable[pilot >> (32 - TableBits)];
                    }
                    float swing = _deviationStep[s] * modulation;
                    var chips = _stations[s].RdsChips;
                    if (chips != null)
                    {
                        // Each chip is a half-sine pulse (smooth at the chip edges) on the 57 kHz subcarrier
                        uint before = _chipPhase[s];
                        uint chip = _chipPhase[s] = before + _chipStep;
                        if (chip < before && ++_chipIndex[s] == chips.Length)
                            _chipIndex[s] = 0;
                        swing += _rdsStep[s] * chips[_chipIndex[s]] * SinTable[chip >> (33 - TableBits)] * SinTable[(pilot * 3) >> (32 - TableBits)];
                    }
                    uint phase = _carrierPhase[s] += _carrierStep[s] + unchecked((uint)(int)swing);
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
