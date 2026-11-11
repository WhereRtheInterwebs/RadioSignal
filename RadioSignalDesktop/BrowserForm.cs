using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RadioSignalDesktop;

/// <summary>
/// One native window hosting the RadioSignal UI in WebView2. Same-origin pop-ups (target="_blank",
/// window.open) become new BrowserForms; external links open in the user's default browser.
/// </summary>
internal sealed class BrowserForm : Form
{
    private static readonly Color Background = Color.FromArgb(0x12, 0x14, 0x18);

    private readonly DesktopAppContext _app;
    private readonly WebView2 _webView;
    private readonly Label _status;
    private Task? _init;

    public BrowserForm(DesktopAppContext app, CoreWebView2WindowFeatures? features)
    {
        _app = app;
        Text = "RadioSignal";
        Icon = app.AppIcon;
        BackColor = Background;
        StartPosition = FormStartPosition.Manual;
        Bounds = InitialBounds(features);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Background,
            Visible = false,
        };
        _status = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.Gainsboro,
            BackColor = Background,
            Font = new Font("Segoe UI", 11f),
            Text = "Starting…",
        };
        Controls.Add(_webView);
        Controls.Add(_status);
    }

    /// <summary>Create the CoreWebView2 (idempotent) and wire up event handlers.</summary>
    public Task InitializeAsync() => _init ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        await _webView.EnsureCoreWebView2Async(await _app.GetEnvironmentAsync());
        var core = _webView.CoreWebView2;

        core.DocumentTitleChanged += (_, _) => Text = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "RadioSignal" : core.DocumentTitle;
        core.FaviconChanged += OnFaviconChanged;
        core.WindowCloseRequested += (_, _) => Close();
        core.NewWindowRequested += OnNewWindowRequested;
        core.NavigationStarting += OnNavigationStarting;
        core.DownloadStarting += OnDownloadStarting;
        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) ShowWebView();
            else ShowStatus($"Couldn't load RadioSignal ({e.WebErrorStatus}).", isError: true);
        };
    }

    private IntPtr _faviconHandle;

    /// <summary>Show the page's favicon (each tool sets its own) as the window/taskbar icon; fall back to the app icon.</summary>
    private async void OnFaviconChanged(object? sender, object e)
    {
        try
        {
            var core = _webView.CoreWebView2;
            using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (stream is null || string.IsNullOrEmpty(core.FaviconUri))
            {
                Icon = _app.AppIcon;
            }
            else
            {
                using var bitmap = new Bitmap(stream);
                var handle = bitmap.GetHicon();
                Icon = Icon.FromHandle(handle);
                if (_faviconHandle != IntPtr.Zero) DestroyIcon(_faviconHandle);
                _faviconHandle = handle;
            }
        }
        catch
        {
            // Keep the current icon if the favicon can't be fetched or decoded.
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        if (_faviconHandle != IntPtr.Zero) { DestroyIcon(_faviconHandle); _faviconHandle = IntPtr.Zero; }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public async Task NavigateAsync(Uri uri)
    {
        await InitializeAsync();
        _webView.CoreWebView2.Navigate(uri.ToString());
    }

    public void ShowStatus(string message) => ShowStatus(message, isError: false);

    public void ShowStatus(string message, bool isError)
    {
        _status.Text = message;
        _status.ForeColor = isError ? Color.LightCoral : Color.Gainsboro;
        _status.Visible = true;
        _webView.Visible = false;
    }

    private void ShowWebView()
    {
        _webView.Visible = true;
        _status.Visible = false;
    }

    private bool IsAppUri(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) &&
        Uri.Compare(u, _app.BaseUri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static void OpenExternally(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { /* no handler */ }
    }

    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (!IsAppUri(e.Uri))
        {
            e.Handled = true;
            OpenExternally(e.Uri);
            return;
        }

        // Host the pop-up in a new native window. The deferral keeps WebView2 waiting until it's ready.
        var deferral = e.GetDeferral();
        try
        {
            var form = _app.OpenWindow(e.WindowFeatures);
            form.Show();
            await form.InitializeAsync();
            e.NewWindow = form._webView.CoreWebView2;
            e.Handled = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        // Keep the app windows on the app; anything off-origin goes to the default browser.
        if ((e.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             e.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) && !IsAppUri(e.Uri))
        {
            e.Cancel = true;
            OpenExternally(e.Uri);
        }
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        // Ask where to save (like a browser with "ask where to save" on), then let WebView2 download quietly.
        var deferral = e.GetDeferral();
        SynchronizationContext.Current!.Post(_ =>
        {
            try
            {
                using var dialog = new SaveFileDialog
                {
                    FileName = Path.GetFileName(e.ResultFilePath),
                    InitialDirectory = Path.GetDirectoryName(e.ResultFilePath),
                    Filter = "All files (*.*)|*.*",
                    OverwritePrompt = true,
                };
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    e.ResultFilePath = dialog.FileName;
                    e.Handled = true; // suppress WebView2's download flyout
                }
                else
                {
                    e.Cancel = true;
                }
            }
            finally
            {
                deferral.Complete();
            }
        }, null);
    }

    private Rectangle InitialBounds(CoreWebView2WindowFeatures? features)
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1600, 1000);
        if (features is { HasSize: true })
        {
            int w = (int)Math.Max(800, features.Width);
            int h = (int)Math.Max(600, features.Height);
            int x = features.HasPosition ? (int)features.Left : area.Left + (area.Width - w) / 2;
            int y = features.HasPosition ? (int)features.Top : area.Top + (area.Height - h) / 2;
            return new Rectangle(x, y, w, h);
        }

        // Initial size only (the user can still resize/maximize freely): 85% of the screen height, with the width
        // capped at 16:9 so an ultrawide monitor doesn't get an equally ultrawide window.
        int height = (int)(area.Height * 0.85);
        int width = Math.Min((int)(area.Width * 0.85), height * 16 / 9);
        var bounds = new Rectangle(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) / 2, width, height);
        if (features is not null) bounds.Offset(32, 32); // un-sized pop-up: cascade off the opener
        return bounds;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1; // dark title bar to match the UI (Windows 10 20H1+ / 11)
        _ = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
