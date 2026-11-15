using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>One FAA-published frequency: a tower, approach, ATIS, en-route centre site, weather station or navaid.</summary>
public sealed record FaaFrequency(
    long FrequencyHz,
    string Title,
    string Detail,
    string Facility,
    string FacilityName,
    string FacilityType,
    string Use,
    string Place,
    GeoPoint Site);

/// <summary>
/// US aviation frequencies from the FAA's NASR 28-day subscription (the FRQ CSV group: towers, approach,
/// ATIS, CTAF/UNICOM, ARTCC remote sites, flight service outlets, ASOS/AWOS and navaids, with coordinates).
/// The whole country is about 40,000 rows, so it is kept in memory and needs no re-import when the location
/// moves. The FAA publishes a new cycle every 28 days; the file is fetched only when asked, once per cycle.
/// </summary>
public sealed class FaaDirectory
{
    /// <summary>A known cycle start; every cycle is 28 days after the one before.</summary>
    private static readonly DateOnly AnchorCycle = new(2026, 10, 29);

    private readonly string _dir;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private FaaFrequency[] _rows = Array.Empty<FaaFrequency>();
    private long[] _freqs = Array.Empty<long>();

    public FaaDirectory(string directory, HttpClient http)
    {
        _dir = directory;
        _http = http;
        Directory.CreateDirectory(_dir);
        try
        {
            if (LatestZip() is { } zip)
                Load(zip.Path, zip.Cycle);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[FrequencyInfo] Could not read the FAA file: {ex.Message}");
        }
    }

    /// <summary>The cycle of the data loaded, or null when nothing is downloaded.</summary>
    public DateOnly? LoadedCycle { get; private set; }

    public int Count => _rows.Length;

    public string Message { get; private set; } = "";
    public bool Running { get; private set; }
    public string? Error { get; private set; }

    /// <summary>The cycle in effect on a date.</summary>
    public static DateOnly CycleOn(DateOnly date)
    {
        int days = date.DayNumber - AnchorCycle.DayNumber;
        int cycles = (int)Math.Floor(days / 28.0);
        return AnchorCycle.AddDays(cycles * 28);
    }

    public static DateOnly CurrentCycle => CycleOn(DateOnly.FromDateTime(DateTime.UtcNow));

    public bool IsCurrent => LoadedCycle is DateOnly c && c >= CurrentCycle;

    public static string Url(DateOnly cycle) =>
        $"https://nfdc.faa.gov/webContent/28DaySub/extra/{cycle.ToString("dd_MMM_yyyy", CultureInfo.InvariantCulture)}_FRQ_CSV.zip";

