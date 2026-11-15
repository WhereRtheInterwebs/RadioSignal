using System.Globalization;

namespace RadioSignalUI.Services.FrequencyInfo;

public enum BroadcastService { Am, Fm, Tv }

/// <summary>A licensed AM, FM or TV station from the FCC's broadcast query.</summary>
public sealed record BroadcastStation(BroadcastService Service, string Call, long FrequencyHz, int? TvChannel,
    string Kind, string StationClass, string City, string State, string Licensee, GeoPoint Site, double? PowerKw, string FacilityId)
{
    /// <summary>The call letters without the "-FM", "-LP", "-D" style suffix, for matching RDS.</summary>
    public string BaseCall => Call.Split('-')[0].Trim();
}

/// <summary>
/// AM, FM and TV stations near a place, from the FCC's AM/FM/TV query (transition.fcc.gov/fcc-bin/amq, fmq, tvq).
/// One radius query returns every station of that service around the place, so it is made once per service and
/// location and kept on disk for <see cref="MaxAge"/>; every lookup after that is offline. Requests are serialised,
/// spaced out, and a failed one isn't retried for an hour, so the FCC's servers never see a burst from here.
/// </summary>
public sealed class BroadcastDirectory
{
    private static readonly TimeSpan MinSpacing = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromHours(1);

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, DateTime> _failedUtc = new();
    private readonly Dictionary<string, IReadOnlyList<BroadcastStation>> _memory = new();
    private DateTime _lastRequestUtc = DateTime.MinValue;

    public BroadcastDirectory(string cacheDir, HttpClient http)
    {
        _cacheDir = cacheDir;
        _http = http;
        Directory.CreateDirectory(cacheDir);
    }

    /// <summary>How long a cached query is used before it is fetched again.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Counts the requests actually sent to the FCC (for the page, and for tests).</summary>
    public int RequestsSent { get; private set; }

    /// <summary>The cache file and its age for a service at a place, or null when nothing is cached.</summary>
    public (string Path, DateTime FetchedUtc)? Cached(BroadcastService service, GeoPoint at, double radiusKm)
    {
        string path = CachePath(service, at, radiusKm);
        return File.Exists(path) ? (path, File.GetLastWriteTimeUtc(path)) : null;
    }

