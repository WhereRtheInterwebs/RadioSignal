using System.Runtime.InteropServices;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Runtime.Intrinsics;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Hardware.Usb;
using Build = Android.OS.Build;
using Android.Views;
using RadioSignal.Hardware;
using RadioSignal.Remote;
using static RadioSignalProbe.Ui;

namespace RadioSignalProbe;

/// <summary>
/// The app's one screen: a top bar with the link indicator and the Probe / View tabs. Probe holds the radio, the
/// paired desktop, the probe's start/stop, its activity log and settings; View shows the desktop's own UI.
/// Plugging a HackRF or an RTL-SDR in launches the app (USB device filter), and Android then asks once whether this app may
/// use it. The developer tools (benchmarks) stay hidden until the version in Settings is tapped seven times.
/// </summary>
[Activity(Label = "Radio Signal Probe", Icon = "@mipmap/ic_launcher", RoundIcon = "@mipmap/ic_launcher_round", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop,
    Theme = "@android:style/Theme.Material.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
[IntentFilter(new[] { UsbManager.ActionUsbDeviceAttached })]
[MetaData(UsbManager.ActionUsbDeviceAttached, Resource = "@xml/device_filter")]
// A pairing QR code scanned with the camera app (rsprobe://pair?...) opens here too
[IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = RadioSignal.Remote.ProbeInvite.Scheme, DataHost = "pair")]
public partial class MainActivity : Activity
{
    private const string Tag = "RSProbe";
    private const string ActionUsbPermission = "com.radiosignal.probe.USB_PERMISSION";
    private const int GsgVendorId = 0x1d50;
    private static readonly int[] HackRfProductIds = { 0x6089, 0x604b, 0xcc15 }; // HackRF One, Jawbreaker, rad1o
    private const int RtlVendorId = 0x0bda; // Realtek
    private static readonly int[] RtlProductIds = { 0x2838, 0x2832 }; // RTL2832U dongles (NooElec, RTL-SDR Blog, most others)

    private const string UiPrefs = "ui";
    private const string DevModeKey = "developer_mode";

    private TextView _log = null!;
    private ScrollView _logScroll = null!;
    private readonly List<Button> _devButtons = new();
    private UsbManager _usb = null!;
    private UsbReceiver? _receiver;
    private volatile bool _busy;

    /// <summary>The open radio lives in <see cref="ProbeRuntime"/>, so it outlives this screen while the probe runs.</summary>
    private static IRadioDevice? _radio => ProbeRuntime.Radio;

    /// <summary>The open radio when it is a HackRF (the developer tools' RX tests).</summary>
    private static HackRfDevice? _hackrf => ProbeRuntime.HackRf;

    private ISharedPreferences Prefs => GetSharedPreferences(UiPrefs, FileCreationMode.Private)!;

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
        // A desktop that dials this phone before it's paired (or with the probe stopped) gets an answer, and this
        // screen offers to scan its code
        ProbeRuntime.DesktopKnocked += OnDesktopKnocked;
        ProbeRuntime.PairedOverLan += OnPairedOverLan;
        ProbeRuntime.StartResponder(this);

        if (history.Length == 0)
        {
            if (DeveloperMode)
                LogEnvironment();
            else
                Log($"Radio Signal Probe {AppVersion} on {Build.Manufacturer} {Build.Model}");
        }
        if (Intent?.Action == UsbManager.ActionUsbDeviceAttached)
            Connect();
        else if (Intent?.Action == Intent.ActionView)
            OnInviteScanned(Intent.DataString);
        RefreshUi();
    }

    protected override void OnResume()
    {
        base.OnResume();
        // Back from Android's battery dialog or settings: show what was decided
        RefreshUi();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.Action == UsbManager.ActionUsbDeviceAttached && _radio == null)
            Connect();
        else if (intent?.Action == Intent.ActionView)
            OnInviteScanned(intent.DataString);
        else if (intent?.GetStringExtra("devtool") is { } devtool)
            RunDevTool(devtool, intent);
    }

    /// <summary>
    /// Developer tools started over adb, for benchmarking without touching the phone:
    /// <c>adb shell am start -n com.radiosignal.probe/crc64e62c811f35a00627.MainActivity --es devtool rx --ef rate 2.4 --ez channel true</c>
    /// (also <c>packed</c> with <c>--ef rate</c> and <c>--ei channels</c>, <c>packedbench</c> with <c>--ef rate</c>, <c>fft</c>, <c>dsp</c>, <c>env</c>).
    /// </summary>
    private void RunDevTool(string devtool, Intent intent)
    {
        // --ef is a float: 3.2 arrives as 3.2000000477, past the RTL-SDR's 3.2 MSPS limit
        double rate = Math.Round(intent.GetFloatExtra("rate", 20f), 4);
        switch (devtool)
        {
            case "fft": RunTest(FftBenchmark); break;
            case "dsp": RunTest(DspBenchmark); break;
            case "packedbench": RunTest(() => PackedBenchmark(rate)); break;
            case "env": LogEnvironment(); break;
            case "rx": RunTest(() => RxTest(rate, intent.GetBooleanExtra("channel", false))); break;
            case "packed": RunTest(() => PackedRxTest(rate, intent.GetIntExtra("channels", 5))); break;
            default: Log($"Unknown devtool \"{devtool}\"."); break;
        }
    }

    protected override void OnDestroy()
    {
        ProbeRuntime.Logged -= OnRuntimeLogged;
        ProbeRuntime.Changed -= OnRuntimeChanged;
        ProbeRuntime.DesktopKnocked -= OnDesktopKnocked;
        ProbeRuntime.PairedOverLan -= OnPairedOverLan;
        if (_receiver != null)
            UnregisterReceiver(_receiver);
        // A running probe carries on in ProbeService; otherwise nothing needs the radio any more
        if (!ProbeRuntime.IsRunning && !_busy)
            ProbeRuntime.CloseDevice();
        base.OnDestroy();
    }

    private DateTime _lastKnockPrompt;

    /// <summary>
    /// A desktop dialed this phone on the LAN while the probe wasn't running. Not paired with it: offer to scan its
    /// code (the desktop shows it). The paired one: say the probe has to start. At most one prompt per 20 s, since a
    /// desktop's Probes page dials again on every visit.
    /// </summary>
    private void OnDesktopKnocked(string desktopName, bool paired) => RunOnUiThread(() =>
    {
        if (IsFinishing || IsDestroyed || DateTime.UtcNow - _lastKnockPrompt < TimeSpan.FromSeconds(20))
            return;
        _lastKnockPrompt = DateTime.UtcNow;
        if (paired)
        {
            Toast.MakeText(this, $"{desktopName} is looking for this phone: tap Start probe.", ToastLength.Long)!.Show();
            return;
        }
        if (_pairingInProgress)
            return;
        new AlertDialog.Builder(this)
            .SetTitle($"Pair with {desktopName}?")!
            .SetMessage(_paired == null
                ? $"{desktopName} found this phone on the LAN and is showing a pairing code on its Probes page. Scan it to pair."
                : $"{desktopName} found this phone on the LAN, but this phone is paired with {_paired.ServerName}. Scanning {desktopName}'s code pairs with it instead.")!
            .SetPositiveButton("Scan code", (_, _) => ScanToPair())!
            .SetNegativeButton("Not now", (_, _) => { })!
            .Show();
    });

    private void OnRuntimeLogged(string line) => RunOnUiThread(() =>
    {
        _log.Append(line + "\n");
        _logScroll.Post(() => _logScroll.FullScroll(FocusSearchDirection.Down));
    });

    /// <summary>The probe's state changed (maybe from the notification, or the desktop revoking this phone).</summary>
    private void OnRuntimeChanged() => RunOnUiThread(() =>
    {
        if (ProbeRuntime.Refusal is { } refusal && _paired != null && ProbeRuntime.Uplink == null)
        {
            _paired = null;
            _desktopNote = refusal;
            _desktopView.Unload();
        }
        RefreshUi();
    });

    // ---------------------------------------------------------------------------------------------------------------
    // Layout
    // ---------------------------------------------------------------------------------------------------------------

    // Top bar
    private Badge _linkBadge = null!;
    private TextView _probeTab = null!, _viewTab = null!;

    // Radio card
    private TextView _radioState = null!, _radioDetail = null!;
    private Button _radioToggle = null!;

    // Desktop card
    private TextView _desktopName = null!, _desktopDetail = null!;
    private LinearLayout _pairedBox = null!, _pairBox = null!;
    private TextView _pairHint = null!;
    private const string PairHint = "On the desktop, open Probes › Pair a phone, then scan its code.";
    private Button _changeDesktop = null!;

    // Probe card
    private TextView _probeHeadline = null!, _probeDetail = null!, _outboxStatus = null!;
    private Button _probeToggle = null!;

    // Activity card
    private Button _logToggle = null!;

    // Settings card
    private LinearLayout _settingsBody = null!;
    private Button _settingsToggle = null!;
    private TextView _backgroundState = null!;
    private Button _backgroundButton = null!;
    private EditText _outboxCap = null!;
    private TextView _version = null!;
    private int _versionTaps;

    // Developer card
    private View _devCard = null!;

    private View _probePanel = null!;
    private DesktopView _desktopView = null!;
    private bool _viewShown;
    private string? _desktopNote;

    private static string AppVersion => "0.1";

    private void BuildUi()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