    /// <summary>
    /// Downloads the current cycle's FRQ file unless it is already here, then loads it. One request per cycle;
    /// if the current cycle isn't posted yet, the one before it is tried.
    /// </summary>
    public async Task<bool> UpdateAsync(Action? changed = null, CancellationToken cancel = default)
    {
        lock (_gate)
        {
            if (Running)
                return false;
            Running = true;
            Error = null;
        }
        try
        {
            var current = CurrentCycle;
            if (LoadedCycle is DateOnly loaded && loaded >= current)
            {
                Message = "Already the latest cycle";
                return true;
            }
            foreach (var cycle in new[] { current, current.AddDays(-28) })
            {
                if (LoadedCycle is DateOnly have && have >= cycle)
                    break;
                Message = $"Downloading the {cycle:yyyy-MM-dd} cycle from the FAA…";
                changed?.Invoke();
                using var response = await _http.GetAsync(Url(cycle), HttpCompletionOption.ResponseHeadersRead, cancel);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    continue;
                response.EnsureSuccessStatusCode();
                string path = ZipPath(cycle);
                string tmp = path + ".part";
                await using (var source = await response.Content.ReadAsStreamAsync(cancel))
                await using (var target = File.Create(tmp))
                    await source.CopyToAsync(target, cancel);
                File.Move(tmp, path, overwrite: true);
                Load(path, cycle);
                foreach (var old in Directory.GetFiles(_dir, "FRQ_*.zip").Where(f => !string.Equals(f, path, StringComparison.OrdinalIgnoreCase)))
                    try { File.Delete(old); } catch (IOException) { }
                Message = $"Loaded {Count:N0} frequencies from the {cycle:yyyy-MM-dd} cycle";
                return true;
            }
            if (LoadedCycle is DateOnly kept)
            {
                Message = $"The {current:yyyy-MM-dd} cycle isn't posted yet; keeping {kept:yyyy-MM-dd}";
                return true;
            }
            throw new InvalidOperationException("The FAA hasn't posted a recent cycle at the expected address.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Error = ex.Message;
            Message = "Failed";
            Console.WriteLine($"[FrequencyInfo] FAA update: {ex}");
            return false;
        }
        finally
        {
            Running = false;
            changed?.Invoke();
        }
    }

    public void Remove()
    {
        lock (_gate)
        {
            _rows = Array.Empty<FaaFrequency>();
            _freqs = Array.Empty<long>();
            LoadedCycle = null;
        }
        foreach (var f in Directory.GetFiles(_dir, "FRQ_*.zip"))
            try { File.Delete(f); } catch (IOException) { }
        Message = "";
        Error = null;
    }

    /// <summary>Published frequencies within <paramref name="tolHz"/> and <paramref name="radiusKm"/>, nearest first.</summary>
    public IReadOnlyList<FrequencyMatch> Query(long freqHz, double tolHz, GeoPoint at, double radiusKm, int limit = 25)
    {
        var rows = _rows;
        var freqs = _freqs;
        int i = Array.BinarySearch(freqs, freqHz - (long)tolHz);
        if (i < 0)
            i = ~i;
        while (i > 0 && freqs[i - 1] >= freqHz - (long)tolHz)
            i--;
        var found = new List<(double Km, FaaFrequency Row)>();
        for (; i < freqs.Length && freqs[i] <= freqHz + (long)tolHz; i++)
        {
            double km = at.DistanceKm(rows[i].Site);
            if (km <= radiusKm)
                found.Add((km, rows[i]));
        }
        var seen = new HashSet<(string, long, string)>();
        return found
            .OrderBy(f => f.Km)
            .Where(f => seen.Add((f.Row.Title, f.Row.FrequencyHz, f.Row.Facility)))
            .Take(limit)
            .Select(f => new FrequencyMatch
            {
                Source = FrequencySource.Aviation,
                Title = f.Row.Title,
                Detail = f.Row.Detail,
                FrequencyHz = f.Row.FrequencyHz,
                CallSign = f.Row.Facility,
                Licensee = f.Row.FacilityName,
                Service = f.Row.Use,
                Place = f.Row.Place,
                Site = f.Row.Site,
                DistanceKm = f.Km,
                BearingDeg = at.BearingTo(f.Row.Site),
            })
            .ToList();
    }

    /// <summary>
    /// Frequencies of a facility by its FAA identifier ("JFK", or the ICAO "KJFK"), or by name ("Kennedy" finds
    /// Kennedy Tower and John F Kennedy Intl), any case. Names need three letters or more.
    /// </summary>
    public IEnumerable<FaaFrequency> Search(string text)
    {
        string q = text.Trim();
        if (q.Length == 0)
            yield break;
        string? icaoLocal = q.Length == 4 && (q[0] is 'K' or 'k' or 'P' or 'p') ? q[1..] : null;
        foreach (var r in _rows)
        {
            if (string.Equals(r.Facility, q, StringComparison.OrdinalIgnoreCase)
                || icaoLocal != null && string.Equals(r.Facility, icaoLocal, StringComparison.OrdinalIgnoreCase)
                || q.Length >= 3 && (r.FacilityName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || r.Title.Contains(q, StringComparison.OrdinalIgnoreCase)))
                yield return r;
        }
    }

    /// <summary>Every published frequency with a site within <paramref name="radiusKm"/> (for the map).</summary>
    public IEnumerable<FaaFrequency> Within(GeoPoint at, double radiusKm)
    {
        var (minLat, maxLat, minLon, maxLon) = at.BoundingBox(radiusKm);
        return _rows.Where(r => r.Site.Latitude >= minLat && r.Site.Latitude <= maxLat
            && r.Site.Longitude >= minLon && r.Site.Longitude <= maxLon && at.DistanceKm(r.Site) <= radiusKm);
    }

    private string ZipPath(DateOnly cycle) => Path.Combine(_dir, $"FRQ_{cycle:yyyy-MM-dd}.zip");

    private (string Path, DateOnly Cycle)? LatestZip() => Directory.GetFiles(_dir, "FRQ_*.zip")
        .Select(p => (Path: p, Ok: DateOnly.TryParseExact(System.IO.Path.GetFileNameWithoutExtension(p)[4..], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var c), Cycle: c))
        .Where(x => x.Ok)
        .OrderByDescending(x => x.Cycle)
        .Select(x => ((string, DateOnly)?)(x.Path, x.Cycle))
        .FirstOrDefault();

    private void Load(string zipPath, DateOnly cycle)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.Name, "FRQ.csv", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("FRQ.csv is missing from the FAA zip.");
        using var reader = new StreamReader(entry.Open(), Encoding.Latin1);
        var rows = Parse(reader).OrderBy(r => r.FrequencyHz).ToArray();
        lock (_gate)
        {
            _rows = rows;
            _freqs = rows.Select(r => r.FrequencyHz).ToArray();
            LoadedCycle = cycle;
        }
    }

