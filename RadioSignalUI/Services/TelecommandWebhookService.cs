using System.Security.Cryptography;
using System.Text;
using RadioSignal;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

/// <summary>
/// Fires Telecommand Studio buttons from HTTP webhooks, without a browser open. Buttons are read from the saved
/// remote files, so a webhook uses what was last saved, not unsaved edits in an open studio.
/// <list type="bullet">
/// <item>Click and Click &amp; Hold buttons run their action sequence once (hold has no "release" over HTTP).</item>
/// <item>Click &amp; Toggle buttons need an explicit <c>start</c> or <c>stop</c>; starting a running stream or
/// stopping a stopped one is a harmless no-op, so automations can repeat a command safely.</item>
/// </list>
/// Like the studio, one webhook transmission runs at a time: a new stream replaces a running one, and a one-shot
/// while something is transmitting is refused as busy.
/// </summary>
public sealed class TelecommandWebhookService : IDisposable
{
    public const string RoutePrefix = "/api/telecommand/webhook";

    /// <summary>The engine that runs sequences; its own active remote and UI state are unused.</summary>
    private readonly TelecommandStudioService _engine;
    private readonly object _lock = new();

    private CancellationTokenSource? _streamCts;
    private string? _streamButtonKey;
    private bool _oneShotRunning;

    /// <summary>Raised for each webhook transmission log entry, so open studios can show it in their TX log.</summary>
    public event Action<TxLogEntry>? OnLog;

    public TelecommandWebhookService(RadioPipeline radio)
    {
        _engine = new TelecommandStudioService(radio);
        _engine.OnLogsChanged += ForwardLatestLog;
    }

    public static string NewToken() => Guid.NewGuid().ToString("N");

    /// <summary>A readable URL segment for a remote or button name: letters and digits, runs of anything else become '-'.</summary>
    public static string Slugify(string? name)
    {
        var sb = new StringBuilder();
        bool pendingDash = false;
        foreach (char c in name ?? string.Empty)
        {
            if (char.IsLetterOrDigit(c))
            {
                if (pendingDash && sb.Length > 0) sb.Append('-');
                sb.Append(c);
                pendingDash = false;
            }
            else
            {
                pendingDash = true;
            }
        }
        return sb.Length > 0 ? sb.ToString() : "button";
    }

    /// <summary>The webhook URL for a button. <paramref name="command"/> is "start"/"stop" for toggle buttons.</summary>
    public static string BuildUrl(string baseUri, string remoteName, VirtualRemoteButton button, string? command = null)
    {
        string url = $"{baseUri.TrimEnd('/')}{RoutePrefix}/{Slugify(remoteName)}/{Slugify(button.Label)}";
        if (!string.IsNullOrEmpty(command)) url += "/" + command;
        return $"{url}?token={button.WebhookToken}";
    }

    public sealed record WebhookResult(int StatusCode, string Status, string Message, string? Remote = null, string? Button = null);

    public WebhookResult Handle(string remoteSlug, string? token, string? command)
    {
        if (string.IsNullOrWhiteSpace(token))
            return new(StatusCodes.Status401Unauthorized, "unauthorized", "A token is required (?token= or the X-Webhook-Token header).");

        var match = FindButton(remoteSlug, token.Trim());
        if (match == null)
            return new(StatusCodes.Status404NotFound, "not-found", "No saved remote has an enabled webhook with this token.");

        var (remote, button) = match.Value;
        string key = $"{remote.Id}:{button.Id}";
        string cmd = (command ?? string.Empty).Trim().ToLowerInvariant();

        if (button.Mode == TelecommandButtonMode.ClickAndToggle)
        {
            return cmd switch
            {
                "start" or "on" => StartStream(remote, button, key),
                "stop" or "off" => StopStream(remote, button, key),
                _ => new(StatusCodes.Status400BadRequest, "command-required",
                    "This is a toggle button: call .../start or .../stop.", remote.Name, button.Label)
            };
        }

        if (cmd is "stop" or "off")
            return new(StatusCodes.Status200OK, "ignored", "Only toggle buttons can be stopped.", remote.Name, button.Label);

        return RunOnce(remote, button);
    }

