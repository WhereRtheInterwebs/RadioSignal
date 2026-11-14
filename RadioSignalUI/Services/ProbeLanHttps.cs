using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>
/// An HTTPS endpoint for phones on the LAN, with the desktop's own certificate (<see cref="ProbeTlsCertificate"/>,
/// whose key pin goes in the pairing QR code). Off unless <c>Probe:LanHttpsUrl</c> is set, e.g.
/// <c>https://*:7443</c>; <c>Probe:TlsCertificateFile</c> overrides where the certificate is kept.
/// <para>
/// Kestrel ignores the URLs from the launch profile (<c>urls</c>, <c>http_ports</c>, <c>https_ports</c>) as soon as
/// an endpoint is added in code, so this binds those again first: turning the LAN endpoint on adds a port and
/// changes nothing else. Endpoints set in the <c>Kestrel:Endpoints</c> config section aren't combined: use
/// <c>urls</c> with this.
/// </para>
/// </summary>
public sealed partial class ProbeLanHttps
{
    private ProbeLanHttps()
    {
    }

    public bool Enabled => Certificate != null;

    public X509Certificate2? Certificate { get; private init; }

    /// <summary>The certificate's key pin (<see cref="ProbeTrust.KeyPin"/>), or null when the LAN endpoint is off.</summary>
    public string? KeyPin { get; private init; }

    /// <summary>The LAN endpoint's host as configured (<c>*</c> for every interface) and port.</summary>
    public string? Host { get; private init; }

    public int Port { get; private init; }

    /// <summary>The port of an HTTPS URL the launch profile already had (for the browser), if any.</summary>
    public int? OtherHttpsPort { get; private init; }

    /// <summary>Addresses a phone on the LAN can use for this endpoint: each LAN IPv4 for <c>*</c>, else the configured host.</summary>
    public IEnumerable<string> SuggestedAddresses()
    {
        if (!Enabled)
            yield break;
        if (Host is "*" or "+" or "0.0.0.0" or "[::]")
        {
            foreach (var ip in ProbeTlsCertificate.LanAddresses())
                yield return $"https://{ip}:{Port}";
        }
        else
        {
            yield return $"https://{Host}:{Port}";
        }
    }

    /// <summary>
    /// This desktop's LAN HTTPS address for a phone (null when the LAN endpoint is off): the one on the phone's subnet
    /// when <paramref name="phoneLan"/> ("ip[:port]") says which, else the first.
    /// </summary>
    public string? AddressFor(string? phoneLan)
    {
        var addresses = SuggestedAddresses().ToList();
        if (addresses.Count == 0)
            return null;
        if (!string.IsNullOrWhiteSpace(phoneLan))
        {
            try
            {
                var (host, _) = ProbeAddress.LanEndpoint(phoneLan);
                int lastDot = host.LastIndexOf('.');
                if (lastDot > 0 && addresses.FirstOrDefault(a => a.Contains($"//{host[..(lastDot + 1)]}", StringComparison.Ordinal)) is { } same)
                    return same;
            }
            catch (FormatException)
            {
            }
        }
        return addresses[0];
    }

    /// <summary>Reads <c>Probe:LanHttpsUrl</c> and, when set, sets Kestrel up with it plus the configured URLs.</summary>
    public static ProbeLanHttps Configure(WebApplicationBuilder builder)
    {
        string? lanUrl = builder.Configuration["Probe:LanHttpsUrl"];
        if (string.IsNullOrWhiteSpace(lanUrl))
            return new ProbeLanHttps();

        var lan = ParseUrl(lanUrl) ?? throw new InvalidOperationException($"Probe:LanHttpsUrl \"{lanUrl}\" is not scheme://host:port.");
        if (lan.Scheme != "https")
            throw new InvalidOperationException("Probe:LanHttpsUrl must be an https:// URL.");

        var certificate = ProbeTlsCertificate.LoadOrCreate(builder.Configuration["Probe:TlsCertificateFile"] ?? ProbeTlsCertificate.DefaultPath);
        var existing = ConfiguredUrls(builder.Configuration).ToList();
        int? otherHttps = existing.FirstOrDefault(u => u.Scheme == "https") is { } https ? https.Port : null;

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            foreach (var url in existing)
                Bind(kestrel, url, certificate: null);
            Bind(kestrel, lan, certificate);
        });
        var result = new ProbeLanHttps
        {
            Certificate = certificate,
            KeyPin = ProbeTrust.KeyPin(certificate),
            Host = lan.Host,
            Port = lan.Port,
            OtherHttpsPort = otherHttps,
        };
        Console.WriteLine($"[Probe] LAN HTTPS on {lan.Scheme}://{lan.Host}:{lan.Port}, key pin {result.KeyPin}");
        return result;
    }

    /// <summary>For a host that sets Kestrel up itself (tests): the endpoint's certificate, host and port.</summary>
    public static ProbeLanHttps FromCertificate(X509Certificate2 certificate, string host, int port) => new()
    {
        Certificate = certificate,
        KeyPin = ProbeTrust.KeyPin(certificate),
        Host = host,
        Port = port,
    };

    public sealed record ListenUrl(string Scheme, string Host, int Port);

    [GeneratedRegex(@"^(?<scheme>https?)://(?<host>\[[^\]]+\]|[^:/]+)(?::(?<port>\d+))?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    /// <summary>scheme://host[:port] as Kestrel takes it (<c>*</c> and <c>+</c> allowed as hosts); null when it isn't one.</summary>
    public static ListenUrl? ParseUrl(string url)
    {
        var match = UrlPattern().Match(url.Trim());
        if (!match.Success)
            return null;
        string scheme = match.Groups["scheme"].Value.ToLowerInvariant();
        int port = match.Groups["port"].Success ? int.Parse(match.Groups["port"].Value) : scheme == "https" ? 443 : 80;
        return port is < 0 or > 65535 ? null : new ListenUrl(scheme, match.Groups["host"].Value, port);
    }

    /// <summary>What Kestrel would have bound without endpoints in code: <c>urls</c>, else <c>http(s)_ports</c>, else localhost:5000.</summary>
    public static IEnumerable<ListenUrl> ConfiguredUrls(IConfiguration configuration)
    {
        string? urls = configuration["urls"];
        if (!string.IsNullOrWhiteSpace(urls))
        {
            foreach (string url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (ParseUrl(url) is { } parsed)
                    yield return parsed;
            }
            yield break;
        }
        bool any = false;
        foreach (var (key, scheme) in new[] { ("http_ports", "http"), ("https_ports", "https") })
        {
            foreach (string port in (configuration[key] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (int.TryParse(port, out int p))
                {
                    any = true;
                    yield return new ListenUrl(scheme, "*", p);
                }
            }
        }
        if (!any)
            yield return new ListenUrl("http", "localhost", 5000);
    }

    private static void Bind(KestrelServerOptions kestrel, ListenUrl url, X509Certificate2? certificate)
    {
        Action<ListenOptions> configure = options =>
        {
            if (url.Scheme != "https")
                return;
            if (certificate != null)
                options.UseHttps(certificate);
            else
                options.UseHttps(); // the default certificate (the ASP.NET dev certificate in Development)
        };
        string host = url.Host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            kestrel.ListenLocalhost(url.Port, configure);
        else if (host is "*" or "+" or "0.0.0.0" or "::")
            kestrel.ListenAnyIP(url.Port, configure);
        else if (IPAddress.TryParse(host, out var ip))
            kestrel.Listen(ip, url.Port, configure);
        else
            kestrel.ListenAnyIP(url.Port, configure); // a host name: Kestrel binds every interface for these too
    }
}