    // ---- parsing ----------------------------------------------------------------------------------------------

    /// <summary>Reads FRQ.csv. Rows without a position borrow one from another row of the same facility.</summary>
    public static List<FaaFrequency> Parse(TextReader reader)
    {
        using var records = Csv(reader).GetEnumerator();
        if (!records.MoveNext())
            return new();
        var header = records.Current;
        var col = header.Select((name, i) => (name, i)).ToDictionary(x => x.name.Trim(), x => x.i, StringComparer.OrdinalIgnoreCase);
        string Get(string[] r, string name) => col.TryGetValue(name, out int i) && i < r.Length ? r[i].Trim() : "";

        var raw = new List<(string[] R, GeoPoint? Site)>();
        var sites = new Dictionary<string, GeoPoint>(StringComparer.OrdinalIgnoreCase);
        while (records.MoveNext())
        {
            var r = records.Current;
            GeoPoint? site = GeoPoint.TryNumber(Get(r, "LAT_DECIMAL"), out double lat) && GeoPoint.TryNumber(Get(r, "LONG_DECIMAL"), out double lon)
                && new GeoPoint(lat, lon) is { IsValid: true } p ? p : null;
            if (site is GeoPoint s)
            {
                sites.TryAdd(Get(r, "FACILITY"), s);
                sites.TryAdd(Get(r, "SERVICED_FACILITY"), s);
            }
            raw.Add((r, site));
        }

        var list = new List<FaaFrequency>(raw.Count);
        foreach (var (r, rowSite) in raw)
        {
            bool ndb = Get(r, "FACILITY_TYPE").Equals("NAVAID", StringComparison.OrdinalIgnoreCase)
                && Get(r, "SERVICED_SITE_TYPE").Contains("NDB", StringComparison.OrdinalIgnoreCase);
            if (ParseFrequency(Get(r, "FREQ"), kHz: ndb) is not long hz)
                continue;
            GeoPoint site;
            if (rowSite is GeoPoint own)
                site = own;
            else if (sites.TryGetValue(Get(r, "SERVICED_FACILITY"), out var a) || sites.TryGetValue(Get(r, "FACILITY"), out a))
                site = a;
            else
                continue;
            list.Add(Describe(hz, site, Get(r, "FACILITY"), Get(r, "FAC_NAME"), Get(r, "FACILITY_TYPE"), Get(r, "ARTCC_OR_FSS_ID"),
                Get(r, "SERVICED_FACILITY"), Get(r, "SERVICED_FAC_NAME"), Get(r, "SERVICED_SITE_TYPE"), Get(r, "SERVICED_CITY"),
                Get(r, "SERVICED_STATE"), Get(r, "TOWER_OR_COMM_CALL"), Get(r, "PRIMARY_APPROACH_RADIO_CALL"),
                Get(r, "SECTORIZATION"), Get(r, "FREQ_USE")));
        }
        return list;
    }

