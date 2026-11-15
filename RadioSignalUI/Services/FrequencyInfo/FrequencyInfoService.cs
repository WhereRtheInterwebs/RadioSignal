using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>Where the receiver is and how far to look; saved beside the FCC data.</summary>
public sealed record FrequencyInfoSettings
{
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }

    /// <summary>Licensed sites (two-way radio, marine, aviation) farther than this are not offered.</summary>
    public double LicenceRadiusKm { get; init; } = 80;

    /// <summary>AM/FM/TV stations within this distance are fetched (once) and offered.</summary>
    public double BroadcastRadiusKm { get; init; } = 150;

    /// <summary>FAA ground stations (towers, centre sites, ATIS) within this distance are offered; they sit high and carry far.</summary>
    public double AviationRadiusKm { get; init; } = 150;

    /// <summary>ULS files keep only sites within this distance of the location when imported.</summary>
    public double ImportRadiusKm { get; init; } = 250;

    /// <summary>When off, nothing is fetched; only data already on disk answers.</summary>
    public bool AllowOnline { get; init; } = true;

    [System.Text.Json.Serialization.JsonIgnore]
    public GeoPoint? Home => Latitude is double lat && Longitude is double lon && new GeoPoint(lat, lon) is { IsValid: true } p ? p : null;
}

