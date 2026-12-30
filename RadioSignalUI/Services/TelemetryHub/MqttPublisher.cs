using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Protocol;
using RadioSignal.Protocols;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>A connection to a broker. Behind an interface so the publisher can be tested without one.</summary>
public interface IMqttLink : IAsyncDisposable
{
    bool IsConnected { get; }

    /// <summary>Connects, leaving <paramref name="willTopic"/> set to "offline" by the broker if the link is lost.</summary>
    Task ConnectAsync(MqttSettings settings, string willTopic, CancellationToken cancel);

    Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancel);

    Task DisconnectAsync();
}

internal sealed class MqttNetLink : IMqttLink
{
    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();

    public bool IsConnected => _client.IsConnected;

    public async Task ConnectAsync(MqttSettings settings, string willTopic, CancellationToken cancel)
    {
        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(settings.Host, settings.Port)
            .WithClientId($"radiosignal-telemetry-hub-{Guid.NewGuid():N}"[..36])
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithWillTopic(willTopic)
            .WithWillPayload("offline")
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        if (settings.User.Length > 0)
            options.WithCredentials(settings.User, settings.Password);
        if (settings.Tls)
            options.WithTlsOptions(o => o.UseTls());
        var result = await _client.ConnectAsync(options.Build(), cancel).ConfigureAwait(false);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
            throw new InvalidOperationException(result.ResultCode is MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized
                ? "the broker refused the user or password" : $"the broker refused: {result.ResultCode}");
    }

    public Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancel) => _client.PublishAsync(
        new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build(), cancel);

    public async Task DisconnectAsync()
    {
        try { await _client.DisconnectAsync().ConfigureAwait(false); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _client.Dispose();
    }
}

/// <summary>
/// Keeps one broker up to date: each published device's readings, whether it is available, and what Home Assistant needs
/// to show it by itself. One loop does all the talking, so it never holds up the receiver. A sensor's latest reading is
/// sent again after reconnecting; button presses from meanwhile are dropped.
/// </summary>
public sealed class MqttPublisher : IAsyncDisposable
{
    public const string Root = "radiosignal/telemetry-hub";
    public const string StatusTopic = Root + "/status";

    /// <summary>Where it published when it was called Packet Watch. Its topics are cleared like those of removed devices.</summary>
    private const string OldRoot = "radiosignal/packet-watch";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly TimeSpan MaxPressAge = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly Func<IMqttLink> _makeLink;
    private readonly Func<IReadOnlyList<string>> _knownTopics;
    private readonly Action<IReadOnlyList<string>> _saveTopics;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private MqttSettings _settings = new();
    private IReadOnlyList<WatchDevice> _devices = Array.Empty<WatchDevice>();
    private bool _running;
    private readonly HashSet<string> _overdue = new();
    private readonly Dictionary<string, DeviceEvent> _latest = new();
    private readonly Queue<DeviceEvent> _presses = new();
    private readonly HashSet<string> _unsent = new();