    /// <summary>
    /// "118.3", "122.1R" (receive-only) and "112.9/76X" (with its TACAN channel) are MHz; NDBs are listed in kHz
    /// ("341.0"), which as a bare number would clash with military UHF, so the caller says which it is.
    /// </summary>
    public static long? ParseFrequency(string text, bool kHz = false)
    {
        int end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.'))
            end++;
        if (end == 0 || !double.TryParse(text.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value <= 0)
            return null;
        return (long)Math.Round(value * (kHz ? 1e3 : 1e6));
    }

    private static FaaFrequency Describe(long hz, GeoPoint site, string facility, string facName, string facType, string artccOrFss,
        string serviced, string servicedName, string servicedType, string city, string state, string towerCall, string approachCall,
        string sector, string use)
    {
        string place = string.Join(", ", new[] { Nice(city), state }.Where(x => x.Length > 0));
        string name = Nice(servicedName.Length > 0 ? servicedName : facName);
        string id = serviced.Length > 0 ? serviced : facility;
        string sectorText = sector.Length > 0 ? $" · {Nice(sector)}" : "";
        string title, detail, kind;
        switch (facType.ToUpperInvariant())
        {
            case "ASOS_AWOS":
                title = $"{servicedType} {id}".Trim();
                kind = "Automated weather";
                detail = $"Automated weather broadcast{(place.Length > 0 ? " · " + place : "")}";
                name = $"{servicedType} {id}".Trim();
                break;
            case "NAVAID":
                title = $"{name} {servicedType} ({id})";
                kind = $"{servicedType} navaid";
                detail = $"{servicedType} navigation beacon";
                break;
            case "RCAG":
                title = $"{ArtccName(artccOrFss)} Center";
                kind = "En-route centre";
                detail = $"{Nice(facName)} remote site ({artccOrFss}){sectorText}";
                name = $"{ArtccName(artccOrFss)} Center ({artccOrFss})";
                break;
            case "ARTCC":
                title = Nice(facName).Replace(" Artcc", " Center", StringComparison.OrdinalIgnoreCase);
                kind = "En-route centre";
                detail = $"{Nice(use)}{sectorText}";
                break;
            case "RCO":
                title = "Flight Service";
                kind = "Flight service";
                detail = $"{Nice(towerCall.Length > 0 ? towerCall : facName)} remote outlet ({artccOrFss})";
                name = $"Flight Service ({artccOrFss})";
                break;
            case "FSS":
                title = $"{Nice(towerCall.Length > 0 ? towerCall : facName)} Radio";
                kind = "Flight service";
                detail = $"Flight service station · {Nice(use)}";
                break;
            default:
                (string role, bool approach) = Role(use);
                string call = approach && approachCall.Length > 0 ? approachCall : towerCall.Length > 0 ? towerCall : approachCall;
                title = $"{Nice(call.Length > 0 && !IsAirportWide(use) ? call : name)} {role}".Trim();
                kind = role;
                detail = $"{name} ({id}){sectorText}";
                name = $"{name} ({id})";
                break;
        }
        return new FaaFrequency(hz, title, detail, id, name, facType, kind, place, site);
    }

    // CTAF and UNICOM belong to the field, not a controller: name them by the airport
    private static bool IsAirportWide(string use) => use.Contains("CTAF", StringComparison.OrdinalIgnoreCase)
        || use.Contains("UNICOM", StringComparison.OrdinalIgnoreCase);

    /// <summary>A controller position from the FAA's FREQ_USE codes ("LCL/P", "APCH/P DEP/P IC", "D-ATIS").</summary>
    private static (string Role, bool Approach) Role(string use)
    {
        string u = use.ToUpperInvariant();
        bool apch = u.Contains("APCH"), dep = u.Contains("DEP");
        if (apch && dep) return ("Approach/Departure", true);
        if (apch) return ("Approach", true);
        if (dep && !u.Contains(" DP")) return ("Departure", true);
        if (u.StartsWith("CLASS B") || u.StartsWith("CLASS C") || u.StartsWith("TRSA")) return ($"Approach ({Nice(use)})", true);
        if (u.StartsWith("LCL")) return ("Tower", false);
        if (u.StartsWith("GND")) return ("Ground", false);
        if (u.StartsWith("CD")) return ("Clearance Delivery", false);
        if (u.Contains("D-ATIS")) return ("D-ATIS", false);
        if (u.Contains("ATIS")) return ("ATIS", false);
        if (u.Contains("CTAF")) return ("CTAF", false);
        if (u.Contains("UNICOM")) return ("UNICOM", false);
        if (u.StartsWith("EMERG")) return ("Emergency", false);
        if (u.Contains("PMSV")) return ("Military weather (PMSV)", false);
        if (u == "PTD") return ("Pilot-to-dispatcher", false);
        if (u.Contains("COMD POST")) return ("Command post", false);
        if (u.Contains("RAMP")) return ("Ramp", false);
        if (u.Contains("RANGE")) return ("Range control", false);
        if (u.Contains("OPS")) return ("Ops", false);
        return (Nice(use), false);
    }

    private static readonly Dictionary<string, string> Artccs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ZAB"] = "Albuquerque", ["ZAN"] = "Anchorage", ["ZAU"] = "Chicago", ["ZBW"] = "Boston", ["ZDC"] = "Washington",
        ["ZDV"] = "Denver", ["ZFW"] = "Fort Worth", ["ZHN"] = "Honolulu", ["ZHU"] = "Houston", ["ZID"] = "Indianapolis",
        ["ZJX"] = "Jacksonville", ["ZKC"] = "Kansas City", ["ZLA"] = "Los Angeles", ["ZLC"] = "Salt Lake", ["ZMA"] = "Miami",
        ["ZME"] = "Memphis", ["ZMP"] = "Minneapolis", ["ZNY"] = "New York", ["ZOA"] = "Oakland", ["ZOB"] = "Cleveland",
        ["ZSE"] = "Seattle", ["ZSU"] = "San Juan", ["ZTL"] = "Atlanta", ["ZUA"] = "Guam", ["ZAK"] = "Oakland Oceanic",
    };

