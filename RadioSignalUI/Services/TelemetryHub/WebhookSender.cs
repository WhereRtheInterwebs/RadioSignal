using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>How one webhook call went.</summary>
public sealed record WebhookCall(string WebhookId, DateTime Utc, bool Ok, string Result, int Attempts, bool IsTest);

/// <summary>
/// Calls webhooks, each on a queue of its own: they never hold up the receiver or one another, and one webhook's calls
/// stay in order.
/// </summary>
public sealed class WebhookSender : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>A call that waited longer is dropped, so an outage doesn't end in a flood of old button presses.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan[] Pauses = { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(40) };
    private const int MaxQueued = 200;
    private const int Remembered = 20;

    private static readonly string[] Methods = { "GET", "POST", "PUT", "PATCH", "DELETE" };

    private readonly object _gate = new();
    private readonly HttpClient _http;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _pause;
    private readonly Dictionary<string, (Task Tail, int Count)> _queues = new();
    private readonly Dictionary<string, List<WebhookCall>> _calls = new();
    private readonly CancellationTokenSource _stop = new();

    public WebhookSender(HttpMessageHandler? handler = null, Func<DateTime>? utcNow = null, Func<TimeSpan, CancellationToken, Task>? pause = null)
    {
        // No redirects: they could take the headers' secrets to another host
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout,
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RadioSignal", null));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _pause = pause ?? Task.Delay;
    }

    /// <summary>A call finished, well or not.</summary>
    public event Action? Changed;

    /// <summary>What is wrong with a webhook for a device with these fields, or null.</summary>
    public static string? Validate(Webhook hook, IReadOnlyCollection<string> fieldNames)
    {
        if (string.IsNullOrWhiteSpace(hook.Url))
            return "Enter the URL to call.";
        // A placeholder in the host would let a radio packet choose who gets the call
        string head = hook.Url.Split('/', 4) is { Length: >= 3 } parts ? string.Join('/', parts.Take(3)).Split('?', '#')[0] : hook.Url;
        if (!Uri.TryCreate(hook.Url.Replace("{{", "").Replace("}}", ""), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return "The URL must start with http:// or https://.";
        if (head.Contains("{{"))
            return "The host name can't contain a placeholder.";
        if (!Methods.Contains(hook.Method))
            return $"Unknown method {hook.Method}.";
        foreach (string template in new[] { hook.Url, hook.Body }.Concat(hook.Headers.Values))
        {
            if (PacketTemplate.UnknownPlaceholder(template, fieldNames) is { } unknown)
                return $"{unknown} is not a field of this device.";
        }
        foreach (var (name, value) in hook.Headers)
        {
            if (name.Length == 0 || name.Any(c => c <= ' ' || c >= 127 || "()<>@,;:\\\"/[]?={}".Contains(c)) || value.AsSpan().IndexOfAny('\r', '\n') >= 0)
                return $"The header \"{name}\" is not valid.";
        }
        bool needsField = hook.Trigger is WebhookTrigger.FieldChanged or WebhookTrigger.FieldEquals or WebhookTrigger.CrossesAbove or WebhookTrigger.CrossesBelow;
        if (needsField && !fieldNames.Contains(hook.Field, StringComparer.OrdinalIgnoreCase))
            return "Choose the field to look at.";
        if (hook.MinIntervalSeconds < 0 || hook.Margin < 0)
            return "The margin and the time between calls can't be negative.";
        if (LooksLikeJson(hook) && hook.Body.Trim().Length > 0)
        {
            try
            {
                // With numbers in place of the placeholders, wherever they stand
                using var _ = System.Text.Json.JsonDocument.Parse(System.Text.RegularExpressions.Regex.Replace(hook.Body, @"\{\{[^{}]+\}\}", "0"));
            }
            catch (System.Text.Json.JsonException)
            {
                return "The body is not valid JSON. Text values need quotes: \"{{device}}\".";
            }
        }
        return null;
    }

    private static bool LooksLikeJson(Webhook hook)
    {
        string? type = hook.Headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
        return type != null ? type.Contains("json", StringComparison.OrdinalIgnoreCase) : hook.Body.TrimStart() is ['{' or '[', ..] body && !body.StartsWith("{{");
    }

    /// <summary>Its last calls, newest first.</summary>
    public IReadOnlyList<WebhookCall> CallsOf(string webhookId)
    {
        lock (_gate)
            return _calls.TryGetValue(webhookId, out var calls) ? calls.ToArray() : Array.Empty<WebhookCall>();
    }

    /// <summary>Queues a call. Returns when it is done, for tests and the Test button; events don't wait for it.</summary>
    public Task Send(Webhook hook, DeviceEvent e, bool isTest = false)
    {
        var queuedAt = _utcNow();
        lock (_gate)
        {
            var (tail, count) = _queues.GetValueOrDefault(hook.Id, (Task.CompletedTask, 0));
            if (count >= MaxQueued)
            {
                Note(new WebhookCall(hook.Id, queuedAt, false, "Dropped: too many calls are waiting", 0, isTest));
                return Task.CompletedTask;
            }
            var next = tail.ContinueWith(_ => RunAsync(hook, e, queuedAt, isTest), TaskScheduler.Default).Unwrap();
            _queues[hook.Id] = (next, count + 1);
            return next;
        }
    }

    private async Task RunAsync(Webhook hook, DeviceEvent e, DateTime queuedAt, bool isTest)
    {
        string result = "";
        bool ok = false;
        int attempt = 0;
        try
        {
            while (true)
            {
                if (_utcNow() - queuedAt > MaxAge)
                {
                    result = attempt == 0 ? "Dropped: it waited more than 5 minutes" : $"Gave up after 5 minutes: {result}";
                    break;
                }
                attempt++;
                bool again;
                (ok, again, result) = await CallAsync(hook, e).ConfigureAwait(false);
                if (ok || !again || isTest || attempt > Pauses.Length)
                    break;
                await _pause(Pauses[attempt - 1], _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            result = "Dropped: RadioSignal is closing";
        }
        lock (_gate)
        {
            var (tail, count) = _queues[hook.Id];
            _queues[hook.Id] = (tail, count - 1);
        }
        Note(new WebhookCall(hook.Id, _utcNow(), ok, result, attempt, isTest));
        if (!ok)
            Console.WriteLine($"[TelemetryHub] Webhook \"{hook.Name}\" of {e.Device.Name} failed: {result}");
    }

    private async Task<(bool Ok, bool Again, string Result)> CallAsync(Webhook hook, DeviceEvent e)
    {
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(hook.Method), PacketTemplate.Fill(hook.Url, e, TemplateContext.Url));
            bool json = LooksLikeJson(hook);
            if (hook.Body.Length > 0 && hook.Method != "GET")
            {
                request.Content = new StringContent(PacketTemplate.Fill(hook.Body, e, json ? TemplateContext.Json : TemplateContext.Text), Encoding.UTF8);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(json ? "application/json" : "text/plain") { CharSet = "utf-8" };
            }
            foreach (var (name, value) in hook.Headers)
            {
                string filled = PacketTemplate.Fill(value, e, TemplateContext.Header);
                if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    if (request.Content != null)
                    {
                        request.Content.Headers.Remove(name);
                        request.Content.Headers.TryAddWithoutValidation(name, filled);
                    }
                }
                else
                {
                    request.Headers.TryAddWithoutValidation(name, filled);
                }
            }
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _stop.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            bool redirect = status is >= 300 and < 400;
            return (status is >= 200 and < 300, response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500,
                redirect ? $"{status}: redirects are not followed" : $"{status} {response.ReasonPhrase}".TrimEnd());
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            return (false, true, "No answer within 10 s");
        }
        catch (HttpRequestException ex)
        {
            return (false, true, ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "The host name was not found",
                HttpRequestError.ConnectionError => "Could not connect",
                HttpRequestError.SecureConnectionError => "The secure connection failed (certificate?)",
                _ => "The connection failed",
            });
        }
        catch (Exception ex) when (ex is UriFormatException or InvalidOperationException or FormatException)
        {
            return (false, false, "The URL or a header is not valid");
        }
    }

    private void Note(WebhookCall call)
    {
        lock (_gate)
        {
            if (!_calls.TryGetValue(call.WebhookId, out var calls))
                _calls[call.WebhookId] = calls = new();
            calls.Insert(0, call);
            if (calls.Count > Remembered)
                calls.RemoveAt(calls.Count - 1);
        }
        try { Changed?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _http.Dispose();
    }
}