#pragma warning disable CA1422 // ignored from Android 15, which draws edge to edge
            Window?.SetStatusBarColor(Ui.Page);
            Window?.SetNavigationBarColor(Ui.Page);
#pragma warning restore CA1422
        }
        _pairing = new DesktopPairingStore(this);
        _paired = _pairing.Load();

        var outer = new LinearLayout(this) { Orientation = Orientation.Vertical };
        outer.SetBackgroundColor(Ui.Page);
        // Android 15+ draws apps edge to edge: keep the content clear of the status and navigation bars
        outer.SetOnApplyWindowInsetsListener(new SystemBarPadding(Dp(this, 10)));
        outer.AddView(BuildTopbar());

        var content = new FrameLayout(this);
        _probePanel = BuildProbePanel();
        content.AddView(_probePanel, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _desktopView = new DesktopView(this);
        _desktopView.Root.Visibility = ViewStates.Gone;
        content.AddView(_desktopView.Root, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        outer.AddView(content, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f) { TopMargin = Dp(this, 10) });
        SetContentView(outer);
        ShowTab(view: false);
    }

    /// <summary>The .dso-topbar: brand, the link badge, and the Probe / View tabs as a segmented control.</summary>
    private View BuildTopbar()
    {
        var bar = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var bg = new GradientDrawable(GradientDrawable.Orientation.LeftRight!, new int[] { TopbarStart, TopbarEnd });
        bg.SetCornerRadius(Dp(this, 8));
        bg.SetStroke(Math.Max(1, Dp(this, 1)), TopbarBorder);
        bar.Background = bg;
        bar.Elevation = Dp(this, 4);
        int p = Dp(this, 12);
        bar.SetPadding(p, Dp(this, 10), p, Dp(this, 10));

        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        // The same logo as the desktop launcher's top bar
        var glyph = new ImageView(this);
        glyph.SetImageResource(Resource.Drawable.brand_logo);
        glyph.SetScaleType(ImageView.ScaleType.FitCenter);
        int g = Dp(this, 32);
        row.AddView(glyph, new LinearLayout.LayoutParams(g, g) { RightMargin = Dp(this, 10) });
        var title = Label(this, "Radio Signal Probe", 17f, Color.ParseColor("#f8fafc"), bold: true);
        title.SetSingleLine(true);
        title.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        row.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _linkBadge = new Badge(this);
        // Tapping the badge jumps to the Probe tab, where the link is controlled
        _linkBadge.Root.Click += (_, _) => ShowTab(view: false);
        row.AddView(_linkBadge.Root, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { LeftMargin = Dp(this, 8) });
        bar.AddView(row);

        var tabs = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        tabs.Background = Rounded(this, FieldBg, 7, Ui.Divider);
        int t = Dp(this, 3);
        tabs.SetPadding(t, t, t, t);
        _probeTab = AddTab(tabs, "Probe", () => ShowTab(view: false));
        _viewTab = AddTab(tabs, "Desktop view", () => ShowTab(view: true));
        bar.AddView(tabs, Stacked(this, 10));
        return bar;
    }

    private TextView AddTab(LinearLayout tabs, string text, Action onClick)
    {
        var tab = Label(this, text, 14f, Muted, bold: true);
        tab.Gravity = GravityFlags.Center;
        int v = Dp(this, 7);
        tab.SetPadding(0, v, 0, v);
        tab.Click += (_, _) => onClick();
        tabs.AddView(tab, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        return tab;
    }

    private View BuildProbePanel()
    {
        var scroll = new ScrollView(this) { FillViewport = true };
        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.SetPadding(0, 0, 0, Dp(this, 8));
        scroll.AddView(column);

        column.AddView(BuildRadioCard());
        column.AddView(BuildDesktopCard(), Stacked(this));
        column.AddView(BuildProbeCard(), Stacked(this));
        column.AddView(BuildActivityCard(), Stacked(this));
        column.AddView(BuildSettingsCard(), Stacked(this));
        _devCard = BuildDeveloperCard();
        column.AddView(_devCard, Stacked(this));
        _devCard.Visibility = DeveloperMode ? ViewStates.Visible : ViewStates.Gone;
        return scroll;
    }

    private View BuildRadioCard()
    {
        var card = Card(this, "Radio", out var body, out _);
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        var text = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _radioState = Label(this, "", 16f, Strong, bold: true);
        _radioDetail = Label(this, "", 13f, Muted);
        text.AddView(_radioState);
        text.AddView(_radioDetail);
        row.AddView(text, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _radioToggle = Ui.Button(this, "Connect", ButtonKind.Outline, ToggleRadio);
        row.AddView(_radioToggle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { LeftMargin = Dp(this, 12) });
        body.AddView(row);
        return card;
    }

    private View BuildDesktopCard()
    {
        _changeDesktop = Ui.Button(this, "Change", ButtonKind.Ghost, () =>
        {
            _pairBox.Visibility = _pairBox.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible;
            RefreshUi();
        });
        var card = Card(this, "Desktop", out var body, out _, _changeDesktop);

        // Paired: who, and how the link is trusted
        _pairedBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _desktopName = Label(this, "", 16f, Strong, bold: true);
        _desktopDetail = Label(this, "", 13f, Muted);
        _pairedBox.AddView(_desktopName);
        _pairedBox.AddView(_desktopDetail);
        var forget = Ui.Button(this, "Forget this desktop", ButtonKind.GhostDanger, ConfirmForgetDesktop);
        var forgetLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(this, 4) };
        forget.SetPadding(0, forget.PaddingTop, Dp(this, 8), forget.PaddingBottom);
        _pairedBox.AddView(forget, forgetLp);
        body.AddView(_pairedBox);

        // Pairing: scan the desktop's QR code, or type its address and the 6-digit code
        _pairBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _pairHint = Label(this, PairHint, 13.5f, Muted);
        _pairBox.AddView(_pairHint);
        var scan = Ui.Button(this, "Scan QR code", ButtonKind.Outline, ScanToPair);
        _pairBox.AddView(scan, Stacked(this, 10));
        _desktopAddress = Field(this, "Or type the desktop's address", _paired?.Address ?? "",
            Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationUri);
        _pairBox.AddView(_desktopAddress, Stacked(this, 12));
        var code = Ui.Button(this, "Pair with code", ButtonKind.Ghost, PairWithCode);
        _pairBox.AddView(code, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(this, 4), Gravity = GravityFlags.End });
        body.AddView(_pairBox);
        _pairBox.Visibility = _paired == null ? ViewStates.Visible : ViewStates.Gone;
        return card;
    }

    private View BuildProbeCard()
    {
        var card = Card(this, "Probe", out var body, out _);
        _probeHeadline = Label(this, "", 16f, Strong, bold: true);
        _probeDetail = Label(this, "", 13f, Muted);
        body.AddView(_probeHeadline);
        body.AddView(_probeDetail);
        _probeToggle = Ui.Button(this, "Start probe", ButtonKind.Run, ToggleProbe);
        _probeToggle.TextSize = 16f;
        int v = Dp(this, 14);
        _probeToggle.SetPadding(_probeToggle.PaddingLeft, v, _probeToggle.PaddingRight, v);
        body.AddView(_probeToggle, Stacked(this, 12));
        _outboxStatus = Label(this, "", 12.5f, Dim);
        body.AddView(_outboxStatus, Stacked(this, 10));
        return card;
    }

    private View BuildActivityCard()
    {
        _logToggle = Ui.Button(this, "Hide", ButtonKind.Ghost, () =>
        {
            bool show = _logScroll.Visibility != ViewStates.Visible;
            _logScroll.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            _logToggle.Text = show ? "Hide" : "Show";
        });
        var card = Card(this, "Activity", out var body, out _, _logToggle);
        _logScroll = new ScrollView(this) { NestedScrollingEnabled = true };
        _logScroll.Background = Rounded(this, LogBackground, 6, Ui.Divider);
        int p = Dp(this, 10);
        _logScroll.SetPadding(p, p, p, p);
        _log = Monospace(this, "", 11f, Ui.Text);
        _log.SetTextIsSelectable(true);
        _logScroll.AddView(_log);
        body.AddView(_logScroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(this, 220)));
        return card;
    }

    private View BuildSettingsCard()
    {
        _settingsToggle = Ui.Button(this, "Show", ButtonKind.Ghost, () =>
        {
            bool show = _settingsBody.Visibility != ViewStates.Visible;
            _settingsBody.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            _settingsToggle.Text = show ? "Hide" : "Show";
        });
        var card = Card(this, "Settings", out var body, out _, _settingsToggle);
        _settingsBody = body;
        body.Visibility = ViewStates.Gone;

        // Background running: Android's battery optimization exemption, asked for when the probe starts
        var bgRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        bgRow.SetGravity(GravityFlags.CenterVertical);
        var bgText = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bgText.AddView(Label(this, "Background running", 14f, Ui.Text));
        _backgroundState = Label(this, "", 12.5f, Muted);
        bgText.AddView(_backgroundState);
        bgRow.AddView(bgText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _backgroundButton = Ui.Button(this, "Allow", ButtonKind.Outline, () => AskToRunInBackground());
        bgRow.AddView(_backgroundButton);
        body.AddView(bgRow);

        // Accept any certificate (for a desktop whose key the phone doesn't have): encrypted, but not authenticated
        _ignoreTrust = Ui.Switch(this, "Ignore certificate trust (unsafe)", _paired?.IgnoreTrust ?? false);
        _ignoreTrust.CheckedChange += OnIgnoreTrustChanged;
        body.AddView(_ignoreTrust);

        // The outbox: how much the full-rate recordings the desktop asks for may take on the phone
        body.AddView(Label(this, "Recording outbox cap (GB)", 14f, Ui.Text), Stacked(this, 10));
        double? capGb = ProbeRuntime.CapGigabytes(this);
        _outboxCap = Field(this, "Half the free space",
            capGb is { } gb ? gb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "",
            Android.Text.InputTypes.ClassNumber | Android.Text.InputTypes.NumberFlagDecimal);
        _outboxCap.FocusChange += (_, e) => { if (!e.HasFocus) SaveOutboxCap(); };
        _outboxCap.EditorAction += (_, e) => { SaveOutboxCap(); e.Handled = false; };
        body.AddView(_outboxCap, Stacked(this, 6));

        // Seven taps on the version show the developer tools, as in Android's own settings
        _version = Label(this, $"Version {AppVersion}", 12.5f, Dim);
        _version.SetPadding(0, Dp(this, 14), 0, Dp(this, 4));
        _version.Click += (_, _) => OnVersionTapped();
        body.AddView(_version);
        return card;
    }

    private View BuildDeveloperCard()
    {
        var hide = Ui.Button(this, "Hide", ButtonKind.Ghost, () => SetDeveloperMode(false));
        var card = Card(this, "Developer", out var body, out var title, hide);
        title.SetTextColor(Amber);
        body.AddView(Label(this, "Bring-up tests and benchmarks. RX tests need a radio (HackRF or RTL-SDR) and a stopped probe.", 12.5f, Muted));
        var grid = new GridLayout(this) { ColumnCount = 2 };
        AddDevButton(grid, "RX 10 MSPS", () => RunTest(() => RxTest(10.0, channelize: false)));
        AddDevButton(grid, "RX 20 MSPS", () => RunTest(() => RxTest(20.0, channelize: false)));
        AddDevButton(grid, "RX 10 + channel", () => RunTest(() => RxTest(10.0, channelize: true)));
        AddDevButton(grid, "RX 20 + channel", () => RunTest(() => RxTest(20.0, channelize: true)));
        AddDevButton(grid, "RX 20 + packed 5", () => RunTest(() => PackedRxTest(20.0, 5)));
        AddDevButton(grid, "RX 20 + packed 25", () => RunTest(() => PackedRxTest(20.0, 25)));
        AddDevButton(grid, "RTL 2.4 MSPS", () => RunTest(() => RxTest(2.4, channelize: false)));
        AddDevButton(grid, "RTL 3.2 MSPS", () => RunTest(() => RxTest(3.2, channelize: false)));
        AddDevButton(grid, "RTL 2.4 + channel", () => RunTest(() => RxTest(2.4, channelize: true)));
        AddDevButton(grid, "RTL 2.4 + packed 5", () => RunTest(() => PackedRxTest(2.4, 5)));
        AddDevButton(grid, "DSP benchmark", () => RunTest(DspBenchmark));
        AddDevButton(grid, "Packed benchmark", () => RunTest(PackedBenchmark));
        AddDevButton(grid, "Copy speeds", () => RunTest(CopyBenchmark));
        AddDevButton(grid, "FFT sizes", () => RunTest(FftBenchmark));
        AddDevButton(grid, "Soak: old FIR", () => RunTest(() => ChannelizerSoak(0)));
        AddDevButton(grid, "Soak: streaming", () => RunTest(() => ChannelizerSoak(1)));
        AddDevButton(grid, "Soak: old, Span copy", () => RunTest(() => ChannelizerSoak(2)));
        AddDevButton(grid, "Soak: streaming, spans", () => RunTest(() => ChannelizerSoak(3)));
        AddDevButton(grid, "Environment", LogEnvironment);
        AddDevButton(grid, "Clear log", () => _log.Text = "");
        body.AddView(grid, Stacked(this, 8));
        return card;
    }

    private void AddDevButton(GridLayout grid, string text, Action onClick)
    {
        var button = Ui.Button(this, text, ButtonKind.Outline, onClick);
        button.TextSize = 13f;
        var lp = new GridLayout.LayoutParams(GridLayout.InvokeSpec(GridLayout.Undefined, 1f),
                                             GridLayout.InvokeSpec(GridLayout.Undefined, 1f)) { Width = 0 };
        int m = Dp(this, 3);
        lp.SetMargins(m, m, m, m);
        grid.AddView(button, lp);
        _devButtons.Add(button);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // State → views
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Brings every card and the link badge up to date with the runtime and the pairing.</summary>
    private void RefreshUi()
    {
        var radio = _radio;
        bool running = ProbeRuntime.IsRunning;

        // Radio
        if (radio != null)
        {
            _radioState.Text = $"{radio.Name} connected";
            _radioState.SetTextColor(GreenText);
            _radioDetail.Text = ProbeRuntime.DeviceLabel ?? radio.ToString();
            _radioToggle.Text = "Disconnect";
            Restyle(_radioToggle, ButtonKind.Stop);
        }
        else
        {
            var plugged = FindRadio();
            _radioState.Text = plugged != null ? $"{RadioKindName(plugged)} plugged in" : "Not connected";
            _radioState.SetTextColor(plugged != null ? Amber : Strong);
            _radioDetail.Text = plugged != null ? "Tap Connect to open it." : "Plug a HackRF or an RTL-SDR into the phone's USB-C port.";
            _radioToggle.Text = "Connect";
            Restyle(_radioToggle, ButtonKind.Outline);
        }
        Ui.SetEnabled(_radioToggle, !_busy);

        // Desktop
        if (_paired is { } paired)
        {
            _pairedBox.Visibility = ViewStates.Visible;
            _desktopName.Text = paired.ServerName;
            _desktopDetail.Text = paired.Address + (paired.IgnoreTrust ? " · trust ignored" : paired.KeyPin != null ? " · key pinned" : "");
            _changeDesktop.Visibility = ViewStates.Visible;
            _changeDesktop.Text = _pairBox.Visibility == ViewStates.Visible ? "Cancel" : "Change";
        }
        else
        {
            _pairedBox.Visibility = ViewStates.Gone;
            _pairBox.Visibility = ViewStates.Visible;
            _changeDesktop.Visibility = ViewStates.Gone;
        }
        // Why the pairing was dropped (the desktop revoked this phone), until the next pairing
        _pairHint.Text = _paired == null && _desktopNote != null ? _desktopNote : PairHint;
        _pairHint.SetTextColor(_paired == null && _desktopNote != null ? Amber : Muted);

        // Probe
        var (badgeText, badgeColor, pulse) = LinkIndicator();
        _linkBadge.Set(badgeText, badgeColor, pulse);
        _probeHeadline.Text = running ? badgeText : "Stopped";
        _probeHeadline.SetTextColor(running ? badgeColor : Strong);
        _probeDetail.Text = running
            ? ProbeRuntime.StatusLine
            : radio == null ? "Connect the radio to start."
            : _paired == null ? "Pair with a desktop to start."
            : _paired.LanKey == null
                ? $"Starts streaming to {_paired.ServerName} when it asks. Pair again so it can also reach this phone on the LAN."
            : $"Starts streaming to {_paired.ServerName} when it asks, through its address or on the LAN.";
        _probeToggle.Text = running ? "Stop probe" : "Start probe";
        Restyle(_probeToggle, running ? ButtonKind.Stop : ButtonKind.Run);
        int v = Dp(this, 14);
        _probeToggle.SetPadding(_probeToggle.PaddingLeft, v, _probeToggle.PaddingRight, v);
        Ui.SetEnabled(_probeToggle, running || (!_busy && radio != null && _paired != null));
        string cap = ProbeRuntime.CapGigabytes(this) is { } gb ? $"cap {gb:0.#} GB" : "cap: half the free space";
        _outboxStatus.Text = $"{ProbeRuntime.OutboxLine ?? "Outbox: empty"} ({cap})";

        // Settings
        bool exempt = IgnoresBatteryOptimizations;
        _backgroundState.Text = exempt ? "Allowed: streams with the screen off" : "Restricted: Android may slow the probe with the screen off";
        _backgroundState.SetTextColor(exempt ? GreenText : Amber);
        _backgroundButton.Visibility = exempt ? ViewStates.Gone : ViewStates.Visible;
        Ui.SetEnabled(_ignoreTrust, _paired != null);

        foreach (var b in _devButtons)
            Ui.SetEnabled(b, !_busy);
    }

    /// <summary>The link to/from the desktop as the top bar shows it: text, color and whether the dot pulses.</summary>
    private static (string Text, Color Color, bool Pulse) LinkIndicator()
    {
        // The desktop's LAN link, when it has one, is the link in use (the uplink waits meanwhile)
        if (ProbeRuntime.Server is { ClientEndPoint: not null } server)
        {
            return server.IsStreaming
                ? ($"Streaming on LAN · {ProbeRuntime.LinkMbps:0.0} Mbit/s", Accent, true)
                : ("Connected on LAN", GreenText, false);
        }
        if (ProbeRuntime.Uplink is { } uplink)
        {
            return uplink.State switch
            {
                ProbeUplinkState.Connected when uplink.IsStreaming => ($"Streaming · {ProbeRuntime.LinkMbps:0.0} Mbit/s", Accent, true),
                ProbeUplinkState.Connected => ("Connected", GreenText, false),
                ProbeUplinkState.Connecting => ("Connecting…", Amber, true),
                ProbeUplinkState.Retrying => ("Reconnecting…", Amber, true),
                ProbeUplinkState.Paused => ("Connected on LAN", GreenText, false),
                ProbeUplinkState.Unpaired => ("Refused", RedText, false),
                _ => ("Offline", Muted, false),
            };
        }
        return ("Offline", Muted, false);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Tabs and Back
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Switches between the probe's controls and the desktop's UI. The probe keeps running either way; the desktop
    /// page loads the first time View opens and stays loaded after that.
    /// </summary>
    private void ShowTab(bool view)
    {
        _viewShown = view;
        _probePanel.Visibility = view ? ViewStates.Gone : ViewStates.Visible;
        _desktopView.Root.Visibility = view ? ViewStates.Visible : ViewStates.Gone;
        StyleTab(_probeTab, !view);
        StyleTab(_viewTab, view);
        if (view)
            _desktopView.Show(_paired);
        UpdateBackHandling();
    }

    private void StyleTab(TextView tab, bool selected)
    {
        tab.SetTextColor(selected ? Accent : Muted);
        tab.Background = selected ? Rounded(this, WithAlpha(Accent, 0.16f), 5, WithAlpha(Accent, 0.35f)) : null;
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

    // ---------------------------------------------------------------------------------------------------------------
    // Settings and developer mode
    // ---------------------------------------------------------------------------------------------------------------

    private bool DeveloperMode => Prefs.GetBoolean(DevModeKey, false);

    /// <summary>
    /// The countdown shows in the version line itself, replaced at each tap: Toasts queue (each waits for the last to
    /// finish), so a quick run of taps kept flashing counts long after it, and they covered the version.
    /// </summary>
    private void OnVersionTapped()
    {
        if (DeveloperMode)
        {
            ShowVersionNote("developer tools are shown");
            return;
        }
        _versionTaps++;
        int left = 7 - _versionTaps;
        if (left <= 0)
        {
            _versionTaps = 0;
            SetDeveloperMode(true);
        }
        else if (left <= 3)
        {
            ShowVersionNote($"{left} more tap{(left == 1 ? "" : "s")} for developer tools");
        }
        else
        {
            ShowVersionNote(null); // early taps: just (re)start the pause timer
        }
    }

    private readonly Android.OS.Handler _versionNoteHandler = new(Android.OS.Looper.MainLooper!);

    /// <summary>
    /// Puts a note after the version (null: the version alone), then the version alone again after a pause in the
    /// taps, which also starts the count over, as in Android's own settings.
    /// </summary>
    private void ShowVersionNote(string? note)
    {
        _version.Text = note == null ? $"Version {AppVersion}" : $"Version {AppVersion} · {note}";
        _versionNoteHandler.RemoveCallbacksAndMessages(null);
        _versionNoteHandler.PostDelayed(() =>
        {
            _versionTaps = 0;
            _version.Text = $"Version {AppVersion}";
        }, 3000);
    }

    private void SetDeveloperMode(bool on)
    {
        Prefs.Edit()!.PutBoolean(DevModeKey, on)!.Apply();
        _devCard.Visibility = on ? ViewStates.Visible : ViewStates.Gone;
        if (on)
            ShowVersionNote("developer tools shown"); // where the taps were
        else
            Toast.MakeText(this, "Developer tools hidden.", ToastLength.Short)!.Show(); // from the card's Hide button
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
        RefreshUi();
    }

    /// <summary>To logcat, this screen and the runtime's history (which a reopened screen shows).</summary>
    private static void Log(string line) => ProbeRuntime.Log(line);

    private void RunTest(Action test)
    {
        if (_busy)
            return;
        if (ProbeRuntime.IsRunning)
        {
            Log("Stop the probe before running a test.");
            return;
        }
        _busy = true;
        RefreshUi();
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
                RunOnUiThread(RefreshUi);
            }
        });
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
        Log(NativeLibrary.TryLoad("rtlsdr", typeof(RtlSdrDevice).Assembly, null, out _)
            ? "librtlsdr: loaded"
            : "librtlsdr: missing (RTL-SDR dongles can't be opened; build it with native/android/build-android.ps1 -RtlsdrSource)");
        Log("");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // USB permission and open
    // ---------------------------------------------------------------------------------------------------------------

    private static bool IsHackRf(UsbDevice d) => d.VendorId == GsgVendorId && HackRfProductIds.Contains(d.ProductId);

    private static bool IsRtlSdr(UsbDevice d) => d.VendorId == RtlVendorId && RtlProductIds.Contains(d.ProductId);

    private static string RadioKindName(UsbDevice d) => IsHackRf(d) ? "HackRF" : "RTL-SDR";

    /// <summary>The radio plugged into the phone: a HackRF when there is one, otherwise an RTL-SDR dongle.</summary>
    private UsbDevice? FindRadio()
    {
        var devices = _usb.DeviceList?.Values;
        if (devices == null)
            return null;
        return devices.FirstOrDefault(IsHackRf) ?? devices.FirstOrDefault(IsRtlSdr);
    }

    private void ToggleRadio()
    {
        if (_radio == null)
        {
            Connect();
            return;
        }
        if (_busy)
            return;
        string name = _radio.Name;
        CloseDevice();
        Log($"{name} disconnected.");
    }

    private void Connect()
    {
        if (_radio != null)
        {
            Log($"Already connected: {_radio}");
            return;
        }
        var device = FindRadio();
        if (device == null)
        {
            Log("No radio found. Plug a HackRF or an RTL-SDR into the phone's USB-C port.");
            Toast.MakeText(this, "No radio found. Plug a HackRF or an RTL-SDR into the phone's USB-C port.", ToastLength.Short)!.Show();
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
        if (device == null || !(IsHackRf(device) || IsRtlSdr(device)) || _radio == null)
        {
            RefreshUi();
            return;
        }
        if (_busy)
            Log($"{RadioKindName(device)} unplugged.");
        else
            ProbeRuntime.DeviceDetached(device.DeviceName);
    }

    private void OpenDevice(UsbDevice device)
    {
        UsbDeviceConnection? connection = null;
        try
        {
            connection = _usb.OpenDevice(device) ?? throw new InvalidOperationException("UsbManager.OpenDevice returned null");
            int fd = connection.FileDescriptor;
            var sw = Stopwatch.StartNew();
            string serial = device.SerialNumber is { Length: > 8 } s ? "…" + s[^8..] : device.SerialNumber ?? "";
            if (IsHackRf(device))
            {
                var hackrf = HackRfDevice.OpenFromFileDescriptor(fd, device.SerialNumber ?? "");
                ProbeRuntime.SetDevice(connection, hackrf, $"{device.ProductName ?? "HackRF"} · {serial} · firmware {hackrf.FirmwareVersion}", device.DeviceName);
                Log($"Opened via fd {fd} in {sw.ElapsedMilliseconds} ms");
                Log($"  {device.ProductName} serial {device.SerialNumber}");
                Log($"  firmware {hackrf.FirmwareVersion}, USB API 0x{hackrf.UsbApiVersion:x4}, libhackrf {HackRfDevice.LibraryRelease}");
            }
            else
            {
                // Take the dongle from a kernel DVB-T driver, if the phone's kernel has one (librtlsdr can't on Android)
                if (device.InterfaceCount > 0)
                    connection.ClaimInterface(device.GetInterface(0), true);
                string product = device.ProductName ?? "RTL2832U";
                var rtl = RtlSdrDevice.OpenFromFileDescriptor(fd, device.SerialNumber ?? "", product);
                ProbeRuntime.SetDevice(connection, rtl, $"{product} · {serial} · tuner {rtl.TunerName}", device.DeviceName);
                Log($"Opened via fd {fd} in {sw.ElapsedMilliseconds} ms");
                Log($"  {device.ManufacturerName} {device.ProductName} serial {device.SerialNumber}");
                Log($"  RTL-SDR, tuner {rtl.TunerName}, {rtl.GainTableTenthsDb.Count} gain steps, receive only up to {RtlSdrDevice.DefaultCapabilities.MaxSampleRateMHz:0.#} MSPS");
            }
            Log("");
        }
        catch (DllNotFoundException ex) when (IsRtlSdr(device))
        {
            Log($"Open FAILED: librtlsdr.so is missing from this build ({ex.Message}).");
            try { connection?.Close(); } catch { }
        }
        catch (Exception ex)
        {
            Log($"Open FAILED: {ex.GetType().Name}: {ex.Message}");
            Android.Util.Log.Error(Tag, ex.ToString());
            try { connection?.Close(); } catch { }
        }
    }

    private static void CloseDevice() => ProbeRuntime.CloseDevice();

    // ---------------------------------------------------------------------------------------------------------------
    // Probe: the phone dials the paired desktop, and listens on the LAN for the desktop to dial it
    // ---------------------------------------------------------------------------------------------------------------

    private EditText _desktopAddress = null!;
    private bool _askedForNotifications, _askedForBackground;

    private void ToggleProbe()
    {
        if (ProbeRuntime.IsRunning)
            StopServing();
        else
            StartUplink();
    }

    private bool CanServe()
    {
        if (ProbeRuntime.IsRunning)
        {
            Log("The probe is already running.");
            return false;
        }
        if (_radio == null)
        {
            Log("Connect the radio first.");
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
            Log("Pair with a desktop first: Scan QR code (Probes page on the desktop).");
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

    private static void StopServing() => ProbeRuntime.StopProbe();

    /// <summary>
    /// Background running is the default: once per run of the screen, the first start asks to show the service's
    /// notification (Android 13+) and, if Android still optimizes this app's battery use, opens Android's dialog to
    /// exempt it (only the user can grant that).
    /// </summary>
    private void PrepareForBackground()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !_askedForNotifications &&
            CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            _askedForNotifications = true;
            RequestPermissions(new[] { Android.Manifest.Permission.PostNotifications }, 1);
            // The battery dialog would cover the permission prompt: ask after it closes
            return;
        }
        if (!_askedForBackground && !IgnoresBatteryOptimizations)
        {
            _askedForBackground = true;
            AskToRunInBackground();
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == 1 && ProbeRuntime.IsRunning)
            PrepareForBackground();
    }

    private bool IgnoresBatteryOptimizations =>
        ((Android.OS.PowerManager?)GetSystemService(PowerService))?.IsIgnoringBatteryOptimizations(PackageName) ?? true;

    /// <summary>Opens Android's own dialog to exempt this app from battery optimization (the user decides).</summary>
    private void AskToRunInBackground()
    {
        if (IgnoresBatteryOptimizations)
            return;
#pragma warning disable CA1416 // API 23+, below our minimum
        var intent = new Intent(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations)
            .SetData(Android.Net.Uri.Parse($"package:{PackageName}"));
#pragma warning restore CA1416
        try
        {
            StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
            Log("This phone has no dialog for battery optimization; allow it in Settings › Apps › Radio Signal Probe › Battery.");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Pairing: the desktop's Probes page shows a QR code (or its address and a 6-digit code)
    // ---------------------------------------------------------------------------------------------------------------

    private DesktopPairingStore _pairing = null!;
    private RadioSignal.Remote.PairedDesktop? _paired;
    private bool _pairingInProgress;

    private Switch _ignoreTrust = null!;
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
        // From the store: the runtime may have updated the desktop's LAN address since this screen loaded it
        _paired = (_pairing.Load() ?? _paired) with { IgnoreTrust = ignore };
        _pairing.Save(_paired);
        RefreshUi();
        Log(ignore ? "Certificate trust is ignored for this desktop (from the next connection)." : "Certificate trust is checked again (from the next connection).");
    }

    /// <summary>The View tab follows the pairing: dropped when forgotten, reloaded for a new desktop.</summary>
    private void OnPairingChanged()
    {
        if (_paired == null)
            _desktopView.Unload();
        else if (_viewShown)
            _desktopView.Show(_paired);
        _pairBox.Visibility = _paired == null ? ViewStates.Visible : ViewStates.Gone;
        RefreshUi();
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
        // If the desktop's address can't be reached from here (no VPN), the desktop finishes the pairing over the LAN
        if (ProbeRuntime.Uplink != null)
            StopServing(); // the LAN port has to answer, and the new pairing replaces the one the running link uses
        ProbeRuntime.WaitForLanPairing(this, invite);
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
            Toast.MakeText(this, "Enter the address the desktop's Probes page shows.", ToastLength.Short)!.Show();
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
                address, code, _pairing.DeviceId, ProbeRuntime.DeviceName, expectedServerId, keyPin, ignoreTrust,
                lanAddress: ProbeRuntime.PhoneLanAddress(RadioSignal.Remote.ProbeProtocol.DefaultPort)));
            ProbeRuntime.ClearPendingInvite();
            _pairing.Save(paired);
            RunOnUiThread(() => OnPaired(paired));
        }
        catch (Exception ex)
        {
            string reason = ex is RadioSignal.Remote.ProbePairingException ? ex.Message : $"Pairing failed: {ex.Message}";
            if (expectedServerId != null && _pairing.Load()?.ServerId == expectedServerId && _paired?.ServerId == expectedServerId &&
                ProbeRuntime.PendingInvite == null)
            {
                // Paired over the LAN meanwhile: this attempt lost the race for the code, nothing's wrong
            }
            else if (expectedServerId != null && ProbeRuntime.PendingInvite?.ServerId == expectedServerId)
            {
                Log($"{reason} Waiting for {label} to finish pairing over the LAN: keep its Probes page open.");
            }
            else
            {
                Log(reason);
            }
        }
        finally
        {
            _pairingInProgress = false;
        }
    }

    /// <summary>A pairing is stored (through the desktop's address, or over the LAN): show it and start the probe.</summary>
    private void OnPaired(RadioSignal.Remote.PairedDesktop paired)
    {
        _paired = paired;
        _desktopNote = null;
        OnPairingChanged();
        Log($"Paired with {paired.ServerName}.");
        if (_radio != null)
        {
            if (ProbeRuntime.IsRunning)
                StopServing();
            StartUplink();
        }
        else
        {
            Log("Connect the radio, then Start probe.");
        }
    }

    private void OnPairedOverLan(RadioSignal.Remote.PairedDesktop paired) => RunOnUiThread(() =>
    {
        if (!IsFinishing && !IsDestroyed)
            OnPaired(paired);
    });

    private void ConfirmForgetDesktop()
    {
        if (_paired is not { } paired)
            return;
        new AlertDialog.Builder(this)
            .SetTitle($"Forget {paired.ServerName}?")!
            .SetMessage("The probe stops, and you'll need to pair again to reconnect.")!
            .SetPositiveButton("Forget", (_, _) => ForgetDesktop())!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Show();
    }

    private void ForgetDesktop()
    {
        var paired = _paired;
        if (paired == null)
            return;
        StopServing();
        _pairing.Clear();
        _paired = null;
        _desktopNote = null;
        OnPairingChanged();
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
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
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
