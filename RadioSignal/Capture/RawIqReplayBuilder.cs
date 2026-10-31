using System;
using System.Linq;

namespace RadioSignal.Capture
{
    /// <summary>
    /// Result of preparing a raw .cs8 capture for over-the-air replay.
    /// </summary>
    public sealed record RawIqReplayBuffer(
        byte[] IqBytes,
        double DurationMs,
        double DetectedBurstStartMs,
        double DetectedBurstEndMs,
        double Gain,
        bool SquelchApplied);

    /// <summary>
    /// Prepares a raw HackRF .cs8 recording for verbatim replay: trims to a window, removes the receiver's DC offset
    /// (which would otherwise radiate as a carrier at the LO), optionally zeroes the noise floor so only the burst is
    /// re-transmitted, and scales the level towards full-scale for the TX DAC.
    /// </summary>
    public static class RawIqReplayBuilder
    {
        /// <summary>The HackRF TX path always streams at this rate.</summary>
        public const double TxSampleRateMHz = 8.0;

        private const double BlockUs = 50.0;
        private const double TargetPeak = 120.0;
        private const double MaxGain = 8.0;

        /// <summary>
        /// Finds where the carrier is on (first/last 50 µs block clearly above the noise floor), in ms from the start.
        /// Returns null when the recording has no distinct burst (constant level throughout).
        /// </summary>
        public static (double StartMs, double EndMs)? DetectBurst(ReadOnlySpan<byte> cs8, double sampleRateMHz)
        {
            var rms = BlockRms(cs8, sampleRateMHz, 0, 0, out int win);
            if (rms.Length < 4) return null;

            double threshold = SquelchThreshold(rms);
            if (threshold <= 0) return null;

            int first = Array.FindIndex(rms, r => r >= threshold);
            int last = Array.FindLastIndex(rms, r => r >= threshold);
            if (first < 0) return null;

            double msPerBlock = win / (sampleRateMHz * 1000.0);
            return (first * msPerBlock, (last + 1) * msPerBlock);
        }

