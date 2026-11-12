using Android.Content;
using Android.Hardware.Usb;
using RadioSignal.Hardware;
using RadioSignal.Remote;

namespace RadioSignalProbe;

/// <summary>
/// The probe's state for the whole process, not for one screen: the open HackRF, the running link (an uplink to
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

    public static HackRfDevice? HackRf { get; private set; }

    public static ProbeUplink? Uplink { get; private set; }

    public static ProbeServer? Server { get; private set; }

    /// <summary>A link (uplink or LAN listener) is running: the foreground service should be up.</summary>
    public static bool IsRunning => Uplink != null || Server != null;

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
            if (Uplink is { } uplink)
            {
                return uplink.State == ProbeUplinkState.Connected && uplink.IsStreaming
                    ? $"Streaming to {PeerName} · {LinkMbps:0.0} Mbit/s"
                    : uplink.StatusMessage;
            }
            if (Server is { } server)
            {
                return server.ClientEndPoint is { } client
                    ? server.IsStreaming ? $"Streaming to {client} · {LinkMbps:0.0} Mbit/s" : $"Serving {client}"
                    : $"Listening on port {server.Port}";
            }
            return HackRf != null ? "HackRF connected, probe stopped" : "No HackRF";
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

    /// <summary>One line naming the open HackRF for the screen (product, serial, firmware).</summary>
    public static string? DeviceLabel { get; private set; }

    public static void SetDevice(UsbDeviceConnection connection, HackRfDevice hackrf, string? label = null)
    {
        Connection = connection;
        HackRf = hackrf;
        DeviceLabel = label;
        RaiseChanged();
    }

    /// <summary>Stops the probe and closes the HackRF.</summary>
    public static void CloseDevice()
    {
        StopProbe();
        try { HackRf?.Dispose(); } catch { }
        HackRf = null;
        DeviceLabel = null;
        try { Connection?.Close(); } catch { }
        Connection = null;
        RaiseChanged();
    }

    /// <summary>The HackRF was unplugged: a probe without its radio is no use to the desktop.</summary>
    public static void DeviceDetached()
    {
        if (HackRf == null)
            return;
        Log("HackRF unplugged.");
        CloseDevice();
    }

    /// <summary>Starts dialing the paired desktop, and the foreground service that keeps it going.</summary>
    public static void StartUplink(Context context, PairedDesktop desktop)
    {
        var hackrf = HackRf ?? throw new InvalidOperationException("Connect the HackRF first.");
        var endpoint = ProbeAddress.StreamUri(desktop.Address);
        var uplink = new ProbeUplink(hackrf, endpoint, m => Log($"[probe] {m}"))
        {
            DeviceToken = desktop.DeviceToken,
            // A publicly trusted certificate (through Cloudflare), or the desktop's own key from pairing (LAN)
            CertificateValidation = desktop.CertificateValidator,
            Outbox = Outbox(context),
        };
        uplink.StateChanged += () =>
        {
            Log($"[probe] {uplink.StatusMessage}");
            if (uplink.State == ProbeUplinkState.Unpaired && Uplink == uplink)
                DesktopRefusedThisPhone(desktop);
            RaiseChanged();
        };
        Refusal = null;
        Uplink = uplink;
        PeerName = desktop.ServerName;
        Log($"Dialing {desktop.ServerName} at {endpoint}");
        Begin(context);
        uplink.Start();
    }

    /// <summary>The direct mode: the desktop dials this phone on the LAN.</summary>
    public static ProbeServer StartServer(Context context)
    {
        var hackrf = HackRf ?? throw new InvalidOperationException("Connect the HackRF first.");
        var server = new ProbeServer(hackrf, log: m => Log($"[probe] {m}")) { Outbox = Outbox(context) };
        server.Start();
        Server = server;
        PeerName = "the LAN";
        Begin(context);
        return server;
    }

    public static void StopProbe()
    {
        var uplink = Uplink;
        var server = Server;
        if (uplink == null && server == null)
            return;
        Uplink = null;
        Server = null;
        _stats?.Dispose();
        _stats = null;
        LinkMbps = 0;
        try { uplink?.Dispose(); } catch { }
        try { server?.Dispose(); } catch { }
        Log("Probe stopped.");
        RaiseChanged(); // the service stops itself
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
        if (Uplink is { } uplink)
            (streaming, sent, read, peer) = (uplink.IsStreaming, uplink.BytesSent, uplink.RadioBytesRead, uplink.Endpoint.Authority);
        else if (Server is { } server)
            (streaming, sent, read, peer) = (server.IsStreaming, server.BytesSent, server.RadioBytesRead, server.ClientEndPoint ?? "?");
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