    /// <param name="knownTopics">Retained topics this app has put on the broker, over all its runs.</param>
    public MqttPublisher(Func<IReadOnlyList<string>> knownTopics, Action<IReadOnlyList<string>> saveTopics, Func<IMqttLink>? makeLink = null, Func<DateTime>? utcNow = null)
    {
        _knownTopics = knownTopics;
        _saveTopics = saveTopics;
        _makeLink = makeLink ?? (() => new MqttNetLink());
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>In words, for the page.</summary>
    public string Status { get; private set; } = "Off";

    public bool IsConnected { get; private set; }

    public event Action? Changed;

    /// <summary>What to publish and where. <paramref name="running"/> is false while Telemetry Hub is stopped.</summary>
    public void Configure(MqttSettings settings, IReadOnlyList<WatchDevice> devices, bool running)
    {
        lock (_gate)
            (_settings, _devices, _running) = (settings, devices, running);
        Wake();
    }

    /// <summary>A sensor's last logged reading, so the broker has it after a restart. Never a button press.</summary>
    public void Prime(DeviceEvent last)
    {
        if (last.Device.Kind != WatchDeviceKind.Sensor)
            return;
        lock (_gate)
        {
            if (_latest.TryAdd(last.Device.Id, last))
                _unsent.Add(last.Device.Id);
        }
        Wake();
    }

    public void Publish(DeviceEvent e)
    {
        lock (_gate)
        {
            if (e.Device.Kind == WatchDeviceKind.Sensor)
            {
                _latest[e.Device.Id] = e;
                _unsent.Add(e.Device.Id);
            }
            else if (IsConnected)
            {
                _presses.Enqueue(e);
            }
        }
        Wake();
    }

    public void SetOverdue(string deviceId, bool overdue)
    {
        lock (_gate)
        {
            if (!(overdue ? _overdue.Add(deviceId) : _overdue.Remove(deviceId)))
                return;
        }
        Wake();
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void SetStatus(string status, bool connected)
    {
        if (Status == status && IsConnected == connected)
            return;
        (Status, IsConnected) = (status, connected);
        try { Changed?.Invoke(); } catch { }
    }

    private async Task LoopAsync()
    {
        IMqttLink? link = null;
        MqttSettings? connectedAs = null;
        var sent = new Dictionary<string, string>(); // retained topic → payload, as the broker has them on this connection
        int failures = 0;
        while (!_stop.IsCancellationRequested)
        {
            TimeSpan wait = TimeSpan.FromSeconds(5);
            try
            {
                MqttSettings settings;
                lock (_gate)
                    settings = _settings;
                bool wanted = settings is { Enabled: true, Host.Length: > 0 };

                if (link != null && (!wanted || !SameBroker(settings, connectedAs!)))
                {
                    if (link.IsConnected)
                    {
                        // Leaving this broker for good: take our topics with us
                        await ClearAsync(link, sent.Keys.Concat(_knownTopics()).ToHashSet()).ConfigureAwait(false);
                        _saveTopics(Array.Empty<string>());
                        await link.PublishAsync(StatusTopic, "offline", retain: true, _stop.Token).ConfigureAwait(false);
                    }
                    await link.DisposeAsync().ConfigureAwait(false);
                    link = null;
                    sent.Clear();
                }
                if (link is { IsConnected: false })
                {
                    await link.DisposeAsync().ConfigureAwait(false);
                    link = null;
                    sent.Clear();
                    SetStatus("The connection was lost", false);
                }

                if (!wanted)
                {
                    lock (_gate) _presses.Clear();
                    SetStatus(settings.Enabled ? "Enter the broker's address" : "Off", false);
                }
                else
                {
                    if (link == null)
                    {
                        SetStatus($"Connecting to {settings.Host}…", false);
                        var made = _makeLink();
                        try { await made.ConnectAsync(settings, StatusTopic, _stop.Token).ConfigureAwait(false); }
                        catch { await made.DisposeAsync().ConfigureAwait(false); throw; }
                        link = made;
                        connectedAs = settings;
                        sent.Clear();
                        lock (_gate)
                        {
                            _presses.Clear();
                            foreach (string id in _latest.Keys)
                                _unsent.Add(id);
                        }
                        SetStatus($"Connected to {settings.Host}", true);
                    }
                    await SyncAsync(link, settings, sent).ConfigureAwait(false);
                    failures = 0;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failures++;
                wait = TimeSpan.FromSeconds(Math.Min(60, 2 * Math.Pow(2, Math.Min(5, failures))));
                Console.WriteLine($"[TelemetryHub] MQTT: {ex.Message}");
                SetStatus($"Not connected: {ex.Message}", false);
                if (link != null)
                {
                    await link.DisposeAsync().ConfigureAwait(false);
                    link = null;
                }
            }

            try
            {
                if (failures > 0)
                {
                    // New readings must not hurry a broker that is down; new settings may
                    MqttSettings before;
                    lock (_gate) before = _settings;
                    var until = DateTime.UtcNow + wait;
                    while (DateTime.UtcNow < until)
                    {
                        await _wake.WaitAsync(until - DateTime.UtcNow is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero, _stop.Token).ConfigureAwait(false);
                        lock (_gate)
                        {
                            if (_settings != before)
                                break;
                        }
                    }
                }
                else
                {
                    await _wake.WaitAsync(wait, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { break; }
        }

        if (link is { IsConnected: true })
        {
            try { await link.PublishAsync(StatusTopic, "offline", retain: true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        if (link != null)
            await link.DisposeAsync().ConfigureAwait(false);
    }

    private static bool SameBroker(MqttSettings a, MqttSettings b) =>
        (a.Host, a.Port, a.Tls, a.User, a.Password) == (b.Host, b.Port, b.Tls, b.User, b.Password);

    private static async Task ClearAsync(IMqttLink link, IEnumerable<string> topics)
    {
        var clear = topics.Where(t => t != StatusTopic).ToList();
        if (clear.Any(t => t.StartsWith(OldRoot + "/", StringComparison.Ordinal)))
            clear.Add(OldRoot + "/status"); // never among the known topics
        foreach (string topic in clear)
            await link.PublishAsync(topic, "", retain: true, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Brings the broker's retained topics to what they should be, and sends the button presses.</summary>
    private async Task SyncAsync(IMqttLink link, MqttSettings settings, Dictionary<string, string> sent)
    {
        List<WatchDevice> devices;
        List<DeviceEvent> readings, presses;
        HashSet<string> overdue;
        bool running;
        lock (_gate)
        {
            devices = _devices.Where(d => d.PublishMqtt).ToList();
            var published = devices.Select(d => d.Id).ToHashSet();
            readings = _unsent.Where(id => published.Contains(id) && _latest.ContainsKey(id)).Select(id => _latest[id]).ToList();
            _unsent.Clear();
            var now = _utcNow();
            presses = _presses.Where(p => published.Contains(p.Device.Id) && now - p.Utc < MaxPressAge).ToList();
            _presses.Clear();
            overdue = _overdue.ToHashSet();
            running = _running;
        }

        try
        {
            var wanted = new Dictionary<string, string>();
            foreach (var device in devices)
            {
                if (settings.HomeAssistant)
                {
                    foreach (var (topic, payload) in Discovery(device))
                        wanted[topic] = payload;
                }
                wanted[AvailabilityTopic(device.Id)] = overdue.Contains(device.Id) ? "offline" : "online";
            }

            // Noted before anything is sent, so topics are never left behind on the broker unknown
            var states = devices.Where(d => d.Kind == WatchDeviceKind.Sensor).Select(d => StateTopic(d.Id));
            var ours = wanted.Keys.Concat(states).ToHashSet();
            var stale = _knownTopics().Where(t => !ours.Contains(t)).ToList();
            if (stale.Count > 0 || !ours.SetEquals(_knownTopics()))
                _saveTopics(ours.Concat(stale).Order().ToArray());
            if (stale.Count > 0)
            {
                await ClearAsync(link, stale).ConfigureAwait(false);
                foreach (string topic in stale)
                    sent.Remove(topic);
                _saveTopics(ours.Order().ToArray());
            }

            foreach (var (topic, payload) in wanted)
            {
                if (sent.TryGetValue(topic, out string? had) && had == payload)
                    continue;
                await link.PublishAsync(topic, payload, retain: true, _stop.Token).ConfigureAwait(false);
                sent[topic] = payload;
            }
            foreach (var reading in readings)
                await link.PublishAsync(StateTopic(reading.Device.Id), State(reading), retain: true, _stop.Token).ConfigureAwait(false);
            foreach (var press in presses)
                await link.PublishAsync(StateTopic(press.Device.Id), State(press), retain: false, _stop.Token).ConfigureAwait(false);
            string status = running ? "online" : "offline";
            if (sent.GetValueOrDefault(StatusTopic) != status)
            {
                await link.PublishAsync(StatusTopic, status, retain: true, _stop.Token).ConfigureAwait(false);
                sent[StatusTopic] = status;
            }
        }
        catch
        {
            lock (_gate)
            {
                foreach (var reading in readings)
                    _unsent.Add(reading.Device.Id);
            }
            throw;
        }
    }

    public static string StateTopic(string deviceId) => $"{Root}/{deviceId}/state";

    public static string AvailabilityTopic(string deviceId) => $"{Root}/{deviceId}/availability";

    private static IEnumerable<FieldReading> Kept(DeviceEvent e) =>
        e.Fields.Where(f => e.Device.Keep.Contains(f.Name, StringComparer.OrdinalIgnoreCase)).DistinctBy(f => f.Name);

    /// <summary>An event's message: the kept fields by name, and when it was.</summary>
    public static string State(DeviceEvent e)
    {
        var state = new JsonObject();
        foreach (var field in Kept(e))
        {
            state[field.Name] = field.Number is double number ? JsonValue.Create(number)
                : field.Definition.FieldType == PacketFieldType.Boolean ? JsonValue.Create(field.Raw != 0)
                : JsonValue.Create(field.Value);
        }
        if (e.Device.Kind == WatchDeviceKind.Remote)
            state["event_type"] = EventType(e);
        state["time"] = e.Utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        state["event_id"] = e.Id.ToString("N");
        return state.ToJsonString(Json);
    }

    /// <summary>Home Assistant only takes event types it was told of: a button's labels, and "other" for the rest.</summary>
    private static string EventType(DeviceEvent e)
    {
        var button = ButtonField(e.Device);
        return button != null && e.Field(button.Name) is { } pressed && button.EnumMap!.Values.Contains(pressed.Value) ? pressed.Value : "other";
    }

    private static PacketFieldDefinition? ButtonField(WatchDevice device) => KeptDefinitions(device)
        .FirstOrDefault(f => f is { FieldType: PacketFieldType.Enum, EnumMap.Count: > 0 });

    private static IEnumerable<PacketFieldDefinition> KeptDefinitions(WatchDevice device)
    {
        var signature = ProtocolDecoderEngine.FindSignature(device.Protocol);
        if (signature == null || (device.Layout != null && signature.FindFieldLayout(device.Layout) == null))
            return Array.Empty<PacketFieldDefinition>();
        return ProtocolDecoderEngine.EnsureDefaultDissectorSchema(signature.WithFieldLayout(device.Layout)).Fields
            .Where(f => f.FieldType != PacketFieldType.Checksum && device.Keep.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
            .DistinctBy(f => f.Name);
    }

    /// <summary>What Home Assistant needs to show a device by itself: one message for each kept field, or one event for a remote.</summary>
    public static IEnumerable<(string Topic, string Payload)> Discovery(WatchDevice device)
    {
        string node = $"radiosignal_{device.Id}";
        JsonObject Common(string name, string id) => new()
        {
            ["name"] = name,
            ["unique_id"] = $"{node}_{id}",
            ["state_topic"] = StateTopic(device.Id),
            ["availability"] = new JsonArray(new JsonObject { ["topic"] = StatusTopic }, new JsonObject { ["topic"] = AvailabilityTopic(device.Id) }),
            ["availability_mode"] = "all",
            ["device"] = new JsonObject
            {
                ["identifiers"] = new JsonArray(node),
                ["name"] = device.Name,
                ["model"] = device.Protocol,
                ["manufacturer"] = "RadioSignal Telemetry Hub",
            },
        };

        if (device.Kind == WatchDeviceKind.Remote)
        {
            var config = Common("Button", "event");
            var types = (ButtonField(device)?.EnumMap!.Values ?? Enumerable.Empty<string>()).Append("other").Distinct();
            config["event_types"] = new JsonArray(types.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray());
            yield return ($"homeassistant/event/{node}/event/config", config.ToJsonString(Json));
            yield break;
        }

        foreach (var field in KeptDefinitions(device))
        {
            string id = Slug(field.Name);
            var config = Common(field.Name, id);
            string value = $"value_json['{field.Name.Replace("\\", "\\\\").Replace("'", "\\'")}']";
            if (field.FieldType == PacketFieldType.Boolean)
            {
                config["value_template"] = $"{{{{ 'ON' if {value} else 'OFF' }}}}";
                yield return ($"homeassistant/binary_sensor/{node}/{id}/config", config.ToJsonString(Json));
                continue;
            }
            config["value_template"] = $"{{{{ {value} }}}}";
            if (field.FieldType is PacketFieldType.UnsignedInt or PacketFieldType.SignedIntTwosComplement)
            {
                if (!string.IsNullOrWhiteSpace(field.Unit))
                    config["unit_of_measurement"] = field.Unit;
                if (!PacketMatcher.LooksLikeIdentity(field.Name))
                    config["state_class"] = "measurement";
                if (DeviceClass(field) is { } kind)
                    config["device_class"] = kind;
            }
            yield return ($"homeassistant/sensor/{node}/{id}/config", config.ToJsonString(Json));
        }
    }

    private static string? DeviceClass(PacketFieldDefinition field) => (field.Unit ?? "").Trim() switch
    {
        "°C" or "°F" => "temperature",
        "%" when field.Name.Contains("humid", StringComparison.OrdinalIgnoreCase) => "humidity",
        "%" when field.Name.Contains("batt", StringComparison.OrdinalIgnoreCase) => "battery",
        "hPa" or "mbar" or "kPa" or "psi" or "inHg" => "pressure",
        "km/h" or "mph" or "m/s" => "wind_speed",
        "V" or "mV" => "voltage",
        "W" or "kW" => "power",
        "kWh" or "Wh" => null, // needs a state class of its own
        "lx" => "illuminance",
        _ => null,
    };

    private static string Slug(string name)
    {
        string slug = new(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());
        // Two names may come to the same letters
        return slug.Any(char.IsAsciiLetterOrDigit) && slug.All(c => c != '_') ? slug : $"{slug}_{(uint)StableHash(name) % 10000:0000}";
    }

    private static int StableHash(string text)
    {
        int hash = 17;
        foreach (char c in text)
            hash = unchecked(hash * 31 + c);
        return hash;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
    }
}
