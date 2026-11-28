using System.Collections.Concurrent;

namespace RadioSignalUI.Services.MapTiles;

/// <summary>Progress of saving an area of the map for offline use.</summary>
public sealed record MapDownloadStatus(bool Running, int Done, int Total, int Fetched, int Failed, string Message);

/// <summary>
/// OpenStreetMap tiles for the app's maps, served from this computer. Every tile a map shows is kept under
/// LocalAppData/RadioSignal/map-tiles, so a place looked at once still has a map with no internet; a tile is fetched
/// again after a month when online, and the old copy is used whenever fetching fails. An area around Home can also
/// be saved ahead of time, within the limits of the OpenStreetMap tile usage policy (zoom 12 at most, two
/// connections, no more than a few thousand tiles).
/// </summary>
public sealed class MapTileCache
{
    public const string RoutePrefix = "/map-tiles/osm";
    /// <summary>What the browser maps ask for (Leaflet's tile URL template).</summary>
    public const string UrlTemplate = RoutePrefix + "/{z}/{x}/{y}.png";

    /// <summary>Deepest zoom saved ahead of time: OSM forbids bulk downloads at zoom 13 and beyond.</summary>
    public const int MaxDownloadZoom = 12;
    /// <summary>Most tiles one area download may fetch.</summary>
    public const int MaxDownloadTiles = 4000;
    /// <summary>Within this radius the area download goes down to <see cref="MaxDownloadZoom"/>; beyond it, to zoom 10.</summary>
    public const double DetailRadiusNm = 30;

    private const string Upstream = "https://tile.openstreetmap.org";
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(30);
    private static readonly TimeSpan OfflineBackoff = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(4);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inflight = new();
    private DateTime _offlineUntil;
    private CancellationTokenSource? _downloadCts;
    private (int Files, long Bytes)? _usage;

