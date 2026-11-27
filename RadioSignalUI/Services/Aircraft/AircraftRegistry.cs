using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using RadioSignal.Adsb;

using RadioSignalUI.Services.FrequencyInfo;

namespace RadioSignalUI.Services.Aircraft;

/// <summary>What is known about one transponder address, merged from every registry on this computer.</summary>
public sealed record AircraftRecord
{
    public required uint Address { get; init; }
    public string? Registration { get; init; }
    /// <summary>The ICAO type designator ("B738", "C172"), from BaseStation.</summary>
    public string? IcaoType { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? Owner { get; init; }
    /// <summary>The operator's ICAO code ("SWA", "UAL"), from BaseStation.</summary>
    public string? Operator { get; init; }
    /// <summary>The owner's city and state (FAA).</summary>
    public string? Place { get; init; }
    public string? Country { get; init; }
    public string? Year { get; init; }
    /// <summary>Fixed wing single engine, rotorcraft, balloon… (FAA).</summary>
    public string? Kind { get; init; }
    /// <summary>"FAA", "BaseStation", or empty when nothing but the address is known.</summary>
    public IReadOnlyList<string> Sources { get; init; } = Array.Empty<string>();
    /// <summary>The registration was worked out from a US address (the FAA's N-number rule), not read from a file.</summary>
    public bool RegistrationComputed { get; init; }

    public string Hex => Address.ToString("X6", CultureInfo.InvariantCulture);

    /// <summary>"Boeing 737-8H4 (B738)", or whatever part of it is known.</summary>
    public string? AircraftText
    {
        get
        {
            string mm = string.Join(' ', new[] { Manufacturer, Model }.Where(s => !string.IsNullOrEmpty(s)));
            if (IcaoType is { Length: > 0 } t)
                return mm.Length > 0 ? $"{mm} ({t})" : t;
            return mm.Length > 0 ? mm : null;
        }
    }
}

/// <summary>
/// Who an aircraft is, from its 24-bit transponder address: the FAA's releasable aircraft registry (every
/// US-registered aircraft, with owner, make and model; a ~60 MB zip refreshed daily) and a BaseStation.sqb
/// (the SQLite aircraft database Kinetic SBS, Virtual Radar Server and community lists share; worldwide, with
/// ICAO type codes and operators). Both are imported into one local SQLite table so Sky Watch can look up a busy
/// sky in a single query. With neither, US addresses still get their N-number, which follows from the address.
/// </summary>
public sealed class AircraftRegistry
{
    public const string Faa = "faa";
    public const string BaseStation = "basestation";
    public const string OpenSky = "opensky";
    /// <summary>The public bucket OpenSky publishes its aircraft database in (aircraft-database-complete-YYYY-MM.csv).</summary>
    public const string OpenSkyBucket = "https://s3.opensky-network.org/data-samples";
    public const string OpenSkyPage = "https://opensky-network.org";
    public const string FaaUrl = "https://registry.faa.gov/database/ReleasableAircraft.zip";
    public const string FaaPage = "https://www.faa.gov/licenses_certificates/aircraft_certification/aircraft_registry/releasable_aircraft_download";

    private readonly string _dir;
    private readonly HttpClient _http;
    private readonly string _connectionString;
    private readonly ConcurrentDictionary<uint, AircraftRecord> _cache = new();
    private readonly ConcurrentDictionary<string, Job> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, SourceStatus> _status = new(StringComparer.OrdinalIgnoreCase);
    private int _version;

    /// <summary>What has been imported from one registry.</summary>
    public sealed record SourceStatus(string Source, int Rows, DateTimeOffset? FileDate, DateTimeOffset ImportedUtc, string FileName);

    /// <summary>A download or import running (or just finished) for one registry.</summary>
    public sealed class Job
    {
        public string Message { get; internal set; } = "";
        public bool Running { get; internal set; } = true;
        public string? Error { get; internal set; }
    }