    private static string ArtccName(string id) => Artccs.TryGetValue(id, out var name) ? name : id;

    private static readonly HashSet<string> KeepUpper = new(StringComparer.OrdinalIgnoreCase)
    {
        "ATIS", "CTAF", "UNICOM", "RCAG", "RCO", "FSS", "VOR", "VORTAC", "VOR/DME", "NDB", "NDB/DME", "TACAN", "DME", "ILS",
        "AWOS", "ASOS", "ARTCC", "TRACON", "AFB", "ANG", "NAS", "NAF", "MCAS", "AAF", "LLC", "II", "III", "VI", "VII",
        "IC", "DP", "RNAV", "STAR", "HIGH", "LOW", "ARR", "DEP", "RWY", "SW", "SE", "NE", "NW",
    };

    /// <summary>"JOHN F KENNEDY INTL" → "John F Kennedy Intl", keeping aviation abbreviations in capitals.</summary>
    internal static string Nice(string text)
    {
        if (text.Length == 0)
            return text;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            if (KeepUpper.Contains(w) || w.Any(char.IsDigit) || w.Contains('-') && w.Length <= 6 || IsAbbreviation(w))
                continue;
            words[i] = char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant();
        }
        return string.Join(' ', words);
    }

    // Short words with no vowels are abbreviations ("RF", "LLC"), except the place-name ones read as words
    private static bool IsAbbreviation(string w) => w.Length is >= 2 and <= 3
        && !w.Any(ch => "AEIOUYaeiouy".Contains(ch))
        && w.ToUpperInvariant() is not ("ST" or "MT" or "FT" or "PT");

    /// <summary>RFC 4180 records: quoted fields may hold commas, doubled quotes and line breaks.</summary>
    internal static IEnumerable<string[]> Csv(TextReader reader)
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
                if (ch == '"')
                {
                    if (reader.Peek() == '"') { field.Append('"'); reader.Read(); }
                    else quoted = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"') quoted = true;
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
}
