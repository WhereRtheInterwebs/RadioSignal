using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>A probe build ready to send (build-probe-update.ps1 wrote it, with its manifest).</summary>
public sealed record ProbeUpdateBundle(string Version, string Runtime, string Path, long Size, DateTimeOffset? BuiltAt);

public enum ProbeUpdatePhase { Checking, Ready, Sending, Installing, Done, Failed }

/// <summary>Where an update of one probe stands, for the Probes page.</summary>
public sealed record ProbeUpdateStatus(ProbeUpdatePhase Phase, string Message, ProbeUpdateInfo? Info = null, ProbeUpdateBundle? Bundle = null,
    long Sent = 0, long Total = 0, bool Succeeded = false)
{
    public bool Working => Phase is ProbeUpdatePhase.Checking or ProbeUpdatePhase.Sending or ProbeUpdatePhase.Installing;

    /// <summary>The bundle on offer is newer than what the probe runs (<see cref="ProbeVersion"/>).</summary>
    public bool UpdateAvailable => Bundle != null && Info != null && ProbeVersion.IsNewer(Bundle.Version, Info.Version);
}

/// <summary>
/// Updates paired Linux probes' software over the LAN (<see cref="ProbeUpdateClient"/>): finds the bundle that
/// build-probe-update.ps1 made (in <c>Probe:UpdateFolder</c>, default the repo's <c>publish\probe-update</c>), signs it
/// with this desktop's update key, sends it to the probe, then follows the probe's root helper until it reports the
/// new version running (or that it rolled back). Only paired probes with a LAN key can be updated: the update link
/// uses the same handshake as the LAN probe link.
/// </summary>
public sealed class ProbeUpdateService
{
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions ManifestJson = new() { PropertyNameCaseInsensitive = true };

    private readonly ProbeDeviceRegistry _registry;
    private readonly ProbeLanDialer _dialer;
    private readonly RadioSignal.RadioPipeline _pipeline;
    private readonly ProbeReleaseService _releases;
    private readonly ILogger<ProbeUpdateService> _logger;
    private readonly ProbeUpdateKey _key;
    private readonly ConcurrentDictionary<string, ProbeUpdateStatus> _status = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();

    public ProbeUpdateService(ProbeDeviceRegistry registry, ProbeLanDialer dialer, RadioSignal.RadioPipeline pipeline, ProbeReleaseService releases, ProbeUpdateKey key, IConfiguration configuration, IWebHostEnvironment environment,
        ILogger<ProbeUpdateService> logger)
    {
        _registry = registry;
        _dialer = dialer;
        _pipeline = pipeline;
        _releases = releases;
        _logger = logger;
        Folder = configuration["Probe:UpdateFolder"] is { Length: > 0 } folder ? folder : DefaultFolder(environment.ContentRootPath);
        _key = key;
        registry.DeviceRemoved += id => _status.TryRemove(id, out _);
    }

    /// <summary>Where bundles are looked for.</summary>
    public string Folder { get; }

    /// <summary>The public half of this desktop's update key, which probes pin (made on first use).</summary>
    public string SignerPublicPath => _key.PublicPath;

    /// <summary>A short fingerprint of this desktop's update key, as probes report a pin mismatch.</summary>
    public string SignerFingerprint => _key.Signer.Fingerprint;

    /// <summary>Raised (on any thread) when an update's state changes.</summary>
    public event Action? Changed;

    public ProbeUpdateStatus? StatusOf(string deviceId) => _status.TryGetValue(deviceId, out var status) ? status : null;

    public void Dismiss(string deviceId)
    {
        if (StatusOf(deviceId) is { Working: false })
            _status.TryRemove(deviceId, out _);
        Changed?.Invoke();
    }

