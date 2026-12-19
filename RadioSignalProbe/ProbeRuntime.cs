using Android.Content;
using Android.Hardware.Usb;
using RadioSignal.Hardware;
using RadioSignal.Remote;

namespace RadioSignalProbe;

/// <summary>
/// The probe's state for the whole process, not for one screen: the open radio, the running link (an uplink to
/// the paired desktop, or the LAN listener), its statistics and a log. The activity is only a view onto it, so
/// closing the activity (or the screen turning off) leaves the probe running; <see cref="ProbeService"/> keeps the
/// process in the foreground while a link runs.
/// </summary>
internal static class ProbeRuntime
{
    private const string Tag = "RSProbe";
    private const int MaxLogLines = 300;

    private static readonly object Gate = new();
    private static readonly LinkedList<string> RecentLines = new();
    private static Timer? _stats;
    private static long _lastSent, _lastRead;
    private static Context? _context;

    public static UsbDeviceConnection? Connection { get; private set; }

    /// <summary>The open radio: a HackRF or an RTL-SDR dongle.</summary>
    public static IRadioDevice? Radio { get; private set; }

    /// <summary>The open radio when it is a HackRF (the developer tools' RX tests need one).</summary>
    public static HackRfDevice? HackRf => Radio as HackRfDevice;

    /// <summary>What to call the open radio on screen: "HackRF" or "RTL-SDR".</summary>
    public static string RadioName => Radio?.Name ?? "radio";

    public static ProbeUplink? Uplink { get; private set; }

    public static ProbeServer? Server { get; private set; }

    /// <summary>
    /// What the running probe's links serve: <see cref="Radio"/>, or a <see cref="ProbeNoRadio"/> while none is
    /// plugged in. Plugging the radio in or out swaps it here, and the links stay up (the desktop is told over them).
    /// </summary>
    private static ProbeRadioSlot? _slot;

    /// <summary>A link (uplink or LAN listener) is running: the foreground service should be up.</summary>
    public static bool IsRunning => Uplink != null || Server != null;

    private static readonly object SwapGate = new();

    // ---- Outbox: full-rate recordings the desktop asked for, staged here until it has them ----------------------------

    private const string PrefsName = "outbox";
    private const string CapKey = "cap_gb";
    private static ProbeOutbox? _outbox;
    private static Task? _uploader;
    private static DateTime _lastUploadError;

    /// <summary>The outbox (in the app's private files). Created on first use.</summary>
    public static ProbeOutbox Outbox(Context context)
    {
        if (_outbox != null)
            return _outbox;
        lock (Gate)
        {
            if (_outbox == null)
            {
                var app = context.ApplicationContext!;
                string dir = System.IO.Path.Combine(app.FilesDir!.AbsolutePath, "outbox");
                var outbox = new ProbeOutbox(dir, m => Log($"[outbox] {m}"));
                outbox.CapBytes = () => CapBytesFor(app, dir, outbox);
                outbox.Changed += RaiseChanged;
                _outbox = outbox;
            }
            return _outbox;
        }
    }

    /// <summary>The cap the user set, in GB; null for the default (half the free space).</summary>
    public static double? CapGigabytes(Context context)
    {
        var prefs = context.ApplicationContext!.GetSharedPreferences(PrefsName, FileCreationMode.Private)!;
        float gb = prefs.GetFloat(CapKey, -1);
        return gb > 0 ? gb : null;
    }

    public static void SetCapGigabytes(Context context, double? gb)
    {
        var editor = context.ApplicationContext!.GetSharedPreferences(PrefsName, FileCreationMode.Private)!.Edit()!;
        if (gb is > 0)
            editor.PutFloat(CapKey, (float)gb.Value);
        else
            editor.Remove(CapKey);
        editor.Apply();
        RaiseChanged();
    }

    private static long CapBytesFor(Context app, string dir, ProbeOutbox outbox)
    {
        if (CapGigabytes(app) is { } gb)
            return (long)(gb * 1e9);
        long free = new Android.OS.StatFs(dir).AvailableBytes;
        return free / 2 + outbox.StagedBytes;
    }

