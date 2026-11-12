using System.Net.WebSockets;
using System.Text;

namespace RadioSignalUI.Services;

/// <summary>
/// <c>/listening-post/audio</c>: the WebSocket a Listening Post page plays its stations from. The browser sends
/// text commands (<c>listen 97900</c>, <c>mute 97900</c>; frequencies in kHz) and receives binary frames: a
/// little-endian int32 station frequency in kHz followed by 16-bit stereo PCM (left, right) at 48 kHz. Which stations are heard is
/// per connection, so two browsers can listen to different stations.
/// </summary>
public static class ListeningPostEndpoint
{
    public const string AudioPath = "/listening-post/audio";
    public const string LibraryPath = "/listening-post/library";

    /// <summary>Maps the audio socket. Call after <c>UseWebSockets</c>; needs <see cref="ListeningPostService"/> registered.</summary>
    public static void MapListeningPostAudio(this IEndpointRouteBuilder endpoints)
    {
        // A recording from the Audio Library, by its bare file name: played in the page (with seeking, so byte
        // ranges are served) or, with ?download=true, saved
        endpoints.MapGet(LibraryPath + "/{name}", (string name, bool? download, ListeningPostService service) =>
        {
            string? path = AudioLibrary.ResolveAudioPath(service.AudioLibraryDirectory, name);
            return path == null
                ? Results.NotFound()
                : Results.File(path, "audio/mpeg", fileDownloadName: download == true ? name : null, enableRangeProcessing: true);
        });

        endpoints.Map(AudioPath, async (HttpContext context, ListeningPostService service) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("The Listening Post audio endpoint takes WebSocket connections from its page.");
                return;
            }
            // Browsers send cookies and need no permission to open a socket to another site, so only this app's
            // own pages may connect
            string? origin = context.Request.Headers.Origin.FirstOrDefault();
            if (origin != null && (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri) ||
                !string.Equals(originUri.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var client = service.AddAudioClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            try
            {
                var sender = SendFramesAsync(socket, client, cts.Token);
                await ReceiveCommandsAsync(socket, client, cts.Token);
                cts.Cancel();
                try { await sender; } catch { }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                // The browser went away
            }
            finally
            {
                service.RemoveAudioClient(client);
            }
        });
    }

    private static async Task SendFramesAsync(WebSocket socket, ListeningPostService.AudioClient client, CancellationToken token)
    {
        await foreach (var frame in client.Reader.ReadAllAsync(token))
        {
            if (socket.State != WebSocketState.Open)
                break;
            await socket.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, token);
        }
    }

    private static async Task ReceiveCommandsAsync(WebSocket socket, ListeningPostService.AudioClient client, CancellationToken token)
    {
        var buffer = new byte[256];
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token); } catch { }
                return;
            }
            if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage)
                continue;

            string[] parts = Encoding.UTF8.GetString(buffer, 0, result.Count).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !int.TryParse(parts[1], out int khz))
                continue;
            if (parts[0] == "listen")
                client.Listen(khz);
            else if (parts[0] == "mute")
                client.Mute(khz);
        }
    }
}
