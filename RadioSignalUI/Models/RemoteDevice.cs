using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RadioSignalUI.Models;

/// <summary>
/// A physical transmitter described by protocol fields instead of recorded timings: one protocol preset, an optional
/// field layout within it, and the field values every button shares (usually the address). Buttons that use a device
/// store only the fields they change (usually the button code), and their signal is synthesized from the current
/// protocol definition whenever the remote loads or the button is edited, so fixing the protocol in Protocol Studio
/// fixes every button that uses it.
/// Saved as its own <c>.device</c> file so several remotes, webhooks and (later) rolling-code counters share one owner.
/// </summary>
public class RemoteDevice
{
    public const string FileExtension = ".device";

    /// <summary>File format version, for future migrations.</summary>
    public int Version { get; set; } = 1;

    public string Name { get; set; } = "New Device";
    public string Description { get; set; } = string.Empty;

    /// <summary>Signal Generator preset that synthesizes this device (a protocol signature with fields).</summary>
    public string PresetId { get; set; } = string.Empty;

    /// <summary>Named field layout within the protocol; null = the protocol's own fields.</summary>
    public string? FieldLayout { get; set; }

    /// <summary>
    /// Payload the field values are written over: keeps any bits no field covers. Field values win over these bits,
    /// so a protocol whose layout moves a field still gets the right value in the new place.
    /// </summary>
    public string BaseCodeHex { get; set; } = "0x0";
    public int BitLength { get; set; }

    /// <summary>Field values every button starts from (field name to editable value, e.g. "Address" = "19").</summary>
    public Dictionary<string, string> SharedFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The field a button normally changes (e.g. "Button"); shown first in the Button Inspector.</summary>
    public string? ButtonField { get; set; }

    public double FrequencyMHz { get; set; } = 433.92;
    public bool IsFsk { get; set; }
    public double FskDeviationKHz { get; set; } = 30.0;
    public bool InvertFsk { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime ModifiedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string? FilePath { get; set; }
}
