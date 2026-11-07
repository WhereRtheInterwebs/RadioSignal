using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using RadioSignal.Dsp;

namespace RadioSignalUI.Components.Oscilloscope
{
    /// <summary>
    /// Live hopper overlay for the sweep chart: "now" / "next" channel bands, focus dimming, the watch line and alert
    /// flashes. Times are relative to <see cref="AnchorUtc"/> (the analysis' newest pass); the browser animates them on
    /// its own clock from <see cref="AgeMs"/>, so the bands move smoothly between the twice-a-second analyses.
    /// </summary>
    public sealed class ChartHopTrack
    {
        [JsonIgnore]
        public DateTime AnchorUtc { get; init; }

        /// <summary>When the sweep stopped (null while it runs): the overlay is held at this moment.</summary>
        [JsonIgnore]
        public DateTime? FrozenAtUtc { get; init; }

        /// <summary>How old the anchor is at the moment this is sent to the browser (or when the sweep stopped).</summary>
        public double AgeMs => Math.Max(0, ((FrozenAtUtc ?? DateTime.UtcNow) - AnchorUtc).TotalMilliseconds);

        public List<Track> Hoppers { get; init; } = new();
        /// <summary>Dim the hoppers (spectrum and waterfall) so everything else stands out.</summary>
        public bool Focus { get; init; }
        public double? WatchMHz { get; init; }
        /// <summary>Hopper channels either side of the watched frequency that still count as "near" (-1 = any channel).</summary>
        public int GuardChannels { get; init; } = 1;
        /// <summary>How many hops ahead to warn that the hopper is coming near the watched frequency.</summary>
        public int WarnHops { get; init; } = 5;
        /// <summary>The sweep is stopped: the browser holds the bands where they were instead of predicting on.</summary>
        public bool Frozen => FrozenAtUtc != null;
        /// <summary>Flat array, 2 values per flash: frequency MHz, time ms relative to the anchor.</summary>
        public double[] Flashes { get; init; } = Array.Empty<double>();
        /// <summary>Tuned in: where the hopper's hops in the shown frame appear mirrored (the receiver's I/Q image), dimmed too.</summary>
        public double[] ImageMHz { get; init; } = Array.Empty<double>();

        public sealed class Track
        {
            public int Index { get; init; }
            public string Color { get; init; } = "#f59e0b";
            public double BandwidthKHz { get; init; }
            public double SpacingKHz { get; init; }
            public double PeriodMs { get; init; }
            /// <summary>Flat array, 5 values per hop: frequency MHz (-1 = unknown), start ms, duration ms, confidence, observed (1/0).</summary>
            public double[] Schedule { get; init; } = Array.Empty<double>();
            /// <summary>Channel frequencies in hop order (one cycle), empty when the order is unknown.</summary>
            public double[] Order { get; init; } = Array.Empty<double>();
            /// <summary>Every channel seen, for focus dimming and the watch lookup.</summary>
            public double[] Channels { get; init; } = Array.Empty<double>();
            public string Lock { get; init; } = "";
        }

        public static string HopperColor(int index) => index switch
        {
            0 => "#f59e0b",
            1 => "#a78bfa",
            _ => "#34d399"
        };

        public static ChartHopTrack From(HopAnalysis analysis, bool focus, double? watchMHz, int guardChannels, int warnHops, DateTime? frozenAtUtc,
            IEnumerable<(double FrequencyMHz, DateTime Utc)> flashes, IEnumerable<double>? imageMHz = null)
        {
            var tracks = analysis.Hoppers.Select(h =>
            {
                var schedule = new double[h.Schedule.Count * 5];
                for (int i = 0; i < h.Schedule.Count; i++)
                {
                    var e = h.Schedule[i];
                    int o = i * 5;
                    schedule[o] = e.FrequencyMHz ?? -1;
                    schedule[o + 1] = Math.Round(e.StartMs, 1);
                    schedule[o + 2] = Math.Round(e.DurationMs, 1);
                    schedule[o + 3] = Math.Round(e.Confidence, 3);
                    schedule[o + 4] = e.Observed ? 1 : 0;
                }
                return new Track
                {
                    Index = h.Index,
                    Color = HopperColor(h.Index),
                    BandwidthKHz = h.ChannelBandwidthKHz,
                    SpacingKHz = h.SpacingKHz,
                    PeriodMs = h.HopPeriodMs ?? 0,
                    Schedule = schedule,
                    Order = h.HopOrder.Select(h.GridFrequencyMHz).ToArray(),
                    Channels = h.Channels.Select(c => c.FrequencyMHz).ToArray(),
                    Lock = h.Lock.ToString()
                };
            }).ToList();

            return new ChartHopTrack
            {
                AnchorUtc = analysis.LatestPassUtc,
                Hoppers = tracks,
                Focus = focus,
                WatchMHz = watchMHz,
                GuardChannels = guardChannels,
                WarnHops = warnHops,
                FrozenAtUtc = frozenAtUtc,
                ImageMHz = imageMHz?.Select(f => Math.Round(f, 4)).ToArray() ?? Array.Empty<double>(),
                Flashes = flashes.SelectMany(f => new[] { f.FrequencyMHz, Math.Round((f.Utc - analysis.LatestPassUtc).TotalMilliseconds, 1) }).ToArray()
            };
        }
    }
}
