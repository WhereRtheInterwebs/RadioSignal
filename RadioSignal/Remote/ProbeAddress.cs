using System;

namespace RadioSignal.Remote
{
    /// <summary>
    /// The desktop's address as the user knows it (what they type in the browser) and the URLs the phone uses on it:
    /// the probe stream (<see cref="ProbeProtocol.StreamPath"/>) and the pairing endpoints, all on the same host.
    /// </summary>
    public static class ProbeAddress
    {
        public const string PairPath = "/probe/pair";
        public const string UnpairPath = "/probe/unpair";

        /// <summary>Outbox uploads: <c>/probe/outbox/{id}</c> (GET status, PUT ?offset= chunk), <c>/probe/outbox/{id}/complete</c> (POST).</summary>
        public const string OutboxPath = "/probe/outbox";

        /// <summary>
        /// The desktop's base URL for what the user typed:
        /// <list type="bullet">
        /// <item><c>host</c> or <c>host:port</c> → <c>https://host[:port]/</c> (HTTPS is the default)</item>
        /// <item><c>http://host:5306</c> stays as is (a LAN desktop without TLS); <c>ws</c>/<c>wss</c> map to <c>http</c>/<c>https</c></item>
        /// <item>a path is kept as the base, for a desktop published under a sub-path; a trailing
        /// <see cref="ProbeProtocol.StreamPath"/> is dropped</item>
        /// </list>
        /// Throws <see cref="FormatException"/> for something that isn't an address.
        /// </summary>
        public static Uri BaseUri(string address)
        {
            address = (address ?? "").Trim();
            if (address.Length == 0)
                throw new FormatException("Enter the desktop's address.");
            if (!address.Contains("://", StringComparison.Ordinal))
                address = "https://" + address;
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
                throw new FormatException($"\"{address}\" is not an address.");
            string scheme = uri.Scheme switch
            {
                "https" or "wss" => "https",
                "http" or "ws" => "http",
                _ => throw new FormatException($"Use an https:// or http:// address, not {uri.Scheme}://."),
            };
            string path = uri.AbsolutePath;
            if (path.EndsWith(ProbeProtocol.StreamPath, StringComparison.OrdinalIgnoreCase))
                path = path[..^ProbeProtocol.StreamPath.Length];
            if (!path.EndsWith('/'))
                path += "/";
            return new UriBuilder(scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, path).Uri;
        }

        /// <summary>The probe stream's WebSocket URL (<c>wss://…/probe/stream</c>, or <c>ws://</c> for an http desktop).</summary>
        public static Uri StreamUri(string address)
        {
            var root = BaseUri(address);
            var builder = new UriBuilder(root)
            {
                Scheme = root.Scheme == "https" ? "wss" : "ws",
                Port = root.IsDefaultPort ? -1 : root.Port,
                Path = root.AbsolutePath.TrimEnd('/') + ProbeProtocol.StreamPath,
            };
            return builder.Uri;
        }

        /// <summary>An HTTP endpoint on the desktop (e.g. <see cref="PairPath"/>).</summary>
        public static Uri HttpUri(string address, string path) =>
            new(BaseUri(address), path.TrimStart('/'));

        /// <summary>Request header on the phone's uplink: its LAN listener ("ip:port"), so the desktop can dial it there.</summary>
        public const string PhoneLanHeader = "X-RadioSignal-Probe-Lan";

        /// <summary>Response header on the desktop's answer to the uplink: its LAN HTTPS address, for the phone to try first.</summary>
        public const string DesktopLanHeader = "X-RadioSignal-Desktop-Lan";

        /// <summary>
        /// Request header on the uplink of a probe that serves several radios, one link each: which one this link carries
        /// (1 for the second; absent for the first). The desktop keeps one link per radio, so they don't replace each other.
        /// </summary>
        public const string RadioIndexHeader = "X-RadioSignal-Probe-Radio";

        /// <summary>
        /// A probe's LAN listener as typed: <c>host</c> or <c>host:port</c> (default port
        /// <see cref="ProbeProtocol.DefaultPort"/>); a bracketed IPv6 literal may carry a port, a bare one can't. Throws
        /// <see cref="FormatException"/> for something that isn't one.
        /// </summary>
        public static (string Host, int Port) LanEndpoint(string address)
        {
            address = (address ?? "").Trim();
            if (address.Length == 0)
                throw new FormatException("Enter the phone's address (the probe app shows it).");
            string host = address;
            int port = ProbeProtocol.DefaultPort;
            if (address.StartsWith('['))
            {
                int close = address.IndexOf(']');
                if (close < 0)
                    throw new FormatException($"\"{address}\" is not host:port.");
                host = address[1..close];
                string rest = address[(close + 1)..];
                if (rest.Length > 0 && (!rest.StartsWith(':') || !int.TryParse(rest.AsSpan(1), out port)))
                    throw new FormatException($"\"{address}\" is not host:port.");
            }
            else
            {
                int colon = address.LastIndexOf(':');
                if (colon > 0 && address.IndexOf(':') == colon) // host:port (a lone colon; IPv6 literals need no port)
                {
                    if (!int.TryParse(address.AsSpan(colon + 1), out port))
                        throw new FormatException($"\"{address}\" is not host:port.");
                    host = address[..colon];
                }
            }
            if (port is < 1 or > 65535)
                throw new FormatException($"Port {port} is out of range.");
            if (host.Length == 0 || Uri.CheckHostName(host) == UriHostNameType.Unknown)
                throw new FormatException($"\"{host}\" isn't an IP address or host name.");
            return (host, port);
        }
    }
}