    /// <param name="contact">
    /// A URL or address for the User-Agent. The tile policy asks for one, and OSM answers requests without it with
    /// an "Access blocked" picture.
    /// </param>
    public MapTileCache(string? directory = null, string? contact = null, HttpMessageHandler? handler = null)
    {
        Directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "map-tiles", "osm");
        System.IO.Directory.CreateDirectory(Directory);
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(15);
        // The tile policy asks for a User-Agent that names the application and says how to reach its author
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            string.IsNullOrWhiteSpace(contact) ? "RadioSignal/1.0" : $"RadioSignal/1.0 (+{contact.Trim()})");
    }

    public string Directory { get; }

    /// <summary>Why OpenStreetMap refused the last tile request, or null when it is answering.</summary>
    public string? Blocked { get; private set; }

    public MapDownloadStatus Download { get; private set; } = new(false, 0, 0, 0, 0, "");

    /// <summary>True while tile fetches are failing (no internet): the maps run on what is saved here.</summary>
    public bool Offline => DateTime.UtcNow < _offlineUntil;

    /// <summary>Raised as an area download progresses, and when the cache is cleared.</summary>
    public event Action? Changed;

    public static bool IsValid(int z, int x, int y) => z is >= 0 and <= 19 && x >= 0 && y >= 0 && x < 1 << z && y < 1 << z;

    private string PathFor(int z, int x, int y) => Path.Combine(Directory, z.ToString(), x.ToString(), y + ".png");

    /// <summary>The tile, from here when it is fresh or the internet is unreachable, otherwise fetched and kept. Null when neither has it.</summary>
    public async Task<byte[]?> GetAsync(int z, int x, int y, CancellationToken cancel = default)
    {
        if (!IsValid(z, x, y)) return null;
        string path = PathFor(z, x, y);
        var info = new FileInfo(path);
        if (info.Exists && (DateTime.UtcNow - info.LastWriteTimeUtc < Fresh || Offline))
            return await ReadAsync(path, cancel);
        var fetched = Offline ? null : await FetchAsync(z, x, y, path);
        return fetched ?? (info.Exists ? await ReadAsync(path, cancel) : null);
    }

    private static async Task<byte[]?> ReadAsync(string path, CancellationToken cancel)
    {
        try { return await File.ReadAllBytesAsync(path, cancel); }
        catch (IOException) { return null; }
    }

    /// <summary>One request per tile however many maps ask for it at once.</summary>
    private Task<byte[]?> FetchAsync(int z, int x, int y, string path)
    {
        string key = $"{z}/{x}/{y}";
        return _inflight.GetOrAdd(key, k => Task.Run(async () =>
        {
            try { return await FetchCoreAsync(key, path); }
            finally { _inflight.TryRemove(key, out _); }
        }));
    }

    private async Task<byte[]?> FetchCoreAsync(string key, string path)
    {
        await _gate.WaitAsync();
        try
        {
            using var response = await _http.GetAsync($"{Upstream}/{key}.png");
            // A refused client gets a 200 with an "Access blocked" picture and an x-blocked header: never keep that
            if (!response.IsSuccessStatusCode || response.Headers.Contains("x-blocked"))
            {
                if (response.Headers.TryGetValues("x-blocked", out var why))
                {
                    // Refused: stop asking for a while rather than repeat it for every tile
                    Blocked = string.Join(" ", why);
                    _offlineUntil = DateTime.UtcNow + TimeSpan.FromMinutes(5);
                }
                return null;
            }
            Blocked = null;
            byte[] bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0) return null;
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, path, overwrite: true);
            _usage = null;
            return bytes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            // No internet (or OSM unreachable): stop trying for a while, so a map full of tiles doesn't wait on each
            if (ex is HttpRequestException or TaskCanceledException) _offlineUntil = DateTime.UtcNow + OfflineBackoff;
            return null;
        }
        finally { _gate.Release(); }
    }

    // ---- saving an area ahead of time ---------------------------------------------------------------------------

    /// <summary>
    /// The tiles that cover <paramref name="radiusNm"/> around a point: zooms 0–10 over the whole circle and zooms
    /// 11–12 within <see cref="DetailRadiusNm"/>, the street detail around the receiver.
    /// </summary>
    public static List<(int Z, int X, int Y)> AreaTiles(double lat, double lon, double radiusNm)
    {
        var tiles = new List<(int, int, int)>();
        for (int z = 0; z <= MaxDownloadZoom; z++)
        {
            double r = z <= 10 ? radiusNm : Math.Min(radiusNm, DetailRadiusNm);
            double dLat = r / 60.0, dLon = r / 60.0 / Math.Max(0.05, Math.Cos(lat * Math.PI / 180));
            var (x0, y0) = TileAt(z, Math.Min(85.05, lat + dLat), lon - dLon);
            var (x1, y1) = TileAt(z, Math.Max(-85.05, lat - dLat), lon + dLon);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    tiles.Add((z, ((x % (1 << z)) + (1 << z)) % (1 << z), y));
        }
        return tiles.Distinct().ToList();
    }

    private static (int X, int Y) TileAt(int z, double lat, double lon)
    {
        int n = 1 << z;
        double rad = lat * Math.PI / 180;
        int x = (int)Math.Floor((lon + 180) / 360 * n);
        int y = (int)Math.Floor((1 - Math.Log(Math.Tan(rad) + 1 / Math.Cos(rad)) / Math.PI) / 2 * n);
        return (x, Math.Clamp(y, 0, n - 1));
    }

    /// <summary>Saves the tiles around a point that aren't here yet, in the background, with two connections.</summary>
    public void StartDownload(double lat, double lon, double radiusNm)
    {
        if (Download.Running) return;
        var tiles = AreaTiles(lat, lon, radiusNm);
        if (tiles.Count > MaxDownloadTiles)
        {
            Download = new(false, 0, tiles.Count, 0, 0, $"{tiles.Count:N0} tiles is more than the {MaxDownloadTiles:N0} allowed at once: choose a smaller radius");
            Changed?.Invoke();
            return;
        }
        var cts = _downloadCts = new CancellationTokenSource();
        Download = new(true, 0, tiles.Count, 0, 0, "Starting…");
        Changed?.Invoke();
        _ = Task.Run(() => DownloadAsync(tiles, cts.Token));
    }

    public void CancelDownload() => _downloadCts?.Cancel();

    private async Task DownloadAsync(List<(int Z, int X, int Y)> tiles, CancellationToken cancel)
    {
        int done = 0, fetched = 0, failed = 0, next = -1;
        var lastReport = DateTime.MinValue;
        void Report(bool force = false)
        {
            if (!force && DateTime.UtcNow - lastReport < TimeSpan.FromMilliseconds(400)) return;
            lastReport = DateTime.UtcNow;
            Download = new(true, done, tiles.Count, fetched, failed, $"Saving the map: {done:N0} of {tiles.Count:N0} tiles");
            Changed?.Invoke();
        }
        async Task Worker()
        {
            int i;
            while (!cancel.IsCancellationRequested && (i = Interlocked.Increment(ref next)) < tiles.Count)
            {
                var (z, x, y) = tiles[i];
                string path = PathFor(z, x, y);
                var info = new FileInfo(path);
                if (!info.Exists || DateTime.UtcNow - info.LastWriteTimeUtc >= Fresh)
                {
                    if (await FetchAsync(z, x, y, path) != null) Interlocked.Increment(ref fetched);
                    else Interlocked.Increment(ref failed);
                    if (Offline) break;
                }
                Interlocked.Increment(ref done);
                Report();
            }
        }
        try { await Task.WhenAll(Worker(), Worker()); }
        catch (Exception ex) { failed++; Console.WriteLine($"[MapTiles] Download failed: {ex.Message}"); }
        string message = cancel.IsCancellationRequested ? $"Stopped after {done:N0} of {tiles.Count:N0} tiles"
            : Offline ? $"No internet: stopped after {done:N0} of {tiles.Count:N0} tiles"
            : failed > 0 ? $"Saved {tiles.Count - failed:N0} of {tiles.Count:N0} tiles ({failed:N0} failed)"
            : $"Saved: all {tiles.Count:N0} tiles are on this computer ({fetched:N0} new)";
        Download = new(false, done, tiles.Count, fetched, failed, message);
        _usage = null;
        Changed?.Invoke();
    }

    // ---- housekeeping -------------------------------------------------------------------------------------------

    /// <summary>How many tiles are saved and their size (counted once, then again after changes).</summary>
    public (int Files, long Bytes) Usage()
    {
        if (_usage is { } u) return u;
        int files = 0;
        long bytes = 0;
        try
        {
            foreach (var f in new DirectoryInfo(Directory).EnumerateFiles("*.png", SearchOption.AllDirectories))
            {
                files++;
                bytes += f.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _usage = (files, bytes);
        return (files, bytes);
    }

    /// <summary>Deletes every saved tile.</summary>
    public void Clear()
    {
        if (Download.Running) return;
        try
        {
            foreach (var dir in new DirectoryInfo(Directory).EnumerateDirectories())
                dir.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[MapTiles] Could not clear: {ex.Message}");
        }
        _usage = null;
        Download = new(false, 0, 0, 0, 0, "");
        Changed?.Invoke();
    }
}
