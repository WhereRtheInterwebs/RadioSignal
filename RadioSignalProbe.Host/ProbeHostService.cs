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
/// screen. Waits for a pairing, then dials the desktop (its LAN address first, then its public one) and
/// listens on the LAN for the desktop to dial in; a LAN link takes the radio and the dial-out waits until it ends.
/// With no radio (HackRF or RTL-SDR) plugged in it links all the same, so the desktop sees it online, and starts over
/// with the radio once one is plugged in.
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
    /// <summary>Setup over a probe link (Wi-Fi from the Probes page), apart from Bluetooth's; null where Wi-Fi can't be set.</summary>
    private readonly ProbeSetupServer? _linkSetup;
    private readonly ProbeSupplyMonitor _supply;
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
        if (OperatingSystem.IsLinux())
            _linkSetup = new ProbeSetupServer(new ProbeSetupHandler(options, _store, state, new NetworkManagerWifi(Log), new WifiCountry(_store.Directory, Log), Log), log: Log);
        // A Pi's supply monitor: under-voltage halves its speed without a word, so the desktop is told
        _supply = new ProbeSupplyMonitor(log: line => _logger.LogWarning("{Line}", line));
        _state.Poke += () =>
        {
            _nextInviteDial = DateTime.MinValue;
            try { _poked.Release(); } catch (SemaphoreFullException) { }
        };
    }

    private void Log(string line) => _logger.LogInformation("{Line}", line);

    /// <summary>What this probe is, sent in each link's hello: the desktop shows Update and Wi-Fi only where they work.</summary>
    private ProbeAbout About() => new(ProbeAbout.CurrentPlatform, ProbeUpdater.Version, ProbeUpdater.Runtime, BoardModel.Value,
        CanUpdate: _updater.Info().CanUpdate,
        // Wi-Fi is set through NetworkManager, on Linux: over a link (the Probes page), or Bluetooth
        CanConfigureWifi: _linkSetup != null);

    private Func<byte[], CancellationToken, Task<byte[]>>? LinkSetup => _linkSetup == null ? null : _linkSetup.HandleAsync;

    /// <summary>The board, from the device tree ("Raspberry Pi 3 Model B Rev 1.2"); empty where there's none (a PC).</summary>
    private static readonly Lazy<string> BoardModel = new(() =>
    {
        try
        {
            const string path = "/proc/device-tree/model";
            if (OperatingSystem.IsLinux() && File.Exists(path))
                return File.ReadAllText(path).Trim('\0', '\n', ' ');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return "";
    });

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
        _supply.Start();
        if (_supply.HasSensor)
            Log(_supply.Status is { UnderVoltageNow: true } ? "Watching the supply: under-voltage now" : "Watching the supply for under-voltage");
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
                    // Serve anyway, so the desktop can connect and see the probe online; a radio plugged in joins the same link
                    radios.Add(new ProbeNoRadio());
                }
                else
                {
                    _lastWait = null;
                }
                // Each link serves a slot: a radio unplugged, or one plugged in, changes the slot and the link stays up
                var slots = radios.Select(r => new ProbeRadioSlot(r)).ToList();
                try
                {
                    bool refused = await RunProbe(desktop, slots, stamp, stoppingToken);
                    if (refused)
                    {
                        _store.Clear();
                        Waiting($"{desktop.ServerName} no longer accepts this probe. Pair again: on the desktop, open Probes > Pair a phone.");
                    }
                }
                finally
                {
                    foreach (var slot in slots)
                    {
                        try { slot.Dispose(); } catch (Exception ex) { Log($"Closing {slot.Name}: {ex.Message}"); }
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
    private async Task<bool> RunProbe(PairedDesktop desktop, IReadOnlyList<ProbeRadioSlot> radios, DateTime? stamp, CancellationToken stoppingToken)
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
            string tag = count > 1 ? $" radio {index + 1}" : "";

            ProbeServer? server = null;
            if (identity != null)
            {
                // Only the first radio's link stages full-rate recordings (the probe's, not a radio's); any link takes an update
                server = new ProbeServer(radio, ProbeProtocol.DefaultPort + index, log: m => Log($"[lan{tag}] {m}"))
                {
                    Outbox = index == 0 ? _outbox : null,
                    Identity = identity,
                    DeviceStatus = () => _supply.Status,
                    Revoked = () => ForgetRevoked(desktop),
                    UpdateTarget = _updater,
                    Setup = LinkSetup,
                    RadioIndex = index,
                    RadioCount = count,
                    About = About,
                };
            }

            var uplink = new ProbeUplink(radio, endpoint, m => Log($"[probe{tag}] {m}"))
            {
                DeviceStatus = () => _supply.Status,
                Revoked = () => ForgetRevoked(desktop),
                DeviceToken = desktop.DeviceToken,
                UpdateTarget = _updater,
                Setup = LinkSetup,
                CertificateValidation = desktop.CertificateValidator,
                Outbox = index == 0 ? _outbox : null,
                LanEndpoint = lanEndpoint,
                PhoneLanAddress = () => _servers.ElementAtOrDefault(radioIndex) is { } listening ? LanAddress.For(listening.Port) : null,
                RadioIndex = index,
                RadioCount = count,
                About = About,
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
            (count > 1 ? $", a link for each of {count} radios" : radios[0].HasRadio ? "" : " with no radio plugged in"));
        foreach (var uplink in uplinks)
            uplink.Start();

        var lastSent = new long[count];
        var lastRead = new long[count];
        var lastStats = DateTime.UtcNow;
        var watch = new RadioWatch(count) { TriedAt = AttachedRadios() };
        try
        {
            while (!stoppingToken.IsCancellationRequested && !refused.Task.IsCompleted && _store.PairingStamp == stamp)
            {
                await Task.WhenAny(refused.Task, Task.Delay(Poll, stoppingToken));
                // Radios unplugged and plugged in change the links' slots; the links stay up
                if (CheckRadios(radios, watch))
                    break;
                if (DateTime.UtcNow - lastStats >= StatsEvery)
                {
                    double seconds = (DateTime.UtcNow - lastStats).TotalSeconds;
                    lastStats = DateTime.UtcNow;
                    for (int index = 0; index < count; index++)
                        (lastSent[index], lastRead[index]) = ReportStats(index, seconds, lastSent[index], lastRead[index]);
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

    /// <summary>What <see cref="CheckRadios"/> carries from one poll to the next.</summary>
    private sealed class RadioWatch(int links)
    {
        /// <summary>Polls in a row each link's radio has been missing from USB.</summary>
        public int[] Missing { get; } = new int[links];

        /// <summary>How many radios were plugged in when opening found no more to serve (try again when more are).</summary>
        public int TriedAt { get; set; }

        public DateTime LastOpenTry { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Once a poll: a radio gone from USB (two polls in a row, so one bad enumeration doesn't count) leaves its link
    /// with no radio, and a radio plugged in takes a link that has none. Neither touches the links: the desktop is
    /// told over them (<see cref="ProbeRadioSlot"/>). True when a radio was plugged in that needs a link of its own
    /// (every link has one) and nothing streams: the probe starts over to add it.
    /// </summary>
    private bool CheckRadios(IReadOnlyList<ProbeRadioSlot> slots, RadioWatch watch)
    {
        var hackrfs = HackRfDevice.ConnectedSerials();
        var rtlsdrs = RtlSdrDevice.ConnectedIdentities();
        bool changed = false;

        for (int i = 0; i < slots.Count; i++)
        {
            var radio = slots[i].Current;
            bool? present = radio switch
            {
                HackRfDevice h => hackrfs?.Contains(h.SerialNumber),
                RtlSdrDevice t => rtlsdrs?.Contains(t.Identity),
                _ => null,
            };
            if (present != false)
            {
                watch.Missing[i] = 0;
                continue;
            }
            if (++watch.Missing[i] < 2)
                continue;
            watch.Missing[i] = 0;
            Log($"{radio.Name} was unplugged: {LinkName(slots, i)} stays up without a radio until one is plugged in.");
            // On a thread of its own: stopping and closing a radio that's gone can hang in its driver, and must hold
            // up neither this poll nor the other radios' links. The slot empties at once (Swap), so the next poll
            // doesn't see it again.
            var slot = slots[i];
            var none = new ProbeNoRadio();
            var swapped = new ManualResetEventSlim();
            new Thread(() =>
            {
                var old = slot.Swap(none, swapped);
                try { old.Dispose(); } catch (Exception ex) { Log($"Closing {old.Name}: {ex.Message}"); }
            }) { IsBackground = true, Name = "Unplugged radio" }.Start();
            swapped.Wait(TimeSpan.FromSeconds(1));
            changed = true;
        }

        int plugged = (hackrfs?.Count ?? 0) + (rtlsdrs?.Length ?? 0);
        watch.TriedAt = Math.Min(watch.TriedAt, plugged);
        bool restart = false;
        int served = slots.Count(s => s.HasRadio);
        bool hasEmpty = served < slots.Count;
        // More plugged in than served: open the new ones (one that wouldn't open is tried again now and then)
        if (plugged > served && (plugged > watch.TriedAt || DateTime.UtcNow - watch.LastOpenTry >= StatsEvery) && (hasEmpty || !IsStreamingNow))
        {
            watch.LastOpenTry = DateTime.UtcNow;
            watch.TriedAt = plugged;
            var open = new HashSet<string>(slots.Select(s => s.Current switch
            {
                HackRfDevice h => h.SerialNumber,
                RtlSdrDevice t => t.Identity,
                _ => null,
            }).OfType<string>(), StringComparer.Ordinal);
            foreach (var radio in OpenRadios(open, report: false))
            {
                int empty = slots.ToList().FindIndex(s => !s.HasRadio);
                if (empty >= 0)
                {
                    Log($"{radio.Name} plugged in: {LinkName(slots, empty)} serves it now.");
                    var none = slots[empty].Swap(radio);
                    none.Dispose();
                    changed = true;
                    continue;
                }
                // Every link has a radio: this one needs a link of its own, which takes starting over
                restart = !IsStreamingNow;
                try { radio.Dispose(); } catch (Exception ex) { Log($"Closing {radio.Name}: {ex.Message}"); }
            }
            if (restart)
                Log("Another radio was plugged in: restarting the probe to give it a link of its own.");
        }
        if (changed)
            ShowRadios(slots.Select(s => s.Current));
        return restart;
    }

    private static string LinkName(IReadOnlyList<ProbeRadioSlot> slots, int index) =>
        slots.Count > 1 ? $"link {index + 1} to the desktop" : "the link to the desktop";

    /// <summary>The radios served, for the Bluetooth setup's status.</summary>
    private void ShowRadios(IEnumerable<IRadioDevice> radios)
    {
        var names = radios.Where(r => r is not ProbeNoRadio).Select(r => r switch
        {
            HackRfDevice h => $"HackRF {h.SerialNumber}",
            RtlSdrDevice t => $"RTL-SDR {t.Identity}",
            _ => r.Name,
        }).ToList();
        _state.Radio = names.Count > 0 ? string.Join(", ", names) : "No radio found";
    }

    /// <summary>HackRFs and RTL-SDRs plugged in, open or not.</summary>
    private static int AttachedRadios()
    {
        // Each on its own: a missing libhackrf mustn't hide the RTL-SDRs (and look like an unplug)
        int hackrfs = 0, rtlsdrs = 0;
        try { hackrfs = HackRfDevice.ConnectedCount(); } catch (Exception) { }
        try { rtlsdrs = RtlSdrDevice.ConnectedCount(); } catch (Exception) { }
        return hackrfs + rtlsdrs;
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
    /// why, logged once) when there is none. Skips the radios in <paramref name="alreadyOpen"/> (serials and RTL-SDR
    /// identities); with <paramref name="report"/> off, leaves the status and the waiting line alone (a poll for new radios).
    /// </summary>
    private List<IRadioDevice> OpenRadios(ISet<string>? alreadyOpen = null, bool report = true)
    {
        string? wanted = _options.Serial is { Length: > 0 } s ? s : null;
        bool Matches(string serial) => (wanted == null || serial.EndsWith(wanted, StringComparison.OrdinalIgnoreCase)) && alreadyOpen?.Contains(serial) != true;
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
                    rtl.PowerDownWhenIdle = true; // an open dongle runs warm, and the board's supply is tight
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

        if (!report)
            return radios;
        ShowRadios(radios);
        if (radios.Count > 0)
            return radios;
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
