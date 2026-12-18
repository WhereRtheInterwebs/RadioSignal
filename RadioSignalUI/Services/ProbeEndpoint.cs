using System.Collections.Concurrent;
using System.Net.WebSockets;
using RadioSignal;
using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>
/// The endpoints phones use, on the same address as the UI, so whatever publishes the UI (Cloudflare Tunnel, a
/// reverse proxy, the LAN) carries them too:
/// <list type="bullet">
/// <item><c>POST /probe/pair</c>: a pairing code for a device token (<see cref="ProbeDeviceRegistry.Pair"/>)</item>
/// <item><c>POST /probe/unpair</c>: the phone forgets this desktop (Bearer token)</item>
/// <item><c>/probe/stream</c>: the probe link, a WebSocket (Bearer token) handed to <see cref="RadioPipeline.AcceptProbeAsync"/></item>
/// <item><c>/probe/outbox/{id}</c>: outbox uploads (Bearer token): GET status, PUT <c>?offset=</c> a chunk, POST <c>/complete</c></item>
/// </list>
/// An unknown or revoked token gets 401 with <see cref="ProbePairingClient.RefusalHeader"/>, so the phone can tell
/// it apart from a proxy's refusal and stop redialing.
/// </summary>
public static class ProbeEndpoint
{
    /// <summary>
    /// Ping interval and pong wait. A dead link (the phone lost Wi-Fi or switched networks) is found within ~30 s,
    /// and a probe that isn't streaming still has traffic, so idle proxies don't close it.
    /// </summary>
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    /// <summary>Maps the probe endpoints. Call after <c>UseWebSockets</c>; needs <see cref="ProbeDeviceRegistry"/> and <see cref="ProbeLinks"/> registered.</summary>
    public static void MapProbeEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(ProbeAddress.PairPath, async (HttpContext context, ProbeDeviceRegistry registry) =>
        {
            ProbePairRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync(ProbeJsonContext.Default.ProbePairRequest, context.RequestAborted);
            }
            catch (Exception)
            {
                request = null;
            }
            if (request == null)
                return Results.Json(new ProbePairError("Not a pairing request."), ProbeJsonContext.Default.ProbePairError, statusCode: 400);
            try
            {
                var (token, device) = registry.Pair(request.Code, request.DeviceId, request.DeviceName, request.LanAddress);
                Console.WriteLine($"[Probe] Paired {device.Name} ({DescribePeer(context)})");
                // The LAN certificate's key and address: a phone pairing through Cloudflare can then also reach the
                // desktop directly; the LAN key admits this desktop to the phone's own listener; a Linux probe takes updates
                // signed by the update key only
                string? keyPin = context.RequestServices.GetService<ProbeLanHttps>()?.KeyPin;
                return Results.Json(new ProbePairResponse(token, registry.ServerId, registry.ServerName, keyPin,
                    device.LanKey, DesktopLanAddress(context, request.LanAddress), context.RequestServices.GetService<ProbeUpdateKey>()?.PublicKey),
                    ProbeJsonContext.Default.ProbePairResponse);
            }
            catch (ProbePairingException ex)
            {
                return Results.Json(new ProbePairError(ex.Message), ProbeJsonContext.Default.ProbePairError, statusCode: 400);
            }
        });

        endpoints.MapPost(ProbeAddress.UnpairPath, (HttpContext context, ProbeDeviceRegistry registry) =>
        {
            var device = registry.Authenticate(BearerToken(context));
            if (device == null)
                return Unpaired(context);
            registry.Revoke(device.DeviceId);
            Console.WriteLine($"[Probe] {device.Name} unpaired itself");
            return Results.Ok();
        });

        // Outbox uploads: full-rate recordings the phone made for this desktop, in resumable chunks
        var receiver = endpoints.ServiceProvider.GetRequiredService<ProbeOutboxReceiver>();
        var pipelineForUploads = endpoints.ServiceProvider.GetRequiredService<RadioPipeline>();
        receiver.CaptureArrived += path =>
        {
            Console.WriteLine($"[Probe] Recording from a phone filed as {Path.GetFileName(path)}");
            pipelineForUploads.NotifyProbeCaptureArrived(path);
        };

        endpoints.MapGet(ProbeAddress.OutboxPath + "/{id}", (HttpContext context, string id, ProbeDeviceRegistry registry) =>
        {
            var device = registry.Authenticate(BearerToken(context));
            if (device == null)
                return Unpaired(context);
            if (!ProbeOutboxReceiver.IsValidId(id))
                return Results.BadRequest();
            return Results.Json(receiver.Status(device.DeviceId, id), ProbeJsonContext.Default.ProbeUploadStatus);
        });

        endpoints.MapPut(ProbeAddress.OutboxPath + "/{id}", async (HttpContext context, string id, long offset, ProbeDeviceRegistry registry) =>
        {
            var device = registry.Authenticate(BearerToken(context));
            if (device == null)
                return Unpaired(context);
            if (!ProbeOutboxReceiver.IsValidId(id) || offset < 0)
                return Results.BadRequest();
            try
            {
                var (accepted, length) = await receiver.AppendAsync(device.DeviceId, id, offset, context.Request.Body, context.RequestAborted);
                return Results.Json(new ProbeUploadStatus(length), ProbeJsonContext.Default.ProbeUploadStatus,
                    statusCode: accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
            }
            catch (InvalidDataException ex)
            {
                return Results.Json(new ProbePairError(ex.Message), ProbeJsonContext.Default.ProbePairError, statusCode: StatusCodes.Status413PayloadTooLarge);
            }
        });

        endpoints.MapPost(ProbeAddress.OutboxPath + "/{id}/complete", async (HttpContext context, string id, ProbeDeviceRegistry registry) =>
        {
            var device = registry.Authenticate(BearerToken(context));
            if (device == null)
                return Unpaired(context);
            if (!ProbeOutboxReceiver.IsValidId(id))
                return Results.BadRequest();
            var complete = await context.Request.ReadFromJsonAsync(ProbeJsonContext.Default.ProbeUploadComplete, context.RequestAborted);
            if (complete == null)
                return Results.BadRequest();
            try
            {
                string fileName = await receiver.CompleteAsync(device.DeviceId, id, complete, context.RequestAborted);
                return Results.Json(new ProbeUploadDone(fileName), ProbeJsonContext.Default.ProbeUploadDone);
            }
            catch (InvalidDataException ex)
            {
                return Results.Json(new ProbePairError(ex.Message), ProbeJsonContext.Default.ProbePairError, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });

        endpoints.Map(ProbeProtocol.StreamPath, async (HttpContext context) =>
        {
            var registry = context.RequestServices.GetRequiredService<ProbeDeviceRegistry>();
            var device = registry.Authenticate(BearerToken(context));
            if (device == null)
            {
                await Unpaired(context).ExecuteAsync(context);
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("The RadioSignal probe endpoint takes WebSocket connections from the probe app.");
                return;
            }

            // Which of the probe's radios this link carries (a probe with several runs a link for each)
            int radio = int.TryParse(context.Request.Headers[ProbeAddress.RadioIndexHeader].FirstOrDefault(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int index) && index is > 0 and < 16 ? index : 0;

            // The phone's LAN listener, for the desktop to dial (Probes page); and this desktop's own, for the phone to try first.
            // The first radio's listener is the probe's address; the others listen on the ports after it.
            string? phoneLan = context.Request.Headers[ProbeAddress.PhoneLanHeader].FirstOrDefault();
            if (radio == 0 && !string.IsNullOrWhiteSpace(phoneLan))
            {
                try { registry.SetLanAddress(device.DeviceId, phoneLan); } catch (FormatException) { }
            }
            if (DesktopLanAddress(context, phoneLan) is { } desktopLan)
                context.Response.Headers[ProbeAddress.DesktopLanHeader] = desktopLan;

            bool onLan = ArrivedOnLan(context);
            string? refusal = (device.Held, device.Mode, onLan) switch
            {
                (true, _, _) => ProbePairingClient.HeldValue,
                (_, ProbeLinkMode.Lan, false) => ProbePairingClient.LanOnlyValue,
                (_, ProbeLinkMode.Wan, true) => ProbePairingClient.WanOnlyValue,
                _ => null,
            };
            if (refusal != null)
            {
                context.Response.Headers[ProbePairingClient.RefusalHeader] = refusal;
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsync(refusal == ProbePairingClient.HeldValue
                    ? $"{device.Name} was disconnected on this desktop's Probes page."
                    : $"{device.Name} is set to {(refusal == ProbePairingClient.LanOnlyValue ? "LAN" : "WAN")} only on this desktop.");
                return;
            }

            var pipeline = context.RequestServices.GetRequiredService<RadioPipeline>();
            var links = context.RequestServices.GetRequiredService<ProbeLinks>();
            WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                KeepAliveInterval = KeepAlive,
                KeepAliveTimeout = KeepAlive,
            });
            registry.Touch(device.DeviceId);
            using var link = links.Open(device.DeviceId, context.RequestAborted, onLan, onLan ? "LAN, phone dialed" : "WAN", radio);
            await pipeline.AcceptProbeAsync(socket, $"{device.Name} at {DescribePeer(context)}", link.Token, device.DeviceId);
        });
    }

    /// <summary>
    /// True when the request came straight from the LAN: no proxy in between (Cloudflare and reverse proxies add
    /// forwarding headers; cloudflared connects from this machine), from a private, link-local or loopback address.
    /// </summary>
    private static bool ArrivedOnLan(HttpContext context)
    {
        var headers = context.Request.Headers;
        if (headers.ContainsKey("CF-Connecting-IP") || headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("Forwarded"))
            return false;
        var ip = context.Connection.RemoteIpAddress;
        if (ip == null)
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip))
            return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>
    /// This desktop's LAN HTTPS address for a phone (null when the LAN endpoint is off): the one on the phone's
    /// subnet when its LAN address says which, else the first.
    /// </summary>
    private static string? DesktopLanAddress(HttpContext context, string? phoneLan) =>
        context.RequestServices.GetService<ProbeLanHttps>()?.AddressFor(phoneLan);

    private static string? BearerToken(HttpContext context)
    {
        string? header = context.Request.Headers.Authorization.FirstOrDefault();
        return header != null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
    }

    private static IResult Unpaired(HttpContext context)
    {
        context.Response.Headers[ProbePairingClient.RefusalHeader] = ProbePairingClient.UnpairedValue;
        return Results.Json(new ProbePairError("This phone isn't paired with this desktop. Pair it again."),
            ProbeJsonContext.Default.ProbePairError, statusCode: StatusCodes.Status401Unauthorized);
    }

    /// <summary>
    /// Who dialed, for display: the phone's address as a proxy reports it (Cloudflare sets CF-Connecting-IP), or the
    /// connection's own address on the LAN.
    /// </summary>
    private static string DescribePeer(HttpContext context)
    {
        string? forwarded = context.Request.Headers["CF-Connecting-IP"].FirstOrDefault()
                            ?? context.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim();
        if (!string.IsNullOrEmpty(forwarded))
            return forwarded;
        var ip = context.Connection.RemoteIpAddress;
        if (ip == null)
            return "?";
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        return ip.ToString();
    }
}

