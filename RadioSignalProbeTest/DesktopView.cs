using System.Security.Cryptography.X509Certificates;
using Android.Content;
using Android.Graphics;
using Android.Net.Http;
using Android.Views;
using Android.Webkit;
using RadioSignal.Remote;

namespace RadioSignalProbeTest;

/// <summary>
/// The View tab: the paired desktop's own UI (its oscilloscope) in a WebView, at the same address the probe link
/// uses, so the phone shows what the desktop makes of the signal it is sending. Nothing is drawn on the phone; the
/// desktop stays the one place where processing and captures live.
/// <para>
/// Trust is the same as the link's (<see cref="ProbeTrust"/>): a publicly trusted certificate (through Cloudflare)
/// passes as usual; the desktop's own self-signed certificate (on the LAN) passes only when its key matches the pin
/// from pairing, or when the user chose to ignore certificate trust. Links to other sites open in the browser.
/// </para>
/// </summary>
internal sealed class DesktopView
{
    private const string StartPage = "oscilloscope";

    private readonly Activity _activity;
    private readonly TextView _message;
    private WebView? _web;
    private PairedDesktop? _loadedFor;

    public DesktopView(Activity activity)
    {
        _activity = activity;
        Root = new FrameLayout(activity);
        _message = new TextView(activity) { TextSize = 15f, Visibility = ViewStates.Gone };
        _message.SetPadding(24, 24, 24, 24);
        _message.SetBackgroundColor(Color.Argb(235, 30, 41, 59));
        _message.SetTextColor(Color.White);
        // Tap the message to try again (after the desktop starts, or the network comes back)
        _message.Click += (_, _) => Reload();
        Root.AddView(_message, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
    }

    public FrameLayout Root { get; }

    /// <summary>Shows the desktop's UI for <paramref name="desktop"/>; loads it the first time (or when the pairing changed).</summary>
    public void Show(PairedDesktop? desktop)
    {
        if (desktop == null)
        {
            Unload();
            ShowMessage("Pair with a desktop to see its UI here: on the Probe tab, Scan QR to pair.");
            return;
        }
        if (_loadedFor == desktop && _web != null)
            return;

        Uri start;
        try
        {
            start = ProbeAddress.HttpUri(desktop.Address, StartPage);
        }
        catch (FormatException ex)
        {
            ShowMessage(ex.Message);
            return;
        }
        _web ??= CreateWebView();
        _loadedFor = desktop;
        HideMessage();
        _web.Visibility = ViewStates.Visible;
        _web.LoadUrl(start.ToString());
    }

    /// <summary>Back in the desktop's pages; false when there is no page to go back to.</summary>
    public bool GoBack()
    {
        if (_web?.CanGoBack() != true)
            return false;
        _web.GoBack();
        return true;
    }

    /// <summary>Drops the page (the pairing was forgotten): the next <see cref="Show"/> loads afresh.</summary>
    public void Unload()
    {
        _loadedFor = null;
        if (_web == null)
            return;
        _web.LoadUrl("about:blank");
        _web.ClearHistory();
        _web.Visibility = ViewStates.Gone;
    }

    private void Reload()
    {
        var desktop = _loadedFor;
        _loadedFor = null;
        Show(desktop);
    }

    private WebView CreateWebView()
    {
        var web = new WebView(_activity);
        var settings = web.Settings!;
        settings.JavaScriptEnabled = true;  // Blazor Server
        settings.DomStorageEnabled = true;
        // Lay the page out as on a desktop and fit it to the screen; pinch to zoom in
        settings.UseWideViewPort = true;
        settings.LoadWithOverviewMode = true;
        settings.SetSupportZoom(true);
        settings.BuiltInZoomControls = true;
        settings.DisplayZoomControls = false;
        web.SetWebViewClient(new Client(this));
        Root.AddView(web, 0, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        return web;
    }

    private bool _loadFailed;

    private void ShowMessage(string text)
    {
        _loadFailed = true;
        _message.Text = text;
        _message.Visibility = ViewStates.Visible;
    }

    private void HideMessage() => _message.Visibility = ViewStates.Gone;

    /// <summary>Same scheme, host and port as the desktop: its own pages stay in the tab.</summary>
    private bool IsDesktop(Android.Net.Uri? url)
    {
        if (url == null || _loadedFor == null)
            return false;
        var desktop = ProbeAddress.BaseUri(_loadedFor.Address);
        int port = url.Port == -1 ? (url.Scheme == "https" ? 443 : 80) : url.Port;
        return string.Equals(url.Scheme, desktop.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(url.Host, desktop.Host, StringComparison.OrdinalIgnoreCase) &&
               port == desktop.Port;
    }

    /// <summary>
    /// The desktop's own certificate (self-signed, so the WebView flags it): accept it only for the desktop's host and
    /// when its key is the one pinned at pairing, or when trust is ignored for this desktop.
    /// </summary>
    private bool MayProceed(SslError error)
    {
        var desktop = _loadedFor;
        if (desktop == null || !IsDesktop(Android.Net.Uri.Parse(error.Url)))
            return false;
        if (desktop.IgnoreTrust)
            return true;
        if (string.IsNullOrEmpty(desktop.KeyPin) || !OperatingSystem.IsAndroidVersionAtLeast(29))
            return false;
        byte[]? der = error.Certificate?.X509Certificate?.GetEncoded();
        if (der == null)
            return false;
        using var certificate = X509CertificateLoader.LoadCertificate(der);
        return ProbeTrust.KeyPin(certificate) == desktop.KeyPin;
    }

    private sealed class Client : WebViewClient
    {
        private readonly DesktopView _view;

        public Client(DesktopView view) => _view = view;

        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
        {
            var url = request?.Url;
            if (url == null || _view.IsDesktop(url) || url.Scheme is "about" or "data" or "blob")
                return false;
            // Somewhere else: the phone's browser, not this tab
            try
            {
                _view._activity.StartActivity(new Intent(Intent.ActionView, url));
            }
            catch (ActivityNotFoundException)
            {
            }
            return true;
        }

        public override void OnReceivedSslError(WebView? view, SslErrorHandler? handler, SslError? error)
        {
            if (error != null && _view.MayProceed(error))
            {
                handler?.Proceed();
                return;
            }
            handler?.Cancel();
            _view.ShowMessage(ProbeTrust.CertificateFailureHelp + " (Tap to retry.)");
        }

        public override void OnReceivedError(WebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            if (request?.IsForMainFrame == true)
                _view.ShowMessage($"Can't reach the desktop: {error?.DescriptionFormatted}. Tap to retry.");
        }

        public override void OnReceivedHttpError(WebView? view, IWebResourceRequest? request, WebResourceResponse? response)
        {
            if (request?.IsForMainFrame != true || response == null)
                return;
            int status = response.StatusCode;
            _view.ShowMessage(status is 502 or 503 or 504 or 521 or 522 or 523 or 530
                ? $"The desktop's address answered HTTP {status}: the proxy in front of it can't reach it (is the desktop running?). Tap to retry."
                : $"The desktop's address answered HTTP {status}. Tap to retry.");
        }

        public override void OnPageStarted(WebView? view, string? url, Bitmap? favicon) => _view._loadFailed = false;

        public override void OnPageFinished(WebView? view, string? url)
        {
            // An error during this load keeps its message up; a clean load clears an old one
            if (url != null && url != "about:blank" && !_view._loadFailed)
                _view.HideMessage();
        }
    }
}
