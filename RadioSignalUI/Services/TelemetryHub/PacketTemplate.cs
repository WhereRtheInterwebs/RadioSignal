using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>Where a value lands, and so how it must be escaped.</summary>
public enum TemplateContext
{
    Url,
    Json,
    Header,
    Text,
}

/// <summary>What a webhook or MQTT message is about: a device and a packet of it.</summary>
public sealed record DeviceEvent(Guid Id, DateTime Utc, WatchDevice Device, IReadOnlyList<FieldReading> Fields)
{
    public FieldReading? Field(string name) => Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Fills in <c>{{Temperature}}</c>-style placeholders: a field's value, <c>.text</c> with its unit, <c>.raw</c> as
/// sent, and <c>{{device}}</c>, <c>{{time}}</c> and <c>{{eventId}}</c>. Double braces, because JSON is full of single ones.
/// </summary>
public static partial class PacketTemplate
{
    [GeneratedRegex(@"\{\{\s*([^{}]+?)\s*\}\}")]
    private static partial Regex Placeholder();

    private static readonly string[] BuiltIn = { "device", "time", "eventId" };

    /// <summary>The first placeholder that names nothing, or null. Checked on saving, so a typo doesn't send empty values.</summary>
    public static string? UnknownPlaceholder(string template, IReadOnlyCollection<string> fieldNames)
    {
        foreach (Match match in Placeholder().Matches(template))
        {
            string name = match.Groups[1].Value;
            if (!BuiltIn.Contains(name) && !fieldNames.Contains(Split(name, fieldNames).Name, StringComparer.OrdinalIgnoreCase))
                return match.Value;
        }
        return null;
    }

    public static string Fill(string template, DeviceEvent e, TemplateContext context) =>
        Placeholder().Replace(template, match => Escape(ValueOf(match.Groups[1].Value, e), context));

    private static string ValueOf(string name, DeviceEvent e)
    {
        switch (name)
        {
            case "device": return e.Device.Name;
            case "time": return e.Utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            case "eventId": return e.Id.ToString("N");
        }
        var (field, form) = Split(name, e.Fields.Select(f => f.Name).ToArray());
        if (e.Field(field) is not { } value)
            return "";
        return form switch
        {
            "text" => value.Text,
            "raw" => value.Raw.ToString(CultureInfo.InvariantCulture),
            _ => value.Value,
        };
    }

    private static (string Name, string Form) Split(string placeholder, IReadOnlyCollection<string> fieldNames)
    {
        // A field may itself be called "x.raw"
        if (fieldNames.Contains(placeholder, StringComparer.OrdinalIgnoreCase))
            return (placeholder, "");
        foreach (string form in new[] { "text", "raw" })
        {
            if (placeholder.EndsWith("." + form, StringComparison.OrdinalIgnoreCase))
                return (placeholder[..^(form.Length + 1)].TrimEnd(), form);
        }
        return (placeholder, "");
    }

    private static string Escape(string value, TemplateContext context) => context switch
    {
        TemplateContext.Url => Uri.EscapeDataString(value),
        TemplateContext.Json => JsonEncodedText.Encode(value, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
        TemplateContext.Header => new string(value.Where(c => c is >= ' ' and < (char)127).ToArray()),
        _ => value,
    };
}