    /// <summary>One line about the outbox for the screen and the notification; null when it's empty.</summary>
    public static string? OutboxLine
    {
        get
        {
            var outbox = _outbox;
            if (outbox == null)
                return null;
            var items = outbox.Items;
            if (outbox.IsRecording)
                return $"Outbox: recording full rate · {outbox.StagedBytes / 1e9:0.00} GB";
            if (items.Count == 0)
                return null;
            string staged = $"Outbox: {items.Count} recording{(items.Count == 1 ? "" : "s")}, {items.Sum(i => i.SizeBytes) / 1e9:0.00} GB";
            var (done, total) = outbox.UploadProgress;
            return outbox.IsUploading && total > 0 ? $"{staged} · uploading {done * 100 / total}%" : $"{staged} · uploads when the desktop isn't streaming";
        }
    }

    /// <summary>
    /// Uploads the outbox to the paired desktop whenever there is something staged and the desktop isn't streaming
    /// from this phone (the live link gets the bandwidth). Runs for the life of the process; checks every 10 s.
    /// </summary>
    public static void StartUploader(Context context)
    {
        lock (Gate)
        {
            if (_uploader != null)
                return;
            var app = context.ApplicationContext!;
            var outbox = Outbox(app);
            _uploader = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        if (outbox.Items.Count > 0 && !outbox.IsRecording && !IsStreamingNow &&
                            new DesktopPairingStore(app).Load() is { } desktop)
                        {
                            // A running service stays up until this finishes (it checks IsUploading)
                            int filed = await outbox.UploadAsync(desktop, () => !IsStreamingNow && !outbox.IsRecording);
                            if (filed > 0)
                                Log($"[outbox] {filed} recording{(filed == 1 ? "" : "s")} uploaded to {desktop.ServerName}");
                        }
                    }
                    catch (Exception ex)
                    {
                        // Unreachable, or refused: try again later, and don't fill the log while it stays that way
                        if (DateTime.UtcNow - _lastUploadError > TimeSpan.FromMinutes(5))
                        {
                            _lastUploadError = DateTime.UtcNow;
                            Log($"[outbox] Upload waits: {(ex is ProbePairingException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}")}");
                        }
                    }
                    RaiseChanged();
                    await Task.Delay(TimeSpan.FromSeconds(10));
                }
            });
        }
    }

    /// <summary>An outbox upload is under way (the service stays up for it).</summary>
    public static bool IsUploading => _outbox?.IsUploading ?? false;

    /// <summary>The desktop is receiving from this phone's radio right now.</summary>
    private static bool IsStreamingNow => (Uplink?.IsStreaming ?? false) || (Server?.IsStreaming ?? false);

    /// <summary>Who the probe serves: the paired desktop's name, or "the LAN".</summary>
    public static string? PeerName { get; private set; }

    /// <summary>The link rate over the last 2 s while streaming (0 otherwise).</summary>
    public static double LinkMbps { get; private set; }

    /// <summary>Set when the desktop refused this phone's token (revoked): why the pairing was dropped.</summary>
    public static string? Refusal { get; private set; }

    /// <summary>Raised on any thread with each new log line.</summary>
    public static event Action<string>? Logged;

    /// <summary>Raised on any thread when the device, the link or its state changes.</summary>
    public static event Action? Changed;

    /// <summary>The last few hundred log lines, for a screen that opens while the probe runs.</summary>
    public static string[] History
    {
        get { lock (Gate) return RecentLines.ToArray(); }
    }

    /// <summary>One line for the notification and the screen.</summary>
    public static string StatusLine
    {
        get
        {
            // The running probe serves no radio: the desktop sees the phone online, with nothing to stream
            string noRadio = _slot is { HasRadio: false } ? " · no radio plugged in" : "";
            if (Server is { ClientEndPoint: { } client } server)
            {
                return server.IsStreaming
                    ? $"Streaming to {PeerName} on the LAN · {LinkMbps:0.0} Mbit/s"
                    : $"Connected to {PeerName} on the LAN ({client}){noRadio}";
            }
            if (Uplink is { } uplink)
            {
                string line = uplink.State == ProbeUplinkState.Connected && uplink.IsStreaming
                    ? $"Streaming to {PeerName} · {LinkMbps:0.0} Mbit/s"
                    : uplink.StatusMessage + noRadio;
                return Server is { } listening && uplink.State != ProbeUplinkState.Connected
                    ? $"{line} · listening on LAN port {listening.Port}"
                    : line;
            }
            return Radio != null ? $"{Radio.Name} connected, probe stopped" : "No radio";
        }
    }

    public static void Log(string line)
    {
        Android.Util.Log.Info(Tag, line);
        lock (Gate)
        {
            RecentLines.AddLast(line);
            while (RecentLines.Count > MaxLogLines)
                RecentLines.RemoveFirst();
        }
        Logged?.Invoke(line);
    }

    /// <summary>One line naming the open radio for the screen (product, serial, firmware or tuner).</summary>
    public static string? DeviceLabel { get; private set; }

    /// <summary>Android's name for the open radio's USB device (its /dev/bus/usb path), to match an unplug against.</summary>
    private static string? _usbDeviceName;

    public static void SetDevice(UsbDeviceConnection connection, IRadioDevice radio, string? label = null, string? usbDeviceName = null)
    {
        Connection = connection;
        Radio = radio;
        DeviceLabel = label;
        _usbDeviceName = usbDeviceName;
        // The probe runs without a radio: its links serve this one from now on, without going down
        lock (SwapGate)
        {
            if (IsRunning && _slot is { HasRadio: false } slot)
            {
                Log($"{radio.Name} plugged in: the probe serves it now.");
                slot.Swap(radio).Dispose();
            }
        }
        RaiseChanged();
    }

    /// <summary>
    /// Closes the radio. A running probe carries on without one, its links up, so the desktop still sees the phone
    /// online, and takes the next radio plugged in.
    /// </summary>
    public static void CloseDevice()
    {
        lock (SwapGate)
        {
            // The links let go of the radio (their streams stop, the desktop is told) before it closes
            if (_slot is { HasRadio: true } slot)
            {
                slot.Swap(new ProbeNoRadio());
                if (IsRunning)
                    Log("The probe carries on without a radio until one is plugged in.");
            }
            try { Radio?.Dispose(); } catch { }
            Radio = null;
            DeviceLabel = null;
            _usbDeviceName = null;
            try { Connection?.Close(); } catch { }
            Connection = null;
        }
        RaiseChanged();
    }

    /// <summary>
    /// A USB device was unplugged. When it is the radio (or Android didn't say which), close it; a running probe
    /// carries on without a radio.
    /// </summary>
    public static void DeviceDetached(string? usbDeviceName = null)
    {
        if (Radio == null)
            return;
        if (usbDeviceName != null && _usbDeviceName != null && usbDeviceName != _usbDeviceName)
            return;
        Log($"{Radio.Name} unplugged.");
        CloseDevice();
    }

    /// <summary>This phone's name as desktops show it.</summary>
    public static string DeviceName => $"{Android.OS.Build.Manufacturer} {Android.OS.Build.Model}".Trim();

    /// <summary>What this probe is, sent in each link's hello: a phone, so the desktop offers no update or Wi-Fi setup.</summary>
    private static ProbeAbout About(Context context) => new(ProbeAbout.Android, AppVersion(context), Model: DeviceName);

    /// <summary>The app's version name (ApplicationDisplayVersion), or "?".</summary>
    private static string AppVersion(Context context)
    {
        try
        {
#pragma warning disable CA1422 // GetPackageInfo(string, int) is what API 26–32 has
            return context.PackageManager?.GetPackageInfo(context.PackageName ?? "", 0)?.VersionName ?? "?";
#pragma warning restore CA1422
        }
        catch (Exception)
        {
            return "?";
        }
    }

    /// <summary>
    /// The phone's LAN listener as the desktop should dial it ("ip:port"), on Wi-Fi or Ethernet; null when on neither
    /// (a cellular address is no use to a desktop on the LAN).
    /// </summary>
    public static string? PhoneLanAddress(int port)
    {
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                !(nic.Name.StartsWith("wlan", StringComparison.OrdinalIgnoreCase) || nic.Name.StartsWith("eth", StringComparison.OrdinalIgnoreCase)))
                continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(ua.Address))
                    return $"{ua.Address}:{port}";
            }
        }
        return null;
    }

    /// <summary>The phone's battery level and whether it's charging, for the desktop's Probes page (null if unreadable).</summary>
    private static ProbeDeviceStatus? BatteryStatus(Context context)
    {
        if (context.ApplicationContext?.GetSystemService(Context.BatteryService) is not Android.OS.BatteryManager battery)
            return null;
        int percent = battery.GetIntProperty((int)Android.OS.BatteryProperty.Capacity);
        return new ProbeDeviceStatus(percent is >= 0 and <= 100 ? percent : -1, battery.IsCharging);
    }

    /// <summary>
    /// Starts the probe for the paired desktop, and the foreground service that keeps it going: the phone dials the
    /// desktop (its LAN address first, then its public one), and listens on the LAN for the desktop to dial it. A LAN
    /// link from the desktop takes the radio; the dial-out waits until it ends.
    /// </summary>
    public static void StartUplink(Context context, PairedDesktop desktop)
    {
        // No radio plugged in: link all the same, so the desktop sees the phone online. The links serve a slot, so a
        // radio plugged in or out later changes what they serve while they stay up
        ProbeRadioSlot radio;
        lock (SwapGate)
            _slot = radio = new ProbeRadioSlot(Radio ?? new ProbeNoRadio());
        _context ??= context.ApplicationContext;
        var endpoint = ProbeAddress.StreamUri(desktop.Address);
        Uri? lanEndpoint = null;
        if (!string.IsNullOrEmpty(desktop.LanAddress))
        {
            try { lanEndpoint = ProbeAddress.StreamUri(desktop.LanAddress); } catch (FormatException) { }
        }

        // The probe's own listener takes the LAN port over from the responder
        StopResponder();
        ProbeServer? server = null;
        if (desktop.LanIdentity(DeviceName) is { } identity)
            server = new ProbeServer(radio, log: m => Log($"[lan] {m}"))
            {
                Outbox = Outbox(context),
                Identity = identity,
                DeviceStatus = () => BatteryStatus(context),
                Revoked = () => DesktopRefusedThisPhone(desktop),
                About = () => About(context),
            };

        var uplink = new ProbeUplink(radio, endpoint, m => Log($"[probe] {m}"))
        {
            DeviceStatus = () => BatteryStatus(context),
            // Revoke on the desktop's Probes page: forget it now, like a refused token
            Revoked = () => DesktopRefusedThisPhone(desktop),
            DeviceToken = desktop.DeviceToken,
            // A publicly trusted certificate (through Cloudflare), or the desktop's own key from pairing (LAN)
            CertificateValidation = desktop.CertificateValidator,
            Outbox = Outbox(context),
            LanEndpoint = lanEndpoint,
            PhoneLanAddress = () => Server is { } listening ? PhoneLanAddress(listening.Port) : null,
            About = () => About(context),
        };
        uplink.StateChanged += () =>
        {
            Log($"[probe] {uplink.StatusMessage}");
            if (uplink.State == ProbeUplinkState.Unpaired && Uplink == uplink)
                DesktopRefusedThisPhone(desktop);
            RaiseChanged();
        };
        uplink.DesktopLanAddressSeen += address => RememberDesktopLanAddress(context, desktop.ServerId, address);

        if (server != null)
        {
            server.LinkStarted += () =>
            {
                uplink.Suspend(); // frees the radio before the desktop's LAN session uses it
                Log($"[lan] {desktop.ServerName} connected on the LAN");
                RaiseChanged();
            };
            server.LinkEnded += () =>
            {
                Log($"[lan] {desktop.ServerName} left the LAN link; dialing it again");
                uplink.Resume();
                RaiseChanged();
            };
            try
            {
                server.Start();
            }
            catch (Exception ex)
            {
                // The port is taken, or no network: the dial-out still works
                Log($"[lan] Can't listen on the LAN: {ex.Message}");
                server.Dispose();
                server = null;
            }
        }
        else
        {
            Log("Paired before LAN links: the desktop can't dial this phone until it pairs again.");
        }

        Refusal = null;
        Uplink = uplink;
        Server = server;
        PeerName = desktop.ServerName;
        Log($"Dialing {desktop.ServerName} at {(lanEndpoint != null ? $"{lanEndpoint.Authority} (LAN), then " : "")}{endpoint}");
        Begin(context);
        uplink.Start();
    }

    /// <summary>The desktop's LAN HTTPS address changed: kept with the pairing, used from the next start.</summary>
    private static void RememberDesktopLanAddress(Context context, string serverId, string address)
    {
        try
        {
            ProbeAddress.BaseUri(address);
            var store = new DesktopPairingStore(context.ApplicationContext!);
            if (store.Load() is { } paired && paired.ServerId == serverId && paired.LanAddress != address)
            {
                store.Save(paired with { LanAddress = address });
                Log($"{paired.ServerName}'s LAN address is now {address}");
            }
        }
        catch (Exception ex)
        {
            Log($"Desktop LAN address not kept: {ex.Message}");
        }
    }

    public static void StopProbe()
    {
        var uplink = Uplink;
        var server = Server;
        if (uplink == null && server == null)
            return;
        Uplink = null;
        Server = null;
        _slot = null;
        _stats?.Dispose();
        _stats = null;
        LinkMbps = 0;
        try { uplink?.Dispose(); } catch { }
        try { server?.Dispose(); } catch { }
        Log("Probe stopped.");
        if (_context != null)
            StartResponder(_context); // the LAN port answers desktops again
        RaiseChanged(); // the service stops itself
    }

    // ---- The LAN port while the probe isn't running: answers desktops that dial, so pairing can start from them --------

    private static ProbeLanResponder? _responder;

    /// <summary>
    /// Raised (on a background thread) when a desktop dials this phone while the probe isn't running: its name, and
    /// whether it's the paired one (else it wants to pair).
    /// </summary>
    public static event Action<string, bool>? DesktopKnocked;

    /// <summary>
    /// Listens on the LAN port while the probe isn't running, so a desktop that dials this phone learns it isn't
    /// paired (and shows its pairing code) or that the probe is stopped, instead of finding nothing. No-op while the
    /// probe runs (its own listener has the port then) or when already listening.
    /// </summary>
    public static void StartResponder(Context context)
    {
        lock (Gate)
        {
            if (_responder != null || IsRunning)
                return;
            var app = context.ApplicationContext!;
            _context ??= app;
            var store = new DesktopPairingStore(app);
            var responder = new ProbeLanResponder(store.DeviceId, DeviceName, () => new DesktopPairingStore(app).Load()?.ServerId,
                log: m => Log($"[lan] {m}"))
            {
                PendingInvite = () => PendingInvite,
                StorePairing = paired => new DesktopPairingStore(app).Save(paired),
            };
            responder.PairedOverLan += paired =>
            {
                lock (Gate)
                    _pendingInvite = null;
                Refusal = null;
                try { PairedOverLan?.Invoke(paired); } catch (Exception ex) { Log($"[lan] {ex.Message}"); }
                RaiseChanged();
            };
            responder.DesktopKnocked += (name, _, paired) =>
            {
                try { DesktopKnocked?.Invoke(name, paired); } catch (Exception ex) { Log($"[lan] {ex.Message}"); }
            };
            try
            {
                responder.Start();
                _responder = responder;
            }
            catch (Exception ex)
            {
                responder.Dispose();
                Log($"[lan] Can't answer on LAN port {ProbeProtocol.DefaultPort}: {ex.Message}");
            }
        }
    }

    // ---- Pairing over the LAN: the scanned invite waits here until its desktop dials this phone ------------------------

    private static ProbeInvite? _pendingInvite;
    private static DateTime _pendingUntil;

    /// <summary>Raised (on a background thread) when a desktop finished pairing this phone over the LAN; it's stored already.</summary>
    public static event Action<PairedDesktop>? PairedOverLan;

    /// <summary>The scanned invite a desktop can still finish over the LAN (one with a secret, within the code's lifetime), or null.</summary>
    public static ProbeInvite? PendingInvite
    {
        get
        {
            lock (Gate)
                return _pendingInvite != null && DateTime.UtcNow < _pendingUntil ? _pendingInvite : null;
        }
    }

    /// <summary>
    /// Keeps a scanned invite so its desktop can finish pairing over the LAN when this phone can't reach the desktop's
    /// address (no VPN). Also makes sure the LAN port answers (the responder runs while the probe is stopped).
    /// </summary>
    public static void WaitForLanPairing(Context context, ProbeInvite invite)
    {
        if (string.IsNullOrEmpty(invite.PairingSecret))
            return;
        lock (Gate)
        {
            _pendingInvite = invite;
            _pendingUntil = DateTime.UtcNow + ProbeDeviceRegistry.CodeLifetime;
        }
        StartResponder(context);
    }

    public static void ClearPendingInvite()
    {
        lock (Gate)
            _pendingInvite = null;
    }

    private static void StopResponder()
    {
        lock (Gate)
        {
            _responder?.Dispose();
            _responder = null;
        }
    }

    private static void Begin(Context context)
    {
        _context = context.ApplicationContext;
        StartUploader(context);
        _lastSent = _lastRead = 0;
        _stats = new Timer(_ => ReportStats(), null, 2000, 2000);
        ProbeService.Start(context);
        RaiseChanged();
    }

    /// <summary>Every 2 s: the link rate against the raw rate it stands for.</summary>
    private static void ReportStats()
    {
        bool streaming;
        long sent, read;
        string peer;
        if (Server is { ClientEndPoint: { } client } server)
            (streaming, sent, read, peer) = (server.IsStreaming, server.BytesSent, server.RadioBytesRead, $"{client} (LAN)");
        else if (Uplink is { } uplink)
            (streaming, sent, read, peer) = (uplink.IsStreaming, uplink.BytesSent, uplink.RadioBytesRead, uplink.CurrentEndpoint.Authority);
        else
            return;
        double linkMbps = (sent - _lastSent) * 8 / 2.0 / 1e6, rawMbps = (read - _lastRead) * 8 / 2.0 / 1e6;
        bool valid = streaming && sent >= _lastSent && read >= _lastRead && rawMbps > 0;
        LinkMbps = valid ? linkMbps : 0;
        if (valid)
            Log($"[probe] {peer}: link {linkMbps:0.0} Mbit/s for {rawMbps:0} Mbit/s of raw samples ({linkMbps / rawMbps * 100:0.0}%)");
        _lastSent = sent;
        _lastRead = read;
        RaiseChanged();
    }

    /// <summary>The desktop no longer knows this phone's token (revoked there): the pairing is useless, drop it.</summary>
    private static void DesktopRefusedThisPhone(PairedDesktop desktop)
    {
        Refusal = $"{desktop.ServerName} no longer accepts this phone. Pair again: on the desktop, open Probes > Pair a phone.";
        if (_context != null)
            new DesktopPairingStore(_context).Clear();
        // Not on the uplink's own thread: disposing it there would wait for itself
        Task.Run(StopProbe);
    }

    private static void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch (Exception ex) { Android.Util.Log.Warn(Tag, $"Changed handler: {ex.Message}"); }
    }
}
