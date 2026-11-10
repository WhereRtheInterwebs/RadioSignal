using System.Net.WebSockets;
using RadioSignal;
using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>
/// The WebSocket endpoint phones dial to become this desktop's probe (<see cref="ProbeUplink"/> in the phone app).
/// It lives on the same address as the UI, so whatever publishes the UI (Cloudflare Tunnel, a reverse proxy, the
/// LAN) carries the probe link too.
/// </summary>
public static class ProbeEndpoint
{
    /// <summary>
    /// Ping interval and pong wait. A dead link (the phone lost Wi-Fi or switched networks) is found within ~30 s,
    /// and a probe that isn't streaming still has traffic, so idle proxies don't close it.
    /// </summary>
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    /// <summary>Maps <see cref="ProbeProtocol.StreamPath"/>. Call after <c>UseWebSockets</c>.</summary>
    public static IEndpointConventionBuilder MapProbeEndpoint(this IEndpointRouteBuilder endpoints) =>
        endpoints.Map(ProbeProtocol.StreamPath, async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("The RadioSignal probe endpoint takes WebSocket connections from the probe app.");
                return;
            }

            var pipeline = context.RequestServices.GetRequiredService<RadioPipeline>();
            WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                KeepAliveInterval = KeepAlive,
                KeepAliveTimeout = KeepAlive,
            });
            await pipeline.AcceptProbeAsync(socket, DescribePeer(context), context.RequestAborted);
        });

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
        return $"{ip}:{context.Connection.RemotePort}";
    }
}
