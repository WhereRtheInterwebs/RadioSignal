using System;
using RadioSignal.Models;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Builds chart traces from a per-sample analog trace (envelope dB or FSK kHz) at the decimated rate.
    /// The overview traces are bucketed to a fixed point budget, so a few-ms burst inside a long window gets only a
    /// handful of points; <see cref="SpliceVisibleDetail"/> swaps in the real samples for the range the user zoomed to.
    /// </summary>
    public static class ChartDetail
    {
        /// <summary>Point budget for the zoomed-in detail section (about one point per pixel on a wide chart).</summary>
        public const int DetailChartPoints = 4000;

        /// <summary>
        /// Min/max trace of samples [startIdx, endIdx]: every sample when they fit in <paramref name="maxPoints"/>,
        /// otherwise each bucket's minimum and maximum at their own sample times. Unlike keeping one extreme per bucket,
        /// an FSK trace that swings between +dev and -dev inside one bucket draws as a bar instead of a zigzag.
        /// Sample i is drawn at i / rate + <paramref name="xOffsetMs"/>.
        /// </summary>
        public static ChartData[] BuildMinMaxChart(
            ReadOnlySpan<float> values,
            int startIdx,
            int endIdx,
            double sampleRateHz,
            int maxPoints,
            double xOffsetMs = 0.0)
        {
            startIdx = Math.Max(0, startIdx);
            endIdx = Math.Min(values.Length - 1, endIdx);
            int spanLen = endIdx - startIdx + 1;
            if (spanLen <= 0 || sampleRateHz <= 0) return Array.Empty<ChartData>();

            double msPerSample = 1000.0 / sampleRateHz;
            maxPoints = Math.Max(2, maxPoints);

            if (spanLen <= maxPoints)
            {
                var raw = new ChartData[spanLen];
                for (int i = 0; i < spanLen; i++)
                {
                    int idx = startIdx + i;
                    raw[i] = new ChartData { x = Math.Round(idx * msPerSample + xOffsetMs, 4), y = Math.Round(values[idx], 2) };
                }
                return raw;
            }

            int buckets = maxPoints / 2;
            int bucketSize = (int)Math.Ceiling(spanLen / (double)buckets);
            buckets = (spanLen + bucketSize - 1) / bucketSize;
            var chart = new ChartData[buckets * 2];
            int count = 0;

            for (int b = 0; b < buckets; b++)
            {
                int bStart = startIdx + b * bucketSize;
                int bEnd = Math.Min(endIdx, bStart + bucketSize - 1);

                int minIdx = bStart, maxIdx = bStart;
                float minVal = values[bStart], maxVal = minVal;
                for (int j = bStart + 1; j <= bEnd; j++)
                {
                    float v = values[j];
                    if (v < minVal) { minVal = v; minIdx = j; }
                    else if (v > maxVal) { maxVal = v; maxIdx = j; }
                }

                int first = Math.Min(minIdx, maxIdx);
                int second = Math.Max(minIdx, maxIdx);
                chart[count++] = new ChartData { x = Math.Round(first * msPerSample + xOffsetMs, 4), y = Math.Round(values[first], 2) };
                if (second != first)
                    chart[count++] = new ChartData { x = Math.Round(second * msPerSample + xOffsetMs, 4), y = Math.Round(values[second], 2) };
            }

            if (count < chart.Length)
                Array.Resize(ref chart, count);
            return chart;
        }

        /// <summary>
        /// Returns <paramref name="overview"/> with the part around [minX, maxX] (ms) replaced by the trace's own samples,
        /// so a zoomed chart shows every decimated sample while the rest (and the data range) stays the overview.
        /// Half a window of margin on each side keeps a short pan detailed until the next refresh.
        /// Returns <paramref name="overview"/> itself when it is already as detailed as the samples allow.
        /// <paramref name="xOffsetMs"/> is how far the overview is shifted from the trace's own time base (sample i sits
        /// at i / rate + offset), e.g. the Packet Analyzer's Slicer B alignment shift.
        /// </summary>
        public static ChartData[] SpliceVisibleDetail(
            ChartData[] overview,
            float[]? trace,
            double sampleRateHz,
            double minX,
            double maxX,
            int maxPoints = DetailChartPoints,
            double xOffsetMs = 0.0)
        {
            if (overview == null || overview.Length < 2 || trace == null || trace.Length < 2 ||
                sampleRateHz <= 0 || double.IsNaN(minX) || double.IsNaN(maxX) || maxX <= minX)
                return overview ?? Array.Empty<ChartData>();

            double msPerSample = 1000.0 / sampleRateHz;
            double margin = (maxX - minX) * 0.5;
            double lo = Math.Max(overview[0].x, minX - margin);
            double hi = Math.Min(overview[^1].x, maxX + margin);
            if (hi <= lo) return overview;

            int i0 = Math.Clamp((int)Math.Floor((lo - xOffsetMs) / msPerSample), 0, trace.Length - 1);
            int i1 = Math.Clamp((int)Math.Ceiling((hi - xOffsetMs) / msPerSample), 0, trace.Length - 1);
            if (i1 <= i0) return overview;

            int left = LowerBound(overview, i0 * msPerSample + xOffsetMs);   // first overview point at or after the detail start
            int right = UpperBound(overview, i1 * msPerSample + xOffsetMs);  // first overview point after the detail end
            int overviewInside = right - left;
            int samples = i1 - i0 + 1;

            // Already one point per sample (or close): nothing to gain
            if (overviewInside * 2 >= Math.Min(samples, maxPoints))
                return overview;

            var detail = BuildMinMaxChart(trace, i0, i1, sampleRateHz, maxPoints, xOffsetMs);
            var result = new ChartData[left + detail.Length + (overview.Length - right)];
            Array.Copy(overview, 0, result, 0, left);
            Array.Copy(detail, 0, result, left, detail.Length);
            Array.Copy(overview, right, result, left + detail.Length, overview.Length - right);
            return result;
        }

        private static int LowerBound(ChartData[] data, double x)
        {
            int lo = 0, hi = data.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (data[mid].x < x) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        private static int UpperBound(ChartData[] data, double x)
        {
            int lo = 0, hi = data.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (data[mid].x <= x) lo = mid + 1; else hi = mid;
            }
            return lo;
        }
    }
}
