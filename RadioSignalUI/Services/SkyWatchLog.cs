using Microsoft.Data.Sqlite;
using RadioSignal.Adsb;

namespace RadioSignalUI.Services;

/// <summary>One aircraft as it was at one moment, from the log.</summary>
public sealed record LoggedAircraft
{
    /// <summary>When it was last heard, in Unix milliseconds.</summary>
    public required long Utc { get; init; }
    public required uint Key { get; init; }
    public AdsbAddressType AddressType { get; init; }
    public double? Lat { get; init; }
    public double? Lon { get; init; }
    /// <summary>When the position is from, in Unix milliseconds.</summary>
    public long? PositionUtc { get; init; }
    public int? AltitudeFt { get; init; }
    public int? GnssAltitudeFt { get; init; }
    public double? GroundSpeedKt { get; init; }
    public double? TrackDeg { get; init; }
    public double? HeadingDeg { get; init; }
    public int? VerticalRateFpm { get; init; }
    public int? Squawk { get; init; }
    public int? Emergency { get; init; }
    public bool? OnGround { get; init; }
    public bool Alert { get; init; }
    public bool HasAdsb { get; init; }
    public AdsbLinks Links { get; init; }
    public double SignalDb { get; init; }
    public long Messages { get; init; }
    public double? EstimatedRangeNm { get; init; }
    public string? Callsign { get; init; }
    public string? Category { get; init; }
}

/// <summary>What the scrubber draws: how busy the sky was in equal slots of time.</summary>
/// <param name="FirstMs">The oldest minute logged, or null when there is nothing.</param>
/// <param name="Counts">The most aircraft at once in each slot; -1 where nothing was receiving.</param>
/// <param name="Emergencies">The slots in which an aircraft had an emergency.</param>
public sealed record SkyWatchTimeline(long? FirstMs, int[] Counts, int[] Emergencies);

/// <summary>
/// Sky Watch's log, in SQLite: where every aircraft was, so the page can go back in time. <see cref="AdsbService"/>
/// records into it once a second while receiving.
/// <para>
/// An aircraft in steady flight is logged every <see cref="SteadySeconds"/>; one that turns, levels off or changes
/// speed every <see cref="ChangingSeconds"/>; a new callsign, squawk or emergency at once. Replay draws straight lines
/// between, so this loses little and keeps the file small. Each row is the aircraft's whole state, so any stretch of
/// the log can be read (or deleted) without the rest.
/// </para>
/// <para>
/// Simulated traffic is kept apart from real traffic, and for a day at most. Safe to use from several threads. If the
/// file can't be used, <see cref="Error"/> says why and Sky Watch works without a log.
/// </para>
/// </summary>
public sealed class SkyWatchLog : IDisposable
{
    public const double SteadySeconds = 10, ChangingSeconds = 2;
    public const int DefaultRetentionDays = 7;
    private const long MinuteMs = 60_000, DayMs = 86_400_000;

    private readonly object _writeGate = new(), _readGate = new();
    private readonly SqliteConnection? _write, _read;
    private readonly Dictionary<uint, (long Version, LoggedAircraft Row)> _last = new();
    private Task _recording = Task.CompletedTask;
    private long _nextPurge;
    private volatile bool _disposed;

