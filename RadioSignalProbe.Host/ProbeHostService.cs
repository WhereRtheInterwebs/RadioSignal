using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RadioSignal.Hardware;
using RadioSignal.Remote;

namespace RadioSignalProbe.Host;

/// <param name="Interactive">Running in a terminal (not as a service): a pairing code can be typed straight in.</param>
internal sealed record ProbeHostOptions(string DataDirectory, string DeviceName, string? Serial, bool Interactive = false);

/// <summary>
/// The probe for the paired desktop, for the life of the process: what the Android app's ProbeRuntime does, without a
/// screen. Waits for a pairing and a HackRF, then dials the desktop (its LAN address first, then its public one) and
/// listens on the LAN for the desktop to dial in; a LAN link takes the radio and the dial-out waits until it ends.
/// A pairing made or forgotten by another process (the <c>pair</c> / <c>unpair</c> commands) is picked up within a
/// few seconds. While no probe runs, the LAN port still answers, so a desktop that dials learns why.
/// </summary>
internal sealed class ProbeHostService : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StatsEvery = TimeSpan.FromSeconds(30);

    private readonly ProbeHostOptions _options;
    private readonly ILogger _logger;
    private readonly ProbeHostStore _store;
    private ProbeOutbox? _outbox;
    private ProbeLanResponder? _responder;
    private ProbeUplink? _uplink;
    private ProbeServer? _server;
    private string? _lastWait;

    public ProbeHostService(ProbeHostOptions options, ILogger<ProbeHostService> logger)
    {
        _options = options;
        _logger = logger;
        _store = new ProbeHostStore(options.DataDirectory);
    }

    private void Log(string line) => _logger.LogInformation("{Line}", line);

    /// <summary>Logs why the probe waits, once per reason (the loop polls every few seconds).</summary>
    private void Waiting(string reason)
    {
        if (reason == _lastWait)
            return;
        _lastWait = reason;
        _logger.LogWarning("{Line}", reason);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        Log($"RadioSignal probe \"{_options.DeviceName}\" (id {_store.DeviceId}), data in {_store.Directory}");
        _outbox = new ProbeOutbox(_store.OutboxDirectory, m => Log($"[outbox] {m}"));
        _ = UploadOutboxAsync(stoppingToken);
        if (_options.Interactive)
            StartCodeReader();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var stamp = _store.PairingStamp;
                var desktop = _store.Load(out string? problem);
                if (desktop == null)
                {
                    StartResponder();
                    Waiting(problem ?? $"Not paired. On the desktop's Probes page, under Connect to a phone on the LAN, connect to {LanAddress.For(ProbeProtocol.DefaultPort) ?? "this machine"}, " +
                        $"then {(_options.Interactive ? "type the code it shows here" : "run: radiosignal-probe pair <code>")}. Or: radiosignal-probe pair \"<pairing link>\"");
                    await WaitForPairingChange(stamp, stoppingToken);
                    continue;
                }

                var hackrf = OpenHackRf();
                if (hackrf == null)
                {
                    StartResponder(); // a desktop that dials learns the probe is stopped
                    await Task.Delay(Poll, stoppingToken);
                    continue;
                }

                _lastWait = null;
                using (hackrf)
                {
                    bool refused = await RunProbe(desktop, hackrf, stamp, stoppingToken);
                    if (refused)
                    {
                        _store.Clear();
                        Waiting($"{desktop.ServerName} no longer accepts this probe. Pair again: on the desktop, open Probes > Pair a phone.");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            StopProbe();
            StopResponder();
            Log("Probe stopped.");
        }
    }

    /// <summary>
    /// Runs the uplink and the LAN listener until the service stops, the pairing file changes, or the desktop refuses
    /// this probe's token (returns true then).
    /// </summary>
    private async Task<bool> RunProbe(PairedDesktop desktop, HackRfDevice hackrf, DateTime? stamp, CancellationToken stoppingToken)
    {
        var endpoint = ProbeAddress.StreamUri(desktop.Address);
        Uri? lanEndpoint = null;
        if (!string.IsNullOrEmpty(desktop.LanAddress))
        {
            try { lanEndpoint = ProbeAddress.StreamUri(desktop.LanAddress); } catch (FormatException) { }
        }

        StopResponder(); // the probe's own listener takes the LAN port over
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ProbeServer? server = null;
        if (desktop.LanIdentity(_options.DeviceName) is { } identity)
            server = new ProbeServer(hackrf, log: m => Log($"[lan] {m}")) { Outbox = _outbox, Identity = identity };

        var uplink = new ProbeUplink(hackrf, endpoint, m => Log($"[probe] {m}"))
        {
            DeviceToken = desktop.DeviceToken,
            CertificateValidation = desktop.CertificateValidator,
            Outbox = _outbox,
            LanEndpoint = lanEndpoint,
            PhoneLanAddress = () => _server is { } listening ? LanAddress.For(listening.Port) : null,
        };
        uplink.StateChanged += () =>
        {
            Log($"[probe] {uplink.StatusMessage}");
            if (uplink.State == ProbeUplinkState.Unpaired)
                refused.TrySetResult();
        };
        uplink.DesktopLanAddressSeen += address => RememberDesktopLanAddress(desktop.ServerId, address);

        if (server != null)
        {
            server.LinkStarted += () =>
            {
                uplink.Suspend(); // frees the radio before the desktop's LAN session uses it
                Log($"[lan] {desktop.ServerName} connected on the LAN");
            };
            server.LinkEnded += () =>
            {
                Log($"[lan] {desktop.ServerName} left the LAN link; dialing it again");
                uplink.Resume();
            };
            try
            {
                server.Start();
            }
            catch (Exception ex)
            {
                Log($"[lan] Can't listen on LAN port {ProbeProtocol.DefaultPort}: {ex.Message}");
                server.Dispose();
                server = null;
            }
        }
        else
        {
            Log("Paired before LAN links: the desktop can't dial this probe until it pairs again.");
        }

        _uplink = uplink;
        _server = server;
        Log($"Dialing {desktop.ServerName} at {(lanEndpoint != null ? $"{lanEndpoint.Authority} (LAN), then " : "")}{endpoint}");
        uplink.Start();

        long lastSent = 0, lastRead = 0;
        var lastStats = DateTime.UtcNow;
        try
        {
            while (!stoppingToken.IsCancellationRequested && !refused.Task.IsCompleted && _store.PairingStamp == stamp)
            {
                await Task.WhenAny(refused.Task, Task.Delay(Poll, stoppingToken));
                if (DateTime.UtcNow - lastStats >= StatsEvery)
                {
                    double seconds = (DateTime.UtcNow - lastStats).TotalSeconds;
                    lastStats = DateTime.UtcNow;
                    (lastSent, lastRead) = ReportStats(seconds, lastSent, lastRead);
                }
            }
            if (!stoppingToken.IsCancellationRequested && !refused.Task.IsCompleted)
                Log("The pairing changed: restarting the probe.");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            StopProbe();
        }
        return refused.Task.IsCompleted;
    }

    /// <summary>The link rate against the raw rate it stands for, while streaming.</summary>
    private (long Sent, long Read) ReportStats(double seconds, long lastSent, long lastRead)
    {
        bool streaming;
        long sent, read;
        string peer;
        if (_server is { ClientEndPoint: { } client } server)
            (streaming, sent, read, peer) = (server.IsStreaming, server.BytesSent, server.RadioBytesRead, $"{client} (LAN)");
        else if (_uplink is { } uplink)
            (streaming, sent, read, peer) = (uplink.IsStreaming, uplink.BytesSent, uplink.RadioBytesRead, uplink.CurrentEndpoint.Authority);
        else
            return (0, 0);
        double linkMbps = (sent - lastSent) * 8 / seconds / 1e6, rawMbps = (read - lastRead) * 8 / seconds / 1e6;
        if (streaming && sent >= lastSent && read >= lastRead && rawMbps > 0)
            Log($"[probe] {peer}: link {linkMbps:0.0} Mbit/s for {rawMbps:0} Mbit/s of raw samples ({linkMbps / rawMbps * 100:0.0}%)");
        return (sent, read);
    }

    private void StopProbe()
    {
        var uplink = _uplink;
        var server = _server;
        _uplink = null;
        _server = null;
        try { uplink?.Dispose(); } catch (Exception ex) { Log($"[probe] {ex.Message}"); }
        try { server?.Dispose(); } catch (Exception ex) { Log($"[lan] {ex.Message}"); }
    }

    /// <summary>The HackRF named by --serial, or the first one; null (and why, logged once) when there is none.</summary>
    private HackRfDevice? OpenHackRf()
    {
        try
        {
            HackRfDevice? device;
            if (_options.Serial is { Length: > 0 } serial)
            {
                var opened = HackRfDevice.OpenAll(s => !s.EndsWith(serial, StringComparison.OrdinalIgnoreCase));
                device = opened.FirstOrDefault();
                foreach (var extra in opened.Skip(1))
                    extra.Dispose();
            }
            else
            {
                device = HackRfDevice.OpenFirst();
            }
            if (device == null)
            {
                Waiting(_options.Serial is { Length: > 0 } s ? $"Waiting for HackRF {s}." : "Waiting for a HackRF (none found, or another program has it).");
                return null;
            }
            Log($"HackRF {device.SerialNumber}, firmware {device.FirmwareVersion}, libhackrf {HackRfDevice.LibraryRelease}");
            return device;
        }
        catch (DllNotFoundException ex)
        {
            Waiting($"libhackrf isn't installed ({ex.Message}). On Linux: sudo apt install libhackrf0");
            return null;
        }
        catch (Exception ex)
        {
            Waiting($"Can't open the HackRF: {ex.Message}");
            return null;
        }
    }

    private async Task WaitForPairingChange(DateTime? stamp, CancellationToken token)
    {
        while (_store.PairingStamp == stamp)
            await Task.Delay(Poll, token);
    }

    /// <summary>The desktop's LAN HTTPS address changed: kept with the pairing, used from the next start.</summary>
    private void RememberDesktopLanAddress(string serverId, string address)
    {
        try
        {
            ProbeAddress.BaseUri(address);
            if (_store.Load() is { } paired && paired.ServerId == serverId && paired.LanAddress != address)
            {
                _store.Save(paired with { LanAddress = address });
                Log($"{paired.ServerName}'s LAN address is now {address}");
            }
        }
        catch (Exception ex)
        {
            Log($"Desktop LAN address not kept: {ex.Message}");
        }
    }

    // ---- The LAN port while no probe runs: answers desktops that dial, so they learn this probe's state ---------------

    private void StartResponder()
    {
        if (_responder != null)
            return;
        var responder = new ProbeLanResponder(_store.DeviceId, _options.DeviceName, () => _store.Load()?.ServerId, log: m => Log($"[lan] {m}"))
        {
            StorePairing = _store.Save,
            PendingCode = () => _store.PendingCode,
            CodeUsed = worked =>
            {
                _store.ClearPendingCode();
                if (!worked)
                    _logger.LogWarning("{Line}", $"That code didn't match the desktop's. {(_options.Interactive ? "Type it again" : "Run radiosignal-probe pair <code> again")}.");
            },
        };
        responder.DesktopKnocked += (name, address, paired) =>
        {
            // The responder logs the dial itself; only an unpaired desktop needs telling what to do
            if (!paired && _store.PendingCode == null)
                _logger.LogWarning("{Line}", $"{name} ({address}) wants to pair with this probe. " +
                    (_options.Interactive ? "Type the 6-digit code its Probes page shows, then Enter." : "Run: radiosignal-probe pair <the 6-digit code its Probes page shows>"));
        };
        responder.PairedOverLan += paired => Log($"Paired with {paired.ServerName}.");
        try
        {
            responder.Start();
            _responder = responder;
        }
        catch (Exception ex)
        {
            responder.Dispose();
            Waiting($"[lan] Can't answer on LAN port {ProbeProtocol.DefaultPort}: {ex.Message}");
        }
    }

    private void StopResponder()
    {
        _responder?.Dispose();
        _responder = null;
    }

    /// <summary>
    /// In a terminal: a 6-digit line is a pairing code from a desktop's Probes page (spaces and dashes are fine). It
    /// waits for that desktop, which polls this probe while it shows the code.
    /// </summary>
    private void StartCodeReader()
    {
        var thread = new Thread(() =>
        {
            while (Console.ReadLine() is { } line)
            {
                string code = ProbeCodePake.Normalize(line);
                if (line.Trim().Length == 0)
                    continue;
                if (code.Length != 6)
                {
                    _logger.LogWarning("{Line}", "A pairing code is 6 digits (the desktop's Probes page shows it).");
                    continue;
                }
                if (_responder == null)
                {
                    _logger.LogWarning("{Line}", _store.Load() is { } paired
                        ? $"This probe is running for {paired.ServerName}. To pair with another desktop, stop it and run radiosignal-probe unpair first."
                        : "This probe can't answer on the LAN right now, so it can't pair by code.");
                    continue;
                }
                _store.SetPendingCode(code);
                Log("Code taken: pairing as soon as the desktop asks (within a few seconds while its Probes page waits for this probe).");
            }
        })
        { IsBackground = true, Name = "Pairing code reader" };
        thread.Start();
    }

    // ---- Outbox: full-rate recordings the desktop asked for, uploaded when it isn't streaming from this probe ---------

    private bool IsStreamingNow => (_uplink?.IsStreaming ?? false) || (_server?.IsStreaming ?? false);

    private async Task UploadOutboxAsync(CancellationToken token)
    {
        var outbox = _outbox!;
        var lastError = DateTime.MinValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (outbox.Items.Count > 0 && !outbox.IsRecording && !IsStreamingNow && _store.Load() is { } desktop)
                {
                    int filed = await outbox.UploadAsync(desktop, () => !IsStreamingNow && !outbox.IsRecording, token);
                    if (filed > 0)
                        Log($"[outbox] {filed} recording{(filed == 1 ? "" : "s")} uploaded to {desktop.ServerName}");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Unreachable, or refused: try again later, and don't fill the log while it stays that way
                if (DateTime.UtcNow - lastError > TimeSpan.FromMinutes(5))
                {
                    lastError = DateTime.UtcNow;
                    Log($"[outbox] Upload waits: {(ex is ProbePairingException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}")}");
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), token); } catch (OperationCanceledException) { return; }
        }
    }
}
