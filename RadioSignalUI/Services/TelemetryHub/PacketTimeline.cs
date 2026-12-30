namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>How many packets of a device, or of unknown senders of a protocol, were logged in one slot of time.</summary>
/// <param name="Slot">Counted from the start of the time asked for.</param>
/// <param name="WatchId">The watch that heard the last of them.</param>
public sealed record PacketCount(string? DeviceId, string Protocol, string WatchId, int Slot, int Count, DateTime LastUtc);

/// <summary>Packets in one slot of a row.</summary>
public sealed record TimelineMark(int Slot, int Count, DateTime LastUtc);

/// <summary>A stretch in which a row's watch was not listening, in slots with fractions.</summary>
public sealed record TimelineGap(double From, double To, string Reason);

/// <summary>A stretch in which some or all rows' watches were not listening.</summary>
/// <param name="Whole">No row's was.</param>
/// <param name="Rows">The rows it was so for, and why.</param>
public sealed record SharedGap(double From, double To, bool Whole, IReadOnlyList<(string Name, string Reason)> Rows);

/// <summary>One row of the timeline.</summary>
/// <param name="DeviceId">Null for unknown senders.</param>
public sealed record TimelineRow(string Name, string? DeviceId, IReadOnlyList<TimelineMark> Marks, IReadOnlyList<TimelineGap> Gaps)
{
    /// <summary>The protocol of a row of unknown senders; null for a device, and for the row that several protocols share.</summary>
    public string? Protocol { get; init; }
}

/// <summary>An unknown sender, which has no row of its own, and the slots it was heard in.</summary>
public sealed record TimelineSender(string Protocol, IReadOnlySet<int> Slots);

/// <summary>
/// The log as a picture: a row for each device and each protocol of unknown senders, with when they were heard and when
/// nothing was listening. Slots start at round times, so marks don't change as time goes on, they only move along.
/// </summary>
public sealed record PacketTimeline(DateTime FromUtc, TimeSpan Slot, IReadOnlyList<TimelineRow> Rows)
{
    public const int Slots = 240;

    /// <summary>More kinds of unknown senders than this share a row: a noisy band can have dozens.</summary>
    public const int MaxUnknownRows = 4;

    public DateTime ToUtc => At(Slots);

    public DateTime At(double slot) => FromUtc + slot * Slot;

    /// <summary>Where a time is, in slots.</summary>
    public double Place(DateTime utc) => (utc - FromUtc) / Slot;

    /// <summary>The time a log of the last <paramref name="hours"/> covers, from a round time to just past now.</summary>
    public static (DateTime FromUtc, TimeSpan Slot) Window(int hours, DateTime nowUtc)
    {
        var slot = TimeSpan.FromHours(hours) / Slots;
        var end = new DateTime((nowUtc.Ticks / slot.Ticks + 1) * slot.Ticks, DateTimeKind.Utc);
        return (end - Slots * slot, slot);
    }

    /// <param name="devices">The devices to show, each in a row even when it was not heard, and the watch that hears it if known.</param>
    /// <param name="withUnknown">Also show unknown senders.</param>
    public static PacketTimeline Build(TelemetryHubLog log, IReadOnlyList<(string Id, string Name, string? WatchId)> devices, bool withUnknown, int hours, DateTime nowUtc)
    {
        var (from, slot) = Window(hours, nowUtc);
        var timeline = new PacketTimeline(from, slot, Array.Empty<TimelineRow>());
        var counts = log.Counts(from, slot, Slots, withUnknown || devices.Count != 1 ? null : devices[0].Id);
        var listening = log.Coverage(from, nowUtc).Reverse().ToLookup(c => c.WatchId);

        TimelineRow Row(string name, string? id, string? watch, IEnumerable<PacketCount> packets) => new(name, id,
            packets.GroupBy(p => p.Slot).OrderBy(g => g.Key).Select(g => new TimelineMark(g.Key, g.Sum(p => p.Count), g.Max(p => p.LastUtc))).ToArray(),
            timeline.GapsOf(watch == null ? null : listening[watch], nowUtc));

        var rows = devices.Select(d =>
        {
            var packets = counts.Where(c => c.DeviceId == d.Id).ToList();
            return Row(d.Name, d.Id, packets.MaxBy(p => p.LastUtc)?.WatchId ?? d.WatchId, packets);
        }).ToList();
        if (withUnknown)
        {
            var unknown = counts.Where(c => c.DeviceId == null).GroupBy(c => c.Protocol).OrderByDescending(g => g.Sum(c => c.Count)).ThenBy(g => g.Key).ToList();
            int own = unknown.Count <= MaxUnknownRows ? unknown.Count : MaxUnknownRows - 1;
            rows.AddRange(unknown.Take(own).Select(g => Row($"Unknown {g.Key}", null, g.MaxBy(c => c.LastUtc)!.WatchId, g) with { Protocol = g.Key }));
            var rest = unknown.Skip(own).SelectMany(g => g).ToList();
            if (rest.Count > 0)
                rows.Add(Row($"{unknown.Count - own} other unknown", null, rest.MaxBy(c => c.LastUtc)!.WatchId, rest));
        }
        return timeline with { Rows = rows };
    }

