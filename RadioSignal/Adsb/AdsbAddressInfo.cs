using System;
using System.Collections.Generic;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// What a 24-bit ICAO address says on its own. States allocate address blocks, and some set aside a block for
    /// military aircraft. An address in one of those blocks is very likely military even when it sends no callsign
    /// and no position. Only blocks commonly recognised as military are listed. An address outside them may still be
    /// military, so this is a hint, not a classification.
    /// </summary>
    public static class AdsbAddressInfo
    {
        private static readonly (uint From, uint To, string Who)[] MilitaryBlocks =
        {
            (0xADF7C8, 0xAFFFFF, "US military"),
            (0x43C000, 0x43CFFF, "UK military"),
            (0x3AA000, 0x3AFFFF, "French military"),
            (0x3B7000, 0x3BFFFF, "French military"),
            (0x3EA000, 0x3EBFFF, "German military"),
            (0x3F4000, 0x3FBFFF, "German military"),
        };

        /// <summary>The military block an address falls in ("US military"), or null.</summary>
        public static string? MilitaryBlock(uint address)
        {
            foreach (var (from, to, who) in MilitaryBlocks)
                if (address >= from && address <= to) return who;
            return null;
        }

        /// <summary>
        /// Estimates the distance of aircraft that send no position (Mode S-only transponders) from their signal
        /// strength. It calibrates against the aircraft that do send one. Free space loses 20 dB per decade of
        /// distance, so signal + 20·log10(distance) is roughly the same for every transponder. The median over aircraft
        /// with known distances sets that constant, and a Mode S-only aircraft's signal then gives its distance.
        /// Transmitter power varies from about 125 to 500 W between transponders, so the estimate is good to roughly
        /// ±40%: enough to say "about 30 NM out", not where.
        /// </summary>
        public sealed class RangeCalibration
        {
            private readonly List<double> _samples = new();

            /// <summary>Adds an aircraft whose distance is known, NM, with its signal, dBFS.</summary>
            public void Add(double signalDb, double distanceNm)
            {
                if (!double.IsFinite(signalDb) || distanceNm < 3 || distanceNm > 300) return;
                _samples.Add(signalDb + 20 * Math.Log10(distanceNm));
            }

            /// <summary>The calibration constant, or null with fewer than three aircraft to go on.</summary>
            public double? Constant
            {
                get
                {
                    if (_samples.Count < 3) return null;
                    _samples.Sort();
                    return _samples[_samples.Count / 2];
                }
            }

            /// <summary>The distance a signal suggests, NM, or null without a calibration.</summary>
            public double? DistanceNm(double signalDb)
            {
                if (Constant is not { } c || !double.IsFinite(signalDb)) return null;
                return Math.Clamp(Math.Pow(10, (c - signalDb) / 20), 0.5, 400);
            }
        }
    }
}
