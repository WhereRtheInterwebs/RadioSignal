using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>
/// The local, offline copy of FCC licence data: each imported ULS weekly file becomes rows of (frequency, site,
/// licensee) in one SQLite database, indexed by frequency. Only active licences, and only sites within the import
/// radius of the chosen location, are kept, so even the 426 MB private land mobile file becomes a small table.
/// </summary>
public sealed class UlsStore
{
    private readonly string _connectionString;

    public UlsStore(string databasePath)
    {
        DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = true }.ToString();
        using var db = Open();
        Exec(db, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS uls_file (
                code TEXT PRIMARY KEY, zip_modified TEXT, imported_utc TEXT,
                center_lat REAL, center_lon REAL, radius_km REAL, licences INTEGER, rows INTEGER);
            CREATE TABLE IF NOT EXISTS assignment (
                file TEXT NOT NULL, freq_hz INTEGER NOT NULL, upper_hz INTEGER,
                call TEXT, licensee TEXT, radio_service TEXT, station_class TEXT,
                lat REAL NOT NULL, lon REAL NOT NULL, place TEXT, radius_km REAL, power_w REAL, emission TEXT);
            CREATE INDEX IF NOT EXISTS ix_assignment_freq ON assignment(freq_hz);
            CREATE INDEX IF NOT EXISTS ix_assignment_range ON assignment(upper_hz) WHERE upper_hz IS NOT NULL;
            CREATE INDEX IF NOT EXISTS ix_assignment_call ON assignment(call);
            CREATE INDEX IF NOT EXISTS ix_assignment_file ON assignment(file);
            """);
    }

    public string DatabasePath { get; }

    /// <summary>What has been imported from one ULS file.</summary>
    public sealed record FileStatus(string Code, DateTimeOffset? ZipModified, DateTimeOffset ImportedUtc,
        GeoPoint Center, double RadiusKm, int Licences, int Rows);

    public IReadOnlyList<FileStatus> Files()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT code, zip_modified, imported_utc, center_lat, center_lon, radius_km, licences, rows FROM uls_file ORDER BY code";
        using var r = cmd.ExecuteReader();
        var list = new List<FileStatus>();
        while (r.Read())
            list.Add(new FileStatus(r.GetString(0),
                r.IsDBNull(1) ? null : DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                new GeoPoint(r.GetDouble(3), r.GetDouble(4)), r.GetDouble(5), r.GetInt32(6), r.GetInt32(7)));
        return list;
    }

    public void Remove(string code)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (string sql in new[] { "DELETE FROM assignment WHERE file = $c", "DELETE FROM uls_file WHERE code = $c" })
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$c", code);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// Licences on <paramref name="frequencyHz"/> (± <paramref name="toleranceHz"/>, or a filed range that holds it)
    /// with a site within <paramref name="radiusKm"/> of <paramref name="at"/>, nearest first.
    /// </summary>
    public IReadOnlyList<FrequencyMatch> Query(long frequencyHz, double toleranceHz, GeoPoint at, double radiusKm, int limit = 50)
    {
        var (minLat, maxLat, minLon, maxLon) = at.BoundingBox(radiusKm);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT freq_hz, upper_hz, call, licensee, radio_service, station_class, lat, lon, place, power_w, emission FROM assignment
            WHERE freq_hz BETWEEN $lo AND $hi AND lat BETWEEN $la0 AND $la1 AND lon BETWEEN $lo0 AND $lo1
            UNION ALL
            SELECT freq_hz, upper_hz, call, licensee, radio_service, station_class, lat, lon, place, power_w, emission FROM assignment
            WHERE upper_hz IS NOT NULL AND upper_hz >= $f AND freq_hz <= $f AND lat BETWEEN $la0 AND $la1 AND lon BETWEEN $lo0 AND $lo1
            """;
        long tol = (long)Math.Round(toleranceHz);
        cmd.Parameters.AddWithValue("$lo", frequencyHz - tol);
        cmd.Parameters.AddWithValue("$hi", frequencyHz + tol);
        cmd.Parameters.AddWithValue("$f", frequencyHz);
        cmd.Parameters.AddWithValue("$la0", minLat);
        cmd.Parameters.AddWithValue("$la1", maxLat);
        cmd.Parameters.AddWithValue("$lo0", minLon);
        cmd.Parameters.AddWithValue("$lo1", maxLon);
        using var r = cmd.ExecuteReader();
        var hits = new List<FrequencyMatch>();
        var seen = new HashSet<(string, long, string)>();
        while (r.Read())
        {
            var site = new GeoPoint(r.GetDouble(6), r.GetDouble(7));
            double km = at.DistanceKm(site);
            if (km > radiusKm)
                continue;
            long hz = r.GetInt64(0);
            string call = r.IsDBNull(2) ? "" : r.GetString(2);
            string place = r.IsDBNull(8) ? "" : r.GetString(8);
            if (!seen.Add((call, hz, place)))
                continue;
            string service = UlsCatalog.RadioServiceName(r.IsDBNull(4) ? "" : r.GetString(4));
            string cls = UlsCatalog.StationClassName(r.IsDBNull(5) ? "" : r.GetString(5));
            string licensee = r.IsDBNull(3) ? "" : r.GetString(3);
            hits.Add(new FrequencyMatch
            {
                Source = FrequencySource.Licence,
                Title = call,
                Detail = string.Join(" · ", new[] { licensee, cls }.Where(s => s.Length > 0)),
                FrequencyHz = hz,
                CallSign = call,
                Licensee = licensee,
                Service = cls.Length > 0 ? $"{service}, {cls}" : service,
                Place = place,
                Site = site,
                DistanceKm = km,
                BearingDeg = at.BearingTo(site),
                PowerWatts = r.IsDBNull(9) ? null : r.GetDouble(9),
                Emission = r.IsDBNull(10) ? null : r.GetString(10),
            });
        }
        return hits.OrderBy(h => Math.Abs(h.FrequencyHz!.Value - frequencyHz) > tol ? 1 : 0)
            .ThenBy(h => h.DistanceKm).Take(limit).ToList();
    }