    /// <summary>The repo's publish\probe-update (when the desktop runs from a checkout), else LocalAppData\RadioSignal\probe-update.</summary>
    private static string DefaultFolder(string contentRoot)
    {
        for (var dir = new DirectoryInfo(contentRoot); dir != null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "RadioSignalProbe.Host")))
                return Path.Combine(dir.FullName, "publish", "probe-update");
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "probe-update");
    }

    /// <summary>
    /// The newest bundle for <paramref name="runtime"/>: one built here (<see cref="Folder"/>, by build-probe-update.ps1)
    /// or one downloaded from the project's releases (<see cref="ProbeReleaseService"/>); null when there's neither.
    /// </summary>
    public ProbeUpdateBundle? BundleFor(string runtime)
    {
        var local = ReadBundle(Folder, runtime);
        var released = ReadBundle(_releases.Folder, runtime);
        if (local == null || released == null)
            return local ?? released;
        return ProbeVersion.IsNewer(released.Version, local.Version) ? released : local;
    }

    private ProbeUpdateBundle? ReadBundle(string folder, string runtime)
    {
        string manifest = Path.Combine(folder, $"radiosignal-probe-{runtime}.json");
        try
        {
            if (!File.Exists(manifest))
                return null;
            var m = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifest).TrimStart('\uFEFF'), ManifestJson);
            if (m == null || string.IsNullOrEmpty(m.File) || !string.Equals(m.Runtime, runtime, StringComparison.OrdinalIgnoreCase))
                return null;
            var file = new FileInfo(Path.Combine(folder, Path.GetFileName(m.File)));
            return file.Exists && ProbeUpdateSigner.IsSafeVersion(m.Version)
                ? new ProbeUpdateBundle(m.Version!, m.Runtime!, file.FullName, file.Length, m.BuiltAt)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Probe update manifest {Path}: {Message}", manifest, ex.Message);
            return null;
        }
    }

    private sealed record Manifest(string? Version, string? Runtime, string? File, DateTimeOffset? BuiltAt);

    private readonly ConcurrentDictionary<string, (DateTime At, ProbeUpdateBundle? Bundle)> _bundleCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The newer build for a paired probe, from what it said it runs when it last connected (<see cref="ProbeDevice.About"/>),
    /// without dialing it; null when it's up to date, can't update, or hasn't said. The Probes page renders this every
    /// second, so the bundle folder is read at most every few seconds.
    /// </summary>
    public ProbeUpdateBundle? AvailableFor(ProbeDevice device)
    {
        if (device.About is not { CanUpdate: true, Runtime: { Length: > 0 } runtime } about)
            return null;
        var now = DateTime.UtcNow;
        if (!_bundleCache.TryGetValue(runtime, out var cached) || now - cached.At > TimeSpan.FromSeconds(5))
            _bundleCache[runtime] = cached = (now, BundleFor(runtime));
        return cached.Bundle is { } bundle && ProbeVersion.IsNewer(bundle.Version, about.Version) ? bundle : null;
    }

    /// <summary>
    /// An update can get to <paramref name="device"/>: over a link it has now that takes updates (LAN or not, whoever
    /// dialed), or by dialing it on the LAN.
    /// </summary>
    public bool CanReach(ProbeDevice device) =>
        _pipeline.UpdateLinkOf(device.DeviceId) != null ||
        (device.LanKey != null && !string.IsNullOrEmpty(device.LanAddress) && device.Mode != ProbeLinkMode.Wan);

    /// <summary>Asks the probe what it runs and, when the build here is newer, sends it (<see cref="CheckAsync"/>, then <see cref="UpdateAsync"/>).</summary>
    public async Task UpdateNowAsync(string deviceId)
    {
        await CheckAsync(deviceId);
        if (StatusOf(deviceId) is { UpdateAvailable: true })
            await UpdateAsync(deviceId);
    }

    /// <summary>Asks the probe what it runs, and finds the bundle for it.</summary>
    public async Task CheckAsync(string deviceId)
    {
        if (StatusOf(deviceId) is { Working: true })
            return;
        Set(deviceId, new ProbeUpdateStatus(ProbeUpdatePhase.Checking, "Asking the probe what it runs…"));
        try
        {
            var info = await Task.Run(() => Query(deviceId));
            if (info.CanUpdate)
                await _releases.EnsureAsync(info.Runtime, info.Version);
            var bundle = BundleFor(info.Runtime);
            string message = !info.CanUpdate ? info.Reason ?? "This probe can't install updates."
                : info.Busy ? "The probe is installing an update now."
                : bundle == null ? $"{ProbeVersion.Short(info.Version)}: no {info.Runtime} probe build here yet{(_releases.Error != null ? $" ({_releases.Error})" : "")}"
                : ProbeVersion.Compare(bundle.Version, info.Version) switch
                {
                    > 0 => $"{ProbeVersion.Short(info.Version)} → {ProbeVersion.Short(bundle.Version)}",
                    0 when bundle.Version == info.Version => $"Up to date ({ProbeVersion.Short(info.Version)})",
                    0 => $"{ProbeVersion.Short(info.Version)}: the build here is the same version from another commit",
                    _ => $"{ProbeVersion.Short(info.Version)}: the build here ({ProbeVersion.Short(bundle.Version)}) is older",
                };
            Set(deviceId, new ProbeUpdateStatus(ProbeUpdatePhase.Ready, message, info, info.CanUpdate && !info.Busy ? bundle : null));
        }
        catch (Exception ex)
        {
            Set(deviceId, new ProbeUpdateStatus(ProbeUpdatePhase.Failed, Explain(ex)));
        }
    }

    /// <summary>Sends the bundle <see cref="CheckAsync"/> found and follows the install to the end.</summary>
    public async Task UpdateAsync(string deviceId)
    {
        if (StatusOf(deviceId) is not { Phase: ProbeUpdatePhase.Ready, Bundle: { } bundle, Info: { } before })
            return;
        var cts = new CancellationTokenSource();
        if (!_running.TryAdd(deviceId, cts))
            return;
        try
        {
            Set(deviceId, new ProbeUpdateStatus(ProbeUpdatePhase.Sending, $"Signing {bundle.Version}…", before, bundle, 0, bundle.Size));
            string staged = await Task.Run(() =>
            {
                string sha;
                using (var file = File.OpenRead(bundle.Path))
                    sha = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
                var offer = _key.Signer.Sign(bundle.Version, bundle.Runtime, bundle.Size, sha);
                using var stream = File.OpenRead(bundle.Path);
                var lastShown = DateTime.MinValue;
                void Progress(long sent)
                {
                    if ((DateTime.UtcNow - lastShown).TotalMilliseconds < 250 && sent < bundle.Size)
                        return;
                    lastShown = DateTime.UtcNow;
                    Set(deviceId, new ProbeUpdateStatus(ProbeUpdatePhase.Sending, $"Sending {bundle.Version}…", before, bundle, sent, bundle.Size));
                }
                // Over the probe's own link when it has one (however it runs), else a LAN dial
                if (_pipeline.UpdateLinkOf(deviceId) is { } link)
                    return ProbeUpdateClient.Push(link, offer, stream, Progress, cts.Token);
                var (host, port, serverId, lanKeyFor) = Target(deviceId);
                return ProbeUpdateClient.Push(host, port, serverId, lanKeyFor, deviceId, offer, stream, Progress, cts.Token, _registry.ServerName);
            }, cts.Token);
            _logger.LogInformation("Probe {Device}: {Message}", deviceId, staged);

            Set(deviceId, new ProbeUpdateStatus(ProbeUpdatePhase.Installing, "Sent. The probe is installing it and restarting…", before, bundle, bundle.Size, bundle.Size));
            var outcome = await WaitForInstall(deviceId, before.LastResult, bundle, cts.Token);
            Set(deviceId, outcome);
            if (outcome.Succeeded)
                _ = _dialer.ScanAsync(); // the restart dropped the probe's LAN link: dial it again
        }
        catch (OperationCanceledException)
        {
            Set(deviceId, new ProbeUpdateStatus(ProbeUpdatePhase.Failed, "Cancelled. Nothing was installed unless the probe had the whole bundle.", before, bundle));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Probe {Device} update failed: {Message}", deviceId, ex.Message);
            Set(deviceId, new ProbeUpdateStatus(ProbeUpdatePhase.Failed, Explain(ex), before, bundle));
        }
        finally
        {
            _running.TryRemove(deviceId, out _);
            cts.Dispose();
        }
    }

    public void Cancel(string deviceId)
    {
        if (_running.TryGetValue(deviceId, out var cts) && StatusOf(deviceId)?.Phase == ProbeUpdatePhase.Sending)
            cts.Cancel();
    }

    /// <summary>Asks the probe every few seconds (it's restarting, so most fail at first) until its helper reports.</summary>
    private async Task<ProbeUpdateStatus> WaitForInstall(string deviceId, ProbeUpdateResult? previous, ProbeUpdateBundle bundle, CancellationToken token)
    {
        var until = DateTime.UtcNow + InstallTimeout;
        ProbeUpdateInfo? last = null;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(TimeSpan.FromSeconds(4), token);
            try
            {
                last = await Task.Run(() => Query(deviceId), token);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ProbeLanException or TimeoutException or InvalidOperationException)
            {
                continue; // stopped, unpacking, or starting (a probe that dials in has no link until it's back)
            }
            if (last.LastResult is { } result && result != previous && !last.Busy)
            {
                return result.Installed && last.Version == bundle.Version
                    ? new ProbeUpdateStatus(ProbeUpdatePhase.Done, $"Updated: it runs {last.Version}.", last, Succeeded: true)
                    : new ProbeUpdateStatus(ProbeUpdatePhase.Failed, result.Outcome switch
                    {
                        "rolled-back" => $"{result.Version} didn't start, so the probe went back to {last.Version}. {result.Message}",
                        _ => $"Not installed: {result.Message}",
                    }, last);
            }
        }
        return new ProbeUpdateStatus(ProbeUpdatePhase.Failed,
            last == null ? "No word from the probe for 5 minutes. It may still be restarting: check again shortly." : $"The probe still runs {last.Version} after 5 minutes.", last);
    }

    private ProbeUpdateInfo Query(string deviceId)
    {
        if (_pipeline.UpdateLinkOf(deviceId) is { } link)
            return ProbeUpdateClient.QueryInfo(link, TimeSpan.FromSeconds(6));
        var (host, port, serverId, lanKeyFor) = Target(deviceId);
        return ProbeUpdateClient.QueryInfo(host, port, serverId, lanKeyFor, deviceId, TimeSpan.FromSeconds(6), _registry.ServerName);
    }

    private (string Host, int Port, string ServerId, Func<string, string?> LanKeyFor) Target(string deviceId)
    {
        var device = _registry.Find(deviceId) ?? throw new InvalidOperationException("That probe isn't paired any more.");
        if (device.LanKey == null || string.IsNullOrEmpty(device.LanAddress) || device.Mode == ProbeLinkMode.Wan)
            throw new InvalidOperationException($"{device.Name} isn't connected: connect it, then update it.");
        var (host, port) = ProbeAddress.LanEndpoint(device.LanAddress);
        return (host, port, _registry.ServerId, id => _registry.Find(id)?.LanKey);
    }

    private static string Explain(Exception ex) => ex switch
    {
        ProbeLanException lan => lan.Message,
        System.Net.Sockets.SocketException socket => $"Can't reach the probe on the LAN ({socket.SocketErrorCode}).",
        _ => ex.Message,
    };

    private void Set(string deviceId, ProbeUpdateStatus status)
    {
        _status[deviceId] = status;
        try { Changed?.Invoke(); } catch (Exception ex) { _logger.LogWarning("ProbeUpdateService.Changed: {Message}", ex.Message); }
    }
}