/// <summary>
/// Answers "what is this frequency, here?" for every page, from three sources merged and ranked: the built-in
/// band plan (offline), imported FCC ULS licence files (offline once downloaded) and the FCC's broadcast lists
/// (one request per service and place, cached for a month). Pages that render synchronously use
/// <see cref="Peek"/>, which answers from memory and computes in the background on a miss.
/// </summary>
public sealed class FrequencyInfoService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _settingsPath;
    private readonly string _zipDir;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<(long, int, string), FrequencyAnswer> _answers = new();
    private readonly ConcurrentDictionary<(long, int, string), Task> _pending = new();
    private readonly ConcurrentDictionary<string, UlsJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private int _generation;

    public FrequencyInfoService(string? dataDirectory = null, HttpMessageHandler? handler = null)
    {
        DataDirectory = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "fcc");
        Directory.CreateDirectory(DataDirectory);
        _settingsPath = Path.Combine(DataDirectory, "settings.json");
        _zipDir = Path.Combine(DataDirectory, "uls");
        Directory.CreateDirectory(_zipDir);
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("RadioSignal/1.0");
        Settings = LoadSettings();
        Uls = new UlsStore(Path.Combine(DataDirectory, "uls.db"));
        Broadcast = new BroadcastDirectory(Path.Combine(DataDirectory, "broadcast"), _http);
        Faa = new FaaDirectory(Path.Combine(DataDirectory, "faa"), _http);
    }

    public string DataDirectory { get; }
    public FrequencyInfoSettings Settings { get; private set; }
    public UlsStore Uls { get; }
    public BroadcastDirectory Broadcast { get; }
    public FaaDirectory Faa { get; }

    /// <summary>Downloads the FAA's current 28-day cycle if it isn't here yet (one small file per cycle).</summary>
    public async Task UpdateFaaAsync()
    {
        if (!Settings.AllowOnline)
            return;
        await Faa.UpdateAsync(() => Changed?.Invoke());
        Invalidate();
    }

    public void RemoveFaa()
    {
        Faa.Remove();
        Invalidate();
    }

    /// <summary>Raised when an answer computed in the background is ready, or the data or settings change.</summary>
    public event Action? Changed;

    public void UpdateSettings(FrequencyInfoSettings settings)
    {
        Settings = settings;
        try
        {
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[FrequencyInfo] Could not save settings: {ex.Message}");
        }
        Invalidate();
    }

    /// <summary>
    /// Everything known about a frequency. Location defaults to the saved one; without either, only the band plan
    /// answers. Broadcast stations are fetched from the FCC only when none are cached for this place.
    /// </summary>
    public async Task<FrequencyAnswer> LookupAsync(FrequencyQuery query, CancellationToken cancel = default)
    {
        double mhz = query.FrequencyMHz;
        var plan = BandPlan.Lookup(mhz, query.BandwidthHz / 1000);
        var at = query.Location ?? Settings.Home;
        if (at is not GeoPoint here)
            return new FrequencyAnswer(query, plan, Array.Empty<FrequencyMatch>());

        var candidates = new List<FrequencyMatch>();
        if (BandPlan.BroadcastServiceFor(mhz) is BroadcastService service)
        {
            var stations = await Broadcast.StationsAsync(service, here, Settings.BroadcastRadiusKm, Settings.AllowOnline, cancel: cancel);
            candidates.AddRange(RankBroadcast(stations, query, here));
        }

        // Half the signal's width, at least 2.5 kHz of tuning error, at most 12.5 kHz (a land-mobile channel)
        double tolHz = Math.Clamp(query.BandwidthHz / 2, 2_500, 12_500);
        // NDBs sit 1 kHz apart in the FAA list; a wide tolerance there would name the wrong beacon
        double faaTol = query.FrequencyHz < 2_000_000 ? Math.Min(tolHz, 1_000) : tolHz;
        candidates.AddRange(Faa.Query(query.FrequencyHz, faaTol, here, Settings.AviationRadiusKm));
        candidates.AddRange(Uls.Query(query.FrequencyHz, tolHz, here, Settings.LicenceRadiusKm));
        return new FrequencyAnswer(query, plan, candidates);
    }

    /// <summary>
    /// The answer if it is already known; otherwise null, and it is worked out in the background and
    /// <see cref="Changed"/> fires when it is ready. For pages that render synchronously.
    /// </summary>
    public FrequencyAnswer? Peek(double mhz, double bandwidthKHz, string? callSignHint = null)
    {
        var query = FrequencyQuery.FromMHz(mhz, bandwidthKHz, null, string.IsNullOrWhiteSpace(callSignHint) ? null : callSignHint.Trim());
        var key = (query.FrequencyHz / 100, (int)Math.Round(bandwidthKHz * 10), query.CallSignHint ?? "");
        if (_answers.TryGetValue(key, out var known))
            return known;
        int generation = _generation;
        _pending.GetOrAdd(key, k => Task.Run(async () =>
        {
            try
            {
                var answer = await LookupAsync(query);
                if (generation == _generation)
                    _answers[k] = answer;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FrequencyInfo] Lookup of {mhz} MHz failed: {ex.Message}");
            }
            finally
            {
                _pending.TryRemove(k, out _);
            }
            Changed?.Invoke();
        }));
        return null;
    }

    /// <summary>Re-fetches the broadcast lists for the saved location now (one request per service).</summary>
    public async Task RefreshBroadcastAsync(CancellationToken cancel = default)
    {
        if (Settings.Home is not GeoPoint here)
            return;
        foreach (var service in Enum.GetValues<BroadcastService>())
            await Broadcast.StationsAsync(service, here, Settings.BroadcastRadiusKm, allowOnline: true, forceRefresh: true, cancel);
        Invalidate();
    }

    // ---- ULS files ------------------------------------------------------------------------------------------

    /// <summary>Progress of a download or import running (or just finished) for one ULS file.</summary>
    public sealed class UlsJob
    {
        public required string Code { get; init; }
        public string Message { get; internal set; } = "";
        public bool Running { get; internal set; } = true;
        public string? Error { get; internal set; }
        public long BytesDone { get; internal set; }
        public long? BytesTotal { get; internal set; }
    }

    public UlsJob? Job(string code) => _jobs.TryGetValue(code, out var job) ? job : null;

    public string ZipPath(string code) => Path.Combine(_zipDir, $"l_{code}.zip");

    /// <summary>The FCC's Last-Modified for the zip on disk, or null when there is none.</summary>
    public DateTimeOffset? ZipModified(string code)
    {
        string zip = ZipPath(code);
        return File.Exists(zip) ? File.GetLastWriteTimeUtc(zip) : null;
    }

    /// <summary>
    /// Downloads a ULS file if it is missing or the FCC has a newer one (a conditional request, so an unchanged
    /// file costs one tiny 304), then imports it for the saved location.
    /// </summary>
    public Task DownloadAndImportAsync(string code) => RunJob(code, download: true);

    /// <summary>Imports the zip already on disk again, e.g. after the location moved. Uses no network.</summary>
    public Task ReimportAsync(string code) => RunJob(code, download: false);

    public void RemoveFile(string code)
    {
        Uls.Remove(code);
        try { File.Delete(ZipPath(code)); } catch (IOException) { }
        _jobs.TryRemove(code, out _);
        Invalidate();
    }

    /// <summary>The saved location has moved far enough from where a file was imported that its region is off.</summary>
    public bool NeedsReimport(UlsStore.FileStatus status) =>
        Settings.Home is GeoPoint here && (here.DistanceKm(status.Center) > status.RadiusKm * 0.2
            || Math.Abs(status.RadiusKm - Settings.ImportRadiusKm) > 1);

    private Task RunJob(string code, bool download)
    {
        if (UlsCatalog.Find(code) is not { } file)
            throw new ArgumentException($"Unknown ULS file '{code}'", nameof(code));
        if (_jobs.TryGetValue(code, out var running) && running.Running)
            return Task.CompletedTask;
        var job = new UlsJob { Code = file.Code, Message = "Starting…" };
        _jobs[file.Code] = job;
        Changed?.Invoke();
        return Task.Run(async () =>
        {
            try
            {
                if (Settings.Home is not GeoPoint here)
                    throw new InvalidOperationException("Set your location first: files are imported for the area around it.");
                if (download)
                    await DownloadAsync(file, job);
                else if (!File.Exists(ZipPath(file.Code)))
                    throw new InvalidOperationException("The file isn't downloaded yet.");
                var progress = new Progress<string>(m => { job.Message = m; Changed?.Invoke(); });
                var status = Uls.Import(file.Code, ZipPath(file.Code), here, Settings.ImportRadiusKm, ZipModified(file.Code), progress);
                job.Message = $"Imported {status.Rows:N0} frequencies from {status.Licences:N0} licences";
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
                job.Message = "Failed";
                Console.WriteLine($"[FrequencyInfo] {file.Code}: {ex}");
            }
            finally
            {
                job.Running = false;
                Invalidate();
            }
        });
    }

    private async Task DownloadAsync(UlsCatalog.File file, UlsJob job)
    {
        if (!Settings.AllowOnline)
            throw new InvalidOperationException("Online access is off in the settings.");
        string zip = ZipPath(file.Code);
        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        if (File.Exists(zip))
            request.Headers.IfModifiedSince = File.GetLastWriteTimeUtc(zip);
        job.Message = "Contacting the FCC…";
        Changed?.Invoke();
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            job.Message = "Already the latest file";
            return;
        }
        response.EnsureSuccessStatusCode();
        job.BytesTotal = response.Content.Headers.ContentLength;
        string tmp = zip + ".part";
        await using (var source = await response.Content.ReadAsStreamAsync())
        await using (var target = File.Create(tmp))
        {
            var buffer = new byte[1 << 16];
            int read;
            long lastReport = 0;
            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read));
                job.BytesDone += read;
                if (job.BytesDone - lastReport > 2_000_000)
                {
                    lastReport = job.BytesDone;
                    job.Message = job.BytesTotal is long total
                        ? $"Downloading… {job.BytesDone / 1e6:F0} of {total / 1e6:F0} MB"
                        : $"Downloading… {job.BytesDone / 1e6:F0} MB";
                    Changed?.Invoke();
                }
            }
        }
        File.Move(tmp, zip, overwrite: true);
        // The zip's time is the FCC's Last-Modified, so the next update asks "newer than this?"
        if (response.Content.Headers.LastModified is DateTimeOffset modified)
            File.SetLastWriteTimeUtc(zip, modified.UtcDateTime);
    }

    // ---- ranking ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Broadcast stations on the query's channel, best first: one whose call letters the signal itself sent (RDS),
    /// then by a rough received-strength guess (ERP over distance squared), which favours the big local station
    /// over a far one or a translator.
    /// </summary>
    public static IEnumerable<FrequencyMatch> RankBroadcast(IReadOnlyList<BroadcastStation> stations, FrequencyQuery query, GeoPoint here)
    {
        double mhz = query.FrequencyMHz;
        int? tvChannel = BandPlan.TvChannelAt(mhz);
        string? hint = query.CallSignHint?.Split('-')[0].Trim().ToUpperInvariant();
        return stations
            .Where(s => s.Service switch
            {
                BroadcastService.Tv => s.TvChannel == tvChannel,
                BroadcastService.Am => Math.Abs(s.FrequencyHz - query.FrequencyHz) <= 5_000,
                _ => Math.Abs(s.FrequencyHz - query.FrequencyHz) <= 100_000,
            })
            .Select(s =>
            {
                double km = here.DistanceKm(s.Site);
                bool matched = hint != null && string.Equals(s.BaseCall, hint, StringComparison.OrdinalIgnoreCase);
                // Translators, boosters and low-power FM sit low and fill gaps: without an RDS match, a full-power
                // station a little farther away is the likelier one (10 dB, i.e. about 3× the distance)
                bool filler = s.Service == BroadcastService.Fm && s.Kind is "FX" or "FB" or "FL";
                double score = (matched ? 1000 : 0) + 10 * Math.Log10(Math.Max(0.001, s.PowerKw ?? 0.1) * 1000)
                    - 20 * Math.Log10(Math.Max(1, km)) - (filler ? 10 : 0);
                string kind = s.Service switch
                {
                    BroadcastService.Am => "AM",
                    BroadcastService.Tv => $"TV RF ch {s.TvChannel}",
                    _ => s.Kind switch { "FX" => "FM translator", "FL" => "Low-power FM", "FB" => "FM booster", _ => "FM" },
                };
                string city = string.Join(", ", new[] { s.City, s.State }.Where(x => x.Length > 0));
                return (Score: score, Match: new FrequencyMatch
                {
                    Source = FrequencySource.Broadcast,
                    Title = s.Call,
                    Detail = string.Join(" · ", new[] { kind, city }.Where(x => x.Length > 0)),
                    FrequencyHz = s.FrequencyHz,
                    CallSign = s.Call,
                    Licensee = s.Licensee,
                    Service = kind,
                    Place = city,
                    Site = s.Site,
                    DistanceKm = km,
                    BearingDeg = here.BearingTo(s.Site),
                    PowerWatts = s.PowerKw * 1000,
                    CallSignMatched = matched,
                });
            })
            .OrderByDescending(x => x.Score)
            .Select(x => x.Match);
    }

    private void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        _answers.Clear();
        Changed?.Invoke();
    }

    private FrequencyInfoSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                return JsonSerializer.Deserialize<FrequencyInfoSettings>(File.ReadAllText(_settingsPath)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.WriteLine($"[FrequencyInfo] Could not read settings: {ex.Message}");
        }
        return new FrequencyInfoSettings();
    }
}