    /// <summary>
    /// Every row of the licences whose call sign starts with <paramref name="prefix"/> (any case), at most
    /// <paramref name="limit"/> rows. Uses the call sign index: a range on the upper-cased prefix.
    /// </summary>
    public IReadOnlyList<FrequencyMatch> ByCallSign(string prefix, int limit = 5_000)
    {
        string lo = prefix.Trim().ToUpperInvariant();
        if (lo.Length == 0)
            return Array.Empty<FrequencyMatch>();
        string hi = lo[..^1] + (char)(lo[^1] + 1);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT freq_hz, call, licensee, radio_service, station_class, lat, lon, place, power_w, emission FROM assignment
            WHERE call >= $lo AND call < $hi ORDER BY call, freq_hz LIMIT $n
            """;
        cmd.Parameters.AddWithValue("$lo", lo);
        cmd.Parameters.AddWithValue("$hi", hi);
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<FrequencyMatch>();
        while (r.Read())
        {
            string call = r.GetString(1);
            string cls = UlsCatalog.StationClassName(r.IsDBNull(4) ? "" : r.GetString(4));
            string service = UlsCatalog.RadioServiceName(r.IsDBNull(3) ? "" : r.GetString(3));
            list.Add(new FrequencyMatch
            {
                Source = FrequencySource.Licence,
                Title = call,
                FrequencyHz = r.GetInt64(0),
                CallSign = call,
                Licensee = r.IsDBNull(2) ? "" : r.GetString(2),
                Service = cls.Length > 0 ? $"{service}, {cls}" : service,
                Place = r.IsDBNull(7) ? "" : r.GetString(7),
                Site = new GeoPoint(r.GetDouble(5), r.GetDouble(6)),
                PowerWatts = r.IsDBNull(8) ? null : r.GetDouble(8),
                Emission = r.IsDBNull(9) ? null : r.GetString(9),
            });
        }
        return list;
    }

    /// <summary>
    /// Every licensed frequency with a site within <paramref name="radiusKm"/> of <paramref name="at"/> (for the map),
    /// at most <paramref name="limit"/> rows.
    /// </summary>
    public IReadOnlyList<FrequencyMatch> Within(GeoPoint at, double radiusKm, int limit = 200_000)
    {
        var (minLat, maxLat, minLon, maxLon) = at.BoundingBox(radiusKm);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT freq_hz, call, licensee, radio_service, station_class, lat, lon, place, power_w, emission FROM assignment
            WHERE lat BETWEEN $la0 AND $la1 AND lon BETWEEN $lo0 AND $lo1 LIMIT $n
            """;
        cmd.Parameters.AddWithValue("$la0", minLat);
        cmd.Parameters.AddWithValue("$la1", maxLat);
        cmd.Parameters.AddWithValue("$lo0", minLon);
        cmd.Parameters.AddWithValue("$lo1", maxLon);
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<FrequencyMatch>();
        while (r.Read())
        {
            var site = new GeoPoint(r.GetDouble(5), r.GetDouble(6));
            if (at.DistanceKm(site) > radiusKm)
                continue;
            string call = r.IsDBNull(1) ? "" : r.GetString(1);
            string cls = UlsCatalog.StationClassName(r.IsDBNull(4) ? "" : r.GetString(4));
            string service = UlsCatalog.RadioServiceName(r.IsDBNull(3) ? "" : r.GetString(3));
            list.Add(new FrequencyMatch
            {
                Source = FrequencySource.Licence,
                Title = call,
                FrequencyHz = r.GetInt64(0),
                CallSign = call,
                Licensee = r.IsDBNull(2) ? "" : r.GetString(2),
                Service = cls.Length > 0 ? $"{service}, {cls}" : service,
                Place = r.IsDBNull(7) ? "" : r.GetString(7),
                Site = site,
                PowerWatts = r.IsDBNull(8) ? null : r.GetDouble(8),
                Emission = r.IsDBNull(9) ? null : r.GetString(9),
            });
        }
        return list;
    }

