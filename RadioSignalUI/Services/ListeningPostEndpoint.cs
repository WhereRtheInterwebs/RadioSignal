using System.Buffers.Binary;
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

        // How far a recording has got: its size, where its audio starts, and whether it is still being recorded.
        // The player polls this to follow a recording that is still growing.
        endpoints.MapGet(LibraryPath + "/{name}/status", (string name, ListeningPostService service, ListeningPostHub hub) =>
        {
            string? path = AudioLibrary.ResolveAudioPath(service.AudioLibraryDirectory, name);
            var sidecar = path == null ? null : AudioLibrary.ReadSidecar(service.AudioLibraryDirectory, name);
            if (path == null || sidecar == null)
                return Results.NotFound();
            return Results.Json(new
            {
                size = new FileInfo(path).Length,
                tagBytes = sidecar.TagBytes,
                live = hub.ActiveRecordingSeconds(name) != null,
            });
        });

        // The waveform: the peaks file (built from the MP3 the first time for a recording made before there were
        // peaks), served in byte ranges so a growing one can be fetched a piece at a time
        endpoints.MapGet(LibraryPath + "/{name}/peaks", async (string name, ListeningPostService service, ListeningPostHub hub) =>
        {
            string? path = AudioLibrary.ResolveAudioPath(service.AudioLibraryDirectory, name);
            var sidecar = path == null ? null : AudioLibrary.ReadSidecar(service.AudioLibraryDirectory, name);
            if (path == null || sidecar == null)
                return Results.NotFound();
            string? peaks = hub.ActiveRecordingSeconds(name) != null
                ? RecordingPeaks.PathFor(path) is var live && File.Exists(live) ? live : null
                : await AudioLibraryAnalysis.EnsurePeaksAsync(path, sidecar);
            return peaks == null
                ? Results.NotFound()
                : Results.File(peaks, "application/octet-stream", enableRangeProcessing: true);
        });

        // The RDS groups received while it recorded: ?format=text for one a line, otherwise the raw .rds file
        endpoints.MapGet(LibraryPath + "/{name}/rds", (string name, string? format, ListeningPostService service) =>
        {
            string? path = AudioLibrary.ResolveAudioPath(service.AudioLibraryDirectory, name);
            string? rds = path == null ? null : RecordingRds.PathFor(path);
            if (rds == null || !File.Exists(rds))
                return Results.NotFound();
            string baseName = Path.GetFileNameWithoutExtension(name);
            if (format == "text")
            {
                // With the system time each group was received, worked out from the event log's clock stamps
                var sidecar = AudioLibrary.ReadSidecar(service.AudioLibraryDirectory, name);
                var clock = sidecar == null ? null : AudioLibrary.UtcClock(AudioLibrary.ReadEvents(service.AudioLibraryDirectory, sidecar), sidecar);
                var text = string.Join("\n", RecordingRds.Lines(rds, clock)) + "\n";
                return Results.File(System.Text.Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8", baseName + ".rds.txt");
            }
            return Results.File(rds, "application/octet-stream", baseName + ".rds", enableRangeProcessing: true);
        });

        // A spectrogram tile for the player: ?start=seconds&columns=n&cps=columns-a-second
        endpoints.MapGet(LibraryPath + "/{name}/spectrogram", (string name, double start, int columns, double cps,
            ListeningPostService service, HttpContext context) =>
        {
            string? path = AudioLibrary.ResolveAudioPath(service.AudioLibraryDirectory, name);
            var sidecar = path == null ? null : AudioLibrary.ReadSidecar(service.AudioLibraryDirectory, name);
            if (path == null || sidecar == null || Mp3Layout.For(sidecar) is not { } layout || cps <= 0 || cps > 200)
                return Results.NotFound();
            try
            {
                var bytes = AudioLibraryAnalysis.Spectrogram(path, layout, Math.Max(0, start), columns, cps, context.RequestAborted);
                return Results.Bytes(bytes, "application/octet-stream");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Problem($"Could not decode: {ex.Message}");
            }
        });

        // A stretch of a recording (or all of it) decoded to a 16-bit stereo WAV: ?start=seconds&end=seconds
        endpoints.MapGet(LibraryPath + "/{name}/wav", async (string name, double? start, double? end,
            ListeningPostService service, HttpContext context) =>
        {
            string? path = AudioLibrary.ResolveAudioPath(service.AudioLibraryDirectory, name);
            var sidecar = path == null ? null : AudioLibrary.ReadSidecar(service.AudioLibraryDirectory, name);
            if (path == null || sidecar == null || Mp3Layout.For(sidecar) is not { } layout)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            long frames = layout.FramesIn(new FileInfo(path).Length);
            long f0 = Math.Clamp(layout.FrameAt(start ?? 0), 0, frames);
            long f1 = Math.Clamp(end is double e ? (long)Math.Ceiling(e / layout.FrameSeconds - 1e-9) : frames, f0, frames);
            long samples = (f1 - f0) * layout.SamplesPerFrame;
            long dataBytes = samples * 4;

            string fileName = Path.GetFileNameWithoutExtension(name) +
                (start != null || end != null ? $"_{(int)(f0 * layout.FrameSeconds)}s-{(int)(f1 * layout.FrameSeconds)}s" : "") + ".wav";
            context.Response.ContentType = "audio/wav";
            context.Response.ContentLength = 44 + dataBytes;
            context.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
            var body = context.Response.Body;
            await body.WriteAsync(AudioLibraryAnalysis.WavHeader(layout.SampleRateHz, 2, dataBytes), context.RequestAborted);

            // Exactly as many samples as promised: the decoder's own start-up delay is made up with silence at the end
            var buffer = new byte[1152 * 4 * 8];
            int fill = 0;
            long written = 0;
            foreach (var block in Mp3Decoding.Blocks(path, layout, f0, f1, context.RequestAborted))
            {
                for (int i = 0; i < block.Count && written < samples; i++, written++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(fill), (short)Math.Clamp(block.Left[i] * 32767f, -32768f, 32767f));
                    BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(fill + 2), (short)Math.Clamp(block.Right[i] * 32767f, -32768f, 32767f));
                    fill += 4;
                    if (fill == buffer.Length)
                    {
                        await body.WriteAsync(buffer.AsMemory(0, fill), context.RequestAborted);
                        fill = 0;
                    }
                }
            }
            Array.Clear(buffer, fill, buffer.Length - fill);
            while (written < samples)
            {
                int n = (int)Math.Min((buffer.Length - fill) / 4, samples - written);
                fill += n * 4;
                written += n;
                await body.WriteAsync(buffer.AsMemory(0, fill), context.RequestAborted);
                fill = 0;
                Array.Clear(buffer);
            }
            if (fill > 0)
                await body.WriteAsync(buffer.AsMemory(0, fill), context.RequestAborted);
        });

        endpoints.Map(AudioPath, async (HttpContext context, ListeningPostHub hub) =>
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
            // One connection plays every band open on the page
            var client = hub.AddAudioClient();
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
                hub.RemoveAudioClient(client);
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