        public static RawIqReplayBuffer Prepare(
            ReadOnlySpan<byte> cs8,
            double sampleRateMHz,
            double startMs,
            double endMs,
            bool removeDc = true,
            bool squelchNoise = true,
            bool normalize = true)
        {
            if (Math.Abs(sampleRateMHz - TxSampleRateMHz) > 1e-6)
                throw new ArgumentException($"Raw replay needs an {TxSampleRateMHz:0} MSPS capture (this one is {sampleRateMHz:0.###} MSPS).");

            int total = cs8.Length / 2;
            double samplesPerMs = sampleRateMHz * 1000.0;
            int s0 = Math.Clamp((int)Math.Floor(startMs * samplesPerMs), 0, total);
            int s1 = Math.Clamp((int)Math.Ceiling(endMs * samplesPerMs), s0, total);
            int n = s1 - s0;
            if (n <= 0)
                throw new ArgumentException("The replay window is empty.");

            var burst = DetectBurst(cs8, sampleRateMHz);

            var i = new float[n];
            var q = new float[n];
            for (int k = 0; k < n; k++)
            {
                i[k] = (sbyte)cs8[2 * (s0 + k)];
                q[k] = (sbyte)cs8[2 * (s0 + k) + 1];
            }

            if (removeDc)
            {
                float mi = i.Average(), mq = q.Average();
                for (int k = 0; k < n; k++) { i[k] -= mi; q[k] -= mq; }
            }

            bool squelched = false;
            if (squelchNoise)
            {
                var window = new byte[n * 2];
                for (int k = 0; k < n; k++)
                {
                    window[2 * k] = (byte)(sbyte)Math.Clamp(MathF.Round(i[k]), -127, 127);
                    window[2 * k + 1] = (byte)(sbyte)Math.Clamp(MathF.Round(q[k]), -127, 127);
                }
                var rms = BlockRms(window, sampleRateMHz, 0, 0, out int win);
                double threshold = SquelchThreshold(rms);
                if (threshold > 0)
                {
                    for (int b = 0; b < rms.Length; b++)
                    {
                        // Keep a block if it or a neighbour carries signal, so burst edges are not clipped
                        bool keep = rms[b] >= threshold ||
                                    (b > 0 && rms[b - 1] >= threshold) ||
                                    (b + 1 < rms.Length && rms[b + 1] >= threshold);
                        if (keep) continue;
                        int end = Math.Min(n, (b + 1) * win);
                        for (int k = b * win; k < end; k++) { i[k] = 0; q[k] = 0; }
                    }
                    for (int k = rms.Length * win; k < n; k++)
                    {
                        if (rms.Length > 0 && rms[^1] < threshold) { i[k] = 0; q[k] = 0; }
                    }
                    squelched = true;
                }
            }

            double gain = 1.0;
            if (normalize)
            {
                // 99.9th-percentile magnitude via a 1-unit histogram (|I+jQ| of int8 samples is at most ~182)
                var hist = new int[200];
                for (int k = 0; k < n; k++)
                    hist[Math.Min(hist.Length - 1, (int)MathF.Sqrt(i[k] * i[k] + q[k] * q[k]))]++;
                int target = (int)(n * 0.999), seen = 0, peak = 0;
                for (; peak < hist.Length - 1; peak++)
                {
                    seen += hist[peak];
                    if (seen > target) break;
                }
                if (peak > 1) gain = Math.Min(MaxGain, TargetPeak / peak);
            }

            var outBytes = new byte[n * 2];
            for (int k = 0; k < n; k++)
            {
                outBytes[2 * k] = (byte)(sbyte)Math.Clamp(Math.Round(i[k] * gain), -127, 127);
                outBytes[2 * k + 1] = (byte)(sbyte)Math.Clamp(Math.Round(q[k] * gain), -127, 127);
            }

            return new RawIqReplayBuffer(
                outBytes,
                n / samplesPerMs,
                burst?.StartMs ?? 0,
                burst?.EndMs ?? total / samplesPerMs,
                Math.Round(gain, 2),
                squelched);
        }

        private static double[] BlockRms(ReadOnlySpan<byte> cs8, double sampleRateMHz, int startSample, int endSample, out int win)
        {
            win = Math.Max(8, (int)Math.Round(BlockUs * sampleRateMHz));
            int total = cs8.Length / 2;
            if (endSample <= startSample) endSample = total;
            int blocks = (endSample - startSample) / win;
            var rms = new double[Math.Max(0, blocks)];
            for (int b = 0; b < rms.Length; b++)
            {
                double e = 0;
                int baseIdx = startSample + b * win;
                for (int k = 0; k < win; k++)
                {
                    double iv = (sbyte)cs8[2 * (baseIdx + k)], qv = (sbyte)cs8[2 * (baseIdx + k) + 1];
                    e += iv * iv + qv * qv;
                }
                rms[b] = Math.Sqrt(e / win);
            }
            return rms;
        }

        /// <summary>
        /// Geometric midpoint between the noise floor and the carrier level, or 0 when the two are too close (&lt; 6 dB)
        /// to separate a burst from noise. Levels are taken near the extremes (5th quietest / 5th loudest block) because
        /// a held-button FSK capture can be almost entirely carrier, leaving only a few ms of noise before the burst.
        /// </summary>
        private static double SquelchThreshold(double[] rms)
        {
            if (rms.Length == 0) return 0;
            var sorted = rms.OrderBy(r => r).ToArray();
            int edge = Math.Min(4, sorted.Length - 1);
            double floor = sorted[edge];
            double carrier = sorted[sorted.Length - 1 - edge];
            if (floor <= 0 || carrier < floor * 2.0) return 0;
            return Math.Sqrt(floor * carrier);
        }
    }
}