/// <summary>
/// The probe links open right now, by paired device: what the Probes page shows as connected, and what revoking a
/// phone closes. A probe with several radios (a HackRF and an RTL-SDR) runs one link per radio: they are kept apart by
/// radio, and the per-phone answers take any of them.
/// </summary>
public sealed class ProbeLinks
{
    private readonly ConcurrentDictionary<(string DeviceId, int Radio), Link> _links = new();

    public ProbeLinks(ProbeDeviceRegistry registry)
    {
        registry.DeviceRemoved += Close;
    }

    /// <summary>Raised when a link opens or closes.</summary>
    public event Action? Changed;

    private IEnumerable<Link> LinksOf(string deviceId) =>
        _links.Where(pair => pair.Key.DeviceId == deviceId).OrderBy(pair => pair.Key.Radio).Select(pair => pair.Value);

    public bool IsConnected(string deviceId) => LinksOf(deviceId).Any();

    /// <summary>How the phone's link runs now (e.g. "LAN, desktop dialed"), or null when it has none.</summary>
    public string? PathOf(string deviceId) => LinksOf(deviceId).FirstOrDefault()?.Path;

    /// <summary>True when the phone's link runs over the LAN (its first radio's, when it has several).</summary>
    public bool IsOnLan(string deviceId) => LinksOf(deviceId).FirstOrDefault()?.OnLan ?? false;

