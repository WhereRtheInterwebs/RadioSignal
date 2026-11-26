using System;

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
    }
}
