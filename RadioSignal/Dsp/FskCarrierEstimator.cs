using System;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Measures the true RF tone pair of a 2-FSK burst directly from its raw full-rate .cs8 I/Q window.
    /// The live demodulator removes its own AFC estimate before slicing, so a transmitter sitting well off the
    /// tuned centre (e.g. +140 kHz) still decodes, but replay must transmit at the measured centre to be heard.
    /// </summary>
    public static class FskCarrierEstimator
    {
        private const double BlockUs = 50.0;
        private const double MinCoherence = 0.85;  // |Σ y[n]·conj(y[n-1])| / Σ|y|² — near 1 for a steady tone, near 0 for noise
        private const double MinEnergyFraction = 0.1; // blocks quieter than this fraction of the loud (95th percentile) blocks are noise
        private const double BinKHz = 1.0;
        private const double ClusterHalfWidthKHz = 3.0;
        private const double RefineBandwidthKHz = 250.0;

        /// <summary>
        /// Returns the tone-pair centre offset from the capture centre frequency and the ± deviation, both in kHz,
        /// or null when two distinct tones cannot be found.
        /// </summary>
        public static (double CenterOffsetKHz, double DeviationKHz)? Estimate(ReadOnlySpan<byte> cs8, double sampleRateHz)
        {
            // Pass 1 on the raw samples. HackRF noise is not white (its lag-1 correlation is strong), which biases
            // adjacent-sample phase estimates by ~10 kHz, so this only gives a coarse centre.
            var coarse = EstimatePass(cs8, sampleRateHz, mixKHz: 0, smoothSamples: 1);
            if (coarse == null)
                return null;

            // Pass 2: shift the coarse centre to 0 Hz and box-car low-pass (first null at ±RefineBandwidthKHz) so only
            // the tone pair survives, then measure again. The box-car's linear phase leaves frequencies unbiased.
            int smooth = Math.Max(1, (int)Math.Round(sampleRateHz / (RefineBandwidthKHz * 1000.0)));
            var fine = EstimatePass(cs8, sampleRateHz, coarse.Value.CenterOffsetKHz, smooth);
            if (fine == null)
                return coarse;

            return (Math.Round(coarse.Value.CenterOffsetKHz + fine.Value.CenterOffsetKHz, 2), fine.Value.DeviationKHz);
        }

        private static (double CenterOffsetKHz, double DeviationKHz)? EstimatePass(
            ReadOnlySpan<byte> cs8, double sampleRateHz, double mixKHz, int smoothSamples)
        {
            int n = cs8.Length / 2;
            int win = Math.Max(8, (int)Math.Round(BlockUs * 1e-6 * sampleRateHz));
            if (sampleRateHz <= 0 || n < win * 20)
                return null;

            double khzPerRad = sampleRateHz / (2.0 * Math.PI) / 1000.0;
            double mixStep = -2.0 * Math.PI * mixKHz * 1000.0 / sampleRateHz;
            double mixCos = Math.Cos(mixStep), mixSin = Math.Sin(mixStep);

            // Streaming mixer + running-sum box-car filter
            double rotRe = 1.0, rotIm = 0.0;
            var ringRe = new double[smoothSamples];
            var ringIm = new double[smoothSamples];
            double sumRe = 0, sumIm = 0, prevRe = 0, prevIm = 0;

            var blocks = new List<(double FreqKHz, double Energy, double Coherence)>(n / win);
            double sr = 0, si = 0, energy = 0;
            int inBlock = 0;

            for (int i = 0; i < n; i++)
            {
                double xr = (sbyte)cs8[2 * i], xi = (sbyte)cs8[2 * i + 1];
                double zr = xr * rotRe - xi * rotIm;
                double zi = xr * rotIm + xi * rotRe;
                double nr = rotRe * mixCos - rotIm * mixSin;
                rotIm = rotRe * mixSin + rotIm * mixCos;
                rotRe = nr;
                if ((i & 1023) == 0)
                {
                    double mag = Math.Sqrt(rotRe * rotRe + rotIm * rotIm);
                    rotRe /= mag; rotIm /= mag;
                }

                int slot = i % smoothSamples;
                sumRe += zr - ringRe[slot];
                sumIm += zi - ringIm[slot];
                ringRe[slot] = zr;
                ringIm[slot] = zi;

                if (i >= smoothSamples)
                {
                    sr += sumRe * prevRe + sumIm * prevIm;
                    si += sumIm * prevRe - sumRe * prevIm;
                    energy += sumRe * sumRe + sumIm * sumIm;
                    if (++inBlock == win)
                    {
                        blocks.Add((Math.Atan2(si, sr) * khzPerRad, energy, energy > 0 ? Math.Sqrt(sr * sr + si * si) / energy : 0));
                        sr = si = energy = 0;
                        inBlock = 0;
                    }
                }
                prevRe = sumRe;
                prevIm = sumIm;
            }

            if (blocks.Count < 10)
                return null;

            double loudEnergy = blocks.Select(b => b.Energy).OrderBy(e => e).ElementAt(blocks.Count * 95 / 100);
            var tones = blocks
                .Where(b => b.Coherence >= MinCoherence && b.Energy >= loudEnergy * MinEnergyFraction)
                .Select(b => b.FreqKHz)
                .ToList();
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
