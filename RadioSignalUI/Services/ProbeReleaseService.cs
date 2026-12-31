using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>
/// Keeps the probe builds paired probes need, from this project's GitHub releases: looks for a new release a little
/// after start and when the Probes page opens (at most hourly), and downloads a runtime's bundle only when a paired probe on that runtime runs an
/// older version. <see cref="ProbeUpdateService"/> offers the newest of these and any local build.
/// Settings: Probe:ReleaseRepo ("owner/name", empty turns it off), Probe:CheckReleases (false turns it off),
/// Probe:ReleaseFolder, Probe:ReleaseApi.
/// </summary>
public sealed class ProbeReleaseService : BackgroundService
{
    public const string DefaultRepository = "WhereRtheInterwebs/RadioSignal";

    private static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(20);
    /// <summary>A Probes page opening checks again only after this long (Check now always does).</summary>
    private static readonly TimeSpan Stale = TimeSpan.FromHours(1);

    /// <summary>Between checks a probe connecting doesn't start (GitHub allows 60 unsigned API calls an hour).</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);

    private readonly ProbeDeviceRegistry _registry;
    private readonly ILogger<ProbeReleaseService> _logger;
    private readonly ProbeReleaseClient? _client;
    private int _checking;
    private DateTime _lastStarted = DateTime.MinValue;

    public ProbeReleaseService(IConfiguration configuration, ProbeDeviceRegistry registry, ILogger<ProbeReleaseService> logger)
    {
        _registry = registry;
        _logger = logger;
        Repository = configuration["Probe:ReleaseRepo"] ?? DefaultRepository;
        Folder = configuration["Probe:ReleaseFolder"] is { Length: > 0 } folder ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "probe-releases");
        Enabled = configuration.GetValue("Probe:CheckReleases", true) && Repository.Contains('/');
        if (Enabled)
        {
            var api = new Uri((configuration["Probe:ReleaseApi"] ?? "https://api.github.com").TrimEnd('/') + "/");
            _client = new ProbeReleaseClient(new HttpClient { Timeout = TimeSpan.FromMinutes(10) }, Repository, api);
            // A probe that connects with an older version than the release: fetch its build now, not in hours
            registry.Changed += OnDevicesChanged;
        }
    }

    /// <summary>Where downloaded builds are kept (laid out like publish\probe-update).</summary>
    public string Folder { get; }

    /// <summary>"owner/name" of the repository whose releases are read.</summary>
    public string Repository { get; }

    public bool Enabled { get; }

    /// <summary>The newest probe release found, or null (none yet, or not checked).</summary>
    public ProbeRelease? Latest { get; private set; }

    /// <summary>The newest Android app release found, or null. Phones install it themselves: the desktop only links to it.</summary>
    public ProbeRelease? LatestAndroid { get; private set; }

    public DateTime? CheckedAt { get; private set; }

    /// <summary>Why the last check failed, or null.</summary>
    public string? Error { get; private set; }

    public bool Checking => Volatile.Read(ref _checking) == 1;

    /// <summary>Raised (on any thread) when a check starts or ends.</summary>
    public event Action? Changed;

    /// <summary>Looks for a new release, and downloads the builds paired probes need from it.</summary>
    public async Task CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (_client == null || Interlocked.Exchange(ref _checking, 1) == 1)
            return;
        _lastStarted = DateTime.UtcNow;
        Raise();
        try
        {
            var (latest, android) = await _client.LatestSetAsync(cancellationToken);
            Latest = latest;
            LatestAndroid = android;
            Error = null;
            if (latest != null)
            {
                foreach (string runtime in RuntimesNeeding(latest))
                {
                    if (await _client.DownloadAsync(latest, runtime, Folder, cancellationToken))
                        _logger.LogInformation("Probe build {Version} for {Runtime} is ready ({Folder})", latest.Version, runtime, Folder);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Error = ex is HttpRequestException or TaskCanceledException ? $"Couldn't reach GitHub: {ex.Message}" : ex.Message;
            _logger.LogWarning("Probe release check: {Message}", ex.Message);
        }
        finally
        {
            CheckedAt = DateTime.UtcNow;
            Volatile.Write(ref _checking, 0);
            Raise();
        }
    }

    /// <summary>
    /// For a probe just asked what it runs (Check version): fetches the released build for <paramref name="runtime"/>
    /// when it's newer than <paramref name="installed"/> and not here yet. Failures land in <see cref="Error"/>.
    /// </summary>
    public async Task EnsureAsync(string runtime, string installed, CancellationToken cancellationToken = default)
    {
        if (_client == null)
            return;
        try
        {
            if (Latest == null && DateTime.UtcNow - _lastStarted > Quiet)
                await CheckNowAsync(cancellationToken);
            if (Latest is { } latest && ProbeVersion.IsNewer(latest.Version, installed) && !Have(latest, runtime))
                await _client.DownloadAsync(latest, runtime, Folder, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Error = ex is HttpRequestException or TaskCanceledException ? $"Couldn't reach GitHub: {ex.Message}" : ex.Message;
            _logger.LogWarning("Probe release download: {Message}", ex.Message);
            Raise();
        }
    }

    private bool Have(ProbeRelease release, string runtime)
    {
        try
        {
            string path = Path.Combine(Folder, ProbeReleaseClient.ManifestName(runtime));
            return File.Exists(path) && File.ReadAllText(path).Contains($"\"{release.Version}\"", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>The Probes page opened: checks again when the last check is over an hour old. Doesn't wait for it.</summary>
    public void CheckIfStale()
    {
        if (_client != null && !Checking && DateTime.UtcNow - _lastStarted > Stale)
            _ = CheckNowAsync();
    }

    /// <summary>Runtimes of paired probes that can update and run older than <paramref name="release"/>.</summary>
    private IEnumerable<string> RuntimesNeeding(ProbeRelease release) =>
        _registry.Devices.Select(d => d.About)
            .Where(a => a is { CanUpdate: true, Runtime.Length: > 0 } && ProbeVersion.IsNewer(release.Version, a.Version))
            .Select(a => a!.Runtime).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private void OnDevicesChanged()
    {
        if (Latest is not { } latest || Checking || DateTime.UtcNow - _lastStarted < Quiet)
            return;
        if (RuntimesNeeding(latest).Any(r => !File.Exists(Path.Combine(Folder, ProbeReleaseClient.ManifestName(r)))))
            _ = CheckNowAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_client == null)
            return;
        try
        {
            // Once, soon after start; then when the Probes page opens (no schedule: nothing waits on a new build)
            await Task.Delay(FirstCheck, stoppingToken);
            if (DateTime.UtcNow - _lastStarted > Stale)
                await CheckNowAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Raise()
    {
        try { Changed?.Invoke(); } catch (Exception ex) { _logger.LogWarning("ProbeReleaseService.Changed: {Message}", ex.Message); }
    }
}