    /// <summary>
    /// The stations of <paramref name="service"/> within about <paramref name="radiusKm"/> of <paramref name="at"/>:
    /// from memory, else from the disk cache, else (when <paramref name="allowOnline"/>) from one FCC request.
    /// A stale cache is still used if a refresh fails. Empty when nothing is known and nothing can be fetched.
    /// </summary>
    public async Task<IReadOnlyList<BroadcastStation>> StationsAsync(BroadcastService service, GeoPoint at, double radiusKm,
        bool allowOnline, bool forceRefresh = false, CancellationToken cancel = default)
    {
        string path = CachePath(service, at, radiusKm);
        lock (_memory)
            if (!forceRefresh && _memory.TryGetValue(path, out var known) && Fresh(path))
                return known;

        await _gate.WaitAsync(cancel);
        try
        {
            if (!forceRefresh && Fresh(path))
                return Remember(path, Parse(service, await File.ReadAllTextAsync(path, cancel)));

            bool backingOff;
            lock (_failedUtc)
                backingOff = _failedUtc.TryGetValue(path, out var failed) && DateTime.UtcNow - failed < FailureBackoff;
            if (allowOnline && !backingOff)
            {
                try
                {
                    var wait = _lastRequestUtc + MinSpacing - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, cancel);
                    _lastRequestUtc = DateTime.UtcNow;
                    RequestsSent++;
                    string text = await _http.GetStringAsync(QueryUrl(service, Rounded(at), radiusKm), cancel);
                    var stations = Parse(service, text);
                    // An answer with no rows but a message is an error page, not "no stations": keep the old cache
                    if (stations.Count > 0 || !text.Contains("Please modify", StringComparison.OrdinalIgnoreCase))
                    {
                        string tmp = path + ".tmp";
                        await File.WriteAllTextAsync(tmp, text, cancel);
                        File.Move(tmp, path, overwrite: true);
                        return Remember(path, stations);
                    }
                    throw new InvalidOperationException(text.Trim());
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException
                    && !cancel.IsCancellationRequested)
                {
                    lock (_failedUtc)
                        _failedUtc[path] = DateTime.UtcNow;
                    Console.WriteLine($"[FrequencyInfo] FCC {service} query failed: {ex.Message}");
                }
            }
            // Offline, backing off, or the refresh failed: a stale cache is better than nothing
            return File.Exists(path)
                ? Remember(path, Parse(service, await File.ReadAllTextAsync(path, cancel)))
                : Array.Empty<BroadcastStation>();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The FCC query URL: list=4 is the pipe-delimited text output, dist is the radius in km.</summary>
    public static string QueryUrl(BroadcastService service, GeoPoint at, double radiusKm)
    {
        string tool = service switch { BroadcastService.Am => "amq", BroadcastService.Fm => "fmq", _ => "tvq" };
        var (latD, latM, latS) = Dms(Math.Abs(at.Latitude));
        var (lonD, lonM, lonS) = Dms(Math.Abs(at.Longitude));
        var inv = CultureInfo.InvariantCulture;
        return $"https://transition.fcc.gov/fcc-bin/{tool}?list=4&size=9" +
            $"&NS={(at.Latitude >= 0 ? "N" : "S")}&dlat2={latD}&mlat2={latM}&slat2={latS.ToString("F0", inv)}" +
            $"&EW={(at.Longitude >= 0 ? "E" : "W")}&dlon2={lonD}&mlon2={lonM}&slon2={lonS.ToString("F0", inv)}" +
            $"&dist={Math.Round(radiusKm).ToString(inv)}";
    }

    /// <summary>
    /// Parses the list=4 output: one station per line, fields between '|': call, frequency, service, channel, …,
    /// status, city, state, country, file, power, …, facility id, N/S, lat d m s, E/W, lon d m s, licensee, ….
    /// Only licensed stations are kept; AM day and night entries are folded into one.
    /// </summary>
    public static IReadOnlyList<BroadcastStation> Parse(BroadcastService service, string text)
    {
        var stations = new List<BroadcastStation>();
        var seen = new HashSet<(string, long)>();
        foreach (string line in text.Split('\n'))
        {
            string[] f = line.Split('|');
            if (f.Length < 28)
                continue;
            string call = f[1].Trim();
            if (call.Length == 0 || call == "-" || !f[9].Trim().StartsWith("LIC", StringComparison.OrdinalIgnoreCase))
                continue;
            if (GeoPoint.FromDms(f[20], f[21], f[22], f[19]) is not double lat
                || GeoPoint.FromDms(f[24], f[25], f[26], f[23]) is not double lon)
                continue;
            int? channel = int.TryParse(f[4].Trim(), out int ch) ? ch : null;
            long hz;
            string freq = f[2].Trim();
            if (service == BroadcastService.Tv)
            {
                if (channel is not int tvCh || BandPlan.TvChannelLowMHz(tvCh) is not double low)
                    continue;
                hz = (long)Math.Round((low + 3) * 1e6);
            }
            else
            {
                string number = freq.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (!GeoPoint.TryNumber(number, out double value))
                    continue;
                hz = (long)Math.Round(value * (freq.Contains("kHz", StringComparison.OrdinalIgnoreCase) ? 1e3 : 1e6));
            }
            if (!seen.Add((call, hz)))
                continue;
            string power = f[14].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            stations.Add(new BroadcastStation(service, call, hz, channel, f[3].Trim(), f[7].Trim(),
                f[10].Trim(), f[11].Trim(), f[27].Trim(), new GeoPoint(lat, lon),
                GeoPoint.TryNumber(power, out double kw) ? kw : null, f[18].Trim()));
        }
        return stations;
    }

    /// <summary>Queries are made from the place rounded to 0.1° (about 10 km), so small moves reuse the cache.</summary>
    public static GeoPoint Rounded(GeoPoint at) => new(Math.Round(at.Latitude, 1), Math.Round(at.Longitude, 1));

    private string CachePath(BroadcastService service, GeoPoint at, double radiusKm)
    {
        var r = Rounded(at);
        return Path.Combine(_cacheDir, string.Create(CultureInfo.InvariantCulture,
            $"{service.ToString().ToLowerInvariant()}_{r.Latitude:F1}_{r.Longitude:F1}_{Math.Round(radiusKm):F0}km.txt"));
    }

    private bool Fresh(string path) => File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < MaxAge;

    private IReadOnlyList<BroadcastStation> Remember(string path, IReadOnlyList<BroadcastStation> stations)
    {
        lock (_memory)
            _memory[path] = stations;
        return stations;
    }

    private static (int D, int M, double S) Dms(double value)
    {
        // Whole seconds first, so 40.1° comes out as 40 6 0 and never as 40 5 60
        long total = (long)Math.Round(value * 3600);
        return ((int)(total / 3600), (int)(total / 60 % 60), total % 60);
    }
}