    /// <summary>True when the phone's radio <paramref name="radio"/> has a link over the LAN.</summary>
    public bool IsOnLan(string deviceId, int radio) => _links.TryGetValue((deviceId, radio), out var link) && link.OnLan;

    /// <summary>
    /// Registers a link for radio <paramref name="radio"/> of <paramref name="deviceId"/>; its token cancels when the
    /// request ends or the device is revoked. A newer link for the same radio of the same phone closes the older one.
    /// Dispose when the link ends.
    /// </summary>
    /// <param name="onLan">The link runs over the LAN (not through the public address).</param>
    /// <param name="path">How it runs, for display.</param>
    /// <param name="radio">Which of the phone's radios (0 = the first).</param>
    public Link Open(string deviceId, CancellationToken requestAborted, bool onLan, string path, int radio = 0)
    {
        var key = (deviceId, radio);
        var link = new Link(this, key, requestAborted) { OnLan = onLan, Path = path };
        Link? previous = null;
        _links.AddOrUpdate(key, link, (_, old) =>
        {
            previous = old;
            return link;
        });
        previous?.Cancel();
        Changed?.Invoke();
        return link;
    }

    /// <summary>Closes every link of <paramref name="deviceId"/> now (revoked, or disconnected on the Probes page).</summary>
    public void Close(string deviceId)
    {
        foreach (var link in LinksOf(deviceId).ToList())
            link.Cancel();
    }

    public sealed class Link : IDisposable
    {
        private readonly ProbeLinks _owner;
        private readonly (string DeviceId, int Radio) _key;
        private readonly CancellationTokenSource _cts;

        internal Link(ProbeLinks owner, (string DeviceId, int Radio) key, CancellationToken requestAborted)
        {
            _owner = owner;
            _key = key;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        }

        public CancellationToken Token => _cts.Token;

        public bool OnLan { get; init; }

        public string Path { get; init; } = "";

        internal void Cancel()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (((ICollection<KeyValuePair<(string, int), Link>>)_owner._links).Remove(new KeyValuePair<(string, int), Link>(_key, this)))
                _owner.Changed?.Invoke();
            _cts.Dispose();
        }
    }
}
