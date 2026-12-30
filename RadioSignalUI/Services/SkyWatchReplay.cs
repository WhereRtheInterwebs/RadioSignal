using RadioSignal.Adsb;

namespace RadioSignalUI.Services;

/// <summary>
/// Rebuilds the sky at a moment from <see cref="SkyWatchLog"/>, as the <see cref="AdsbSnapshot"/> the page would have
/// been sent then. Keep one per page: it holds the stretch of the log around the moment, so playing on reads the file
/// only now and then. Not thread-safe.
/// </summary>
public sealed class SkyWatchReplay
{
    /// <summary>As the tracker: an aircraft quiet for this long is gone.</summary>
    private const long ExpireMs = 60_000;
    private const long TrailMs = 20 * 60_000;
    /// <summary>Positions further apart than this are not joined by a straight line.</summary>
    private const long InterpolateMs = 30_000;
    /// <summary>Near the present, how often the log is asked for what has been added since.</summary>
    private const long RefreshMs = 2_000;

    private readonly SkyWatchLog _log;
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<uint, List<LoggedAircraft>> _rows = new();
    private long _from = long.MaxValue, _to = long.MinValue, _loadedAt;
    private bool _simulated;

    public SkyWatchReplay(SkyWatchLog log, Func<DateTime>? utcNow = null)
    {
        _log = log;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>The sky at <paramref name="ms"/> (Unix milliseconds).</summary>
    /// <param name="aheadMs">How much of the log after it to read as well, when it has to be read: more when playing fast.</param>
    public AdsbSnapshot At(long ms, bool simulated, long aheadMs = 0, double? refLat = null, double? refLon = null, bool refEstimated = false)
    {
        Load(ms, simulated, Math.Max(aheadMs, InterpolateMs));
        var aircraft = new List<AircraftView>();
        foreach (var rows in _rows.Values)
        {
            int i = LastAtOrBefore(rows, ms);
            if (i < 0 || ms - rows[i].Utc > ExpireMs) continue;
            aircraft.Add(View(rows, i, ms));
        }
        return new AdsbSnapshot(aircraft, ms, refLat, refLon, refEstimated, simulated);
    }

    private void Load(long ms, bool simulated, long ahead)
    {
        long now = SkyWatchLog.Ms(_utcNow());
        long need = ms + InterpolateMs;
        // What was read up to the present is complete only until more is logged
        bool complete = need <= _to && (need <= _loadedAt - ExpireMs || now - _loadedAt < RefreshMs);
        if (simulated == _simulated && ms - TrailMs >= _from && complete) return;
        _simulated = simulated;
        _from = ms - TrailMs;
        _to = ms + ahead;
        _loadedAt = now;
        _rows.Clear();
        foreach (var row in _log.Read(_from, _to, simulated))
        {
            if (!_rows.TryGetValue(row.Key, out var list)) _rows[row.Key] = list = new();
            list.Add(row);
        }
    }

    private static int LastAtOrBefore(List<LoggedAircraft> rows, long ms)
    {
        int lo = 0, hi = rows.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (rows[mid].Utc <= ms) lo = mid + 1; else hi = mid;
        }
        return lo - 1;
    }

    private static AircraftView View(List<LoggedAircraft> rows, int i, long ms)
    {
        var a = rows[i];
        double? lat = a.Lat, lon = a.Lon, track = a.TrackDeg;
        int? altitude = a.AltitudeFt, gnss = a.GnssAltitudeFt;
        double? age = a.PositionUtc is { } at ? Math.Max(0, ms - at) / 1000.0 : null;

        // On the way to the next logged position
        if (i + 1 < rows.Count && rows[i + 1] is { Lat: { } lat2, Lon: { } lon2, PositionUtc: { } at2 } b
            && a is { Lat: { } lat1, Lon: { } lon1, PositionUtc: { } at1 }
            && at2 > at1 && at2 - at1 <= InterpolateMs && Math.Abs(lon2 - lon1) < 180)
        {
            double f = Math.Clamp((ms - at1) / (double)(at2 - at1), 0, 1);
            lat = lat1 + (lat2 - lat1) * f;
            lon = lon1 + (lon2 - lon1) * f;
            altitude = Between(a.AltitudeFt, b.AltitudeFt, f);
            gnss = Between(a.GnssAltitudeFt, b.GnssAltitudeFt, f);
            if (a.TrackDeg is { } t1 && b.TrackDeg is { } t2)
                track = (t1 + Math.IEEERemainder(t2 - t1, 360) * f + 360) % 360;
            age = 0;
        }

        // Where it had been, back to when it was first heard on this pass
        var trail = new List<TrackPoint>();
        long? last = null;
        for (int k = i; k >= 0 && rows[k].Utc >= ms - TrailMs; k--)
        {
            if (k < i && rows[k + 1].Utc - rows[k].Utc > ExpireMs) break;
            if (rows[k] is { Lat: { } la, Lon: { } lo, PositionUtc: { } when } r && when != last)
            {
                trail.Add(new TrackPoint(la, lo, r.AltitudeFt ?? r.GnssAltitudeFt, when / 1000.0));
                last = when;
            }
        }
        trail.Reverse();

        return new AircraftView(a.Key, (a.Key & 0xFFFFFF).ToString("X6"), a.AddressType, a.Callsign, a.Category, a.Squawk, altitude, gnss,
            a.GroundSpeedKt, track, a.HeadingDeg, a.VerticalRateFpm, a.OnGround, a.Emergency, a.Alert, lat, lon, age, (ms - a.Utc) / 1000.0,
            a.Messages, a.SignalDb, a.HasAdsb, ms, trail.ToArray(), a.Links, a.EstimatedRangeNm);
    }

    private static int? Between(int? a, int? b, double f) =>
        a is { } x && b is { } y ? (int)Math.Round((x + (y - x) * f) / 25) * 25 : a;
}