    /// <summary>
    /// Replaces everything from file <paramref name="code"/> with the active licences in <paramref name="zipPath"/>
    /// that have a site within <paramref name="radiusKm"/> of <paramref name="center"/>.
    /// </summary>
    public FileStatus Import(string code, string zipPath, GeoPoint center, double radiusKm, DateTimeOffset? zipModified,
        IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var rows = UlsImporter.Read(zip, center, radiusKm, progress, cancel, out int licences);

        progress?.Report($"Saving {rows.Count:N0} frequencies…");
        using var db = Open();
        using var tx = db.BeginTransaction();
        using (var del = db.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM assignment WHERE file = $c";
            del.Parameters.AddWithValue("$c", code);
            del.ExecuteNonQuery();
        }
        using (var ins = db.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO assignment (file, freq_hz, upper_hz, call, licensee, radio_service, station_class, lat, lon, place, radius_km, power_w, emission)
                VALUES ($file, $f, $u, $call, $who, $svc, $cls, $lat, $lon, $place, $rad, $pw, $em)
                """;
            var p = new Dictionary<string, SqliteParameter>();
            foreach (string name in new[] { "$file", "$f", "$u", "$call", "$who", "$svc", "$cls", "$lat", "$lon", "$place", "$rad", "$pw", "$em" })
            {
                // Untyped, so each value binds as its own type (integer, real or text)
                var param = new SqliteParameter { ParameterName = name, Value = DBNull.Value };
                ins.Parameters.Add(param);
                p[name] = param;
            }
            foreach (var row in rows)
            {
                cancel.ThrowIfCancellationRequested();
                p["$file"].Value = code;
                p["$f"].Value = row.FrequencyHz;
                p["$u"].Value = (object?)row.UpperHz ?? DBNull.Value;
                p["$call"].Value = row.Call;
                p["$who"].Value = row.Licensee;
                p["$svc"].Value = row.RadioService;
                p["$cls"].Value = row.StationClass;
                p["$lat"].Value = row.Site.Latitude;
                p["$lon"].Value = row.Site.Longitude;
                p["$place"].Value = row.Place;
                p["$rad"].Value = (object?)row.RadiusKm ?? DBNull.Value;
                p["$pw"].Value = (object?)row.PowerWatts ?? DBNull.Value;
                p["$em"].Value = (object?)row.Emission ?? DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }
        var status = new FileStatus(code, zipModified, DateTimeOffset.UtcNow, center, radiusKm, licences, rows.Count);
        using (var up = db.CreateCommand())
        {
            up.Transaction = tx;
            up.CommandText = """
                INSERT OR REPLACE INTO uls_file (code, zip_modified, imported_utc, center_lat, center_lon, radius_km, licences, rows)
                VALUES ($c, $m, $i, $la, $lo, $r, $n, $rows)
                """;
            up.Parameters.AddWithValue("$c", code);
            up.Parameters.AddWithValue("$m", (object?)zipModified?.ToString("O") ?? DBNull.Value);
            up.Parameters.AddWithValue("$i", status.ImportedUtc.ToString("O"));
            up.Parameters.AddWithValue("$la", center.Latitude);
            up.Parameters.AddWithValue("$lo", center.Longitude);
            up.Parameters.AddWithValue("$r", radiusKm);
            up.Parameters.AddWithValue("$n", licences);
            up.Parameters.AddWithValue("$rows", rows.Count);
            up.ExecuteNonQuery();
        }
        tx.Commit();
        return status;
    }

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
}

/// <summary>
/// Reads a ULS licence zip in four streaming passes (HD → LO → EN → FR, then EM), keeping only what the region
/// needs in memory. Field positions follow the FCC's public access database definitions.
/// </summary>
public static class UlsImporter
{
    public sealed record Row(long FrequencyHz, long? UpperHz, string Call, string Licensee, string RadioService,
        string StationClass, GeoPoint Site, string Place, double? RadiusKm, double? PowerWatts, string? Emission);

    private sealed record Site(GeoPoint Point, string Place, double? RadiusKm);

    public static List<Row> Read(ZipArchive zip, GeoPoint center, double radiusKm, IProgress<string>? progress,
        CancellationToken cancel, out int licenceCount)
    {
        // HD: active licences and their radio service (service codes interned, so a million licences stay small)
        progress?.Report("Reading licences…");
        var serviceCodes = new List<string>();
        var serviceIndex = new Dictionary<string, byte>();
        var active = new Dictionary<long, byte>();
        foreach (var f in Records(zip, "HD.dat", cancel))
        {
            if (f.Length < 7 || f[5] != "A" || !long.TryParse(f[1], out long usi))
                continue;
            if (!serviceIndex.TryGetValue(f[6], out byte idx))
            {
                idx = (byte)Math.Min(255, serviceCodes.Count);
                if (serviceCodes.Count < 256) { serviceIndex[f[6]] = idx; serviceCodes.Add(f[6]); }
            }
            active[usi] = idx;
        }

        // LO: sites with coordinates inside the region
        progress?.Report($"Finding sites near {center} ({active.Count:N0} active licences)…");
        var (minLat, maxLat, minLon, maxLon) = center.BoundingBox(radiusKm);
        var sites = new Dictionary<(long, int), Site>();
        foreach (var f in Records(zip, "LO.dat", cancel))
        {
            if (f.Length < 27 || !long.TryParse(f[1], out long usi) || !active.ContainsKey(usi)
                || !int.TryParse(f[8], out int loc))
                continue;
            if (GeoPoint.FromDms(f[19], f[20], f[21], f[22]) is not double lat
                || GeoPoint.FromDms(f[23], f[24], f[25], f[26]) is not double lon)
                continue;
            if (lat < minLat || lat > maxLat || lon < minLon || lon > maxLon)
                continue;
            var point = new GeoPoint(lat, lon);
            if (center.DistanceKm(point) > radiusKm)
                continue;
            string place = string.Join(", ", new[] { Tidy(f[12]), f[14].Trim() }.Where(s => s.Length > 0));
            sites[(usi, loc)] = new Site(point, place, GeoPoint.TryNumber(f[15], out double rad) && rad > 0 ? rad : null);
        }
        var keptUsi = sites.Keys.Select(k => k.Item1).ToHashSet();

        // EN: licensee names for the licences kept
        progress?.Report($"Reading licensees ({sites.Count:N0} sites)…");
        var names = new Dictionary<long, string>();
        foreach (var f in Records(zip, "EN.dat", cancel))
        {
            if (f.Length < 11 || !long.TryParse(f[1], out long usi) || !keptUsi.Contains(usi))
                continue;
            string name = f[7].Trim();
            if (name.Length == 0)
                name = string.Join(' ', new[] { f[8].Trim(), f[10].Trim() }.Where(s => s.Length > 0));
            if (name.Length == 0)
                continue;
            if (f[5] == "L" || !names.ContainsKey(usi))
                names[usi] = name;
        }

        // FR: the frequencies at each kept site
        progress?.Report("Reading frequencies…");
        var rows = new Dictionary<(long, int, long), (Row Row, long Usi, int Loc)>();
        foreach (var f in Records(zip, "FR.dat", cancel))
        {
            if (f.Length < 17 || !long.TryParse(f[1], out long usi) || !int.TryParse(f[6], out int loc)
                || !sites.TryGetValue((usi, loc), out var site) || !GeoPoint.TryNumber(f[10], out double mhz) || mhz <= 0)
                continue;
            long hz = (long)Math.Round(mhz * 1e6);
            if (rows.ContainsKey((usi, loc, hz)))
                continue;
            long? upper = GeoPoint.TryNumber(f[11], out double up) && up > mhz ? (long)Math.Round(up * 1e6) : null;
            double? power = GeoPoint.TryNumber(f[15], out double po) && po > 0 ? po
                : GeoPoint.TryNumber(f[16], out double erp) && erp > 0 ? erp : null;
            string svc = active.TryGetValue(usi, out byte si) && si < serviceCodes.Count ? serviceCodes[si] : "";
            rows[(usi, loc, hz)] = (new Row(hz, upper, f[4].Trim(), names.GetValueOrDefault(usi, ""), svc, f[8].Trim(),
                site.Point, site.Place, site.RadiusKm, power, null), usi, loc);
        }

        // EM: emission designators for those frequencies (up to three each)
        if (zip.GetEntry("EM.dat") != null && rows.Count > 0)
        {
            progress?.Report("Reading emissions…");
            var emissions = new Dictionary<(long, int, long), List<string>>();
            foreach (var f in Records(zip, "EM.dat", cancel))
            {
                if (f.Length < 10 || !long.TryParse(f[1], out long usi) || !int.TryParse(f[5], out int loc)
                    || !GeoPoint.TryNumber(f[7], out double mhz) || f[9].Trim().Length == 0)
                    continue;
                var key = (usi, loc, (long)Math.Round(mhz * 1e6));
                if (!rows.ContainsKey(key))
                    continue;
                if (!emissions.TryGetValue(key, out var list))
                    emissions[key] = list = new List<string>();
                string em = f[9].Trim();
                if (list.Count < 3 && !list.Contains(em))
                    list.Add(em);
            }
            foreach (var (key, list) in emissions)
                rows[key] = rows[key] with { Row = rows[key].Row with { Emission = string.Join(' ', list) } };
        }

        licenceCount = rows.Values.Select(v => v.Usi).Distinct().Count();
        return rows.Values.Select(v => v.Row).ToList();
    }

    /// <summary>The records of one .dat file in the zip, split on '|'. A missing file is empty.</summary>
    public static IEnumerable<string[]> Records(ZipArchive zip, string name, CancellationToken cancel = default)
    {
        var entry = zip.GetEntry(name);
        if (entry == null)
            yield break;
        using var reader = new StreamReader(entry.Open(), Encoding.Latin1);
        string? line;
        int n = 0;
        while ((line = reader.ReadLine()) != null)
        {
            if ((++n & 0xFFFF) == 0)
                cancel.ThrowIfCancellationRequested();
            if (line.Length > 3)
                yield return line.Split('|');
        }
    }

    /// <summary>"NEW YORK" → "New York"; mixed-case names are left as filed.</summary>
    private static string Tidy(string text)
    {
        text = text.Trim();
        return text.Length > 0 && text.Any(char.IsLetter) && text.ToUpperInvariant() == text
            ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text.ToLowerInvariant())
            : text;
    }
}