    /// <summary>The app's own file, under LocalApplicationData, unless <paramref name="path"/> names another.</summary>
    public SkyWatchLog(string? path = null)
    {
        path ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "sky-watch.db");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            _write = Open(path);
            Run(_write, """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS samples(
                    sim INTEGER NOT NULL, utc INTEGER NOT NULL, key INTEGER NOT NULL, type INTEGER NOT NULL, lat INTEGER, lon INTEGER,
                    pos INTEGER, alt INTEGER, gnss INTEGER, gs INTEGER, trk INTEGER, hdg INTEGER, vr INTEGER, squawk INTEGER,
                    emergency INTEGER, ground INTEGER, alert INTEGER NOT NULL, adsb INTEGER NOT NULL, links INTEGER NOT NULL,
                    signal INTEGER, messages INTEGER NOT NULL, est INTEGER, callsign TEXT, category TEXT,
                    PRIMARY KEY(sim, utc, key)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS minutes(
                    sim INTEGER NOT NULL, utc INTEGER NOT NULL, aircraft INTEGER NOT NULL, emergencies INTEGER NOT NULL,
                    PRIMARY KEY(sim, utc)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS settings(name TEXT PRIMARY KEY, value INTEGER NOT NULL) WITHOUT ROWID;
                PRAGMA user_version = 1;
                """);
            // Its own connection, so scrubbing never waits for a write
            _read = Open(path);
            RetentionDays = (int)(Setting("days") ?? DefaultRetentionDays);
        }
        catch (Exception ex) when (IsStorage(ex))
        {
            Failed(ex);
            _write?.Dispose();
            _read?.Dispose();
            _write = _read = null;
        }
    }

    /// <summary>Why nothing is being logged, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>How long traffic is kept, in days; 0 logs nothing new and leaves what is there.</summary>
    public int RetentionDays { get; private set; } = DefaultRetentionDays;

    /// <summary>A number kept with the log, or null when it was never set.</summary>
    public long? Setting(string name) => Reading(db => Scalar(db, "SELECT value FROM settings WHERE name=$n", ("$n", name)), null);

    public void SaveSetting(string name, long value) => Maintain(() =>
        Run(_write!, "INSERT OR REPLACE INTO settings(name, value) VALUES($n, $v)", null, ("$n", name), ("$v", value)));

    private static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        Run(db, "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
        return db;
    }

    private static bool IsStorage(Exception ex) => ex is SqliteException or IOException or UnauthorizedAccessException;

    private void Failed(Exception ex)
    {
        if (Error != ex.Message) Console.WriteLine($"[SkyWatch] Log: {ex.Message}");
        Error = ex.Message;
    }

    // ---- Recording ----

    /// <summary>
    /// Records without holding up the receivers. While an earlier write is still going this one is skipped: the next
    /// catches up, because what to log is decided against what was last written.
    /// </summary>
    public void RecordInBackground(AdsbSnapshot snapshot, DateTime utcNow)
    {
        if (_recording.IsCompleted) _recording = Task.Run(() => Record(snapshot, utcNow));
    }

    /// <summary>Logs the aircraft that changed enough since they were last logged.</summary>
    public void Record(AdsbSnapshot snapshot, DateTime utcNow)
    {
        if (_write == null || RetentionDays == 0) return;
        long now = Ms(utcNow);
        lock (_writeGate)
        {
            if (_disposed) return;
            var rows = new List<(long Version, LoggedAircraft Row)>();
            foreach (var a in snapshot.Aircraft)
            {
                bool known = _last.TryGetValue(a.Key, out var was);
                if (known && was.Version == a.Version) continue;
                var row = RowOf(a, now);
                if (!known || Due(was.Row, row)) rows.Add((a.Version, row));
            }
            try
            {
                using (var transaction = _write.BeginTransaction())
                {
                    Insert(rows, snapshot.Simulated, transaction);
                    Run(_write, """
                        INSERT INTO minutes(sim, utc, aircraft, emergencies) VALUES($sim, $utc, $n, $e) ON CONFLICT(sim, utc) DO UPDATE
                        SET aircraft=MAX(aircraft, excluded.aircraft), emergencies=MAX(emergencies, excluded.emergencies)
                        """, transaction, ("$sim", snapshot.Simulated ? 1 : 0), ("$utc", now - now % MinuteMs),
                        ("$n", snapshot.Aircraft.Count), ("$e", snapshot.Aircraft.Count(a => a.IsEmergency)));
                    transaction.Commit();
                }
                Error = null;
            }
            catch (Exception ex) when (IsStorage(ex))
            {
                Failed(ex);
                return;
            }
            foreach (var (version, row) in rows) _last[row.Key] = (version, row);
            if (_last.Count > snapshot.Aircraft.Count)
            {
                var present = snapshot.Aircraft.Select(a => a.Key).ToHashSet();
                foreach (uint gone in _last.Keys.Where(k => !present.Contains(k)).ToList()) _last.Remove(gone);
            }
            if (now >= _nextPurge)
            {
                _nextPurge = now + 10 * MinuteMs;
                Purge(now);
            }
        }
    }

    private static LoggedAircraft RowOf(AircraftView a, long now) => new()
    {
        Utc = now - (long)(a.SeenAgoSeconds * 1000),
        Key = a.Key,
        AddressType = a.AddressType,
        Lat = a.Lat,
        Lon = a.Lon,
        PositionUtc = a.PositionAgeSeconds is { } age ? now - (long)(age * 1000) : null,
        AltitudeFt = a.AltitudeFt,
        GnssAltitudeFt = a.GnssAltitudeFt,
        GroundSpeedKt = a.GroundSpeedKt,
        TrackDeg = a.TrackDeg,
        HeadingDeg = a.HeadingDeg,
        VerticalRateFpm = a.VerticalRateFpm,
        Squawk = a.Squawk,
        Emergency = a.Emergency,
        OnGround = a.OnGround,
        Alert = a.Alert,
        HasAdsb = a.HasAdsb,
        Links = a.Links,
        SignalDb = a.SignalDb,
        Messages = a.Messages,
        EstimatedRangeNm = a.EstimatedRangeNm,
        Callsign = a.Callsign,
        Category = a.Category,
    };

    private static bool Due(LoggedAircraft was, LoggedAircraft now)
    {
        if (was.Callsign != now.Callsign || was.Squawk != now.Squawk || was.Emergency != now.Emergency || was.OnGround != now.OnGround
            || was.Lat.HasValue != now.Lat.HasValue) return true;
        double seconds = (now.Utc - was.Utc) / 1000.0;
        if (seconds >= SteadySeconds) return true;
        return seconds >= ChangingSeconds
            && (Turned(was.TrackDeg, now.TrackDeg) >= 2 || Turned(was.HeadingDeg, now.HeadingDeg) >= 2
                || Moved(was.GroundSpeedKt, now.GroundSpeedKt) >= 10 || Moved(was.VerticalRateFpm, now.VerticalRateFpm) >= 300);
    }

    private static double Moved(double? a, double? b) => a is { } x && b is { } y ? Math.Abs(x - y) : a.HasValue == b.HasValue ? 0 : double.MaxValue;

    private static double Turned(double? a, double? b)
    {
        double d = Moved(a, b);
        return d <= 360 ? Math.Min(d, 360 - d) : d;
    }

    private void Insert(List<(long Version, LoggedAircraft Row)> rows, bool simulated, SqliteTransaction transaction)
    {
        if (rows.Count == 0) return;
        string[] names = { "sim", "utc", "key", "type", "lat", "lon", "pos", "alt", "gnss", "gs", "trk", "hdg", "vr", "squawk", "emergency",
            "ground", "alert", "adsb", "links", "signal", "messages", "est", "callsign", "category" };
        using var command = _write!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT OR REPLACE INTO samples({string.Join(", ", names)}) VALUES({string.Join(", ", names.Select(n => "$" + n))})";
        var p = names.Select(n => command.Parameters.Add(new SqliteParameter("$" + n, null))).ToArray();
        foreach (var (_, r) in rows)
        {
            // Fractions as whole numbers: SQLite stores those in as few bytes as they need
            object?[] values =
            {
                simulated ? 1 : 0, r.Utc, (long)r.Key, (int)r.AddressType, Scaled(r.Lat, 1e5), Scaled(r.Lon, 1e5),
                r.PositionUtc is { } at ? r.Utc - at : null, r.AltitudeFt, r.GnssAltitudeFt, Scaled(r.GroundSpeedKt, 10), Scaled(r.TrackDeg, 10),
                Scaled(r.HeadingDeg, 10), r.VerticalRateFpm, r.Squawk, r.Emergency, r.OnGround is { } g ? (g ? 1 : 0) : null, r.Alert ? 1 : 0,
                r.HasAdsb ? 1 : 0, (int)r.Links, Scaled(r.SignalDb, 10), r.Messages, Scaled(r.EstimatedRangeNm, 10), r.Callsign, r.Category,
            };
            for (int i = 0; i < values.Length; i++) p[i].Value = values[i] ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
    }

    private static object? Scaled(double? v, double by) => v is { } x && double.IsFinite(x) ? (long)Math.Round(x * by) : null;

    // ---- Reading ----

    /// <summary>What was logged from <paramref name="fromMs"/> up to and including <paramref name="toMs"/>, oldest first.</summary>
    public List<LoggedAircraft> Read(long fromMs, long toMs, bool simulated) => Reading(db =>
    {
        var rows = new List<LoggedAircraft>();
        using var command = Command(db, """
            SELECT utc, key, type, lat, lon, pos, alt, gnss, gs, trk, hdg, vr, squawk, emergency, ground, alert, adsb, links, signal, messages,
                est, callsign, category FROM samples WHERE sim=$sim AND utc>=$from AND utc<=$to ORDER BY utc
            """, null, ("$sim", simulated ? 1 : 0), ("$from", fromMs), ("$to", toMs));
        using var r = command.ExecuteReader();
        double? Real(int i, double by) => r.IsDBNull(i) ? null : r.GetInt64(i) / by;
        int? Int(int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
        while (r.Read())
        {
            long utc = r.GetInt64(0);
            rows.Add(new LoggedAircraft
            {
                Utc = utc,
                Key = (uint)r.GetInt64(1),
                AddressType = (AdsbAddressType)r.GetInt32(2),
                Lat = Real(3, 1e5),
                Lon = Real(4, 1e5),
                PositionUtc = r.IsDBNull(5) ? null : utc - r.GetInt64(5),
                AltitudeFt = Int(6),
                GnssAltitudeFt = Int(7),
                GroundSpeedKt = Real(8, 10),
                TrackDeg = Real(9, 10),
                HeadingDeg = Real(10, 10),
                VerticalRateFpm = Int(11),
                Squawk = Int(12),
                Emergency = Int(13),
                OnGround = Int(14) is { } g ? g != 0 : null,
                Alert = r.GetInt32(15) != 0,
                HasAdsb = r.GetInt32(16) != 0,
                Links = (AdsbLinks)r.GetInt32(17),
                SignalDb = Real(18, 10) ?? double.NegativeInfinity,
                Messages = r.GetInt64(19),
                EstimatedRangeNm = Real(20, 10),
                Callsign = r.IsDBNull(21) ? null : r.GetString(21),
                Category = r.IsDBNull(22) ? null : r.GetString(22),
            });
        }
        return rows;
    }, new List<LoggedAircraft>());

    /// <summary>When the next aircraft after <paramref name="ms"/> was logged, or null.</summary>
    public long? NextAfter(long ms, bool simulated) => Reading(db =>
        Scalar(db, "SELECT MIN(utc) FROM samples WHERE sim=$sim AND utc>$utc", ("$sim", simulated ? 1 : 0), ("$utc", ms)), null);

    public bool HasAny(bool simulated) => Reading(db =>
        Scalar(db, "SELECT MIN(utc) FROM minutes WHERE sim=$sim", ("$sim", simulated ? 1 : 0)), null) != null;

    /// <summary>How busy each of <paramref name="slots"/> equal slots was. Slots shorter than a minute would leave gaps.</summary>
    public SkyWatchTimeline Timeline(long fromMs, long toMs, int slots, bool simulated)
    {
        slots = Math.Clamp(slots, 1, 2000);
        var counts = new int[slots];
        Array.Fill(counts, -1);
        double slot = Math.Max(1, (toMs - fromMs) / (double)slots);
        return Reading(db =>
        {
            var emergencies = new SortedSet<int>();
            // The minute under way at the start counts towards the first slot
            using (var command = Command(db, "SELECT utc, aircraft, emergencies FROM minutes WHERE sim=$sim AND utc>$from AND utc<$to", null,
                ("$sim", simulated ? 1 : 0), ("$from", fromMs - MinuteMs), ("$to", toMs)))
            using (var r = command.ExecuteReader())
            {
                while (r.Read())
                {
                    int i = Math.Clamp((int)((r.GetInt64(0) - fromMs) / slot), 0, slots - 1);
                    counts[i] = Math.Max(counts[i], r.GetInt32(1));
                    if (r.GetInt32(2) > 0) emergencies.Add(i);
                }
            }
            return new SkyWatchTimeline(Scalar(db, "SELECT MIN(utc) FROM minutes WHERE sim=$sim", ("$sim", simulated ? 1 : 0)), counts, emergencies.ToArray());
        }, new SkyWatchTimeline(null, counts, Array.Empty<int>()));
    }

    /// <summary>Bytes of the file in use.</summary>
    public long SizeBytes => Reading(db =>
        ((Scalar(db, "PRAGMA page_count") ?? 0) - (Scalar(db, "PRAGMA freelist_count") ?? 0)) * (Scalar(db, "PRAGMA page_size") ?? 0), 0L);

    private T Reading<T>(Func<SqliteConnection, T> read, T otherwise)
    {
        lock (_readGate)
        {
            if (_read == null || _disposed) return otherwise;
            try { return read(_read); }
            catch (SqliteException ex)
            {
                Failed(ex);
                return otherwise;
            }
        }
    }

    // ---- Keeping it in bounds ----

    /// <summary>Sets how long traffic is kept. Anything older goes at once, and the file shrinks. Can take seconds.</summary>
    public void SetRetention(int days, DateTime utcNow)
    {
        days = Math.Max(0, days);
        Maintain(() =>
        {
            SaveSetting("days", days);
            RetentionDays = days;
            if (Purge(Ms(utcNow))) Run(_write!, "VACUUM");
        });
    }

    /// <summary>Deletes everything logged, real and simulated. Can take seconds.</summary>
    public void Clear() => Maintain(() =>
    {
        Run(_write!, "DELETE FROM samples; DELETE FROM minutes; VACUUM;");
        _last.Clear();
    });

    private void Maintain(Action work)
    {
        lock (_writeGate)
        {
            if (_write == null || _disposed) return;
            try { work(); }
            catch (Exception ex) when (IsStorage(ex)) { Failed(ex); }
        }
    }

    /// <summary>Deletes what is past its time. True when there was any.</summary>
    private bool Purge(long now)
    {
        if (RetentionDays == 0) return false;
        int deleted = 0;
        try
        {
            foreach (var (sim, days) in new[] { (0, RetentionDays), (1, 1) })
                foreach (string table in new[] { "samples", "minutes" })
                    deleted += Run(_write!, $"DELETE FROM {table} WHERE sim=$sim AND utc<$before", null, ("$sim", sim), ("$before", now - days * DayMs));
        }
        catch (SqliteException ex) { Failed(ex); }
        return deleted > 0;
    }

    // ---- SQL ----

    public static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static SqliteCommand Command(SqliteConnection db, string sql, SqliteTransaction? transaction, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Run(SqliteConnection db, string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, sql, transaction, parameters);
        return command.ExecuteNonQuery();
    }

    private static long? Scalar(SqliteConnection db, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, sql, null, parameters);
        return command.ExecuteScalar() is long v ? v : null;
    }

    public void Dispose()
    {
        lock (_writeGate)
            lock (_readGate)
            {
                if (_disposed) return;
                _disposed = true;
                _read?.Dispose();
                _write?.Dispose();
            }
    }
}
