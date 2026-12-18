using Android.Content;
using Android.Content.PM;
using Android.Hardware.Usb;
using Android.Net.Wifi;
using Android.OS;

namespace RadioSignalProbe;

/// <summary>
/// Keeps the probe running with the screen off or the app closed: a foreground service (type connectedDevice:
/// the HackRF on USB) with an ongoing notification that shows the link and has a Stop button. While it runs it
/// holds a partial wake lock (the CPU keeps channelizing with the screen off) and a low-latency Wi-Fi lock (the
/// radio stays out of power save, which would otherwise add tens of ms of latency and drop throughput). It
/// stops itself when the probe stops (<see cref="ProbeRuntime.IsRunning"/>), and stops the probe once it has gone
/// <see cref="NoRadioTimeout"/> with no radio plugged in, so a forgotten probe doesn't run on in the background.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class ProbeService : Service
{
    private const int NotificationId = 1;
    private const string ChannelId = "probe";
    private const string ActionStop = "com.radiosignal.probe.STOP_PROBE";

    /// <summary>How long the probe runs with no radio plugged in before it stops itself.</summary>
    private static readonly TimeSpan NoRadioTimeout = TimeSpan.FromMinutes(5);

    private PowerManager.WakeLock? _wakeLock;
    private WifiManager.WifiLock? _wifiLock, _lowLatencyLock;
    private DetachReceiver? _detach;
    private string? _shownText;
    private bool _started;
    private readonly object _noRadioGate = new();
    private Timer? _noRadioTimer;
    private DateTime? _noRadioDeadline;

    /// <summary>Starts (or refreshes) the service. Call from the foreground: Android 12+ refuses it from the background.</summary>
    public static void Start(Context context) =>
        context.StartForegroundService(new Intent(context, typeof(ProbeService)));

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionStop)
        {
            ProbeRuntime.Log("Stopped from the notification.");
            Task.Run(ProbeRuntime.StopProbe); // Changed then stops this service
            return StartCommandResult.NotSticky;
        }
        if (!ProbeRuntime.IsRunning)
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        if (!_started)
        {
            _started = true;
            CreateChannel();
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, BuildNotification(ProbeRuntime.StatusLine), ForegroundService.TypeConnectedDevice);
            else
                StartForeground(NotificationId, BuildNotification(ProbeRuntime.StatusLine));
            AcquireLocks();
            _detach = new DetachReceiver();
            var filter = new IntentFilter(UsbManager.ActionUsbDeviceDetached);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                RegisterReceiver(_detach, filter, ReceiverFlags.NotExported);
            else
                RegisterReceiver(_detach, filter);
            ProbeRuntime.Changed += OnRuntimeChanged;
            ProbeRuntime.Log("Running in the background: the probe keeps going with the screen off or the app closed.");
            OnRuntimeChanged(); // a probe started with no radio starts its countdown now
        }
        // Not restarted by the system after being killed: the radio's USB connection died with the process
        return StartCommandResult.NotSticky;
    }

    private void OnRuntimeChanged()
    {
        // An outbox upload keeps the service (and the process) up after the link stops
        if (!ProbeRuntime.IsRunning && !ProbeRuntime.IsUploading)
        {
            CancelNoRadioCountdown();
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
            return;
        }
        DateTime? deadline = UpdateNoRadioCountdown();
        string text = ProbeRuntime.IsRunning ? ProbeRuntime.StatusLine : "Uploading the outbox";
        if (deadline is { } stopsAt)
            text += $"\nStops at {stopsAt:t} unless a radio is plugged in";
        if (ProbeRuntime.OutboxLine is { } outbox)
            text += "\n" + outbox;
        if (text == _shownText)
            return;
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.Notify(NotificationId, BuildNotification(text));
    }

    /// <summary>
    /// Starts the countdown when the running probe has no radio and cancels it when one is plugged in (or the probe
    /// stops). Returns when the probe will stop, while counting down.
    /// </summary>
    private DateTime? UpdateNoRadioCountdown()
    {
        lock (_noRadioGate)
        {
            if (!ProbeRuntime.IsRunning || ProbeRuntime.Radio != null)
            {
                CancelNoRadioCountdown();
                return null;
            }
            if (_noRadioDeadline == null)
            {
                _noRadioDeadline = DateTime.Now + NoRadioTimeout;
                _noRadioTimer = new Timer(_ => OnNoRadioTimeout(), null, NoRadioTimeout, Timeout.InfiniteTimeSpan);
                ProbeRuntime.Log($"No radio plugged in: the probe stops in {NoRadioTimeout.TotalMinutes:0} minutes unless one is.");
            }
            return _noRadioDeadline;
        }
    }

    private void CancelNoRadioCountdown()
    {
        lock (_noRadioGate)
        {
            _noRadioTimer?.Dispose();
            _noRadioTimer = null;
            _noRadioDeadline = null;
        }
    }

    private void OnNoRadioTimeout()
    {
        lock (_noRadioGate)
        {
            // A radio was plugged in (or the probe stopped) just as the timer fired
            if (_noRadioDeadline == null || !ProbeRuntime.IsRunning || ProbeRuntime.Radio != null)
                return;
            _noRadioTimer?.Dispose();
            _noRadioTimer = null;
            _noRadioDeadline = null;
        }
        ProbeRuntime.Log($"No radio plugged in for {NoRadioTimeout.TotalMinutes:0} minutes: stopping the probe.");
        ProbeRuntime.StopProbe(); // Changed then stops this service
    }

    private void CreateChannel()
    {
        var channel = new NotificationChannel(ChannelId, "Probe link", NotificationImportance.Low)
        {
            Description = "Shown while the phone serves its radio to the desktop",
        };
        channel.SetShowBadge(false);
        ((NotificationManager?)GetSystemService(NotificationService))?.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification(string text)
    {
        _shownText = text;
        var open = PendingIntent.GetActivity(this, 0,
            new Intent(this, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var stop = PendingIntent.GetService(this, 1,
            new Intent(this, typeof(ProbeService)).SetAction(ActionStop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var builder = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_stat_radiosignal)!
            .SetContentTitle("RadioSignal probe")!
            .SetContentText(text.Split('\n')[0])!
            .SetStyle(new Notification.BigTextStyle().BigText(text))!
            .SetContentIntent(open)!
            .SetOngoing(true)!
            .SetOnlyAlertOnce(true)!
            .SetCategory(Notification.CategoryService)!
            .AddAction(new Notification.Action.Builder(
                Android.Graphics.Drawables.Icon.CreateWithResource(this, Android.Resource.Drawable.IcMenuCloseClearCancel), "Stop", stop).Build())!;
        // Show it at once: Android 12+ otherwise holds a new foreground service's notification back for ~10 s
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            builder.SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate);
        return builder.Build()!;
    }

    private void AcquireLocks()
    {
        var power = (PowerManager?)GetSystemService(PowerService);
        _wakeLock = power?.NewWakeLock(WakeLockFlags.Partial, "RadioSignal:probe");
        _wakeLock?.SetReferenceCounted(false);
        _wakeLock?.Acquire();

        var wifi = (WifiManager?)ApplicationContext!.GetSystemService(WifiService);
        // Both kinds, because neither covers every case. Low latency (API 29+) only takes effect while the screen is on
        // and the app is in front; with the screen off it falls back to high performance, which keeps Wi-Fi out of
        // power save on the Android versions that still honour it. The pump's send queue rides out what's left.
#pragma warning disable CA1422 // high performance is deprecated, but still the only screen-off lock on many phones
        _wifiLock = wifi?.CreateWifiLock(Android.Net.WifiMode.FullHighPerf, "RadioSignal:probe");
#pragma warning restore CA1422
        _wifiLock?.SetReferenceCounted(false);
        _wifiLock?.Acquire();
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            _lowLatencyLock = wifi?.CreateWifiLock(Android.Net.WifiMode.FullLowLatency, "RadioSignal:probe-low-latency");
            _lowLatencyLock?.SetReferenceCounted(false);
            _lowLatencyLock?.Acquire();
        }
    }

    public override void OnDestroy()
    {
        ProbeRuntime.Changed -= OnRuntimeChanged;
        CancelNoRadioCountdown();
        if (_detach != null)
            UnregisterReceiver(_detach);
        try { if (_wakeLock?.IsHeld == true) _wakeLock.Release(); } catch { }
        try { if (_wifiLock?.IsHeld == true) _wifiLock.Release(); } catch { }
        try { if (_lowLatencyLock?.IsHeld == true) _lowLatencyLock.Release(); } catch { }
        if (_started)
            ProbeRuntime.Log("Background running ended.");
        base.OnDestroy();
    }

    /// <summary>With the activity closed, this is what notices the radio being unplugged.</summary>
    private sealed class DetachReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == UsbManager.ActionUsbDeviceDetached)
            {
                UsbDevice? device = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? (UsbDevice?)intent.GetParcelableExtra(UsbManager.ExtraDevice, Java.Lang.Class.FromType(typeof(UsbDevice)))
#pragma warning disable CA1422 // the typed overload above is API 33+
                    : (UsbDevice?)intent.GetParcelableExtra(UsbManager.ExtraDevice);
#pragma warning restore CA1422
                string? name = device?.DeviceName;
                Task.Run(() => ProbeRuntime.DeviceDetached(name));
            }
        }
    }
}
