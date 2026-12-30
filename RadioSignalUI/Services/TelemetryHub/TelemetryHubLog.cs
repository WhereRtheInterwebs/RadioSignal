using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>One logged transmission.</summary>
public sealed record LoggedEvent
{
    public required Guid Id { get; init; }

    public required DateTime Utc { get; init; }

    public string? DeviceId { get; init; }

    /// <summary>The unknown sender it belongs to, when no device claims it.</summary>
    public string? SenderKey { get; init; }

    public string WatchId { get; init; } = "";

    public string Protocol { get; init; } = "";

    public string Bits { get; init; } = "";

    public int Copies { get; init; }

    public double DurationMs { get; init; }

    public double FrequencyMHz { get; init; }

    public double SignalDbfs { get; init; }

    public double SnrDb { get; init; }

    public string Radio { get; init; } = "";

    /// <summary>Why it was not passed on ("Sent by us", a conflict), or empty.</summary>
    public string Note { get; init; } = "";

    public IReadOnlyList<LoggedValue> Values { get; init; } = Array.Empty<LoggedValue>();
}

public sealed record LoggedValue(string Name, double? Number, string Text, string Unit, string Value);

/// <summary>An unknown sender in the inbox.</summary>
public sealed record InboxSender
{
    public required string Key { get; init; }

    public string Protocol { get; init; } = "";

    public string? Layout { get; init; }

    /// <summary>The fields it was grouped by; empty when that was the exact bits.</summary>
    public IReadOnlyDictionary<string, string> Identity { get; init; } = new Dictionary<string, string>();

    public string WatchId { get; init; } = "";

    public DateTime FirstUtc { get; init; }

    public DateTime LastUtc { get; init; }

    public long Events { get; init; }

    /// <summary>Its latest packet.</summary>
    public string Bits { get; init; } = "";

    public double FrequencyMHz { get; init; }

    public double SnrDb { get; init; }

    /// <summary>The user has looked at the inbox since it appeared.</summary>
    public bool Seen { get; init; }
}

/// <summary>A stretch of time in which a watch was, or was not, listening.</summary>
public sealed record CoveragePeriod(string WatchId, DateTime FromUtc, DateTime? ToUtc, bool Listening, string Reason);

/// <summary>Telemetry Hub's log, in SQLite. Safe to use from several threads.</summary>
public sealed class TelemetryHubLog : IDisposable
{
    private readonly object _gate = new();
    private readonly SqliteConnection _db;

