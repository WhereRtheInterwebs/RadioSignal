using Microsoft.Web.WebView2.Core;

namespace RadioSignalDesktop;

/// <summary>
/// App lifetime: shows the main window right away, gets the server running (attach or launch), then points the
/// window at it. Every window shares one WebView2 environment (one cookie/localStorage profile). The app exits,
/// and a launched server stops, when the last window closes.
/// </summary>
internal sealed class DesktopAppContext : ApplicationContext
{
    private readonly DesktopOptions _options;
    private readonly ServerHost _server;
    private readonly List<BrowserForm> _windows = [];
    private Task<CoreWebView2Environment>? _environment;

    public DesktopAppContext(DesktopOptions options)
    {
        _options = options;
        _server = new ServerHost(options);

        var main = OpenWindow(windowFeatures: null);
        main.Show();
        _ = StartAsync(main);
    }

    public Uri BaseUri => _options.BaseUri;

    public Icon? AppIcon { get; } = LoadIcon();

    public Task<CoreWebView2Environment> GetEnvironmentAsync() =>
        _environment ??= CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: Path.Combine(ServerHost.DataDirectory, "WebView2"));

    public BrowserForm OpenWindow(CoreWebView2WindowFeatures? windowFeatures)
    {
        var form = new BrowserForm(this, windowFeatures);
        _windows.Add(form);
        form.FormClosed += (_, _) =>
        {
            _windows.Remove(form);
            if (_windows.Count == 0) ExitThread();
        };
        return form;
    }

    private async Task StartAsync(BrowserForm main)
    {
        try
        {
            await _server.StartAsync(new Progress<string>(main.ShowStatus), CancellationToken.None);
            await main.NavigateAsync(_options.BaseUri);
        }
        catch (Exception ex)
        {
            main.ShowStatus($"Couldn't start RadioSignal.\n\n{ex.Message}", isError: true);
        }
    }

    protected override void ExitThreadCore()
    {
        _server.Dispose();
        base.ExitThreadCore();
    }

    private static Icon? LoadIcon()
    {
        // Multi-size .ico (16-256 px), so Windows picks a sharp frame for the title bar, taskbar and Alt-Tab
        using var stream = typeof(DesktopAppContext).Assembly.GetManifestResourceStream("radiosignal.ico");
        return stream is null ? null : new Icon(stream);
    }
}
