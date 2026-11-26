using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RadioSignal.Radios
{
    /// <summary>A closed span of RF frequencies, low to high, in MHz.</summary>
    public readonly record struct FrequencyRange
    {
        public FrequencyRange(double lowMHz, double highMHz)
        {
            if (!double.IsFinite(lowMHz) || !double.IsFinite(highMHz))
                throw new ArgumentOutOfRangeException(nameof(lowMHz), "A frequency range needs finite ends.");
            LowMHz = Math.Min(lowMHz, highMHz);
            HighMHz = Math.Max(lowMHz, highMHz);
        }

        public double LowMHz { get; init; }

        public double HighMHz { get; init; }

        public double WidthMHz => HighMHz - LowMHz;

        public double CenterMHz => (LowMHz + HighMHz) / 2;

        /// <summary>The span <paramref name="widthMHz"/> wide around <paramref name="centerMHz"/>.</summary>
        public static FrequencyRange Around(double centerMHz, double widthMHz) =>
            new(centerMHz - widthMHz / 2, centerMHz + widthMHz / 2);

        public bool Contains(double frequencyMHz) => frequencyMHz >= LowMHz && frequencyMHz <= HighMHz;

        /// <summary>True when all of <paramref name="other"/> lies inside this range.</summary>
        public bool Contains(FrequencyRange other) => other.LowMHz >= LowMHz && other.HighMHz <= HighMHz;

        public bool Overlaps(FrequencyRange other) => other.LowMHz <= HighMHz && other.HighMHz >= LowMHz;

        public override string ToString() => $"{LowMHz:0.###}–{HighMHz:0.###} MHz";

        /// <summary>Ranges as a user types them back: "902–928, 433.05–434.79" (MHz).</summary>
        public static string FormatList(IEnumerable<FrequencyRange> ranges) =>
            string.Join(", ", ranges.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.LowMHz:0.###}–{r.HighMHz:0.###}")));

        /// <summary>
        /// Reads ranges in MHz as a user types them: separated by commas or semicolons, each "low-high" (a hyphen, en
        /// dash or "to"), with an optional "MHz". Blank text is no ranges. False, with what is wrong in
        /// <paramref name="error"/>, when any part isn't a range of two positive frequencies.
        /// </summary>
        public static bool TryParseList(string? text, out List<FrequencyRange> ranges, out string error)
        {
            ranges = new List<FrequencyRange>();
            error = "";
            if (string.IsNullOrWhiteSpace(text))
                return true;
            foreach (var raw in text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string part = raw.Replace("MHz", "", StringComparison.OrdinalIgnoreCase).Replace(" to ", "-", StringComparison.OrdinalIgnoreCase)
                    .Replace('–', '-').Replace('—', '-').Trim();
                var ends = part.Split('-', StringSplitOptions.TrimEntries);
                if (ends.Length != 2
                    || !double.TryParse(ends[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double low)
                    || !double.TryParse(ends[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double high)
                    || !double.IsFinite(low) || !double.IsFinite(high) || low <= 0 || high <= 0 || low == high)
                {
                    error = $"\"{raw}\" isn't a range like 902-928";
                    ranges.Clear();
                    return false;
                }
                ranges.Add(new FrequencyRange(low, high));
            }
            return true;
        }
    }
}
