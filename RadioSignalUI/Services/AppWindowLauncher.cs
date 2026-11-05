using System.Diagnostics;

namespace RadioSignalUI.Services;

/// <summary>
/// Opens the UI in a chromeless Chromium "app" window (no tabs / address bar) once Kestrel is listening.
/// Chrome is tried first so existing localStorage preferences for the same origin carry over; Edge is the fallback.
/// </summary>
public static class AppWindowLauncher
{
    public static void Launch(WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AppWindowLauncher));

        // Prefer the http address (no dev-cert prompt), and swap wildcard hosts for localhost.
        string? url = app.Urls.FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                      ?? app.Urls.FirstOrDefault();
        if (url is null)
        {
            logger.LogWarning("AppWindow: no server address available; not opening a window.");
            return;
        }
        url = url.Replace("://0.0.0.0", "://localhost").Replace("://[::]", "://localhost").Replace("://+", "://localhost");

        string? configured = app.Configuration["AppWindow:Browser"];
        string[] candidates = string.IsNullOrWhiteSpace(configured)
            ? ["chrome", "msedge"]
            : [configured];

        foreach (var browser in candidates)
        {
            try
            {
                // UseShellExecute resolves "chrome"/"msedge" through Windows' App Paths registration.
                Process.Start(new ProcessStartInfo(browser, $"--app={url}") { UseShellExecute = true });
                logger.LogInformation("AppWindow: opened {Url} in {Browser} app window.", url, browser);
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "AppWindow: could not start {Browser}.", browser);
            }
        }

        logger.LogWarning("AppWindow: no supported browser found (tried {Browsers}). Open {Url} manually.",
            string.Join(", ", candidates), url);
    }
}
