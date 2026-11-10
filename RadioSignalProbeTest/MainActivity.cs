using System.Runtime.InteropServices;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Runtime.Intrinsics;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Usb;
using Build = Android.OS.Build;
using Android.Views;
using RadioSignal.Dsp;
using RadioSignal.Hardware;

namespace RadioSignalProbeTest;

/// <summary>
/// One screen: buttons for each test and a log. Plugging the HackRF in launches the app (USB device filter), and
/// Android then asks once whether this app may use it.
/// </summary>
[Activity(Label = "RadioSignal Probe Test", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop,
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
[IntentFilter(new[] { UsbManager.ActionUsbDeviceAttached })]
[MetaData(UsbManager.ActionUsbDeviceAttached, Resource = "@xml/device_filter")]
public class MainActivity : Activity
{
    private const string Tag = "RSProbe";
    private const string ActionUsbPermission = "com.radiosignal.probetest.USB_PERMISSION";
    private const int GsgVendorId = 0x1d50;
    private static readonly int[] HackRfProductIds = { 0x6089, 0x604b, 0xcc15 }; // HackRF One, Jawbreaker, rad1o

    private TextView _log = null!;
    private ScrollView _scroll = null!;
    private readonly List<Button> _buttons = new();
    private UsbManager _usb = null!;
    private UsbReceiver? _receiver;
    private UsbDeviceConnection? _connection;
    private HackRfDevice? _hackrf;
    private volatile bool _busy;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        _usb = (UsbManager)GetSystemService(UsbService)!;
        BuildUi();

        _receiver = new UsbReceiver(this);
        var filter = new IntentFilter(ActionUsbPermission);
        filter.AddAction(UsbManager.ActionUsbDeviceDetached);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            RegisterReceiver(_receiver, filter, ReceiverFlags.NotExported);
        else
            RegisterReceiver(_receiver, filter);

        LogEnvironment();
        if (Intent?.Action == UsbManager.ActionUsbDeviceAttached)
            Connect();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.Action == UsbManager.ActionUsbDeviceAttached && _hackrf == null)
            Connect();
    }

    protected override void OnDestroy()
    {
        if (_receiver != null)
            UnregisterReceiver(_receiver);
        CloseDevice();
        base.OnDestroy();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // UI
    // ---------------------------------------------------------------------------------------------------------------

    private void BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        // Android 15+ draws apps edge to edge: keep the buttons clear of the status and navigation bars
        root.SetOnApplyWindowInsetsListener(new SystemBarPadding(24));

        var grid = new GridLayout(this) { ColumnCount = 2 };
        AddButton(grid, "Connect HackRF", Connect);
        AddButton(grid, "Disconnect", () => { CloseDevice(); Log("Disconnected."); });
        AddButton(grid, "RX 10 MSPS", () => RunTest(() => RxTest(10.0, channelize: false)));
        AddButton(grid, "RX 20 MSPS", () => RunTest(() => RxTest(20.0, channelize: false)));
        AddButton(grid, "RX 10 + channel", () => RunTest(() => RxTest(10.0, channelize: true)));
        AddButton(grid, "RX 20 + channel", () => RunTest(() => RxTest(20.0, channelize: true)));
        AddButton(grid, "DSP benchmark", () => RunTest(DspBenchmark));
        AddButton(grid, "Clear log", () => _log.Text = "");
        root.AddView(grid);

        _scroll = new ScrollView(this);
        _log = new TextView(this) { Typeface = Typeface.Monospace, TextSize = 11f };
        _log.SetTextIsSelectable(true);
        _scroll.AddView(_log);
        root.AddView(_scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        SetContentView(root);
    }

    private void AddButton(GridLayout grid, string text, Action onClick)
    {
        var button = new Button(this) { Text = text };
        button.SetAllCaps(false);
        button.Click += (_, _) => onClick();
        var lp = new GridLayout.LayoutParams(GridLayout.InvokeSpec(GridLayout.Undefined, 1f),
                                             GridLayout.InvokeSpec(GridLayout.Undefined, 1f)) { Width = 0 };
        grid.AddView(button, lp);
        _buttons.Add(button);
    }

    private void Log(string line)
    {
        Android.Util.Log.Info(Tag, line);
        RunOnUiThread(() =>
        {
            _log.Append(line + "\n");
            _scroll.Post(() => _scroll.FullScroll(FocusSearchDirection.Down));
        });
    }

    private void RunTest(Action test)
    {
        if (_busy)
            return;
        _busy = true;
        SetButtonsEnabled(false);
        Task.Run(() =>
        {
            try
            {
                test();
            }
            catch (Exception ex)
            {
                Log($"FAILED: {ex.GetType().Name}: {ex.Message}");
                Android.Util.Log.Error(Tag, ex.ToString());
            }
            finally
            {
                _busy = false;
                RunOnUiThread(() => SetButtonsEnabled(true));
            }
        });
    }

    private void SetButtonsEnabled(bool enabled)
    {
        foreach (var b in _buttons)
            b.Enabled = enabled;
    }

    private void LogEnvironment()
    {
        Log($"Device:  {Build.Manufacturer} {Build.Model}, Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt})");
        Log($"Runtime: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} cores");
        Log($"SIMD:    Vector128 accelerated={Vector128.IsHardwareAccelerated}, Vector256 accelerated={Vector256.IsHardwareAccelerated}");
        try
        {
            Log($"libhackrf: {HackRfDevice.LibraryRelease}");
        }
        catch (Exception ex)
        {
            Log($"libhackrf FAILED to load/init: {ex.GetType().Name}: {ex.Message}");
        }
        Log("");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // USB permission and open
    // ---------------------------------------------------------------------------------------------------------------

    private void Connect()
    {
        if (_hackrf != null)
        {
            Log($"Already connected: {_hackrf}");
            return;
        }
        var device = _usb.DeviceList?.Values.FirstOrDefault(d => d.VendorId == GsgVendorId && HackRfProductIds.Contains(d.ProductId));
        if (device == null)
        {
            Log("No HackRF found. Plug it into the phone's USB-C port.");
            return;
        }
        if (_usb.HasPermission(device))
        {
            OpenDevice(device);
            return;
        }
        // The system adds EXTRA_PERMISSION_GRANTED to this intent, so it must be mutable (and explicit, API 34+)
        var intent = new Intent(ActionUsbPermission).SetPackage(PackageName);
        var flags = OperatingSystem.IsAndroidVersionAtLeast(31) ? PendingIntentFlags.Mutable : 0;
        var pending = PendingIntent.GetBroadcast(this, 0, intent, flags);
        Log("Asking for USB permission...");
        _usb.RequestPermission(device, pending);
    }

    internal void OnPermissionResult(UsbDevice? device, bool granted)
    {
        if (!granted || device == null)
        {
            Log("USB permission denied.");
            return;
        }
        OpenDevice(device);
    }

    internal void OnDetached(UsbDevice? device)
    {
        if (device == null || device.VendorId != GsgVendorId || _hackrf == null)
            return;
        Log("HackRF unplugged.");
        if (!_busy)
            CloseDevice();
    }

    private void OpenDevice(UsbDevice device)
    {
        try
        {
            _connection = _usb.OpenDevice(device) ?? throw new InvalidOperationException("UsbManager.OpenDevice returned null");
            int fd = _connection.FileDescriptor;
            var sw = Stopwatch.StartNew();
            _hackrf = HackRfDevice.OpenFromFileDescriptor(fd, device.SerialNumber ?? "");
            Log($"Opened via fd {fd} in {sw.ElapsedMilliseconds} ms");
            Log($"  {device.ProductName} serial {device.SerialNumber}");
            Log($"  firmware {_hackrf.FirmwareVersion}, USB API 0x{_hackrf.UsbApiVersion:x4}, libhackrf {HackRfDevice.LibraryRelease}");
            Log("");
        }
        catch (Exception ex)
        {
            Log($"Open FAILED: {ex.GetType().Name}: {ex.Message}");
            Android.Util.Log.Error(Tag, ex.ToString());
            CloseDevice();
        }
    }

    private void CloseDevice()
    {
        try { _hackrf?.Dispose(); } catch { }
        _hackrf = null;
        try { _connection?.Close(); } catch { }
        _connection = null;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Tests
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Streams for 10 s at <paramref name="rateMHz"/> and reports throughput and losses: host-side drops (the reader
    /// fell behind and a whole 256 KB transfer did not fit the ring) and firmware shortfalls (USB did not drain the
    /// HackRF fast enough). With <paramref name="channelize"/>, every buffer also goes through the same
    /// shift + FIR + decimate-by-16 the probe would stream (200 kHz channel, 150 kHz offset).
    /// </summary>
    private void RxTest(double rateMHz, bool channelize)
    {
        var device = _hackrf ?? throw new InvalidOperationException("Connect the HackRF first.");
        const double seconds = 10.0;
        const int decimation = 16;
        Log($"RX {rateMHz} MSPS at 915 MHz for {seconds:0} s{(channelize ? $", channelizing (M={decimation})" : "")}...");

        device.SampleFrequencyMHz = rateMHz;
        device.FilterBandwidthMHz = rateMHz * 0.75;
        device.CarrierFrequencyMHz = 915.0;
        device.LNAGainDb = 16;
        device.VGAGainDb = 20;

        var buffer = new byte[256 * 1024];
        var iq = new ComplexF[buffer.Length / 2];
        var channel = new ComplexF[iq.Length / decimation + 1];
        var fir = new DecimatingFirFilter();
        long bytes = 0;
        long dspTicks = 0;

        var sw = Stopwatch.StartNew();
        double nextReport = 1.0;
        using (var rx = device.StartRx(enableAmp: false))
        {
            // The firmware resets its shortfall counter when streaming starts, so take the baseline after that
            uint? shortfallsBefore = device.TryGetM0State()?.NumShortfalls;
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                rx.Read(buffer);
                bytes += buffer.Length;
                if (channelize)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    int n = ComplexF.ConvertFromHackRfBytes(buffer, iq);
                    fir.Process(iq, n, channel, rateMHz * 1e6, 200_000, decimation, 150_000);
                    dspTicks += Stopwatch.GetTimestamp() - t0;
                }
                double t = sw.Elapsed.TotalSeconds;
                if (t >= nextReport)
                {
                    Log($"  {t,4:0.0} s  {bytes / t / 1e6,6:0.0} MB/s  ring {rx.RingFill * 100,3:0}%  dropped {rx.DroppedTransfers}");
                    nextReport += 1.0;
                }
            }
            double elapsed = sw.Elapsed.TotalSeconds;
            uint? shortfallsAfter = device.TryGetM0State()?.NumShortfalls;
            double expectedMBps = rateMHz * 2.0;
            double mbps = bytes / elapsed / 1e6;
            Log($"Result: {mbps:0.00} MB/s of {expectedMBps:0.00} expected ({mbps / expectedMBps * 100:0.0}%)");
            Log($"  host drops: {rx.DroppedTransfers} transfers ({rx.DroppedBytes / 1e6:0.0} MB)");
            Log(shortfallsBefore.HasValue && shortfallsAfter.HasValue
                ? $"  firmware shortfalls: {(shortfallsAfter.Value >= shortfallsBefore.Value ? shortfallsAfter.Value - shortfallsBefore.Value : shortfallsAfter.Value)}"
                : "  firmware shortfalls: n/a (firmware too old for M0 state)");
            if (channelize)
            {
                double dspSeconds = (double)dspTicks / Stopwatch.Frequency;
                Log($"  channelizer: {dspSeconds * 1000:0} ms for {elapsed:0.0} s of air time = {dspSeconds / elapsed * 100:0.0}% of real time");
            }
        }
        Log("");
    }

    /// <summary>
    /// The same CPU benchmark as on the desktop (1 s of 20 MSPS: byte conversion, real-tap FIR, shifted FIR, 511
    /// taps, M=16, all cores), plus a single-core comparison of the scalar and Vector128 complex-tap kernels.
    /// Needs no HackRF.
    /// </summary>
    private void DspBenchmark()
    {
        const int rate = 20_000_000, m = 16;
        Log("DSP benchmark: 1 s of 20 MSPS, 200 kHz channel, M=16, best of 6");
        var raw = new byte[rate * 2];
        new Random(1).NextBytes(raw);
        var iq = new ComplexF[rate];
        var output = new ComplexF[rate / m];
        var fir = new DecimatingFirFilter();
        double bestConvert = double.MaxValue, bestReal = double.MaxValue, bestShifted = double.MaxValue;
        for (int pass = 0; pass < 6; pass++)
        {
            var sw = Stopwatch.StartNew();
            ComplexF.ConvertFromHackRfBytes(raw, iq);
            bestConvert = Math.Min(bestConvert, sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            fir.Process(iq, rate, output, rate, 200_000, m, 0);
            bestReal = Math.Min(bestReal, sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            fir.Process(iq, rate, output, rate, 200_000, m, 150_000);
            bestShifted = Math.Min(bestShifted, sw.Elapsed.TotalMilliseconds);
        }
        Log($"  all cores: convert {bestConvert:0.0} ms, FIR real-tap {bestReal:0.0} ms, FIR shifted {bestShifted:0.0} ms");

        // Single core, complex-tap kernel only: 511 taps per output, as many outputs as 1 s of 20 MSPS at M=16
        const int taps = 511, outputs = rate / m;
        var window = new ComplexF[taps];
        var flat = new float[2 * taps];
        var swapped = new float[2 * taps];
        var rng = new Random(2);
        for (int k = 0; k < taps; k++)
        {
            window[k] = new ComplexF((float)rng.NextDouble(), (float)rng.NextDouble());
            flat[2 * k] = swapped[2 * k + 1] = (float)rng.NextDouble();
            flat[2 * k + 1] = swapped[2 * k] = (float)rng.NextDouble();
        }
        double Time(Func<ComplexF> kernel)
        {
            double best = double.MaxValue;
            for (int pass = 0; pass < 3; pass++)
            {
                var sw = Stopwatch.StartNew();
                ComplexF sink = default;
                for (int i = 0; i < outputs; i++)
                    sink = kernel();
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
                GC.KeepAlive(sink);
            }
            return best;
        }
        double scalar = Time(() => SimdKernels.DotComplexTapsScalar(window, flat, swapped));
        string v128 = Vector128.IsHardwareAccelerated
            ? $"{Time(() => SimdKernels.DotComplexTaps128(window, flat, swapped)):0} ms"
            : "not accelerated";
        Log($"  one core, shifted-FIR kernel: scalar {scalar:0} ms, Vector128 {v128}");
        Log("  (each figure is the time to process 1 s of signal; under 1000 ms keeps up)");
        Log("");
    }

    // ---------------------------------------------------------------------------------------------------------------

    private sealed class SystemBarPadding : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        private readonly int _margin;

        public SystemBarPadding(int margin) => _margin = margin;

        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            int left, top, right, bottom;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                (left, top, right, bottom) = (bars.Left, bars.Top, bars.Right, bars.Bottom);
            }
            else
            {
#pragma warning disable CA1422 // replaced by GetInsets on API 30+
                (left, top, right, bottom) = (insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop,
                                              insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
#pragma warning restore CA1422
            }
            v.SetPadding(left + _margin, top + _margin, right + _margin, bottom + _margin);
            return insets;
        }
    }

    private sealed class UsbReceiver : BroadcastReceiver
    {
        private readonly MainActivity _activity;

        public UsbReceiver(MainActivity activity) => _activity = activity;

        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent == null)
                return;
            UsbDevice? device = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? (UsbDevice?)intent.GetParcelableExtra(UsbManager.ExtraDevice, Java.Lang.Class.FromType(typeof(UsbDevice)))
#pragma warning disable CA1422 // the typed overload above is API 33+
                : (UsbDevice?)intent.GetParcelableExtra(UsbManager.ExtraDevice);
#pragma warning restore CA1422
            if (intent.Action == ActionUsbPermission)
                _activity.OnPermissionResult(device, intent.GetBooleanExtra(UsbManager.ExtraPermissionGranted, false));
            else if (intent.Action == UsbManager.ActionUsbDeviceDetached)
                _activity.OnDetached(device);
        }
    }
}