    public AircraftRegistry(string directory, HttpClient http)
    {
        _dir = directory;
        _http = http;
        Directory.CreateDirectory(_dir);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "aircraft.db"), Pooling = true }.ToString();
        using var db = Open();
        Exec(db, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS registry (
                source TEXT PRIMARY KEY, rows INTEGER, file_date TEXT, imported_utc TEXT, file_name TEXT);
            CREATE TABLE IF NOT EXISTS aircraft (
                icao INTEGER NOT NULL, source TEXT NOT NULL,
                reg TEXT, icao_type TEXT, mfr TEXT, model TEXT, owner TEXT, operator TEXT,
                place TEXT, country TEXT, year TEXT, kind TEXT,
                PRIMARY KEY (icao, source)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_aircraft_reg ON aircraft(reg);
            """);
        LoadStatus();
    }

    /// <summary>Raised when an import starts, reports progress or finishes, or a registry is removed.</summary>
    public event Action? Changed;

    /// <summary>Goes up whenever the data changes, so a page can drop what it looked up before.</summary>
    public int Version => _version;

    public SourceStatus? Status(string source) => _status.TryGetValue(source, out var s) ? s : null;

    public Job? JobFor(string source) => _jobs.TryGetValue(source, out var j) ? j : null;

    public bool Running => _jobs.Values.Any(j => j.Running);

    // ---- lookups ----------------------------------------------------------------------------------------------

    /// <summary>What is known about an address. Never null: at worst the address alone (or its US N-number).</summary>
    public AircraftRecord Lookup(uint address) => Lookup(new[] { address })[address & 0xFFFFFF];

    /// <summary>Many addresses in one query; the result has an entry for every one asked for (masked to 24 bits).</summary>
    public IReadOnlyDictionary<uint, AircraftRecord> Lookup(IEnumerable<uint> addresses)
    {
        var result = new Dictionary<uint, AircraftRecord>();
        var missing = new List<uint>();
        foreach (uint raw in addresses)
        {
            uint a = raw & 0xFFFFFF;
            if (result.ContainsKey(a)) continue;
            if (_cache.TryGetValue(a, out var hit)) result[a] = hit;
            else { result[a] = null!; missing.Add(a); }
        }
        if (missing.Count == 0) return result;

        var rows = new Dictionary<uint, List<Row>>();
        if (_status.Count > 0)
        {
            using var db = Open();
            for (int i = 0; i < missing.Count; i += 500)
            {
                var chunk = missing.Skip(i).Take(500).ToList();
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"SELECT {RowColumns} FROM aircraft WHERE icao IN ({string.Join(',', chunk)})";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var row = ReadRow(r);
                    if (!rows.TryGetValue(row.Icao, out var list)) rows[row.Icao] = list = new();
                    list.Add(row);
                }
            }
        }
        foreach (uint a in missing)
        {
            var rec = Merge(a, rows.TryGetValue(a, out var list) ? list : null);
            _cache[a] = rec;
            result[a] = rec;
        }
        return result;
    }

    /// <summary>
    /// Aircraft by registration ("N12345", "G-EUPT", a prefix of three characters or more), transponder address in
    /// hex ("A1B2C3"), or owner name (four letters or more). Best matches first.
    /// </summary>
    public IReadOnlyList<AircraftRecord> Search(string text, int limit = 25)
    {
        string q = text.Trim().ToUpperInvariant();
        if (q.Length < 2) return Array.Empty<AircraftRecord>();
        var found = new List<uint>();
        void Add(uint a) { if (!found.Contains(a)) found.Add(a); }

        if (q.Length == 6 && uint.TryParse(q, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hex))
            Add(hex);
        // A US registration needs no data: the address follows from it
        if (q.StartsWith('N') && UsRegistration.ToAddress(q) is uint us)
            Add(us);
        if (_status.Count > 0)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            // A registration is matched with or without its dash ("GEUPT" finds G-EUPT)
            cmd.CommandText = """
                SELECT icao FROM (
                    SELECT icao, 0 AS rank FROM aircraft WHERE reg = $q OR replace(reg, '-', '') = $q
                    UNION ALL SELECT icao, 1 FROM aircraft WHERE length($q) >= 3 AND reg LIKE $prefix ESCAPE '\'
                    UNION ALL SELECT icao, 2 FROM aircraft WHERE length($q) >= 4 AND owner LIKE $contains ESCAPE '\')
                GROUP BY icao ORDER BY min(rank) LIMIT $limit
                """;
            string like = q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            cmd.Parameters.AddWithValue("$q", q);
            cmd.Parameters.AddWithValue("$prefix", like + "%");
            cmd.Parameters.AddWithValue("$contains", "%" + like + "%");
            cmd.Parameters.AddWithValue("$limit", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read()) Add((uint)r.GetInt64(0));
        }
        var records = Lookup(found);
        return found.Take(limit).Select(a => records[a])
            // An address with nothing behind it is only worth showing when it was asked for exactly
            .Where(rec => rec.Sources.Count > 0 || rec.RegistrationComputed || found.Count == 1)
            .ToList();
    }

    // ---- imports ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Downloads the FAA registry (only when the FAA has a newer one than the last import) and imports it. The FAA
    /// sometimes refuses programs; then download the zip in a browser and use <see cref="ImportFaaZipAsync"/>.
    /// </summary>
    public Task DownloadFaaAsync() => RunJob(Faa, async job =>
    {
        string part = Path.Combine(_dir, "ReleasableAircraft.zip.part");
        using var request = new HttpRequestMessage(HttpMethod.Get, FaaUrl);
        if (Status(Faa)?.FileDate is DateTimeOffset have)
            request.Headers.IfModifiedSince = have;
        Report(job, "Contacting the FAA…");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            job.Message = "Already the latest registry";
            return;
        }
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is "text/html")
            throw new InvalidOperationException(
                $"The FAA didn't send the file ({(int)response.StatusCode} {response.ReasonPhrase}). Its server often refuses programs: " +
                "download ReleasableAircraft.zip in your browser and import it here instead.");
        await SaveAsync(response, part, job);
        try { ImportFaa(job, part, response.Content.Headers.LastModified, "ReleasableAircraft.zip"); }
        finally { TryDelete(part); }
    });

    private async Task SaveAsync(HttpResponseMessage response, string path, Job job)
    {
        long? total = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync();
        await using var target = File.Create(path);
        var buffer = new byte[1 << 16];
        long done = 0, last = 0;
        int read;
        while ((read = await source.ReadAsync(buffer)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read));
            done += read;
            if (done - last > 2_000_000)
            {
                last = done;
                Report(job, total is long t ? $"Downloading… {done / 1e6:F0} of {t / 1e6:F0} MB" : $"Downloading… {done / 1e6:F0} MB");
            }
        }
    }

    // ---- OpenSky ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Finds OpenSky's newest aircraft database in its public bucket and, unless it is the one already imported,
    /// downloads (~110 MB) and imports it. OpenSky publishes one every few months.
    /// </summary>
    public Task DownloadOpenSkyAsync() => RunJob(OpenSky, async job =>
    {
        Report(job, "Asking OpenSky for its latest file…");
        var (key, modified) = await LatestOpenSkyFileAsync();
        string name = key[(key.LastIndexOf('/') + 1)..];
        if (string.Equals(Status(OpenSky)?.FileName, name, StringComparison.OrdinalIgnoreCase))
        {
            job.Message = "Already the latest file";
            return;
        }
        string part = UploadPath(OpenSky);
        try
        {
            using (var response = await _http.GetAsync($"{OpenSkyBucket}/{key}", HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                await SaveAsync(response, part, job);
            }
            ImportOpenSkyFile(job, part, name, modified);
        }
        finally { TryDelete(part); }
    });

    /// <summary>Imports an OpenSky aircraft database CSV (or a zip holding one) already on disk.</summary>
    public Task ImportOpenSkyAsync(string path, string fileName, DateTimeOffset? fileDate, bool deleteAfter) => RunJob(OpenSky, job =>
    {
        try { ImportOpenSkyFile(job, path, fileName, fileDate); }
        finally { if (deleteAfter) TryDelete(path); }
        return Task.CompletedTask;
    });

    private void ImportOpenSkyFile(Job job, string path, string fileName, DateTimeOffset? fileDate)
    {
        Report(job, "Reading the OpenSky database…");
        List<Row> rows;
        using (var stream = OpenMaybeZipped(path))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            rows = ParseOpenSky(reader).ToList();
        Store(job, OpenSky, rows, fileDate, fileName);
    }

    /// <summary>The file itself, or the biggest .csv inside it when it is a zip.</summary>
    private static Stream OpenMaybeZipped(string path)
    {
        var file = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[2];
        int n = file.Read(magic);
        file.Position = 0;
        if (n < 2 || magic[0] != (byte)'P' || magic[1] != (byte)'K')
            return file;
        var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var entry = zip.Entries.Where(e => e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)).MaxBy(e => e.Length)
            ?? throw new InvalidDataException("The zip holds no .csv file.");
        return new ZipEntryStream(zip, entry.Open());
    }

    /// <summary>Keeps the zip open while its entry is read, and closes both together.</summary>
    private sealed class ZipEntryStream(ZipArchive zip, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); zip.Dispose(); }
            base.Dispose(disposing);
        }
    }

    /// <summary>The newest aircraft-database-complete-YYYY-MM.csv in OpenSky's bucket, from its S3 listing.</summary>
    private async Task<(string Key, DateTimeOffset? Modified)> LatestOpenSkyFileAsync()
    {
        string xml = await _http.GetStringAsync($"{OpenSkyBucket}?list-type=2&prefix=metadata/aircraft-database-complete-");
        return LatestOpenSkyKey(xml) ?? throw new InvalidOperationException("OpenSky's listing has no aircraft database file.");
    }

    /// <summary>Picks the newest database from an S3 ListObjectsV2 answer (the names sort by date).</summary>
    public static (string Key, DateTimeOffset? Modified)? LatestOpenSkyKey(string listingXml)
    {
        var doc = System.Xml.Linq.XDocument.Parse(listingXml);
        return doc.Descendants().Where(e => e.Name.LocalName == "Contents")
            .Select(c => (Key: c.Elements().FirstOrDefault(e => e.Name.LocalName == "Key")?.Value ?? "",
                Modified: DateTimeOffset.TryParse(c.Elements().FirstOrDefault(e => e.Name.LocalName == "LastModified")?.Value,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var m) ? m : (DateTimeOffset?)null))
            .Where(x => Regex.IsMatch(x.Key, @"aircraft-database-complete-\d{4}-\d{2}\.csv$"))
            .OrderByDescending(x => x.Key, StringComparer.Ordinal)
            .Select(x => ((string, DateTimeOffset?)?)(x.Key, x.Modified))
            .FirstOrDefault();
    }

    // ---- BaseStation source -----------------------------------------------------------------------------------

    private string OriginFile => Path.Combine(_dir, "basestation-source.txt");

    /// <summary>
    /// Where <see cref="UpdateBaseStationAsync"/> reads BaseStation from: a path on this computer (Kinetic's or
    /// Virtual Radar Server's own copy, which they keep current) or an http(s) URL of a .sqb, .sqb.gz or zip. Null
    /// when none is set; a file picked in the browser can't be updated, because the browser hides where it came from.
    /// </summary>
    public string? BaseStationOrigin
    {
        get
        {
            try { return File.Exists(OriginFile) && File.ReadAllText(OriginFile).Trim() is { Length: > 0 } s ? s : null; }
            catch (IOException) { return null; }
        }
    }

    public void SetBaseStationOrigin(string? origin)
    {
        string o = (origin ?? "").Trim().Trim('"');
        if (o.Length == 0) TryDelete(OriginFile);
        else File.WriteAllText(OriginFile, o);
        Changed?.Invoke();
    }

    public static bool IsUrl(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// Imports BaseStation again from <see cref="BaseStationOrigin"/> if it changed since the last import: for a
    /// path, its modified time; for a URL, a conditional request, so an unchanged file costs one small 304.
    /// </summary>
    public Task UpdateBaseStationAsync(bool allowOnline) => RunJob(BaseStation, async job =>
    {
        string origin = BaseStationOrigin ?? throw new InvalidOperationException("Set a path or URL to update from first.");
        var have = Status(BaseStation);
        bool sameSource = have != null && string.Equals(have.FileName, origin, StringComparison.OrdinalIgnoreCase);
        string part = UploadPath(BaseStation);
        DateTimeOffset? fileDate;
        try
        {
            if (IsUrl(origin))
            {
                if (!allowOnline)
                    throw new InvalidOperationException("Online access is off in the settings.");
                using var request = new HttpRequestMessage(HttpMethod.Get, origin);
                if (sameSource && have!.FileDate is DateTimeOffset since)
                    request.Headers.IfModifiedSince = since;
                Report(job, "Contacting the server…");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    job.Message = "Already the latest file";
                    return;
                }
                response.EnsureSuccessStatusCode();
                await SaveAsync(response, part, job);
                fileDate = response.Content.Headers.LastModified;
            }
            else
            {
                if (!File.Exists(origin))
                    throw new FileNotFoundException($"There's no file at {origin}.");
                fileDate = new DateTimeOffset(File.GetLastWriteTimeUtc(origin), TimeSpan.Zero);
                if (sameSource && have!.FileDate is DateTimeOffset was && Math.Abs((was - fileDate.Value).TotalSeconds) < 2)
                {
                    job.Message = "Already the latest file";
                    return;
                }
                Report(job, "Copying the BaseStation database…");
                // Kinetic or VRS may have it open: copy without locking them out, then read the copy
                await using (var source = new FileStream(origin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                await using (var target = File.Create(part))
                    await source.CopyToAsync(target);
            }
            ImportBaseStationFile(job, part, origin, fileDate);
        }
        finally
        {
            TryDelete(part);
        }
    });

    /// <summary>Imports an FAA ReleasableAircraft.zip already on disk (e.g. downloaded in a browser).</summary>
    public Task ImportFaaZipAsync(string zipPath, string fileName, DateTimeOffset? fileDate, bool deleteAfter) => RunJob(Faa, job =>
    {
        try { ImportFaa(job, zipPath, fileDate, fileName); }
        finally { if (deleteAfter) TryDelete(zipPath); }
        return Task.CompletedTask;
    });

    /// <summary>Imports the Aircraft table of a BaseStation.sqb (read only; the file itself isn't changed or kept).</summary>
    public Task ImportBaseStationAsync(string sqbPath, string fileName, DateTimeOffset? fileDate, bool deleteAfter) => RunJob(BaseStation, job =>
    {
        try { ImportBaseStationFile(job, sqbPath, fileName, fileDate); }
        finally { if (deleteAfter) TryDelete(sqbPath); }
        return Task.CompletedTask;
    });

    /// <summary>Imports a .sqb, or one packed as .gz or in a zip (community copies often are).</summary>
    private void ImportBaseStationFile(Job job, string path, string fileName, DateTimeOffset? fileDate)
    {
        string? unpacked = null;
        try
        {
            unpacked = Unpack(path, job);
            Report(job, "Reading the BaseStation database…");
            var rows = ReadBaseStation(unpacked ?? path).ToList();
            Store(job, BaseStation, rows, fileDate, fileName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (unpacked != null) TryDelete(unpacked);
        }
    }

    /// <summary>The path of the database unpacked from a .gz or zip, or null when the file is the database itself.</summary>
    private string? Unpack(string path, Job job)
    {
        var magic = new byte[4];
        using (var f = File.OpenRead(path))
            f.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        bool gz = magic[0] == 0x1F && magic[1] == 0x8B;
        bool zip = magic[0] == (byte)'P' && magic[1] == (byte)'K';
        if (!gz && !zip) return null;
        Report(job, "Unpacking…");
        string target = UploadPath(BaseStation) + ".sqb";
        if (gz)
        {
            using var source = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var output = File.Create(target);
            source.CopyTo(output);
        }
        else
        {
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.Entries.Where(e => e.Length > 0)
                .OrderByDescending(e => e.Name.EndsWith(".sqb", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(e => e.Length)
                .FirstOrDefault() ?? throw new InvalidDataException("The zip is empty.");
            entry.ExtractToFile(target, overwrite: true);
        }
        return target;
    }

    /// <summary>A place in this registry's folder to stage an upload before importing it.</summary>
    public string UploadPath(string source) => Path.Combine(_dir, $"upload-{source}-{Guid.NewGuid():N}.part");

    public void Remove(string source)
    {
        using (var db = Open())
        using (var tx = db.BeginTransaction())
        {
            foreach (string sql in new[] { "DELETE FROM aircraft WHERE source = $s", "DELETE FROM registry WHERE source = $s" })
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$s", source);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        _jobs.TryRemove(source, out _);
        DataChanged();
    }

    private Task RunJob(string source, Func<Job, Task> work)
    {
        if (_jobs.TryGetValue(source, out var running) && running.Running)
            return Task.CompletedTask;
        var job = new Job { Message = "Starting…" };
        _jobs[source] = job;
        Changed?.Invoke();
        return Task.Run(async () =>
        {
            try { await work(job); }
            catch (Exception ex)
            {
                job.Error = ex is SqliteException or InvalidDataException ? $"Not a file this can read: {ex.Message}" : ex.Message;
                job.Message = "Failed";
                Console.WriteLine($"[AircraftRegistry] {source}: {ex}");
            }
            finally
            {
                job.Running = false;
                DataChanged();
            }
        });
    }

    private void Report(Job job, string message)
    {
        job.Message = message;
        Changed?.Invoke();
    }

    private void ImportFaa(Job job, string zipPath, DateTimeOffset? fileDate, string fileName)
    {
        Report(job, "Reading the FAA registry…");
        using var zip = ZipFile.OpenRead(zipPath);
        ZipArchiveEntry Entry(string name) => zip.Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"{name} is missing: this isn't the FAA's ReleasableAircraft.zip.");
        var models = new Dictionary<string, (string Mfr, string Model)>(StringComparer.OrdinalIgnoreCase);
        using (var reader = new StreamReader(Entry("ACFTREF.txt").Open(), Encoding.Latin1))
            foreach (var m in ParseAcftRef(reader))
                models[m.Code] = (m.Mfr, m.Model);
        List<Row> rows;
        using (var reader = new StreamReader(Entry("MASTER.txt").Open(), Encoding.Latin1))
            rows = ParseMaster(reader, models).ToList();
        // The zip's newest entry is when the FAA built it, if the server didn't say
        fileDate ??= zip.Entries.Count > 0 ? zip.Entries.Max(e => e.LastWriteTime) : null;
        Store(job, Faa, rows, fileDate, fileName);
    }

    private void Store(Job job, string source, IReadOnlyCollection<Row> rows, DateTimeOffset? fileDate, string fileName)
    {
        if (rows.Count == 0)
            throw new InvalidDataException("It holds no aircraft with a transponder address.");
        Report(job, $"Saving {rows.Count:N0} aircraft…");
        using var db = Open();
        using var tx = db.BeginTransaction();
        using (var del = db.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM aircraft WHERE source = $s";
            del.Parameters.AddWithValue("$s", source);
            del.ExecuteNonQuery();
        }
        using (var ins = db.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO aircraft (icao, source, reg, icao_type, mfr, model, owner, operator, place, country, year, kind)
                VALUES ($icao, $source, $reg, $type, $mfr, $model, $owner, $op, $place, $country, $year, $kind)
                """;
            var names = new[] { "$icao", "$source", "$reg", "$type", "$mfr", "$model", "$owner", "$op", "$place", "$country", "$year", "$kind" };
            var p = names.Select(n => ins.Parameters.Add(new SqliteParameter { ParameterName = n })).ToArray();
            ins.Prepare();
            foreach (var r in rows)
            {
                object V(string? s) => string.IsNullOrEmpty(s) ? DBNull.Value : s;
                p[0].Value = (long)r.Icao; p[1].Value = source; p[2].Value = V(r.Reg); p[3].Value = V(r.IcaoType);
                p[4].Value = V(r.Mfr); p[5].Value = V(r.Model); p[6].Value = V(r.Owner); p[7].Value = V(r.Operator);
                p[8].Value = V(r.Place); p[9].Value = V(r.Country); p[10].Value = V(r.Year); p[11].Value = V(r.Kind);
                ins.ExecuteNonQuery();
            }
        }
        using (var up = db.CreateCommand())
        {
            up.Transaction = tx;
            up.CommandText = "INSERT OR REPLACE INTO registry (source, rows, file_date, imported_utc, file_name) VALUES ($s, $n, $d, $i, $f)";
            up.Parameters.AddWithValue("$s", source);
            up.Parameters.AddWithValue("$n", rows.Count);
            up.Parameters.AddWithValue("$d", fileDate is DateTimeOffset d ? d.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            up.Parameters.AddWithValue("$i", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            up.Parameters.AddWithValue("$f", fileName);
            up.ExecuteNonQuery();
        }
        tx.Commit();
        // A big import leaves its pages in the write-ahead log (as big as the import); fold them in and empty it.
        // Best effort: a reader holding an old snapshot can stop it, and the next import tries again.
        try { Exec(db, "PRAGMA wal_checkpoint(TRUNCATE)"); }
        catch (SqliteException ex) { Console.WriteLine($"[AircraftRegistry] Checkpoint after import: {ex.Message}"); }
        job.Message = $"Imported {rows.Count:N0} aircraft";
    }

    private void DataChanged()
    {
        LoadStatus();
        _cache.Clear();
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    private void LoadStatus()
    {
        var status = new Dictionary<string, SourceStatus>(StringComparer.OrdinalIgnoreCase);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT source, rows, file_date, imported_utc, file_name FROM registry";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            status[r.GetString(0)] = new SourceStatus(r.GetString(0), r.GetInt32(1),
                r.IsDBNull(2) ? null : DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture), r.IsDBNull(4) ? "" : r.GetString(4));
        _status = status;
    }

    // ---- merging ----------------------------------------------------------------------------------------------

    /// <summary>One registry's row for an address.</summary>
    public sealed record Row(uint Icao, string Source, string? Reg, string? IcaoType, string? Mfr, string? Model, string? Owner,
        string? Operator, string? Place, string? Country, string? Year, string? Kind);

    private const string RowColumns = "icao, source, reg, icao_type, mfr, model, owner, operator, place, country, year, kind";

    private static Row ReadRow(SqliteDataReader r)
    {
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        return new Row((uint)r.GetInt64(0), r.GetString(1), S(2), S(3), S(4), S(5), S(6), S(7), S(8), S(9), S(10), S(11));
    }

    /// <summary>
    /// The FAA is the authority on US aircraft (current owner, make and model), so it wins where it has a value;
    /// then BaseStation (your own, usually curated, file), then OpenSky (worldwide, community-kept, can be dated).
    /// The ICAO type code and operator come from BaseStation or OpenSky; the FAA file has neither.
    /// </summary>
    public static AircraftRecord Merge(uint address, IReadOnlyList<Row>? rows)
    {
        var faa = rows?.FirstOrDefault(r => r.Source == Faa);
        var bs = rows?.FirstOrDefault(r => r.Source == BaseStation);
        var os = rows?.FirstOrDefault(r => r.Source == OpenSky);
        var order = new[] { faa, bs, os };
        string? Pick(Func<Row, string?> f) => order.Select(r => r == null ? null : f(r)).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        string? reg = Pick(r => r.Reg);
        string? computed = reg == null ? UsRegistration.FromAddress(address) : null;
        var sources = new List<string>();
        if (faa != null) sources.Add("FAA");
        if (bs != null) sources.Add("BaseStation");
        if (os != null) sources.Add("OpenSky");
        return new AircraftRecord
        {
            Address = address,
            Registration = reg ?? computed,
            RegistrationComputed = computed != null,
            IcaoType = Pick(r => r.IcaoType),
            Manufacturer = Pick(r => r.Mfr),
            Model = Pick(r => r.Model),
            Owner = Pick(r => r.Owner),
            Operator = Pick(r => r.Operator),
            Place = Pick(r => r.Place),
            Country = Pick(r => r.Country) ?? (UsRegistration.IsUsCivil(address) ? "United States" : null)
                ?? AdsbAddressInfo.MilitaryBlock(address),
            Year = Pick(r => r.Year),
            Kind = Pick(r => r.Kind),
            Sources = sources,
        };
    }

    // ---- parsing ----------------------------------------------------------------------------------------------

    /// <summary>ACFTREF.txt: the FAA's make/model codes.</summary>
    public static IEnumerable<(string Code, string Mfr, string Model)> ParseAcftRef(TextReader reader)
    {
        using var lines = Lines(reader).GetEnumerator();
        if (!lines.MoveNext()) yield break;
        var col = Columns(lines.Current);
        while (lines.MoveNext())
        {
            var f = lines.Current.Split(',');
            string code = Get(f, col, "CODE");
            if (code.Length > 0)
                yield return (code, FaaDirectory.Nice(Get(f, col, "MFR")), Get(f, col, "MODEL"));
        }
    }

    /// <summary>MASTER.txt: one row per registered aircraft. Rows without a transponder address get it from the N-number.</summary>
    public static IEnumerable<Row> ParseMaster(TextReader reader, IReadOnlyDictionary<string, (string Mfr, string Model)> models)
    {
        using var lines = Lines(reader).GetEnumerator();
        if (!lines.MoveNext()) yield break;
        var col = Columns(lines.Current);
        while (lines.MoveNext())
        {
            var f = lines.Current.Split(',');
            string n = Get(f, col, "N-NUMBER");
            if (n.Length == 0) continue;
            string reg = "N" + n;
            uint? icao = uint.TryParse(Get(f, col, "MODE S CODE HEX"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint h) && h != 0
                ? h : UsRegistration.ToAddress(reg);
            if (icao is not uint address) continue;
            models.TryGetValue(Get(f, col, "MFR MDL CODE"), out var model);
            string place = string.Join(", ", new[] { FaaDirectory.Nice(Get(f, col, "CITY")), Get(f, col, "STATE") }.Where(s => s.Length > 0));
            string country = Get(f, col, "COUNTRY");
            yield return new Row(address & 0xFFFFFF, Faa, reg, null, model.Mfr, model.Model, FaaDirectory.Nice(Get(f, col, "NAME")), null,
                place, country is "" or "US" ? "United States" : country, Get(f, col, "YEAR MFR"), AircraftKind(Get(f, col, "TYPE AIRCRAFT")));
        }
    }

    /// <summary>The FAA's TYPE AIRCRAFT code.</summary>
    public static string? AircraftKind(string code) => code switch
    {
        "1" => "Glider",
        "2" => "Balloon",
        "3" => "Blimp/dirigible",
        "4" => "Fixed wing single engine",
        "5" => "Fixed wing multi engine",
        "6" => "Rotorcraft",
        "7" => "Weight-shift control",
        "8" => "Powered parachute",
        "9" => "Gyroplane",
        "H" => "Hybrid lift",
        "O" => "Other",
        _ => null,
    };

    /// <summary>The Aircraft table of a BaseStation.sqb, using whichever of the usual columns it has.</summary>
    public static IEnumerable<Row> ReadBaseStation(string path)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var db = new SqliteConnection(cs);
        db.Open();
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = db.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(Aircraft)";
            using var r = info.ExecuteReader();
            while (r.Read()) have.Add(r.GetString(1));
        }
        if (!have.Contains("ModeS"))
            throw new InvalidDataException("It has no Aircraft table with a ModeS column: this isn't a BaseStation database.");
        string C(string name) => have.Contains(name) ? $"\"{name}\"" : "NULL";
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT ModeS, {C("Registration")}, {C("ICAOTypeCode")}, {C("Manufacturer")}, {C("Type")}, {C("RegisteredOwners")},
                   {C("OperatorFlagCode")}, {C("Country")}, {C("ModeSCountry")}, {C("YearBuilt")}
            FROM Aircraft
            """;
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            string? S(int i) => rows.IsDBNull(i) ? null : Convert.ToString(rows.GetValue(i), CultureInfo.InvariantCulture)?.Trim() is { Length: > 0 } s ? s : null;
            if (S(0) is not { } modeS || !uint.TryParse(modeS, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint icao) || icao == 0 || icao > 0xFFFFFF)
                continue;
            yield return new Row(icao, BaseStation, S(1)?.ToUpperInvariant(), S(2)?.ToUpperInvariant(), S(3), S(4), S(5), S(6), null,
                S(7) ?? S(8), S(9), null);
        }
    }

    /// <summary>
    /// OpenSky's aircraft database: comma separated, text in single quotes with '' for a quote, some fields bare.
    /// Rows that say nothing about the aircraft (no registration, type or model; most of the file) are skipped.
    /// </summary>
    public static IEnumerable<Row> ParseOpenSky(TextReader reader)
    {
        using var records = QuotedCsv(reader, '\'').GetEnumerator();
        if (!records.MoveNext()) yield break;
        var col = records.Current.Select((name, i) => (name: name.Trim(), i))
            .GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
        string Get(string[] f, string name) => col.TryGetValue(name, out int i) && i < f.Length ? f[i].Trim() : "";
        string? Val(string[] f, string name) => Get(f, name) is { Length: > 0 } s && !s.StartsWith("unknow", StringComparison.OrdinalIgnoreCase) ? s : null;
        while (records.MoveNext())
        {
            var f = records.Current;
            if (!uint.TryParse(Get(f, "icao24"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint icao) || icao == 0 || icao > 0xFFFFFF)
                continue;
            string? reg = Val(f, "registration")?.ToUpperInvariant(), type = Val(f, "typecode")?.ToUpperInvariant(), model = Val(f, "model");
            if (reg == null && type == null && model == null) continue;
            string? op = Val(f, "operatorIcao")?.ToUpperInvariant();
            string? built = Val(f, "built");
            yield return new Row(icao, OpenSky, reg, type,
                Val(f, "manufacturerName") ?? (Val(f, "manufacturerIcao") is { } mi ? FaaDirectory.Nice(mi) : null),
                model,
                Val(f, "owner") ?? Val(f, "operator"),
                op is { Length: 3 } && op.All(char.IsAsciiLetter) ? op : null,
                null,
                Val(f, "country"),
                built is { Length: >= 4 } && built[..4].All(char.IsAsciiDigit) ? built[..4] : null,
                IcaoClassKind(Get(f, "icaoAircraftClass")));
        }
    }

    /// <summary>The ICAO aircraft description ("L2J": landplane, two jets) in words.</summary>
    public static string? IcaoClassKind(string code)
    {
        if (code.Length != 3 || !char.IsDigit(code[1])) return null;
        string? body = code[0] switch
        {
            'L' => "Landplane", 'S' => "Seaplane", 'A' => "Amphibian", 'H' => "Helicopter", 'G' => "Gyroplane", 'T' => "Tiltrotor",
            _ => null,
        };
        string? engine = code[2] switch { 'P' => "piston", 'T' => "turboprop", 'J' => "jet", 'E' => "electric", _ => null };
        if (body == null) return null;
        int n = code[1] - '0';
        return engine == null || n == 0 ? body : $"{body}, {n} {engine}{(n == 1 ? "" : "s")}";
    }

    /// <summary>CSV whose quoted fields use <paramref name="quote"/>, doubled inside to stand for itself.</summary>
    internal static IEnumerable<string[]> QuotedCsv(TextReader reader, char quote)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, any = false;
        int c;
        while ((c = reader.Read()) != -1)
        {
            char ch = (char)c;
            any = true;
            if (quoted)
            {
                if (ch == quote)
                {
                    if (reader.Peek() == quote) { field.Append(quote); reader.Read(); }
                    else quoted = false;
                }
                else field.Append(ch);
            }
            else if (ch == quote) quoted = true;
            else if (ch == ',') { fields.Add(field.ToString()); field.Clear(); }
            else if (ch == '\r') { }
            else if (ch == '\n')
            {
                fields.Add(field.ToString());
                field.Clear();
                yield return fields.ToArray();
                fields.Clear();
                any = false;
            }
            else field.Append(ch);
        }
        if (any)
        {
            fields.Add(field.ToString());
            yield return fields.ToArray();
        }
    }

    private static IEnumerable<string> Lines(TextReader reader)
    {
        string? line;
        while ((line = reader.ReadLine()) != null)
            if (line.Length > 0) yield return line;
    }

    // The FAA files start with a UTF-8 byte order mark, which reads as "ï»¿" in Latin-1: skip to the first letter
    private static Dictionary<string, int> Columns(string header) => header[header.TakeWhile(c => !char.IsAsciiLetterOrDigit(c)).Count()..].Split(',')
        .Select((name, i) => (name: name.Trim(), i))
        .Where(x => x.name.Length > 0)
        .GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);

    private static string Get(string[] fields, Dictionary<string, int> col, string name) =>
        col.TryGetValue(name, out int i) && i < fields.Length ? fields[i].Trim() : "";

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
