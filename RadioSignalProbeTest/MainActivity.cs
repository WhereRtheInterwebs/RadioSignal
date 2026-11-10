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
// A pairing QR code scanned with the camera app (rsprobe://pair?...) opens here too
[IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = RadioSignal.Remote.ProbeInvite.Scheme, DataHost = "pair")]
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
    private volatile bool _busy;

    /// <summary>The open HackRF lives in <see cref="ProbeRuntime"/>, so it outlives this screen while the probe runs.</summary>
    private static HackRfDevice? _hackrf => ProbeRuntime.HackRf;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Only while this screen is visible: background streaming doesn't need the screen on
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

        // Reopened while the probe runs in the background: show what it has been doing
        var history = ProbeRuntime.History;
        if (history.Length > 0)
            _log.Text = string.Join("\n", history) + "\n";
        ProbeRuntime.Logged += OnRuntimeLogged;
        ProbeRuntime.Changed += OnRuntimeChanged;
        // Recordings staged earlier upload while the app is open, even before a probe link starts
        ProbeRuntime.StartUploader(this);

        if (history.Length == 0)
            LogEnvironment();
        if (Intent?.Action == UsbManager.ActionUsbDeviceAttached)
            Connect();
        else if (Intent?.Action == Intent.ActionView)
            OnInviteScanned(Intent.DataString);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.Action == UsbManager.ActionUsbDeviceAttached && _hackrf == null)
            Connect();
        else if (intent?.Action == Intent.ActionView)
            OnInviteScanned(intent.DataString);
    }

    protected override void OnDestroy()
    {
        ProbeRuntime.Logged -= OnRuntimeLogged;
        ProbeRuntime.Changed -= OnRuntimeChanged;
        if (_receiver != null)
            UnregisterReceiver(_receiver);
        // A running probe carries on in ProbeService; otherwise nothing needs the HackRF any more
        if (!ProbeRuntime.IsRunning && !_busy)
            ProbeRuntime.CloseDevice();
        base.OnDestroy();
    }

    private void OnRuntimeLogged(string line) => RunOnUiThread(() =>
    {
        _log.Append(line + "\n");
        _scroll.Post(() => _scroll.FullScroll(FocusSearchDirection.Down));
    });

    /// <summary>The probe's state changed (maybe from the notification, or the desktop revoking this phone).</summary>
    private void OnRuntimeChanged() => RunOnUiThread(() =>
    {
        if (ProbeRuntime.Refusal is { } refusal && _paired != null && ProbeRuntime.Uplink == null)
        {
            _paired = null;
            ShowDesktopStatus(refusal);
        }
        _probeStatus.Text = ProbeRuntime.StatusLine;
        ShowOutboxStatus();
    });

    private TextView _outboxStatus = null!;
    private EditText _outboxCap = null!;

    private void ShowOutboxStatus()
    {
        string cap = ProbeRuntime.CapGigabytes(this) is { } gb ? $"cap {gb:0.#} GB" : "cap: half the free space";
        _outboxStatus.Text = $"{ProbeRuntime.OutboxLine ?? "Outbox: empty"} ({cap})";
    }

    private void SaveOutboxCap()
    {
        string text = (_outboxCap.Text ?? "").Trim().Replace(',', '.');
        double? gb = double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0
            ? v
            : null;
        if (gb == ProbeRuntime.CapGigabytes(this))
            return;
        ProbeRuntime.SetCapGigabytes(this, gb);
        Log(gb is { } set ? $"Outbox cap set to {set:0.#} GB." : "Outbox cap: half the free space.");
        ShowOutboxStatus();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // UI
    // ---------------------------------------------------------------------------------------------------------------

    private void BuildUi()
    {
        // The Probe tab: the probe's controls, status and log
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };

        // Which desktop this phone is paired with
        _pairing = new DesktopPairingStore(this);
        _paired = _pairing.Load();
        _desktopStatus = new TextView(this) { TextSize = 14f };
        root.AddView(_desktopStatus);

        // For pairing by code: the desktop's address, as used in the browser (e.g. radio.example.com)
        _desktopAddress = new EditText(this)
        {
            Hint = "Desktop address (as in the browser)",
            Text = _paired?.Address ?? "",
            InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationUri,
        };
        _desktopAddress.SetSingleLine(true);
        root.AddView(_desktopAddress);

        // Accept any certificate (for a desktop whose key the phone doesn't have): encrypted, but not authenticated
        _ignoreTrust = new CheckBox(this) { Text = "Ignore certificate trust (unsafe)", Checked = _paired?.IgnoreTrust ?? false };
        _ignoreTrust.CheckedChange += OnIgnoreTrustChanged;
        root.AddView(_ignoreTrust);
        ShowDesktopStatus();

        // What the probe is doing (the same line as the notification)
        _probeStatus = new TextView(this) { TextSize = 14f, Text = ProbeRuntime.StatusLine };
        root.AddView(_probeStatus);

        // The outbox: full-rate recordings the desktop asked for, waiting to upload; and how much it may hold
        _outboxStatus = new TextView(this) { TextSize = 14f };
        root.AddView(_outboxStatus);
        double? capGb = ProbeRuntime.CapGigabytes(this);
        _outboxCap = new EditText(this)
        {
            Hint = "Outbox cap in GB (empty: half the free space)",
            Text = capGb is { } gb ? gb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "",
            InputType = Android.Text.InputTypes.ClassNumber | Android.Text.InputTypes.NumberFlagDecimal,
        };
        _outboxCap.SetSingleLine(true);
        _outboxCap.FocusChange += (_, e) => { if (!e.HasFocus) SaveOutboxCap(); };
        _outboxCap.EditorAction += (_, e) => { SaveOutboxCap(); e.Handled = false; };
        root.AddView(_outboxCap);
        ShowOutboxStatus();

        var grid = new GridLayout(this) { ColumnCount = 2 };
        AddButton(grid, "Connect HackRF", Connect);
        AddButton(grid, "Disconnect", () => { CloseDevice(); Log("Disconnected."); });
        AddButton(grid, "Scan QR to pair", ScanToPair);
        AddButton(grid, "Pair with code", PairWithCode);
        AddButton(grid, "Connect to desktop", StartUplink);
        AddButton(grid, "Forget desktop", ForgetDesktop);
        AddButton(grid, "Serve on LAN", StartServing);
        AddButton(grid, "Stop probe", StopServing);
        AddButton(grid, "Allow background running", AskToRunInBackground);
        AddButton(grid, "Close screen", Finish);
        AddButton(grid, "RX 10 MSPS", () => RunTest(() => RxTest(10.0, channelize: false)));
        AddButton(grid, "RX 20 MSPS", () => RunTest(() => RxTest(20.0, channelize: false)));
        AddButton(grid, "RX 10 + channel", () => RunTest(() => RxTest(10.0, channelize: true)));
        AddButton(grid, "RX 20 + channel", () => RunTest(() => RxTest(20.0, channelize: true)));
        AddButton(grid, "DSP benchmark", () => RunTest(DspBenchmark));
        AddButton(grid, "Clear log", () => _log.Text = "");
        AddButton(grid, "Soak: old FIR", () => RunTest(() => ChannelizerSoak(0)));
        AddButton(grid, "Soak: streaming", () => RunTest(() => ChannelizerSoak(1)));
        AddButton(grid, "Soak: old, Span copy", () => RunTest(() => ChannelizerSoak(2)));
        AddButton(grid, "Soak: streaming, spans", () => RunTest(() => ChannelizerSoak(3)));
        AddButton(grid, "Copy speeds", () => RunTest(CopyBenchmark));
        root.AddView(grid);

        _scroll = new ScrollView(this);
        _log = new TextView(this) { Typeface = Typeface.Monospace, TextSize = 11f };
        _log.SetTextIsSelectable(true);
        _scroll.AddView(_log);
        root.AddView(_scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // Two tabs: Probe (the controls above) and View (the paired desktop's UI)
        var outer = new LinearLayout(this) { Orientation = Orientation.Vertical };
        // Android 15+ draws apps edge to edge: keep the content clear of the status and navigation bars
        outer.SetOnApplyWindowInsetsListener(new SystemBarPadding(24));
        var tabs = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _probeTab = AddTab(tabs, "Probe", () => ShowTab(view: false));
        _viewTab = AddTab(tabs, "View", () => ShowTab(view: true));
        outer.AddView(tabs);
        var content = new FrameLayout(this);
        _probePanel = root;
        content.AddView(root, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _desktopView = new DesktopView(this);
        _desktopView.Root.Visibility = ViewStates.Gone;
        content.AddView(_desktopView.Root, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        outer.AddView(content, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        SetContentView(outer);
        ShowTab(view: false);
    }

    private View _probePanel = null!;
    private DesktopView _desktopView = null!;
    private Button _probeTab = null!, _viewTab = null!;
    private bool _viewShown;

    private Button AddTab(LinearLayout tabs, string text, Action onClick)
    {
        var tab = new Button(this) { Text = text };
        tab.SetAllCaps(false);
        tab.Click += (_, _) => onClick();
        tabs.AddView(tab, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        return tab;
    }

    /// <summary>
    /// Switches between the probe's controls and the desktop's UI. The probe keeps running either way; the desktop
    /// page loads the first time View opens and stays loaded after that.
    /// </summary>
    private void ShowTab(bool view)
    {
        _viewShown = view;
        _probePanel.Visibility = view ? ViewStates.Gone : ViewStates.Visible;
        _desktopView.Root.Visibility = view ? ViewStates.Visible : ViewStates.Gone;
        _probeTab.Enabled = view;
        _viewTab.Enabled = !view;
        if (view)
            _desktopView.Show(_paired);
        UpdateBackHandling();
    }

    /// <summary>
    /// Back goes back in the desktop's pages first, then to the Probe tab, then out of the app. On Android 13+ that
    /// is a back callback, registered only while View shows (Android 16 with this target SDK uses predictive back
    /// and no longer calls <see cref="OnBackPressed"/>); from the Probe tab, Back leaves the app as usual.
    /// </summary>
    private void UpdateBackHandling()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return;
        var dispatcher = OnBackInvokedDispatcher;
        if (_viewShown && _backCallback == null)
        {
            _backCallback = new BackCallback(HandleViewBack);
            dispatcher.RegisterOnBackInvokedCallback(Android.Window.IOnBackInvokedDispatcher.PriorityDefault, _backCallback);
        }
        else if (!_viewShown && _backCallback != null)
        {
            dispatcher.UnregisterOnBackInvokedCallback(_backCallback);
            _backCallback = null;
        }
    }

    private BackCallback? _backCallback;

    private void HandleViewBack()
    {
        if (!_desktopView.GoBack())
            ShowTab(view: false);
    }

    private sealed class BackCallback(Action onBack) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => onBack();
    }

    /// <summary>Before Android 13: the same, through the old back handling.</summary>
#pragma warning disable CA1422 // OnBackPressed: what Android before 13 calls
    public override void OnBackPressed()
    {
        if (_viewShown && _desktopView.GoBack())
            return;
        if (_viewShown)
        {
            ShowTab(view: false);
            return;
        }
        base.OnBackPressed();
    }
#pragma warning restore CA1422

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

    /// <summary>To logcat, this screen and the runtime's history (which a reopened screen shows).</summary>
    private static void Log(string line) => ProbeRuntime.Log(line);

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
        if (_busy)
            Log("HackRF unplugged.");
        else
            ProbeRuntime.DeviceDetached();
    }

    private void OpenDevice(UsbDevice device)
    {
        UsbDeviceConnection? connection = null;
        try
        {
            connection = _usb.OpenDevice(device) ?? throw new InvalidOperationException("UsbManager.OpenDevice returned null");
            int fd = connection.FileDescriptor;
            var sw = Stopwatch.StartNew();
            var hackrf = HackRfDevice.OpenFromFileDescriptor(fd, device.SerialNumber ?? "");
            ProbeRuntime.SetDevice(connection, hackrf);
            Log($"Opened via fd {fd} in {sw.ElapsedMilliseconds} ms");
            Log($"  {device.ProductName} serial {device.SerialNumber}");
            Log($"  firmware {hackrf.FirmwareVersion}, USB API 0x{hackrf.UsbApiVersion:x4}, libhackrf {HackRfDevice.LibraryRelease}");
            Log("");
        }
        catch (Exception ex)
        {
            Log($"Open FAILED: {ex.GetType().Name}: {ex.Message}");
            Android.Util.Log.Error(Tag, ex.ToString());
            try { connection?.Close(); } catch { }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Probe: the phone dials the desktop (Connect to desktop), or the desktop dials the phone on the LAN
    // (Serve on LAN, then Home > Probe > this phone's address on the desktop)
    // ---------------------------------------------------------------------------------------------------------------

    private EditText _desktopAddress = null!;
    private TextView _probeStatus = null!;
    private bool _askedForNotifications;

    private bool CanServe()
    {
        if (ProbeRuntime.IsRunning)
        {
            Log("The probe is already running: Stop probe first.");
            return false;
        }
        if (_hackrf == null)
        {
            Log("Connect the HackRF first.");
            return false;
        }
        if (_busy)
        {
            Log("Wait for the running test to finish.");
            return false;
        }
        return true;
    }

    private void StartUplink()
    {
        var paired = _paired;
        if (paired == null)
        {
            Log("Pair with a desktop first: Scan QR to pair (Probes page on the desktop).");
            return;
        }
        if (!CanServe())
            return;
        try
        {
            ProbeRuntime.StartUplink(this, paired);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            Log(ex.Message);
            return;
        }
        PrepareForBackground();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Pairing: the desktop's Probes page shows a QR code (or its address and a 6-digit code)
    // ---------------------------------------------------------------------------------------------------------------

    private DesktopPairingStore _pairing = null!;
    private RadioSignal.Remote.PairedDesktop? _paired;
    private TextView _desktopStatus = null!;
    private bool _pairingInProgress;

    private CheckBox _ignoreTrust = null!;
    private bool _revertingIgnoreTrust;

    /// <summary>Turning it on asks first; the choice is saved with the paired desktop and used from the next link.</summary>
    private void OnIgnoreTrustChanged(object? sender, CompoundButton.CheckedChangeEventArgs e)
    {
        if (_revertingIgnoreTrust)
            return;
        if (!e.IsChecked)
        {
            SaveIgnoreTrust(false);
            return;
        }
        new AlertDialog.Builder(this)
            .SetTitle("Ignore certificate trust?")!
            .SetMessage("The phone will accept any certificate from the desktop's address. The link stays encrypted, " +
                        "but anyone between the phone and the desktop could pose as the desktop and take this phone's " +
                        "device token. Use it only when the desktop's QR code can't be scanned, on a network you trust.")!
            .SetPositiveButton("Ignore trust", (_, _) => SaveIgnoreTrust(true))!
            .SetNegativeButton("Cancel", (_, _) =>
            {
                _revertingIgnoreTrust = true;
                _ignoreTrust.Checked = false;
                _revertingIgnoreTrust = false;
            })!
            .SetCancelable(false)!
            .Show();
    }

    private void SaveIgnoreTrust(bool ignore)
    {
        if (_paired == null || _paired.IgnoreTrust == ignore)
            return;
        _paired = _paired with { IgnoreTrust = ignore };
        _pairing.Save(_paired);
        ShowDesktopStatus();
        Log(ignore ? "Certificate trust is ignored for this desktop (from the next connection)." : "Certificate trust is checked again (from the next connection).");
    }

    private void ShowDesktopStatus(string? note = null)
    {
        // The View tab follows the pairing: dropped when forgotten, reloaded for a new desktop
        if (_desktopView != null)
        {
            if (_paired == null)
                _desktopView.Unload();
            else if (_viewShown)
                _desktopView.Show(_paired);
        }
        _desktopStatus.Text = _paired != null
            ? $"Desktop: {_paired.ServerName} ({_paired.Address})" +
              (_paired.IgnoreTrust ? " · trust ignored" : _paired.KeyPin != null ? " · key pinned" : "")
            : note ?? "Not paired with a desktop. On the desktop, open Probes > Pair a phone.";
    }

    /// <summary>Google's code scanner (Play services): no camera permission, and it reads only what we ask for.</summary>
    private void ScanToPair()
    {
        var options = new Xamarin.Google.MLKit.Vision.CodeScanner.GmsBarcodeScannerOptions.Builder()
            .SetBarcodeFormats(Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode.FormatQrCode)!
            .EnableAutoZoom()!
            .Build();
        var scanner = Xamarin.Google.MLKit.Vision.CodeScanner.GmsBarcodeScanning.GetClient(this, options);
        scanner.StartScan()
            .AddOnSuccessListener(new GmsTaskListener(result =>
                OnInviteScanned((result as Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode)?.RawValue)))
            // Backing out of the scanner arrives here too ("Failed to scan code"), not as a cancel
            .AddOnFailureListener(new GmsTaskListener(error => Log($"No code scanned ({error}).")))
            .AddOnCanceledListener(new GmsTaskListener(_ => Log("Scan cancelled.")));
    }

    private void OnInviteScanned(string? text)
    {
        if (!RadioSignal.Remote.ProbeInvite.TryParse(text, out var invite))
        {
            Log("That isn't a RadioSignal pairing code. On the desktop, open Probes > Pair a phone.");
            return;
        }
        _desktopAddress.Text = invite.Address;
        _ = PairAsync(invite.Address, invite.Code, invite.ServerId,
            string.IsNullOrEmpty(invite.ServerName) ? invite.Address : invite.ServerName, invite.KeyPin);
    }

    private void PairWithCode()
    {
        string address = _desktopAddress.Text?.Trim() ?? "";
        try
        {
            RadioSignal.Remote.ProbeAddress.BaseUri(address);
        }
        catch (FormatException ex)
        {
            Log($"{ex.Message} Enter the address the desktop's Probes page shows.");
            return;
        }
        var codeBox = new EditText(this)
        {
            Hint = "6-digit code",
            InputType = Android.Text.InputTypes.ClassNumber,
        };
        new AlertDialog.Builder(this)
            .SetTitle($"Pair with {address}")!
            .SetMessage("Enter the code on the desktop's Probes page.")!
            .SetView(codeBox)!
            .SetPositiveButton("Pair", (_, _) => _ = PairAsync(address, codeBox.Text ?? "", expectedServerId: null, address))!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Show();
    }

    private async Task PairAsync(string address, string code, string? expectedServerId, string label, string? keyPin = null)
    {
        bool ignoreTrust = _ignoreTrust.Checked;
        if (_pairingInProgress)
            return;
        if (ProbeRuntime.Uplink != null)
            StopServing(); // the new pairing's token replaces the one the running link uses
        _pairingInProgress = true;
        Log($"Pairing with {label}…");
        try
        {
            var paired = await Task.Run(() => RadioSignal.Remote.ProbePairingClient.PairAsync(
                address, code, _pairing.DeviceId, $"{Build.Manufacturer} {Build.Model}".Trim(), expectedServerId, keyPin, ignoreTrust));
            _pairing.Save(paired);
            _paired = paired;
            RunOnUiThread(() =>
            {
                ShowDesktopStatus();
                Log($"Paired with {paired.ServerName}.");
                if (_hackrf != null)
                    StartUplink();
                else
                    Log("Connect the HackRF, then Connect to desktop.");
            });
        }
        catch (RadioSignal.Remote.ProbePairingException ex)
        {
            Log(ex.Message);
        }
        catch (Exception ex)
        {
            Log($"Pairing failed: {ex.Message}");
        }
        finally
        {
            _pairingInProgress = false;
        }
    }

    private void ForgetDesktop()
    {
        var paired = _paired;
        if (paired == null)
        {
            Log("No desktop to forget.");
            return;
        }
        StopServing();
        _pairing.Clear();
        _paired = null;
        ShowDesktopStatus();
        Log($"Forgot {paired.ServerName}.");
        // Tell the desktop too, so it drops this phone from its list. If it can't be reached, it keeps an entry
        // whose token nobody has any more; revoke it on the Probes page.
        _ = Task.Run(async () =>
        {
            bool told = await RadioSignal.Remote.ProbePairingClient.UnpairAsync(paired);
            Log(told ? $"{paired.ServerName} removed this phone too." : $"Couldn't reach {paired.ServerName} to tell it; revoke this phone on its Probes page.");
        });
    }

    /// <summary>One listener class for Play services task callbacks (success, failure, cancel).</summary>
    private sealed class GmsTaskListener : Java.Lang.Object,
        Android.Gms.Tasks.IOnSuccessListener, Android.Gms.Tasks.IOnFailureListener, Android.Gms.Tasks.IOnCanceledListener
    {
        private readonly Action<Java.Lang.Object?> _callback;

        public GmsTaskListener(Action<Java.Lang.Object?> callback) => _callback = callback;

        public void OnSuccess(Java.Lang.Object? result) => _callback(result);

        public void OnFailure(Java.Lang.Exception e) => _callback(new Java.Lang.String(e.Message ?? e.ToString()));

        public void OnCanceled() => _callback(null);
    }

    private void StartServing()
    {
        if (!CanServe())
            return;
        RadioSignal.Remote.ProbeServer server;
        try
        {
            server = ProbeRuntime.StartServer(this);
        }
        catch (Exception ex)
        {
            Log($"Serve FAILED: {ex.Message}");
            return;
        }
        foreach (var address in LocalAddresses())
            Log($"Probe ready: on the desktop, Home > Probe > {address}:{server.Port}");
        PrepareForBackground();
    }

    private static void StopServing() => ProbeRuntime.StopProbe();

    /// <summary>
    /// Once per run of the screen, asks to show the service's notification (Android 13+), and says when battery
    /// optimization may still slow the probe in the background.
    /// </summary>
    private void PrepareForBackground()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !_askedForNotifications &&
            CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            _askedForNotifications = true;
            RequestPermissions(new[] { Android.Manifest.Permission.PostNotifications }, 1);
        }
        var power = (Android.OS.PowerManager?)GetSystemService(PowerService);
        if (power != null && !power.IsIgnoringBatteryOptimizations(PackageName))
            Log("Tip: tap Allow background running so Android doesn't slow the probe down with the screen off.");
    }

    /// <summary>Opens Android's own dialog to exempt this app from battery optimization (the user decides).</summary>
    private void AskToRunInBackground()
    {
        var power = (Android.OS.PowerManager?)GetSystemService(PowerService);
        if (power?.IsIgnoringBatteryOptimizations(PackageName) == true)
        {
            Log("Background running is already allowed.");
            return;
        }
#pragma warning disable CA1416 // API 23+, below our minimum
        var intent = new Intent(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations)
            .SetData(Android.Net.Uri.Parse($"package:{PackageName}"));
#pragma warning restore CA1416
        StartActivity(intent);
    }

    /// <summary>This phone's IPv4 addresses on the networks that are up (Wi-Fi first), for the desktop to connect to.</summary>
    private static IEnumerable<string> LocalAddresses()
    {
        var found = new List<(bool Wifi, string Address)>();
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    found.Add((nic.Name.StartsWith("wlan", StringComparison.OrdinalIgnoreCase), ua.Address.ToString()));
            }
        }
        return found.OrderByDescending(f => f.Wifi).Select(f => f.Address).DefaultIfEmpty("(no network)");
    }

    private static void CloseDevice() => ProbeRuntime.CloseDevice();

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
        // Channelizing reads ~50 ms at a time (whole 256 KB transfers): each StreamingChannelizer call is a
        // fork/join, and per-transfer calls spend more time waking threads than filtering
        const int transferBytes = 256 * 1024;
        int readBytes = channelize
            ? Math.Max(1, (int)Math.Round(rateMHz * 1e6 * 2 * 0.05 / transferBytes)) * transferBytes
            : transferBytes;
        Log($"RX {rateMHz} MSPS at 915 MHz for {seconds:0} s{(channelize ? $", streaming channelizer (M={decimation}, {readBytes / 1024} KB reads)" : "")}...");

        device.SampleFrequencyMHz = rateMHz;
        device.FilterBandwidthMHz = rateMHz * 0.75;
        device.CarrierFrequencyMHz = 915.0;
        device.LNAGainDb = 16;
        device.VGAGainDb = 20;

        var buffer = new byte[readBytes];
        var iq = new ComplexF[buffer.Length / 2];
        var channelizer = new StreamingChannelizer(rateMHz * 1e6, 200_000, decimation, 150_000);
        var channel = new ComplexF[channelizer.MaxOutputCount(iq.Length)];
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
                    channelizer.Process(iq, 0, n, channel);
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

        // Chunked, as the probe runs it (shifted channel): old one-shot filter per 256 KB transfer vs the streaming
        // channelizer per transfer and per ~50 ms block
        var chunk = new ComplexF[1 << 20];
        double Chunked(int samples, bool streaming, double offset)
        {
            var ch = new StreamingChannelizer(rate, 200_000, m, offset);
            var sw = Stopwatch.StartNew();
            for (int p = 0; p + samples <= rate; p += samples)
            {
                if (streaming)
                {
                    ch.Process(iq, p, samples, output);
                }
                else
                {
                    Array.Copy(iq, p, chunk, 0, samples);
                    fir.Process(chunk, samples, output, rate, 200_000, m, offset);
                }
            }
            return sw.Elapsed.TotalMilliseconds;
        }
        // Interleaved passes, so clock throttling under sustained load hits every variant alike
        var variants = new (string Name, int Samples, bool Streaming, double Offset)[]
        {
            ("shifted, old per 256 KB", 131_072, false, 150_000), ("shifted, streaming 256 KB", 131_072, true, 150_000),
            ("shifted, streaming 2 MB", 1 << 20, true, 150_000),
            ("real, old per 256 KB", 131_072, false, 0), ("real, streaming 256 KB", 131_072, true, 0),
        };
        var best = variants.Select(_ => double.MaxValue).ToArray();
        var sum = new double[variants.Length];
        const int passes = 4;
        for (int pass = 0; pass < passes; pass++)
        {
            for (int v = 0; v < variants.Length; v++)
            {
                int vi = (v + pass) % variants.Length; // rotate the order too
                double ms = Chunked(variants[vi].Samples, variants[vi].Streaming, variants[vi].Offset);
                best[vi] = Math.Min(best[vi], ms);
                sum[vi] += ms;
            }
        }
        for (int v = 0; v < variants.Length; v++)
            Log($"  chunked FIR, {variants[v].Name,-26}: best {best[v],5:0} ms, mean {sum[v] / passes,5:0} ms");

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

    /// <summary>
    /// Runs one channelizer variant on 256 KB chunks (shifted, 20 MSPS, M=16) for ~8 s, so a profiler can sample
    /// it alone (simpleperf record --app com.radiosignal.probetest).
    /// </summary>
    private void ChannelizerSoak(int mode)
    {
        const int rate = 20_000_000, m = 16, chunkSamples = 131_072;
        var iq = new ComplexF[rate];
        var rng = new Random(1);
        for (int i = 0; i < iq.Length; i++)
            iq[i] = new ComplexF(rng.Next(-128, 128), rng.Next(-128, 128));
        var output = new ComplexF[rate / m + 16];
        var chunk = new ComplexF[chunkSamples];
        var fir = new DecimatingFirFilter();
        var ch = new StreamingChannelizer(rate, 200_000, m, 150_000);
        string[] names = { "old FIR (Array.Copy)", "streaming (array API)", "old FIR (Span.CopyTo)", "streaming (span API)" };
        Log($"Soak {names[mode]}: start");
        var sw = Stopwatch.StartNew();
        int seconds = 0;
        while (sw.Elapsed.TotalSeconds < 8)
        {
            var pass = Stopwatch.StartNew();
            for (int p = 0; p + chunkSamples <= rate; p += chunkSamples)
            {
                switch (mode)
                {
                    case 0: Array.Copy(iq, p, chunk, 0, chunkSamples); fir.Process(chunk, chunkSamples, output, rate, 200_000, m, 150_000); break;
                    case 1: ch.Process(iq, p, chunkSamples, output); break;
                    case 2: iq.AsSpan(p, chunkSamples).CopyTo(chunk); fir.Process(chunk, chunkSamples, output, rate, 200_000, m, 150_000); break;
                    default: ch.Process(iq.AsSpan(p, chunkSamples), output); break;
                }
            }
            seconds++;
            Log($"  1 s of signal in {pass.Elapsed.TotalMilliseconds:0} ms");
        }
        Log($"Soak {names[mode]}: done, {seconds} s of signal");
    }

    /// <summary>One thread copying 1 MB blocks of ComplexF (160 MB in all, 1 s of 20 MSPS) by each method.</summary>
    private void CopyBenchmark()
    {
        const int block = 131_072, blocks = 160;
        var src = new ComplexF[block * 8];
        var dst = new ComplexF[block];
        new Random(3).NextBytes(MemoryMarshal.AsBytes(src.AsSpan()));
        var methods = new (string Name, Action<int> Copy)[]
        {
            ("Array.Copy", o => Array.Copy(src, o, dst, 0, block)),
            ("Span<ComplexF>.CopyTo", o => src.AsSpan(o, block).CopyTo(dst)),
            ("bytes Span.CopyTo", o => MemoryMarshal.AsBytes(src.AsSpan(o, block)).CopyTo(MemoryMarshal.AsBytes(dst.AsSpan()))),
            ("Buffer.MemoryCopy", o => { unsafe { fixed (ComplexF* s = &src[o], d = dst) Buffer.MemoryCopy(s, d, block * 8L, block * 8L); } }),
        };
        Log("Copy speeds, 160 MB in 1 MB blocks, one thread:");
        foreach (var (name, copy) in methods)
        {
            double best = double.MaxValue;
            for (int pass = 0; pass < 3; pass++)
            {
                var sw = Stopwatch.StartNew();
                for (int b = 0; b < blocks; b++)
                    copy((b % 8) * block);
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            }
            Log($"  {name,-24} {best,6:0} ms  ({blocks * block * 8 / (best / 1000) / 1e9:0.0} GB/s)");
        }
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
