namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>
/// Learns how often a sensor sends and tells when it is overdue. Time spent not listening never counts: an interval
/// with a gap in it teaches nothing, and a gap does not make a device late. Not thread-safe.
/// </summary>
public sealed class IntervalLearner
{
    /// <summary>Intervals that may pass without a packet before the device is overdue: one or two are often lost.</summary>
    public const int MissedIntervals = 4;

    private const int Remembered = 40;
    private const int Needed = 5;

    private readonly Queue<TimeSpan> _intervals = new();
    private readonly List<(DateTime From, DateTime? To)> _gaps = new();

    public DateTime? LastHeardUtc { get; private set; }

    /// <summary>The usual time between packets, or null while unknown or irregular.</summary>
    public TimeSpan? Interval { get; private set; }

    public void Heard(DateTime utc)
    {
        if (LastHeardUtc is { } last)
        {
            if (utc <= last)
                return;
            if (GapWithin(last, utc) == TimeSpan.Zero)
            {
                _intervals.Enqueue(utc - last);
                if (_intervals.Count > Remembered)
                    _intervals.Dequeue();
                Learn();
            }
        }
        LastHeardUtc = utc;
        _gaps.RemoveAll(g => g.To < utc);
    }

    /// <summary>Listening stopped (<paramref name="toUtc"/> null) or a stretch without it is known.</summary>
    public void Gap(DateTime fromUtc, DateTime? toUtc) => _gaps.Add((fromUtc, toUtc));

    /// <summary>Listening again.</summary>
    public void GapEnded(DateTime utc)
    {
        for (int i = 0; i < _gaps.Count; i++)
        {
            if (_gaps[i].To == null)
                _gaps[i] = (_gaps[i].From, utc);
        }
    }

    public bool IsOverdue(DateTime nowUtc) =>
        Interval is { } interval && LastHeardUtc is { } last
        && nowUtc - last - GapWithin(last, nowUtc) > interval * MissedIntervals;

    private TimeSpan GapWithin(DateTime from, DateTime to)
    {
        // Gaps may overlap (watches pause together): count each moment once
        var total = TimeSpan.Zero;
        var at = from;
        foreach (var (start, stop) in _gaps.OrderBy(g => g.From))
        {
            var a = start > at ? start : at;
            var b = stop is { } s && s < to ? s : to;
            if (b > a)
            {
                total += b - a;
                at = b;
            }
        }
        return total;
    }

    private void Learn()
    {
        if (_intervals.Count < Needed)
            return;
        var sorted = _intervals.Order().ToList();
        var median = sorted[sorted.Count / 2];
        int near = sorted.Count(i => (i - median).Duration() <= median * 0.2);
        Interval = near * 10 >= sorted.Count * 6 ? median : null;
    }
}
