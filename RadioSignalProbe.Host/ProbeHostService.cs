using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RadioSignal.Hardware;
using RadioSignal.Remote;

namespace RadioSignalProbe.Host;

/// <param name="Interactive">Running in a terminal (not as a service): a pairing code can be typed straight in.</param>
/// <param name="Bluetooth">Offer Bluetooth LE setup (Linux with BlueZ).</param>
/// <param name="BluetoothAdapter">The BlueZ adapter for it ("hci0").</param>
internal sealed record ProbeHostOptions(string DataDirectory, string DeviceName, string? Serial, bool Interactive = false,
    bool Bluetooth = true, string BluetoothAdapter = "hci0");

/// <summary>
/// The probe for the paired desktop, for the life of the process: what the Android app's ProbeRuntime does, without a
/// screen. Waits for a pairing and a radio (HackRF or RTL-SDR), then dials the desktop (its LAN address first, then its public one) and
/// listens on the LAN for the desktop to dial in; a LAN link takes the radio and the dial-out waits until it ends.
/// Every free radio is served, each on links of its own (the second listens on the LAN port after the first's), so
/// a board with a HackRF and an RTL-SDR is two radios on the desktop. A radio plugged in later joins at the next idle moment.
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
    private readonly ProbeUpdater _updater;
    private ProbeOutbox? _outbox;
    private ProbeLanResponder? _responder;
    private ProbeUplink[] _uplinks = Array.Empty<ProbeUplink>();
    private ProbeServer?[] _servers = Array.Empty<ProbeServer?>();
    private string? _lastWait;

    private readonly ProbeHostState _state;
    private readonly SemaphoreSlim _poked = new(0, 1);
    private DateTime _nextInviteDial;

    public ProbeHostService(ProbeHostOptions options, ProbeHostState state, ILogger<ProbeHostService> logger)
    {
        _options = options;
        _state = state;
        _logger = logger;
        _store = new ProbeHostStore(options.DataDirectory);
        _updater = new ProbeUpdater(_store.Directory, () => _store.Load(), Log);
        _state.Poke += () =>
        {
            _nextInviteDial = DateTime.MinValue;
            try { _poked.Release(); } catch (SemaphoreFullException) { }
        };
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
        Log($"Version {ProbeUpdater.Version} ({ProbeUpdater.Runtime})");
        _updater.MarkRunning(); // an update in progress waits for this before it calls the new version good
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
                    if (_store.PendingInvite is { } invite)
                    {
                        await DialInvite(invite, stoppingToken);
                        await WaitForPairingChange(stamp, Poll, stoppingToken);
                        continue;
                    }
                    _state.Pairing = null;
                    Waiting(problem ?? $"Not paired. On the desktop's Probes page, under Connect to a phone on the LAN, connect to {LanAddress.For(ProbeProtocol.DefaultPort) ?? "this machine"}, " +
                        $"then {(_options.Interactive ? "type the code it shows here" : "run: radiosignal-probe pair <code>")}. Or: radiosignal-probe pair \"<pairing link>\"" +
                        (_options.Bluetooth && OperatingSystem.IsLinux() ? ". Or set it up over Bluetooth from the Probes page." : ""));
                    await WaitForPairingChange(stamp, Timeout.InfiniteTimeSpan, stoppingToken);
                    continue;
                }
                _store.ClearPendingInvite();
                _state.Pairing = null;

                var radios = OpenRadios();
                if (radios.Count == 0)
                {
                    StartResponder(); // a desktop that dials learns the probe is stopped
                    await Task.Delay(Poll, stoppingToken);
                    continue;
                }

                _lastWait = null;
                try
                {
                    bool refused = await RunProbe(desktop, radios, stamp, stoppingToken);
                    if (refused)
                    {
                        _store.Clear();
                        Waiting($"{desktop.ServerName} no longer accepts this probe. Pair again: on the desktop, open Probes > Pair a phone.");
                    }
                }
                finally
                {
                    foreach (var radio in radios)
                    {
                        try { radio.Dispose(); } catch (Exception ex) { Log($"Closing {radio.Name}: {ex.Message}"); }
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
    /// Runs an uplink and a LAN listener for each radio until the service stops, the pairing file changes, a radio is
    /// plugged in while nothing streams (to serve it too), or the desktop refuses this probe's token (returns true then).
    /// The first radio listens on the probe's LAN port, the others on the ports after it.
    /// </summary>
    private async Task<bool> RunProbe(PairedDesktop desktop, IReadOnlyList<IRadioDevice> radios, DateTime? stamp, CancellationToken stoppingToken)
    {
        var endpoint = ProbeAddress.StreamUri(desktop.Address);
        Uri? lanEndpoint = null;
        if (!string.IsNullOrEmpty(desktop.LanAddress))
        {
            try { lanEndpoint = ProbeAddress.StreamUri(desktop.LanAddress); } catch (FormatException) { }
        }

        StopResponder(); // the probe's own listener takes the LAN port over
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var identity = desktop.LanIdentity(_options.DeviceName);
        if (identity == null)
            Log("Paired before LAN links: the desktop can't dial this probe until it pairs again.");

        int count = radios.Count;
        var uplinks = new ProbeUplink[count];
        var servers = new ProbeServer?[count];
        for (int index = 0; index < count; index++)
        {
            var radio = radios[index];
            int radioIndex = index;
            string tag = count > 1 ? $" {radio.Name}" : "";

            ProbeServer? server = null;
            if (identity != null)
            {
                // Only the first radio's link takes updates and stages full-rate recordings: they are the probe's, not a radio's
                server = new ProbeServer(radio, ProbeProtocol.DefaultPort + index, log: m => Log($"[lan{tag}] {m}"))
                {
                    Outbox = index == 0 ? _outbox : null,
                    Identity = identity,
                    Revoked = () => ForgetRevoked(desktop),
                    UpdateTarget = index == 0 ? _updater : null,
                    RadioIndex = index,
                    RadioCount = count,
                };
            }

            var uplink = new ProbeUplink(radio, endpoint, m => Log($"[probe{tag}] {m}"))
            {
                Revoked = () => ForgetRevoked(desktop),
                DeviceToken = desktop.DeviceToken,
                CertificateValidation = desktop.CertificateValidator,
                Outbox = index == 0 ? _outbox : null,
                LanEndpoint = lanEndpoint,
                PhoneLanAddress = () => _servers.ElementAtOrDefault(radioIndex) is { } listening ? LanAddress.For(listening.Port) : null,
                RadioIndex = index,
                RadioCount = count,
            };
            uplink.StateChanged += () =>
            {
                Log($"[probe{tag}] {uplink.StatusMessage}");
                if (uplink.State == ProbeUplinkState.Unpaired)
                    refused.TrySetResult();
            };
            if (index == 0)
                uplink.DesktopLanAddressSeen += address => RememberDesktopLanAddress(desktop.ServerId, address);

            if (server != null)
            {
                server.LinkStarted += () =>
                {
                    uplink.Suspend(); // frees the radio before the desktop's LAN session uses it
                    Log($"[lan{tag}] {desktop.ServerName} connected on the LAN");
                };
                server.LinkEnded += () =>
                {
                    Log($"[lan{tag}] {desktop.ServerName} left the LAN link; dialing it again");
                    uplink.Resume();
                };
                try
                {
                    server.Start();
                }
                catch (Exception ex)
                {
                    Log($"[lan{tag}] Can't listen on LAN port {ProbeProtocol.DefaultPort + index}: {ex.Message}");
                    server.Dispose();
                    server = null;
                }
            }
            uplinks[index] = uplink;
            servers[index] = server;
        }

        _uplinks = uplinks;
        _servers = servers;
        Log($"Dialing {desktop.ServerName} at {(lanEndpoint != null ? $"{lanEndpoint.Authority} (LAN), then " : "")}{endpoint}" +
            (count > 1 ? $", a link for each of {count} radios" : ""));
        foreach (var uplink in uplinks)
            uplink.Start();

        var lastSent = new long[count];
        var lastRead = new long[count];
        var lastStats = DateTime.UtcNow;
        int attached = AttachedRadios();
        try
        {
            while (!stoppingToken.IsCancellationRequested && !refused.Task.IsCompleted && _store.PairingStamp == stamp)
            {
                await Task.WhenAny(refused.Task, Task.Delay(Poll, stoppingToken));
                if (DateTime.UtcNow - lastStats >= StatsEvery)
                {
                    double seconds = (DateTime.UtcNow - lastStats).TotalSeconds;
                    lastStats = DateTime.UtcNow;
                    for (int index = 0; index < count; index++)
                        (lastSent[index], lastRead[index]) = ReportStats(index, seconds, lastSent[index], lastRead[index]);

                    // A radio plugged in since: start over to serve it too, but never in the middle of a stream
                    int now = AttachedRadios();
                    if (now > attached && !IsStreamingNow)
                    {
                        Log("Another radio was plugged in: restarting the probe to serve it too.");
                        break;
                    }
                    attached = Math.Min(attached, now);
                }
            }
            if (!stoppingToken.IsCancellationRequested && !refused.Task.IsCompleted && _store.PairingStamp != stamp)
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

    /// <summary>HackRFs and RTL-SDRs plugged in, open or not.</summary>
    private static int AttachedRadios()
    {
        try { return HackRfDevice.ConnectedCount() + RtlSdrDevice.ConnectedCount(); }
        catch (Exception) { return 0; }
    }

    /// <summary>The desktop revoked this probe over the link: forget it (the loop sees the pairing go and starts over unpaired).</summary>
    private void ForgetRevoked(PairedDesktop desktop)
    {
        if (_store.Load()?.ServerId != desktop.ServerId)
            return;
        _store.Clear();
        _logger.LogWarning("{Line}", $"{desktop.ServerName} revoked this probe: forgot it. It can be set up again.");
        _state.PokeService();
    }

    /// <summary>The link rate against the raw rate it stands for, while radio <paramref name="index"/> streams.</summary>
    private (long Sent, long Read) ReportStats(int index, double seconds, long lastSent, long lastRead)
    {
        bool streaming;
        long sent, read;
        string peer;
        if (_servers.ElementAtOrDefault(index) is { ClientEndPoint: { } client } server)
            (streaming, sent, read, peer) = (server.IsStreaming, server.BytesSent, server.RadioBytesRead, $"{client} (LAN)");
        else if (_uplinks.ElementAtOrDefault(index) is { } uplink)
            (streaming, sent, read, peer) = (uplink.IsStreaming, uplink.BytesSent, uplink.RadioBytesRead, uplink.CurrentEndpoint.Authority);
        else
            return (0, 0);
        double linkMbps = (sent - lastSent) * 8 / seconds / 1e6, rawMbps = (read - lastRead) * 8 / seconds / 1e6;
        if (streaming && sent >= lastSent && read >= lastRead && rawMbps > 0)
            Log($"[probe{(_uplinks.Length > 1 ? $" radio {index + 1}" : "")}] {peer}: link {linkMbps:0.0} Mbit/s for {rawMbps:0} Mbit/s of raw samples ({linkMbps / rawMbps * 100:0.0}%)");
        return (sent, read);
    }

    private void StopProbe()
    {
        var uplinks = _uplinks;
        var servers = _servers;
        _uplinks = Array.Empty<ProbeUplink>();
        _servers = Array.Empty<ProbeServer?>();
        foreach (var uplink in uplinks)
        {
            try { uplink.Dispose(); } catch (Exception ex) { Log($"[probe] {ex.Message}"); }
        }
        foreach (var server in servers)
        {
            try { server?.Dispose(); } catch (Exception ex) { Log($"[lan] {ex.Message}"); }
        }
    }

    /// <summary>
    /// Every free radio, HackRFs first, then RTL-SDRs; with --serial, only those whose serial ends with it. Empty (and
    /// why, logged once) when there is none.
    /// </summary>
    private List<IRadioDevice> OpenRadios()
    {
        string? wanted = _options.Serial is { Length: > 0 } s ? s : null;
        bool Matches(string serial) => wanted == null || serial.EndsWith(wanted, StringComparison.OrdinalIgnoreCase);
        var problems = new List<string>();
        var radios = new List<IRadioDevice>();

        try
        {
            foreach (var hackrf in HackRfDevice.OpenAll(serial => !Matches(serial), (serial, ex) => problems.Add($"can't open HackRF {serial}: {ex.Message}")))
            {
                Log($"HackRF {hackrf.SerialNumber}, firmware {hackrf.FirmwareVersion}, libhackrf {HackRfDevice.LibraryRelease}");
                radios.Add(hackrf);
            }
        }
        catch (DllNotFoundException)
        {
            problems.Add(OperatingSystem.IsLinux() ? "libhackrf isn't installed (sudo apt install libhackrf0)" : "hackrf.dll is missing");
        }
        catch (Exception ex)
        {
            problems.Add($"can't open the HackRF: {ex.Message}");
        }

        try
        {
            if (!RtlSdrDevice.IsLibraryAvailable)
            {
                problems.Add(OperatingSystem.IsLinux() ? "librtlsdr isn't installed (sudo apt install librtlsdr0)" : "rtlsdr.dll is missing");
            }
            else
            {
                var opened = new HashSet<string>(StringComparer.Ordinal);
                while (RtlSdrDevice.OpenFirst(identity => !Matches(identity) || opened.Contains(identity)) is { } rtl)
                {
                    Log($"RTL-SDR: {rtl.Description}");
                    radios.Add(rtl);
                    if (!opened.Add(rtl.Identity))
                        break; // two dongles that look the same: OpenFirst would hand this one back again
                }
            }
        }
        catch (Exception ex)
        {
            problems.Add($"can't open the RTL-SDR: {ex.Message}");
        }

        if (radios.Count > 0)
        {
            _state.Radio = string.Join(", ", radios.Select(r => r switch
            {
                HackRfDevice h => $"HackRF {h.SerialNumber}",
                RtlSdrDevice t => $"RTL-SDR {t.Identity}",
                _ => r.Name,
            }));
            return radios;
        }

        _state.Radio = "No radio found";
        string what = wanted != null ? $"a HackRF or RTL-SDR with serial {wanted}" : "a HackRF or RTL-SDR";
        Waiting($"Waiting for {what} (none found, or another program has it)" + (problems.Count > 0 ? $"; {string.Join("; ", problems)}." : "."));
        return radios;
    }

    /// <summary>Waits until the pairing file changes, Bluetooth setup pokes the service, or <paramref name="atMost"/> passes.</summary>
    private async Task WaitForPairingChange(DateTime? stamp, TimeSpan atMost, CancellationToken token)
    {
        var until = atMost == Timeout.InfiniteTimeSpan ? DateTime.MaxValue : DateTime.UtcNow + atMost;
        while (_store.PairingStamp == stamp && DateTime.UtcNow < until)
        {
            if (await _poked.WaitAsync(Poll, token))
                return;
        }
    }

    /// <summary>
    /// A desktop's invite came over Bluetooth: dial its address to pair (every 15 s while it lasts). If that address
    /// can't be reached from here (a desktop on localhost, or behind Cloudflare Access), the desktop dials this probe on
    /// the LAN instead, and the responder answers it with the same invite.
    /// </summary>
    private async Task DialInvite(ProbeInvite invite, CancellationToken token)
    {
        string? lan = LanAddress.For(ProbeProtocol.DefaultPort);
        if (lan == null)
        {
            _state.Pairing = "Waiting for a network connection";
            Waiting("Pairing invite received: waiting for a network connection.");
            return;
        }
        if (DateTime.UtcNow < _nextInviteDial)
            return;
        _nextInviteDial = DateTime.UtcNow.AddSeconds(15);
        string name = string.IsNullOrEmpty(invite.ServerName) ? invite.Address : invite.ServerName;
        _state.Pairing = $"Dialing {name} at {invite.Address}";
        Log($"Pairing with {name} at {invite.Address}");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var paired = await ProbePairingClient.PairAsync(invite.Address, invite.Code, _store.DeviceId, _options.DeviceName,
                invite.ServerId, invite.KeyPin, cancellationToken: timeout.Token, lanAddress: lan);
            if (_store.Load() == null)
                _store.Save(paired);
            _store.ClearPendingInvite();
            _state.Pairing = $"Paired with {paired.ServerName}";
            Log($"Paired with {paired.ServerName}.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_store.Load() != null)
                return; // paired over the LAN meanwhile
            string why = ex is ProbePairingException ? ex.Message : ex is OperationCanceledException ? "no answer" : ex.Message;
            _state.Pairing = $"Can't reach {invite.Address} ({why}); waiting for {name} to connect to this probe at {lan}";
            Waiting($"Pairing: can't reach {invite.Address} ({why}). Waiting for {name} to connect to {lan} on the LAN.");
        }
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
            PendingInvite = () => _store.PendingInvite, // sent over Bluetooth setup
            // The paired desktop can update this probe while it waits for a HackRF
            Identity = () => _store.Load()?.LanIdentity(_options.DeviceName),
            UpdateTarget = _updater,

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
        responder.PairedOverLan += paired =>
        {
            _store.ClearPendingInvite();
            _state.Pairing = $"Paired with {paired.ServerName}";
            Log($"Paired with {paired.ServerName}.");
        };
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

    private bool IsStreamingNow => _uplinks.Any(u => u.IsStreaming) || _servers.Any(s => s?.IsStreaming ?? false);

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
