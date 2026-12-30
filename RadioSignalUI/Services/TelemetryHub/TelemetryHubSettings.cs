using System.Text.Json;
using System.Text.Json.Serialization;
using RadioSignal.TelemetryHub;

namespace RadioSignalUI.Services.TelemetryHub;

public enum WatchDeviceKind
{
    /// <summary>Sends readings by itself, usually at a steady interval.</summary>
    Sensor,

    /// <summary>Sends when someone presses a button.</summary>
    Remote,
}

/// <summary>
/// A known transmitter. A layout says where in a packet the address is, so the protocol, the layout and the identity
/// fields' values are kept together. Identity is field values rather than bits, so a layout corrected in Protocol
/// Studio carries over.
/// </summary>
public sealed record WatchDevice
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Name { get; init; } = "";

    public string Protocol { get; init; } = "";

    /// <summary>A named field layout of the protocol; null for the protocol's own fields.</summary>
    public string? Layout { get; init; }

    /// <summary>The fields that tell this device from others, and their values.</summary>
    public IReadOnlyDictionary<string, string> Identity { get; init; } = new Dictionary<string, string>();

    /// <summary>The fields to log, show and publish.</summary>
    public IReadOnlyList<string> Keep { get; init; } = Array.Empty<string>();

    /// <summary>Copies that must be heard before a packet without a checksum counts.</summary>
    public int MinCopies { get; init; } = 2;

    public WatchDeviceKind Kind { get; init; }

    public bool PublishMqtt { get; init; }

    public IReadOnlyList<Webhook> Webhooks { get; init; } = Array.Empty<Webhook>();
}

public enum WebhookTrigger
{
    EveryEvent,
    FieldChanged,
    FieldEquals,
    CrossesAbove,
    CrossesBelow,
    Overdue,
    HeardAgain,
}

/// <summary>A URL to call when something happens to a device.</summary>
public sealed record Webhook
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Name { get; init; } = "";

    public bool Enabled { get; init; } = true;

    public WebhookTrigger Trigger { get; init; }

    /// <summary>The field that <see cref="Trigger"/> looks at.</summary>
    public string Field { get; init; } = "";

    /// <summary>The value for <see cref="WebhookTrigger.FieldEquals"/>.</summary>
    public string Value { get; init; } = "";

    public double Threshold { get; init; }

    /// <summary>How far a number must come back past the threshold before crossing it counts again.</summary>
    public double Margin { get; init; }

    /// <summary>At least this many seconds between calls; 0 for no limit.</summary>
    public int MinIntervalSeconds { get; init; }

    public string Method { get; init; } = "POST";

    public string Url { get; init; } = "";

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    public string Body { get; init; } = "";
}

public enum IgnoreScope
{
    /// <summary>Everything with these identity fields.</summary>
    Sender,

    /// <summary>Only this exact packet.</summary>
    Packet,

    /// <summary>Every unknown sender of the protocol on this watch.</summary>
    Protocol,
}

/// <summary>Unknown senders the user does not want to hear about. Named devices are never ignored.</summary>
public sealed record IgnoreRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public IgnoreScope Scope { get; init; }

    public string Protocol { get; init; } = "";

    /// <summary>The sender's inbox key, for <see cref="IgnoreScope.Sender"/>.</summary>
    public string SenderKey { get; init; } = "";

    public string Bits { get; init; } = "";

    public string WatchId { get; init; } = "";

    /// <summary>What it says in the list.</summary>
    public string Label { get; init; } = "";
}

public sealed record MqttSettings
{
    public bool Enabled { get; init; }

    public string Host { get; init; } = "";

    public int Port { get; init; } = 1883;

    public bool Tls { get; init; }

    public string User { get; init; } = "";

    /// <summary>Kept as plain text in the settings file, like webhook headers.</summary>
    public string Password { get; init; } = "";

    /// <summary>Announce the devices to Home Assistant.</summary>
    public bool HomeAssistant { get; init; } = true;
}

/// <summary>Everything Telemetry Hub remembers except its log. Never changed in place: see <see cref="TelemetryHubSettingsStore.Update"/>.</summary>
public sealed record TelemetryHubSettings
{
    /// <summary>It was started and not stopped since, so it starts again with the app.</summary>
    public bool Running { get; init; }

    public IReadOnlyList<WatchSpec> Watches { get; init; } = Array.Empty<WatchSpec>();

    public IReadOnlyList<WatchDevice> Devices { get; init; } = Array.Empty<WatchDevice>();

    public IReadOnlyList<IgnoreRule> Ignored { get; init; } = Array.Empty<IgnoreRule>();

    public MqttSettings Mqtt { get; init; } = new();

    /// <summary>Retained topics on the broker, so the ones of removed devices can be cleared later.</summary>
    public IReadOnlyList<string> MqttTopics { get; init; } = Array.Empty<string>();

    public int KeepDeviceDays { get; init; } = 90;

    public int KeepInboxDays { get; init; } = 7;

    public bool KeepUnknownSignals { get; init; } = true;

    /// <summary>All kept signals together, in MB.</summary>
    public int MaxSignalsMB { get; init; } = 100;
}

/// <summary>Telemetry Hub's settings file.</summary>
public sealed class TelemetryHubSettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();
    private readonly string _path;
    private TelemetryHubSettings _current = new();

    public TelemetryHubSettingsStore(string path)
    {
        _path = path;
        if (!File.Exists(path))
            return;
        try
        {
            _current = JsonSerializer.Deserialize<TelemetryHubSettings>(File.ReadAllText(path), Json) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The next save would write over devices the user named: keep the file they are in
            Error = $"The settings could not be read ({ex.Message}). They were kept as {Path.GetFileName(path)}.bad.";
            Console.WriteLine($"[TelemetryHub] {Error}");
            try { File.Copy(path, path + ".bad", overwrite: true); } catch { }
        }
    }

    public TelemetryHubSettings Current => Volatile.Read(ref _current);

    /// <summary>Why the file could not be read or written last, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Replaces the settings with what <paramref name="change"/> makes of them, and saves.</summary>
    public TelemetryHubSettings Update(Func<TelemetryHubSettings, TelemetryHubSettings> change)
    {
        lock (_gate)
        {
            var next = change(_current);
            if (ReferenceEquals(next, _current))
                return next;
            Volatile.Write(ref _current, next);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(next, Json));
                File.Move(temp, _path, overwrite: true);
                Error = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = $"The settings could not be saved: {ex.Message}";
                Console.WriteLine($"[TelemetryHub] {Error}");
            }
            return next;
        }
    }
}