    public TelemetryHubLog(string path)
    {
        if (path != ":memory:")
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Run("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
        Run("""
            CREATE TABLE IF NOT EXISTS events(
                id TEXT PRIMARY KEY, utc INTEGER NOT NULL, device TEXT, sender TEXT, watch TEXT NOT NULL, protocol TEXT NOT NULL,
                bits TEXT NOT NULL, copies INTEGER NOT NULL, duration REAL NOT NULL, mhz REAL NOT NULL, dbfs REAL NOT NULL,
                snr REAL NOT NULL, radio TEXT NOT NULL, note TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS events_utc ON events(utc);
            CREATE INDEX IF NOT EXISTS events_device ON events(device, utc);
            CREATE INDEX IF NOT EXISTS events_sender ON events(sender, utc);
            CREATE TABLE IF NOT EXISTS "values"(
                event TEXT NOT NULL REFERENCES events(id) ON DELETE CASCADE, place INTEGER NOT NULL, name TEXT NOT NULL,
                number REAL, text TEXT NOT NULL, unit TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(event, place)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS senders(
                key TEXT PRIMARY KEY, protocol TEXT NOT NULL, layout TEXT, identity TEXT NOT NULL, watch TEXT NOT NULL,
                first INTEGER NOT NULL, last INTEGER NOT NULL, count INTEGER NOT NULL, bits TEXT NOT NULL, mhz REAL NOT NULL,
                snr REAL NOT NULL, seen INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS coverage(
                id INTEGER PRIMARY KEY, watch TEXT NOT NULL, start INTEGER NOT NULL, stop INTEGER, listening INTEGER NOT NULL,
                reason TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS coverage_start ON coverage(watch, start);
            CREATE TABLE IF NOT EXISTS alive(id INTEGER PRIMARY KEY CHECK(id = 1), utc INTEGER NOT NULL);
            PRAGMA user_version = 1;
            """);
    }

    // ---- Events ----

    public void Add(LoggedEvent e)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            Run("""
                INSERT INTO events(id, utc, device, sender, watch, protocol, bits, copies, duration, mhz, dbfs, snr, radio, note)
                VALUES($id, $utc, $device, $sender, $watch, $protocol, $bits, $copies, $duration, $mhz, $dbfs, $snr, $radio, $note)
                """, transaction,
                ("$id", e.Id.ToString("N")), ("$utc", Ms(e.Utc)), ("$device", e.DeviceId), ("$sender", e.SenderKey), ("$watch", e.WatchId),
                ("$protocol", e.Protocol), ("$bits", e.Bits), ("$copies", e.Copies), ("$duration", e.DurationMs), ("$mhz", e.FrequencyMHz),
                ("$dbfs", e.SignalDbfs), ("$snr", e.SnrDb), ("$radio", e.Radio), ("$note", e.Note));
            WriteValues(e.Id.ToString("N"), e.Values, transaction);
            transaction.Commit();
        }
    }

    private void WriteValues(string id, IReadOnlyList<LoggedValue> values, SqliteTransaction transaction)
    {
        for (int i = 0; i < values.Count; i++)
        {
            var v = values[i];
            Run("INSERT INTO \"values\"(event, place, name, number, text, unit, value) VALUES($e, $p, $n, $number, $text, $unit, $value)", transaction,
                ("$e", id), ("$p", i), ("$n", v.Name), ("$number", v.Number), ("$text", v.Text), ("$unit", v.Unit), ("$value", v.Value));
        }
    }

    /// <summary>The transmission is over: its final copies, duration and strength.</summary>
    public void Finish(Guid id, int copies, double durationMs, double mhz, double dbfs, double snr)
    {
        lock (_gate)
            Run("UPDATE events SET copies=$copies, duration=$duration, mhz=$mhz, dbfs=$dbfs, snr=$snr WHERE id=$id", null,
                ("$id", id.ToString("N")), ("$copies", copies), ("$duration", durationMs), ("$mhz", mhz), ("$dbfs", dbfs), ("$snr", snr));
    }

    /// <summary>The newest events first.</summary>
    /// <param name="deviceId">Only this device's; null for every device's and the unknown senders'.</param>
    public IReadOnlyList<LoggedEvent> Events(string? deviceId = null, DateTime? fromUtc = null, DateTime? toUtc = null, int limit = 200,
        string? senderKey = null, bool devicesOnly = false)
    {
        lock (_gate)
        {
            var events = new List<LoggedEvent>();
            using (var command = Command("""
                SELECT id, utc, device, sender, watch, protocol, bits, copies, duration, mhz, dbfs, snr, radio, note FROM events
                WHERE ($device IS NULL OR device=$device) AND ($sender IS NULL OR sender=$sender) AND utc>=$from AND utc<$to
                    AND ($named=0 OR device IS NOT NULL)
                ORDER BY utc DESC LIMIT $limit
                """, null, ("$device", deviceId), ("$sender", senderKey), ("$from", fromUtc is { } f ? Ms(f) : 0L),
                ("$to", toUtc is { } t ? Ms(t) : long.MaxValue), ("$named", devicesOnly ? 1 : 0), ("$limit", limit)))
            using (var row = command.ExecuteReader())
            {
                while (row.Read())
                    events.Add(new LoggedEvent
                    {
                        Id = Guid.ParseExact(row.GetString(0), "N"),
                        Utc = Utc(row.GetInt64(1)),
                        DeviceId = row.IsDBNull(2) ? null : row.GetString(2),
                        SenderKey = row.IsDBNull(3) ? null : row.GetString(3),
                        WatchId = row.GetString(4),
                        Protocol = row.GetString(5),
                        Bits = row.GetString(6),
                        Copies = row.GetInt32(7),
                        DurationMs = row.GetDouble(8),
                        FrequencyMHz = row.GetDouble(9),
                        SignalDbfs = row.GetDouble(10),
                        SnrDb = row.GetDouble(11),
                        Radio = row.GetString(12),
                        Note = row.GetString(13),
                    });
            }
            using var values = Command("SELECT name, number, text, unit, value FROM \"values\" WHERE event=$id ORDER BY place", null, ("$id", ""));
            for (int i = 0; i < events.Count; i++)
            {
                values.Parameters["$id"].Value = events[i].Id.ToString("N");
                var list = new List<LoggedValue>();
                using var row = values.ExecuteReader();
                while (row.Read())
                    list.Add(new LoggedValue(row.GetString(0), row.IsDBNull(1) ? null : row.GetDouble(1), row.GetString(2), row.GetString(3), row.GetString(4)));
                events[i] = events[i] with { Values = list };
            }
            return events;
        }
    }

    /// <summary>How many packets there were in each of <paramref name="slots"/> equal slots of time, for each device and protocol.</summary>
    public IReadOnlyList<PacketCount> Counts(DateTime fromUtc, TimeSpan slot, int slots, string? deviceId = null)
    {
        lock (_gate)
        {
            // With one MAX, SQLite takes the other columns from the row that has it
            using var command = Command("""
                SELECT device, protocol, watch, (utc-$from)/$slot AS place, COUNT(*), MAX(utc) FROM events
                WHERE utc>=$from AND utc<$to AND ($device IS NULL OR device=$device)
                GROUP BY device, protocol, place
                """, null, ("$from", Ms(fromUtc)), ("$to", Ms(fromUtc + slots * slot)), ("$slot", (long)slot.TotalMilliseconds), ("$device", deviceId));
            using var row = command.ExecuteReader();
            var list = new List<PacketCount>();
            while (row.Read())
                list.Add(new PacketCount(row.IsDBNull(0) ? null : row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt32(3), row.GetInt32(4), Utc(row.GetInt64(5))));
            return list;
        }
    }

    /// <summary>In which of <paramref name="slots"/> equal slots of time an unknown sender was heard.</summary>
    public IReadOnlySet<int> SlotsOf(string senderKey, DateTime fromUtc, TimeSpan slot, int slots)
    {
        lock (_gate)
        {
            using var command = Command("SELECT DISTINCT (utc-$from)/$slot FROM events WHERE sender=$sender AND utc>=$from AND utc<$to", null,
                ("$sender", senderKey), ("$from", Ms(fromUtc)), ("$to", Ms(fromUtc + slots * slot)), ("$slot", (long)slot.TotalMilliseconds));
            using var row = command.ExecuteReader();
            var heard = new HashSet<int>();
            while (row.Read())
                heard.Add(row.GetInt32(0));
            return heard;
        }
    }

    /// <summary>When a device was heard, newest first (its own transmissions, not ones sent by us).</summary>
    public IReadOnlyList<DateTime> TimesOf(string deviceId, int limit)
    {
        lock (_gate)
        {
            using var command = Command("SELECT utc FROM events WHERE device=$d AND note='' ORDER BY utc DESC LIMIT $n", null, ("$d", deviceId), ("$n", limit));
            using var row = command.ExecuteReader();
            var times = new List<DateTime>();
            while (row.Read())
                times.Add(Utc(row.GetInt64(0)));
            return times;
        }
    }

    /// <summary>
    /// Reads a device's logged packets again: after its layout was corrected, or when a sender is named. An event whose
    /// packet <paramref name="read"/> refuses (null) is left as it is. Returns how many were rewritten.
    /// </summary>
    public int Recompute(string deviceId, Func<LoggedEvent, IReadOnlyList<LoggedValue>?> read)
    {
        lock (_gate)
        {
            int changed = 0;
            var events = Events(deviceId, limit: int.MaxValue);
            using var transaction = _db.BeginTransaction();
            foreach (var e in events)
            {
                if (read(e) is not { } values)
                    continue;
                Run("DELETE FROM \"values\" WHERE event=$id", transaction, ("$id", e.Id.ToString("N")));
                WriteValues(e.Id.ToString("N"), values, transaction);
                changed++;
            }
            transaction.Commit();
            return changed;
        }
    }

    /// <summary>Gives a device the logged packets of unknown senders that <paramref name="claims"/> accepts, and drops senders left with none.</summary>
    public int Claim(string deviceId, string protocol, Func<string, bool> claims)
    {
        lock (_gate)
        {
            var mine = new List<string>();
            using (var command = Command("SELECT DISTINCT bits FROM events WHERE device IS NULL AND protocol=$p", null, ("$p", protocol)))
            using (var row = command.ExecuteReader())
            {
                while (row.Read())
                {
                    if (claims(row.GetString(0)))
                        mine.Add(row.GetString(0));
                }
            }
            int changed = 0;
            using var transaction = _db.BeginTransaction();
            foreach (string bits in mine)
                changed += Run("UPDATE events SET device=$d, sender=NULL, note='' WHERE device IS NULL AND protocol=$p AND bits=$b", transaction,
                    ("$d", deviceId), ("$p", protocol), ("$b", bits));
            Run("DELETE FROM senders WHERE NOT EXISTS(SELECT 1 FROM events WHERE events.sender=senders.key)", transaction);
            transaction.Commit();
            return changed;
        }
    }

    public void DeleteDevice(string deviceId)
    {
        lock (_gate)
            Run("DELETE FROM events WHERE device=$d", null, ("$d", deviceId));
    }

    // ---- Inbox ----

    public IReadOnlyList<InboxSender> Senders()
    {
        lock (_gate)
        {
            using var command = Command("SELECT key, protocol, layout, identity, watch, first, last, count, bits, mhz, snr, seen FROM senders ORDER BY last DESC", null);
            using var row = command.ExecuteReader();
            var list = new List<InboxSender>();
            while (row.Read())
                list.Add(new InboxSender
                {
                    Key = row.GetString(0),
                    Protocol = row.GetString(1),
                    Layout = row.IsDBNull(2) ? null : row.GetString(2),
                    Identity = JsonSerializer.Deserialize<Dictionary<string, string>>(row.GetString(3)) ?? new(),
                    WatchId = row.GetString(4),
                    FirstUtc = Utc(row.GetInt64(5)),
                    LastUtc = Utc(row.GetInt64(6)),
                    Events = row.GetInt64(7),
                    Bits = row.GetString(8),
                    FrequencyMHz = row.GetDouble(9),
                    SnrDb = row.GetDouble(10),
                    Seen = row.GetInt64(11) != 0,
                });
            return list;
        }
    }

    /// <summary>Notes a packet of an unknown sender. True when the sender is new.</summary>
    public bool Heard(SenderGuess sender, LoggedEvent e)
    {
        lock (_gate)
        {
            int known = Run("UPDATE senders SET last=$last, count=count+1, bits=$bits, mhz=$mhz, snr=$snr WHERE key=$key", null,
                ("$key", sender.Key), ("$last", Ms(e.Utc)), ("$bits", e.Bits), ("$mhz", e.FrequencyMHz), ("$snr", e.SnrDb));
            if (known > 0)
                return false;
            Run("""
                INSERT INTO senders(key, protocol, layout, identity, watch, first, last, count, bits, mhz, snr, seen)
                VALUES($key, $protocol, $layout, $identity, $watch, $last, $last, 1, $bits, $mhz, $snr, 0)
                """, null, ("$key", sender.Key), ("$protocol", e.Protocol), ("$layout", sender.Layout),
                ("$identity", JsonSerializer.Serialize(sender.Identity)), ("$watch", e.WatchId), ("$last", Ms(e.Utc)), ("$bits", e.Bits),
                ("$mhz", e.FrequencyMHz), ("$snr", e.SnrDb));
            return true;
        }
    }

    public void MarkSeen()
    {
        lock (_gate)
            Run("UPDATE senders SET seen=1 WHERE seen=0", null);
    }

    /// <summary>Removes unknown senders and their logged packets.</summary>
    public void DeleteSenders(IEnumerable<string> keys)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            foreach (string key in keys)
            {
                Run("DELETE FROM events WHERE sender=$k", transaction, ("$k", key));
                Run("DELETE FROM senders WHERE key=$k", transaction, ("$k", key));
            }
            transaction.Commit();
        }
    }

    /// <summary>Takes a sender out of the inbox. Its logged packets stay.</summary>
    public void RemoveSender(string key)
    {
        lock (_gate)
            Run("DELETE FROM senders WHERE key=$k", null, ("$k", key));
    }

    /// <summary>Removes one exact packet of unknown senders, and senders left with none.</summary>
    public void DeleteUnknownPacket(string protocol, string bits)
    {
        lock (_gate)
        {
            Run("DELETE FROM events WHERE device IS NULL AND protocol=$p AND bits=$b", null, ("$p", protocol), ("$b", bits));
            Run("DELETE FROM senders WHERE NOT EXISTS(SELECT 1 FROM events WHERE events.sender=senders.key)", null);
        }
    }

    // ---- Coverage ----

    /// <summary>A watch started or stopped listening, or stopped for another reason. Nothing is written when nothing changed.</summary>
    public void SetCoverage(string watchId, DateTime utc, bool listening, string reason)
    {
        lock (_gate)
        {
            using (var command = Command("SELECT listening, reason FROM coverage WHERE watch=$w AND stop IS NULL ORDER BY id DESC LIMIT 1", null, ("$w", watchId)))
            using (var row = command.ExecuteReader())
            {
                if (row.Read() && row.GetInt64(0) != 0 == listening && row.GetString(1) == reason)
                    return;
            }
            Run("UPDATE coverage SET stop=$t WHERE watch=$w AND stop IS NULL", null, ("$w", watchId), ("$t", Ms(utc)));
            Run("INSERT INTO coverage(watch, start, stop, listening, reason) VALUES($w, $t, NULL, $l, $r)", null,
                ("$w", watchId), ("$t", Ms(utc)), ("$l", listening ? 1 : 0), ("$r", reason));
        }
    }

    /// <summary>Noted every minute, so that after a crash the log knows when listening ended.</summary>
    public void NoteAlive(DateTime utc)
    {
        lock (_gate)
            Run("INSERT INTO alive(id, utc) VALUES(1, $t) ON CONFLICT(id) DO UPDATE SET utc=$t", null, ("$t", Ms(utc)));
    }

    /// <summary>
    /// The app starts: whatever was still listening when it last ran stopped then, and it has been closed since. Watches
    /// that were stopped by hand stay stopped.
    /// </summary>
    public void CloseAfterRestart(string reason)
    {
        lock (_gate)
        {
            var open = new List<string>();
            using (var command = Command("SELECT watch FROM coverage WHERE stop IS NULL AND listening=1", null))
            using (var row = command.ExecuteReader())
            {
                while (row.Read())
                    open.Add(row.GetString(0));
            }
            using var last = Command("SELECT utc FROM alive WHERE id=1", null);
            if (last.ExecuteScalar() is not long alive)
                return;
            foreach (string watch in open)
            {
                // It was listening for at least as long as it logged: the time noted is up to a minute old
                using var heard = Command("SELECT MAX(utc) FROM events WHERE watch=$w", null, ("$w", watch));
                long until = Math.Max(alive, heard.ExecuteScalar() is long utc ? utc : 0);
                Run("UPDATE coverage SET stop=MAX(start, $t) WHERE watch=$w AND stop IS NULL", null, ("$w", watch), ("$t", until));
                Run("INSERT INTO coverage(watch, start, stop, listening, reason) VALUES($w, $t, NULL, 0, $r)", null, ("$w", watch), ("$t", until), ("$r", reason));
            }
        }
    }

    /// <summary>Periods that touch the time asked for, newest first.</summary>
    public IReadOnlyList<CoveragePeriod> Coverage(DateTime fromUtc, DateTime toUtc, string? watchId = null, bool gapsOnly = false)
    {
        lock (_gate)
        {
            using var command = Command("""
                SELECT watch, start, stop, listening, reason FROM coverage
                WHERE start<$to AND (stop IS NULL OR stop>$from) AND ($w IS NULL OR watch=$w) AND ($gaps=0 OR listening=0)
                ORDER BY start DESC, id DESC
                """, null, ("$from", Ms(fromUtc)), ("$to", Ms(toUtc)), ("$w", watchId), ("$gaps", gapsOnly ? 1 : 0));
            using var row = command.ExecuteReader();
            var list = new List<CoveragePeriod>();
            while (row.Read())
                list.Add(new CoveragePeriod(row.GetString(0), Utc(row.GetInt64(1)), row.IsDBNull(2) ? null : Utc(row.GetInt64(2)),
                    row.GetInt64(3) != 0, row.GetString(4)));
            return list;
        }
    }

    // ---- Upkeep ----

    /// <summary>Drops what is older than the user wants to keep. Returns the unknown senders that went.</summary>
    public IReadOnlyList<string> Prune(DateTime devicesBeforeUtc, DateTime inboxBeforeUtc)
    {
        lock (_gate)
        {
            Run("DELETE FROM events WHERE (device IS NOT NULL AND utc<$d) OR (device IS NULL AND utc<$i)", null,
                ("$d", Ms(devicesBeforeUtc)), ("$i", Ms(inboxBeforeUtc)));
            var gone = new List<string>();
            using (var command = Command("SELECT key FROM senders WHERE last<$i", null, ("$i", Ms(inboxBeforeUtc))))
            using (var row = command.ExecuteReader())
            {
                while (row.Read())
                    gone.Add(row.GetString(0));
            }
            Run("DELETE FROM senders WHERE last<$i", null, ("$i", Ms(inboxBeforeUtc)));
            Run("DELETE FROM coverage WHERE stop IS NOT NULL AND stop<$d", null, ("$d", Ms(devicesBeforeUtc)));
            return gone;
        }
    }

    private static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static DateTime Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    private int Run(string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, transaction, parameters);
        return command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, SqliteTransaction? transaction, params (string Name, object? Value)[] parameters)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public void Dispose()
    {
        lock (_gate)
            _db.Dispose();
    }

    // ---- Export ----

    /// <summary>Events as CSV: one column per field name, times in UTC.</summary>
    public static string ToCsv(IReadOnlyList<LoggedEvent> events, Func<string, string> deviceName)
    {
        var fields = events.SelectMany(e => e.Values.Select(v => v.Unit.Length > 0 ? $"{v.Name} ({v.Unit})" : v.Name)).Distinct().ToList();
        var csv = new System.Text.StringBuilder();
        csv.AppendJoin(',', new[] { "Time (UTC)", "Device", "Protocol" }.Concat(fields)
            .Concat(new[] { "Copies", "Duration (ms)", "Frequency (MHz)", "Signal (dBFS)", "SNR (dB)", "Radio", "Note", "Bits" }).Select(Cell)).Append("\r\n");
        foreach (var e in events)
        {
            var values = e.Values.GroupBy(v => v.Unit.Length > 0 ? $"{v.Name} ({v.Unit})" : v.Name).ToDictionary(g => g.Key, g => g.First().Value);
            csv.AppendJoin(',', new[] { e.Utc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), e.DeviceId is { } id ? deviceName(id) : "Unknown", e.Protocol }
                .Concat(fields.Select(f => values.GetValueOrDefault(f, "")))
                .Concat(new[]
                {
                    Number(e.Copies), Number(e.DurationMs), Number(e.FrequencyMHz), Number(e.SignalDbfs), Number(e.SnrDb), e.Radio, e.Note,
                    "b" + e.Bits, // a letter first, or a spreadsheet rounds the bits as a number
                }).Select(Cell)).Append("\r\n");
        }
        return csv.ToString();
    }

    private static string Number(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Cell(string text)
    {
        // A name that starts a formula would run when the file is opened in a spreadsheet
        if (text.Length > 0 && (text[0] is '=' or '@' or '\t' || (text[0] is '+' or '-' && !double.TryParse(text, CultureInfo.InvariantCulture, out _))))
            text = "'" + text;
        return text.AsSpan().IndexOfAny("\",\r\n") >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }
}
