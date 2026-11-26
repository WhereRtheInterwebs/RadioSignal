using System;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Mixes transmissions waiting for the same radio into one (see docs/multi-radio-architecture.md): each is rendered to
    /// baseband, shifted to its offset from a common centre, and the sum scaled by 1/N so it can't clip. So several
    /// remotes pressed together go out at once instead of one after another. Each signal is then 20·log10(N) dB weaker
    /// than alone.
    /// </summary>
    public static class TxMixer
    {
        /// <summary>The widest spread of carriers a mix may span at <paramref name="sampleRateHz"/>: three quarters of it.</summary>
        public static double MaxSpreadHz(double sampleRateHz) => sampleRateHz * 0.75;

        /// <summary>The longest a transmission may be to join a mix (it is rendered whole in memory): 4 s.</summary>
        public const double MaxSeconds = 4.0;

        /// <summary>
        /// True when <paramref name="steps"/> could be mixed: they play once (not a loop) and every signal is on one
        /// frequency (<paramref name="frequencyMHz"/>, the first signal's, or the default when none names one).
        /// </summary>
        public static bool IsMixable(IReadOnlyList<TxSequenceStep> steps, bool loop, double defaultFrequencyMHz, out double frequencyMHz)
        {
            frequencyMHz = defaultFrequencyMHz;
            if (loop || steps.Count == 0)
                return false;
            var signals = steps.Where(s => s.StepType == TxSequenceStepType.Signal && s.HasSignalData).ToList();
            if (signals.Count == 0)
                return false;
            frequencyMHz = signals[0].FrequencyMHz ?? defaultFrequencyMHz;
            double f = frequencyMHz;
            return signals.All(s => Math.Abs((s.FrequencyMHz ?? defaultFrequencyMHz) - f) < 1e-6);
        }

        /// <summary>
        /// The whole transmission at baseband, as interleaved signed 8-bit I/Q at <paramref name="sampleRateHz"/>, the way
        /// the transmit path plays it: each signal step's burst its number of repeats, each delay as silence. Null when it
        /// would be longer than <see cref="MaxSeconds"/>.
        /// </summary>
        public static byte[]? Render(IReadOnlyList<TxSequenceStep> steps, double sampleRateHz)
        {
            var pieces = new List<(byte[] Buffer, int Repeats)>();
            long bytes = 0;
            foreach (var s in steps)
            {
                if (s.StepType == TxSequenceStepType.Delay && s.DelayMs > 0)
                {
                    long silence = (long)(s.DelayMs / 1000.0 * sampleRateHz) * 2;
                    pieces.Add((new byte[silence], 1));
                    bytes += silence;
                }
                else if (s.StepType == TxSequenceStepType.Signal && s.HasSignalData)
                {
                    byte[] buffer;
                    if (s.RawIqBytes is { Length: > 0 } raw)
                    {
                        buffer = RadioPipeline.AppendSilence(raw, s.InterBurstGapMs, sampleRateHz);
                    }
                    else
                    {
                        // Repeats play the same buffer back to back: one sync gap between frames, as the transmit path does
                        int[] timings = s.Repeats > 1 ? TxModulator.TrimTrailingGapForRepeat(s.TimingsUs!) : s.TimingsUs!;
                        buffer = TxModulator.GenerateTxBuffer(timings, sampleRateHz, s.IsFsk, s.FskDeviationKHz, s.InterBurstGapMs, out _,
                            invertFsk: s.InvertFsk);
                    }
                    int repeats = Math.Clamp(s.Repeats, 1, 500);
                    pieces.Add((buffer, repeats));
                    bytes += (long)buffer.Length * repeats;
                }
                if (bytes > MaxSeconds * sampleRateHz * 2)
                    return null;
            }
            var all = new byte[bytes];
            long at = 0;
            foreach (var (buffer, repeats) in pieces)
            {
                for (int r = 0; r < repeats; r++)
                {
                    Buffer.BlockCopy(buffer, 0, all, (int)at, buffer.Length);
                    at += buffer.Length;
                }
            }
            return all;
        }

        /// <summary>
        /// The centre that puts every carrier in <paramref name="frequenciesMHz"/> as near the middle as possible: halfway
        /// between the lowest and the highest.
        /// </summary>
        public static double CenterMHz(IEnumerable<double> frequenciesMHz)
        {
            var list = frequenciesMHz.ToList();
            return (list.Min() + list.Max()) / 2;
        }

        /// <summary>
        /// Sums the transmissions in <paramref name="parts"/> (baseband I/Q, each with its offset from the centre in Hz),
        /// each shifted to its offset, scaled by 1/N. As long as the longest; the shorter ones are silent after they end.
        /// </summary>
        public static byte[] Mix(IReadOnlyList<(byte[] Iq, double OffsetHz)> parts, double sampleRateHz)
        {
            ArgumentNullException.ThrowIfNull(parts);
            if (parts.Count == 0)
                return Array.Empty<byte>();
            int samples = parts.Max(p => p.Iq.Length) / 2;
            var re = new float[samples];
            var im = new float[samples];
            foreach (var (iq, offsetHz) in parts)
            {
                double step = 2 * Math.PI * offsetHz / sampleRateHz;
                // A recurrence for the shifting phasor, renormalised now and then so it keeps its length
                double c = Math.Cos(step), s = Math.Sin(step);
                double pr = 1, pi = 0;
                int n = iq.Length / 2;
                for (int i = 0; i < n; i++)
                {
                    double x = (sbyte)iq[2 * i], y = (sbyte)iq[2 * i + 1];
                    re[i] += (float)(x * pr - y * pi);
                    im[i] += (float)(x * pi + y * pr);
                    double npr = pr * c - pi * s;
                    pi = pr * s + pi * c;
                    pr = npr;
                    if ((i & 1023) == 1023)
                    {
                        double length = Math.Sqrt(pr * pr + pi * pi);
                        pr /= length;
                        pi /= length;
                    }
                }
            }
            float scale = 1f / parts.Count;
            var mixed = new byte[samples * 2];
            for (int i = 0; i < samples; i++)
            {
                mixed[2 * i] = (byte)(sbyte)Math.Clamp(MathF.Round(re[i] * scale), -127f, 127f);
                mixed[2 * i + 1] = (byte)(sbyte)Math.Clamp(MathF.Round(im[i] * scale), -127f, 127f);
            }
            return mixed;
        }
    }
}