    private WebhookResult RunOnce(VirtualRemote remote, VirtualRemoteButton button)
    {
        lock (_lock)
        {
            if (_oneShotRunning || _streamCts != null)
                return new(StatusCodes.Status409Conflict, "busy", "Another webhook transmission is in progress.", remote.Name, button.Label);
            _oneShotRunning = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.ExecuteButtonSequenceAsync(remote, button);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TelecommandWebhook] {button.Label}: {ex.Message}");
            }
            finally
            {
                lock (_lock) _oneShotRunning = false;
            }
        });

        return new(StatusCodes.Status202Accepted, "triggered", "Action sequence started.", remote.Name, button.Label);
    }

    private WebhookResult StartStream(VirtualRemote remote, VirtualRemoteButton button, string key)
    {
        CancellationTokenSource cts;
        lock (_lock)
        {
            if (_streamButtonKey == key && _streamCts != null)
                return new(StatusCodes.Status200OK, "already-running", "The button is already streaming.", remote.Name, button.Label);
            if (_oneShotRunning)
                return new(StatusCodes.Status409Conflict, "busy", "Another webhook transmission is in progress.", remote.Name, button.Label);

            // Like the studio, toggling on another button replaces the running stream
            try { _streamCts?.Cancel(); } catch { }

            cts = new CancellationTokenSource();
            _streamCts = cts;
            _streamButtonKey = key;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.ExecuteButtonSequenceAsync(remote, button, ct: cts.Token, loopUntilCancelled: true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"[TelecommandWebhook] {button.Label} stream: {ex.Message}");
            }
            finally
            {
                lock (_lock)
                {
                    if (_streamCts == cts)
                    {
                        _streamCts = null;
                        _streamButtonKey = null;
                    }
                }
                cts.Dispose();
            }
        });

        return new(StatusCodes.Status202Accepted, "started", "Streaming started.", remote.Name, button.Label);
    }

    private WebhookResult StopStream(VirtualRemote remote, VirtualRemoteButton button, string key)
    {
        lock (_lock)
        {
            if (_streamButtonKey != key || _streamCts == null)
                return new(StatusCodes.Status200OK, "already-stopped", "The button is not streaming.", remote.Name, button.Label);
            try { _streamCts.Cancel(); } catch { }
            // Stopped as far as callers are concerned, even while the radio finishes the current burst
            _streamCts = null;
            _streamButtonKey = null;
        }
        return new(StatusCodes.Status200OK, "stopped", "Streaming stopped.", remote.Name, button.Label);
    }

    /// <summary>
    /// Finds the enabled button whose token matches, across all saved remotes. The token alone identifies the button,
    /// so renaming it doesn't break an automation; the remote name only breaks a tie when a remote was saved under
    /// another name with the same tokens.
    /// </summary>
    private (VirtualRemote Remote, VirtualRemoteButton Button)? FindButton(string remoteSlug, string token)
    {
        byte[] tokenBytes = Encoding.UTF8.GetBytes(token);
        var matches = new List<(VirtualRemote, VirtualRemoteButton)>();

        foreach (var info in RemoteFileManager.ListSavedRemotes())
        {
            var remote = RemoteFileManager.LoadRemote(info.FilePath);
            if (remote == null) continue;

            foreach (var button in _engine.GetAllButtons(remote))
            {
                if (!button.WebhookEnabled || string.IsNullOrEmpty(button.WebhookToken)) continue;
                if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(button.WebhookToken), tokenBytes))
                    matches.Add((remote, button));
            }
        }

        if (matches.Count == 0) return null;

        int named = matches.FindIndex(m => string.Equals(Slugify(m.Item1.Name), remoteSlug, StringComparison.OrdinalIgnoreCase));
        var (r, b) = matches[named >= 0 ? named : 0];

        // Loads the capture timings (they aren't stored in the remote file)
        _engine.ValidateRemoteCaptureFiles(r);
        return (r, b);
    }

    private void ForwardLatestLog()
    {
        if (_engine.TxLogs.Count == 0) return;
        var entry = _engine.TxLogs[0];
        entry.ButtonName = $"{entry.ButtonName} (webhook)";
        OnLog?.Invoke(entry);
    }

    public void Dispose()
    {
        _engine.OnLogsChanged -= ForwardLatestLog;
        lock (_lock)
        {
            try { _streamCts?.Cancel(); } catch { }
        }
    }
}

public static class TelecommandWebhookEndpoint
{
    /// <summary>
    /// <c>GET|POST /api/telecommand/webhook/{remote}/{button}[/start|/stop]?token=...</c>. The token may also be sent
    /// in the <c>X-Webhook-Token</c> header.
    /// </summary>
    public static void MapTelecommandWebhooks(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapMethods(TelecommandWebhookService.RoutePrefix + "/{remote}/{button}/{command?}", new[] { "GET", "POST" },
            (HttpContext context, string remote, string button, string? command, string? token, TelecommandWebhookService webhooks) =>
            {
                if (string.IsNullOrWhiteSpace(token))
                    token = context.Request.Headers["X-Webhook-Token"].FirstOrDefault();

                var result = webhooks.Handle(remote, token, command);
                return Results.Json(new
                {
                    status = result.Status,
                    message = result.Message,
                    remote = result.Remote,
                    button = result.Button
                }, statusCode: result.StatusCode);
            })
            .DisableAntiforgery();
    }
}
