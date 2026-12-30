using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Radios;

namespace RadioSignal.TelemetryHub
{
    /// <summary>What to listen for: a frequency or a band, and the protocols to accept there.</summary>
    public sealed record WatchSpec
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N");

        public string Name { get; init; } = "";

        public bool Enabled { get; init; } = true;

        /// <summary>The frequency, or the band's lower edge.</summary>
        public double LowMHz { get; init; } = 433.92;

        /// <summary>The band's upper edge; the same as <see cref="LowMHz"/> for a single frequency.</summary>
        public double HighMHz { get; init; } = 433.92;

        /// <summary>
        /// How wide each channel is. Cheap transmitters are often tens of kHz off, so it is far wider than their signal.
        /// </summary>
        public double ChannelWidthKHz { get; init; } = 200;

        /// <summary>The registered protocols to accept, by name. Empty accepts all of them.</summary>
        public IReadOnlyList<string> Protocols { get; init; } = Array.Empty<string>();

        /// <summary>
        /// The gain each radio uses while it listens here, by <see cref="WatchGain.KeyFor"/>. Watches that share a radio
        /// are set together; should they differ all the same, the first one decides.
        /// </summary>
        public IReadOnlyDictionary<string, WatchGain> Gains { get; init; } = new Dictionary<string, WatchGain>();

        /// <summary>One gain for every radio, from before each had its own. Used for radios that are not in <see cref="Gains"/>.</summary>
        public WatchGain? Gain { get; init; }

        public bool IsBand => HighMHz - LowMHz > 1e-6;

        /// <summary>What is wrong with it, or null when it can be used.</summary>
        public string? Validate()
        {
            if (!double.IsFinite(LowMHz) || !double.IsFinite(HighMHz) || LowMHz < 1 || HighMHz > 6000)
                return "The frequency must be between 1 and 6000 MHz.";
            if (HighMHz < LowMHz)
                return "The band's upper edge is below its lower edge.";
            if (HighMHz - LowMHz > 16)
                return "A band can be at most 16 MHz wide.";
            if (!(ChannelWidthKHz >= 20 && ChannelWidthKHz <= 1000))
                return "The channel width must be between 20 and 1000 kHz.";
            return null;
        }

        /// <summary>
        /// The channels that cover it: one for a frequency; for a band, a row overlapping by half, so that a signal
        /// anywhere in it is well inside at least one of them.
        /// </summary>
        public IReadOnlyList<WatchChannel> Channels()
        {
            if (!IsBand)
                return new[] { new WatchChannel(Id, LowMHz, ChannelWidthKHz) };
            double half = ChannelWidthKHz / 2000;
            double first = LowMHz + half, last = HighMHz - half;
            if (last <= first)
                return new[] { new WatchChannel(Id, (LowMHz + HighMHz) / 2, ChannelWidthKHz) };
            int steps = (int)Math.Ceiling((last - first) / half - 1e-6);
            return Enumerable.Range(0, steps + 1)
                .Select(i => new WatchChannel(Id, first + (last - first) * i / steps, ChannelWidthKHz))
                .ToArray();
        }