    /// <summary>The row an unknown sender's packets are in; null when it has none here.</summary>
    public TimelineRow? RowOf(TimelineSender sender) => sender.Slots.Count == 0 ? null
        : Rows.FirstOrDefault(r => r.Protocol == sender.Protocol) ?? Rows.FirstOrDefault(r => r.DeviceId == null && r.Protocol == null);

    /// <summary>When a watch did not listen, up to now: also before it was first started, which the log has no entry for.</summary>
    /// <param name="periods">The watch's coverage, oldest first.</param>
    private IReadOnlyList<TimelineGap> GapsOf(IEnumerable<CoveragePeriod>? periods, DateTime nowUtc)
    {
        if (periods == null)
            return Array.Empty<TimelineGap>();
        var gaps = new List<TimelineGap>();
        double now = Place(nowUtc), done = 0;

        void Add(double from, double to, string reason)
        {
            (from, to) = (Math.Max(from, 0), Math.Min(to, now));
            // Too short to see. A retune, for one
            if (to - from < 0.1)
                return;
            if (gaps.Count > 0 && gaps[^1].To >= from - 0.01 && gaps[^1].Reason == reason)
                gaps[^1] = gaps[^1] with { To = to };
            else
                gaps.Add(new TimelineGap(from, to, reason));
        }

        foreach (var period in periods)
        {
            double from = Place(period.FromUtc), to = period.ToUtc is { } end ? Place(end) : now;
            Add(done, from, "Not started");
            if (!period.Listening)
                Add(Math.Max(from, done), to, period.Reason);
            done = Math.Max(done, to);
        }
        Add(done, now, "Not started");
        return gaps;
    }

    /// <summary>The gaps of all rows on one line, split where a row starts or stops being listened for.</summary>
    public IReadOnlyList<SharedGap> SharedGaps()
    {
        var shared = new List<SharedGap>();
        var edges = Rows.SelectMany(r => r.Gaps).SelectMany(g => new[] { g.From, g.To }).Distinct().Order().ToArray();
        for (int i = 1; i < edges.Length; i++)
        {
            double from = edges[i - 1], to = edges[i], middle = (from + to) / 2;
            // Too short to see, as in GapsOf
            if (to - from < 0.1)
                continue;
            var rows = Rows.Select(r => (r.Name, Gap: r.Gaps.FirstOrDefault(g => g.From <= middle && middle <= g.To)))
                .Where(r => r.Gap != null).Select(r => (r.Name, r.Gap!.Reason)).ToArray();
            if (rows.Length > 0)
                shared.Add(new SharedGap(from, to, rows.Length == Rows.Count, rows));
        }
        return shared;
    }

    /// <summary>Round local times to label, at most about ten.</summary>
    public IEnumerable<(double Place, string Label)> Ticks()
    {
        var span = Slots * Slot;
        var step = new[] { 10, 60 * 3, 60 * 24, 60 * 24 * 14 }.Select(m => TimeSpan.FromMinutes(m)).First(s => span / s <= 10);
        var local = FromUtc.ToLocalTime().Date;
        for (; ; local += step)
        {
            double place = Place(DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime());
            if (place > Slots)
                yield break;
            if (place >= 0)
                yield return (place, local.TimeOfDay == TimeSpan.Zero ? local.ToString("MMM d") : local.ToString("HH:mm"));
        }
    }
}
