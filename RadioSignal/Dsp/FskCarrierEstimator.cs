using System;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Measures the true RF tone pair of a 2-FSK burst directly from its raw full-rate .cs8 I/Q window.
    /// The live demodulator removes its own AFC estimate before slicing, so a transmitter sitting well off the
    /// tuned centre (e.g. +129 kHz) still decodes, but replay must transmit at the measured centre to be heard.
    /// </summary>
    public static class FskCarrierEstimator
    {
        private const double BlockUs = 50.0;
        private const double MinCoherence = 0.85;  // |Σ x[n]·conj(x[n-1])| / Σ|x|² — near 1 for a steady tone, near 0 for noise
        private const double BinKHz = 1.0;
        private const double ClusterHalfWidthKHz = 3.0;

        /// <summary>
        /// Returns the tone-pair centre offset from the capture centre frequency and the ± deviation, both in kHz,
        /// or null when two distinct tones cannot be found.
        /// </summary>
        public static (double CenterOffsetKHz, double DeviationKHz)? Estimate(ReadOnlySpan<byte> cs8, double sampleRateHz)
        {
            int n = cs8.Length / 2;
            int win = Math.Max(8, (int)Math.Round(BlockUs * 1e-6 * sampleRateHz));
            if (sampleRateHz <= 0 || n < win * 20)
                return null;

            double khzPerRad = sampleRateHz / (2.0 * Math.PI) / 1000.0;
            var tones = new List<double>(n / win);

            for (int start = 1; start + win <= n; start += win)
            {
                double sr = 0, si = 0, energy = 0;
                for (int i = start; i < start + win; i++)
                {
                    double i1 = (sbyte)cs8[2 * i], q1 = (sbyte)cs8[2 * i + 1];
                    double i0 = (sbyte)cs8[2 * i - 2], q0 = (sbyte)cs8[2 * i - 1];
                    sr += i0 * i1 + q0 * q1;
                    si += i0 * q1 - q0 * i1;
                    energy += i1 * i1 + q1 * q1;
                }

                if (energy > 0 && Math.Sqrt(sr * sr + si * si) / energy >= MinCoherence)
                    tones.Add(Math.Atan2(si, sr) * khzPerRad);
            }

            if (tones.Count < 10)
                return null;

            // Two most populated 1 kHz bins at least one cluster width apart are the mark and space tones
            var bins = tones
                .GroupBy(f => (int)Math.Floor(f / BinKHz))
                .Select(g => (CenterKHz: (g.Key + 0.5) * BinKHz, Count: g.Count()))
                .OrderByDescending(b => b.Count)
                .ToList();

            var first = bins[0];
            var second = bins.FirstOrDefault(b =>
                Math.Abs(b.CenterKHz - first.CenterKHz) > 2 * ClusterHalfWidthKHz &&
                Math.Abs(b.CenterKHz - first.CenterKHz) < 400.0);
            if (second.Count < Math.Max(3, first.Count / 50))
                return null;

            double toneA = Median(tones.Where(f => Math.Abs(f - first.CenterKHz) <= ClusterHalfWidthKHz));
            double toneB = Median(tones.Where(f => Math.Abs(f - second.CenterKHz) <= ClusterHalfWidthKHz));

            return (Math.Round((toneA + toneB) / 2.0, 2), Math.Round(Math.Abs(toneA - toneB) / 2.0, 2));
        }

        private static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
        }
    }
}
