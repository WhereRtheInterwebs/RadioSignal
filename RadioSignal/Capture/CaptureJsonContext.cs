using System.Text.Json.Serialization;

namespace RadioSignal.Capture
{
    /// <summary>
    /// Source-generated JSON for capture sidecars: the same shape as the reflection-based serializer writes (and
    /// reads), but it also works where reflection JSON is turned off, as in the trimmed Android probe app, which
    /// records full-rate captures for its outbox.
    /// </summary>
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(CaptureMetadata))]
    public sealed partial class CaptureJsonContext : JsonSerializerContext
    {
    }
}