        public override string ToString() => IsBand ? $"{LowMHz:0.###}–{HighMHz:0.###} MHz" : $"{LowMHz:0.###} MHz";
    }

    /// <summary>
    /// Front-end gain. An RTL-SDR has a single gain, kept in <see cref="LnaDb"/>; it would use the sum of both, with no
    /// amplifier.
    /// </summary>
    public sealed record WatchGain(double LnaDb, double VgaDb, bool Amp)
    {
        /// <summary>
        /// For a watch without its own. Always set: a radio otherwise keeps what its last user chose, which may be none.
        /// An RTL-SDR clips at the HackRF's.
        /// </summary>
        public static WatchGain DefaultFor(RadioKind kind) => kind == RadioKind.RtlSdr ? new(32, 0, false) : new(24, 20, false);

        /// <summary>Which radio a gain is for. With its hardware, since another kind of radio may be plugged into a probe.</summary>
        public static string KeyFor(string radioId, RadioKind kind) => $"{radioId}|{kind}";

        /// <summary>The gain a radio uses for watches that share it, in their order.</summary>
        public static WatchGain Of(IReadOnlyList<WatchSpec> watches, string radioId, RadioKind kind)
        {
            string key = KeyFor(radioId, kind);
            return (watches.Select(w => w.Gains.GetValueOrDefault(key)).FirstOrDefault(g => g != null)
                ?? watches.Select(w => w.Gain).FirstOrDefault(g => g != null)
                ?? DefaultFor(kind)).For(kind);
        }

        /// <summary>The highest tuner gain of an RTL-SDR (R820T family).</summary>
        public const double RtlMaxDb = 49.6;

        /// <summary>Kept within what a radio of <paramref name="kind"/> takes, on its steps.</summary>
        public WatchGain For(RadioKind kind) => kind == RadioKind.RtlSdr
            ? new(Math.Clamp(Math.Round(LnaDb + VgaDb, 1), 0, RtlMaxDb), 0, false)
            : new(Math.Clamp(Math.Round(LnaDb / 8) * 8, 0, 40), Math.Clamp(Math.Round(VgaDb / 2) * 2, 0, 62), Amp);
    }

    /// <summary>One channel of a watch.</summary>
    public readonly record struct WatchChannel(string WatchId, double CenterMHz, double WidthKHz)
    {
        public double LowMHz => CenterMHz - WidthKHz / 2000;

        public double HighMHz => CenterMHz + WidthKHz / 2000;
    }

    /// <summary>What one radio does: where it is tuned, how fast it samples, and the channels taken from its stream.</summary>
    public sealed record WatchSegment(double CenterMHz, double SampleRateMHz, IReadOnlyList<WatchChannel> Channels)
    {
        /// <summary>The part of the spectrum its channels need.</summary>
        public FrequencyRange Span => new(Channels.Min(c => c.LowMHz), Channels.Max(c => c.HighMHz));

        public IReadOnlyList<string> WatchIds => Channels.Select(c => c.WatchId).Distinct().ToArray();
    }

    /// <summary>Puts watches that are close enough together on one radio, and picks where to tune it.</summary>
    public static class TelemetryHubPlanner
    {
        /// <summary>
        /// The sample rates to choose from. The first is the fastest an RTL-SDR runs at without losing samples; the
        /// wider ones need a HackRF.
        /// </summary>
        public static IReadOnlyList<double> SampleRatesMHz { get; } = new[] { 2.4, 4.0, 8.0, 12.0, 20.0 };

        /// <summary>The share of the sample rate that is clean enough to use on every radio.</summary>
        public const double UsableFraction = 0.8;

        /// <summary>Where most cheap transmitters send, so a radio is not tuned right on them (its DC spike is there).</summary>
        private static readonly double[] LikelyMHz = { 303.825, 304.3, 310, 315, 318, 319.5, 345, 390, 418, 433.42, 433.92, 868.3, 868.35, 868.95, 915, 916.5 };

        /// <summary>
        /// The segments for <paramref name="watches"/>, in their order. It uses the narrowest rate that serves as much as
        /// any other would with <paramref name="radios"/>: a wider one spends more CPU, but lets one radio hear
        /// watches further apart. With no radios known it plans for the narrowest.
        /// </summary>
        public static IReadOnlyList<WatchSegment> Plan(IEnumerable<WatchSpec> watches, IReadOnlyList<RadioCapabilities>? radios = null)
        {
            var wanted = watches.Where(w => w.Enabled && w.Validate() == null).ToList();
            if (wanted.Count == 0)
                return Array.Empty<WatchSegment>();
            IReadOnlyList<WatchSegment>? best = null;
            int bestServed = -1;
            foreach (double rate in SampleRatesMHz)
            {
                var plan = PlanAt(wanted, rate);
                int served = ChannelsServed(plan, radios ?? Array.Empty<RadioCapabilities>());
                if (served > bestServed)
                    (best, bestServed) = (plan, served);
            }
            return best!;
        }

        private static List<WatchSegment> PlanAt(List<WatchSpec> watches, double maxRateMHz)
        {
            double usable = maxRateMHz * UsableFraction;
            var groups = new List<List<WatchChannel>>();
            foreach (var channel in watches.SelectMany(w => w.Channels()))
            {
                var home = groups.FirstOrDefault(g =>
                    Math.Max(g.Max(c => c.HighMHz), channel.HighMHz) - Math.Min(g.Min(c => c.LowMHz), channel.LowMHz) <= usable + 1e-9);
                if (home != null)
                    home.Add(channel);
                else
                    groups.Add(new List<WatchChannel> { channel });
            }
            return groups.Select(g =>
            {
                double width = g.Max(c => c.HighMHz) - g.Min(c => c.LowMHz);
                double rate = SampleRatesMHz.First(r => r * UsableFraction >= width - 1e-9 || r >= maxRateMHz);
                return new WatchSegment(CenterFor(g, rate * UsableFraction), rate, g);
            }).ToList();
        }

        private static int ChannelsServed(IReadOnlyList<WatchSegment> plan, IReadOnlyList<RadioCapabilities> radios)
        {
            var free = radios.OrderBy(r => r.CanTransmit).ThenBy(r => r.MaxSampleRateMHz).ToList();
            int served = 0;
            foreach (var segment in plan)
            {
                var radio = free.FirstOrDefault(r => r.MaxSampleRateMHz >= segment.SampleRateMHz && r.Receive.Contains(segment.Span)
                    && (!r.IsChannelizing || r.CanPackBand));
                if (radio == null)
                    continue;
                free.Remove(radio);
                served += segment.Channels.Count;
            }
            return served;
        }

        /// <summary>
        /// Where to tune for <paramref name="channels"/> within <paramref name="usableMHz"/> of clean bandwidth: as far
        /// from the frequencies likely to be used as it helps (400 kHz), then as near the middle as that allows.
        /// </summary>
        public static double CenterFor(IReadOnlyList<WatchChannel> channels, double usableMHz)
        {
            double low = channels.Min(c => c.LowMHz), high = channels.Max(c => c.HighMHz), middle = (low + high) / 2;
            double room = Math.Max(0, (usableMHz - (high - low)) / 2);
            var avoid = LikelyMHz.Where(f => f >= low && f <= high).ToList();
            // A watch on one frequency says exactly where its signal is
            avoid.AddRange(channels.GroupBy(c => c.WatchId).Where(g => g.Count() == 1).Select(g => g.First().CenterMHz));
            const double step = 0.005;
            int steps = (int)Math.Floor(room / step + 1e-6);
            return Enumerable.Range(-steps, 2 * steps + 1)
                .Select(i => middle + i * step)
                .OrderByDescending(c => Math.Round(avoid.Count == 0 ? 0 : Math.Min(0.4, avoid.Min(f => Math.Abs(f - c))), 6))
                .ThenBy(c => Math.Round(Math.Abs(c - middle), 6))
                .First();
        }
    }
}
