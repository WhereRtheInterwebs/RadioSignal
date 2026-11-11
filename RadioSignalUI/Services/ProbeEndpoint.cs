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
                var (token, device) = registry.Pair(request.Code, request.DeviceId, request.DeviceName);
                Console.WriteLine($"[Probe] Paired {device.Name} ({DescribePeer(context)})");
                // The LAN certificate's key: a phone pairing through Cloudflare can then also reach the desktop directly
                string? keyPin = context.RequestServices.GetService<ProbeLanHttps>()?.KeyPin;
                return Results.Json(new ProbePairResponse(token, registry.ServerId, registry.ServerName, keyPin), ProbeJsonContext.Default.ProbePairResponse);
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

            var pipeline = context.RequestServices.GetRequiredService<RadioPipeline>();
            var links = context.RequestServices.GetRequiredService<ProbeLinks>();
            WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                KeepAliveInterval = KeepAlive,
                KeepAliveTimeout = KeepAlive,
            });
            registry.Touch(device.DeviceId);
            using var link = links.Open(device.DeviceId, context.RequestAborted);
            await pipeline.AcceptProbeAsync(socket, $"{device.Name} at {DescribePeer(context)}", link.Token);
        });
    }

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
/// phone closes.
/// </summary>
public sealed class ProbeLinks
{
    private readonly ConcurrentDictionary<string, Link> _links = new();

    public ProbeLinks(ProbeDeviceRegistry registry)
    {
        registry.DeviceRemoved += Close;
    }

    /// <summary>Raised when a link opens or closes.</summary>
    public event Action? Changed;

    public bool IsConnected(string deviceId) => _links.ContainsKey(deviceId);

    /// <summary>
    /// Registers a link for <paramref name="deviceId"/>; its token cancels when the request ends or the device is
    /// revoked. A newer link from the same phone closes the older one. Dispose when the link ends.
    /// </summary>
    public Link Open(string deviceId, CancellationToken requestAborted)
    {
        var link = new Link(this, deviceId, requestAborted);
        Link? previous = null;
        _links.AddOrUpdate(deviceId, link, (_, old) =>
        {
            previous = old;
            return link;
        });
        previous?.Cancel();
        Changed?.Invoke();
        return link;
    }

    private void Close(string deviceId)
    {
        if (_links.TryGetValue(deviceId, out var link))
            link.Cancel();
    }

    public sealed class Link : IDisposable
    {
        private readonly ProbeLinks _owner;
        private readonly string _deviceId;
        private readonly CancellationTokenSource _cts;

        internal Link(ProbeLinks owner, string deviceId, CancellationToken requestAborted)
        {
            _owner = owner;
            _deviceId = deviceId;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        }

        public CancellationToken Token => _cts.Token;

        internal void Cancel()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (((ICollection<KeyValuePair<string, Link>>)_owner._links).Remove(new KeyValuePair<string, Link>(_deviceId, this)))
                _owner.Changed?.Invoke();
            _cts.Dispose();
        }
    }
}
