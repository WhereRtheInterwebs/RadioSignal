using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RadioSignal.Protocols;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

/// <summary>The payload and timings a device produces for one button, or why it couldn't be built.</summary>
public sealed class DeviceResolution
{
    public string? Error { get; init; }
    public bool Success => Error == null;
    public string Bits { get; init; } = string.Empty;
    public string Hex { get; init; } = string.Empty;
    public int[] Timings { get; init; } = Array.Empty<int>();
    public DissectedPacketResult? Dissection { get; init; }
    /// <summary>The protocol with the device's field layout applied.</summary>
    public ProtocolSignature? Signature { get; init; }

    public static DeviceResolution Fail(string error) => new() { Error = error };
}

/// <summary>One value of a device's button field: the enum key, its label, and the value a button stores as its override.</summary>
public sealed record DeviceButtonValue(string Key, string Label, string OverrideValue);

/// <summary>
/// What the "from device" dialogs are building: the device (a Signal Library entry), its button-enum values, which of
/// them are ticked, and how many columns to fill. Everything starts ticked.
/// </summary>
public sealed class DeviceButtonSelection
{
    public DragTransferPayload Source { get; }
    public RemoteDevice Device => Source.Device!;
    public IReadOnlyList<DeviceButtonValue> Values { get; }
    /// <summary>Why this device can't build buttons (button field isn't a named enum); null when it can.</summary>
    public string? Error { get; }
    public int MaxColumns { get; }
    public int Columns { get; set; }

    private readonly HashSet<string> _unchecked = new(StringComparer.OrdinalIgnoreCase);

    public DeviceButtonSelection(DragTransferPayload source, int maxColumns)
    {
        Source = source;
        MaxColumns = Math.Max(1, maxColumns);
        if (source.Device == null)
        {
            Values = Array.Empty<DeviceButtonValue>();
            Error = "Not a device.";
        }
        else
        {
            (Values, Error) = DeviceSignalResolver.GetButtonValues(source.Device);
        }
        Columns = Math.Clamp(Math.Min(TelecommandStudioService.DeviceLayoutColumns, Values.Count), 1, MaxColumns);
    }

    public bool IsChecked(DeviceButtonValue value) => !_unchecked.Contains(value.Key);

    public void SetChecked(DeviceButtonValue value, bool isChecked)
    {
        if (isChecked) _unchecked.Remove(value.Key);
        else _unchecked.Add(value.Key);
    }

    public void SetAll(bool isChecked)
    {
        _unchecked.Clear();
        if (!isChecked)
            foreach (var v in Values) _unchecked.Add(v.Key);
    }

    public List<DeviceButtonValue> Selected => Values.Where(IsChecked).ToList();
}

/// <summary>
/// Builds a device button's signal from the current protocol definition: the device's base payload, overwritten by
/// its shared field values, then by the button's own field values, packed (checksum recomputed) and synthesized.
/// Any field the protocol no longer has, or an enum value it no longer names, is an error rather than a silent zero,
/// so a protocol edit that breaks a button shows up as a red button instead of a wrong transmission.
/// </summary>
public static class DeviceSignalResolver
{
    /// <summary>Shared fields, then the button's overrides (case-insensitive field names). Blank values are ignored.</summary>
    public static Dictionary<string, string> MergeFieldValues(RemoteDevice device, IReadOnlyDictionary<string, string>? overrides)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in device.SharedFields ?? new Dictionary<string, string>())
        {
            if (!string.IsNullOrWhiteSpace(kv.Value))
                merged[kv.Key] = kv.Value.Trim();
        }
        if (overrides != null)
        {
            foreach (var kv in overrides)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                    merged[kv.Key] = kv.Value.Trim();
            }
        }
        return merged;
    }

    /// <summary>
    /// Packs the device's payload against <paramref name="baseSignature"/> (the protocol with all its layouts).
    /// Timings are not synthesized here; see <see cref="Resolve"/>.
    /// </summary>
    public static DeviceResolution ResolveBits(RemoteDevice device, IReadOnlyDictionary<string, string>? overrides, ProtocolSignature? baseSignature)
    {
        if (baseSignature == null)
            return DeviceResolution.Fail($"Protocol '{device.PresetId}' was not found or has no field definitions.");

        if (!string.IsNullOrWhiteSpace(device.FieldLayout) && baseSignature.FindFieldLayout(device.FieldLayout) == null)
            return DeviceResolution.Fail($"Field layout '{device.FieldLayout}' no longer exists in protocol '{baseSignature.Name}'.");

        var sig = baseSignature.WithFieldLayout(device.FieldLayout);
        if (!SignalGeneratorHelper.HasFieldSchema(sig))
            return DeviceResolution.Fail($"Protocol '{baseSignature.Name}' has no fields to set.");

        var merged = MergeFieldValues(device, overrides);
        string layoutText = string.IsNullOrWhiteSpace(device.FieldLayout) ? $"protocol '{sig.Name}'" : $"layout '{device.FieldLayout}'";

        // PackAndSynthesize looks fields up by their exact name: re-key the values to match the definitions
        var values = new Dictionary<string, string>();
        foreach (var kv in merged)
        {
            var def = sig.Fields.FirstOrDefault(f => string.Equals(f.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
            if (def == null)
                return DeviceResolution.Fail($"Field '{kv.Key}' is not in {layoutText}.");
            if (def.FieldType == PacketFieldType.Checksum)
                continue; // recomputed

            string? valueError = ValidateFieldValue(def, kv.Value);
            if (valueError != null)
                return DeviceResolution.Fail(valueError);

            values[def.Name] = kv.Value;
        }

        string baseBits = SignalGeneratorHelper.ConvertToBitString(
            string.IsNullOrWhiteSpace(device.BaseCodeHex) ? "0x0" : device.BaseCodeHex,
            "HEX",
            device.BitLength > 0 ? device.BitLength : null);

        string bits;
        try
        {
            bits = SignalGeneratorHelper.PackFields(sig, values, baseBits);
        }
        catch (Exception ex)
        {
            return DeviceResolution.Fail($"Could not pack fields: {ex.Message}");
        }

        return new DeviceResolution
        {
            Bits = bits,
            Hex = SignalGeneratorHelper.BinaryToHex(bits),
            Dissection = SignalGeneratorHelper.DissectBits(sig, bits),
            Signature = sig
        };
    }

    /// <summary>Resolves against the protocol registry and synthesizes timings the way the Signal Generator does.</summary>
    public static DeviceResolution Resolve(RemoteDevice device, IReadOnlyDictionary<string, string>? overrides)
    {
        if (string.IsNullOrWhiteSpace(device.PresetId) || SignalGeneratorHelper.FindPreset(device.PresetId) == null)
            return DeviceResolution.Fail($"Protocol '{device.PresetId}' was not found.");

        var result = ResolveBits(device, overrides, SignalGeneratorHelper.FindSignatureForPreset(device.PresetId));
        if (!result.Success)
            return result;

        int[] timings;
        try
        {
            timings = SignalGeneratorHelper.PrepareSignal(device.PresetId, result.Hex, result.Bits.Length).Timings;
        }
        catch (Exception ex)
        {
            return DeviceResolution.Fail($"Could not synthesize '{device.PresetId}': {ex.Message}");
        }
        if (timings.Length == 0)
            return DeviceResolution.Fail($"Protocol '{device.PresetId}' produced no timings.");

        return new DeviceResolution
        {
            Bits = result.Bits,
            Hex = result.Hex,
            Dissection = result.Dissection,
            Signature = result.Signature,
            Timings = timings
        };
    }

    /// <summary>
    /// An enum field must name one of its values (label or raw key) or give a number; anything else would pack as 0.
    /// Other fields must fit their bit length. Returns null when the value is usable.
    /// </summary>
    public static string? ValidateFieldValue(PacketFieldDefinition def, string value)
    {
        if (def.FieldType != PacketFieldType.Enum || def.EnumMap is not { Count: > 0 })
            return PacketDissectorEngine.FieldOverflowError(def, value);

        string v = value.Trim();
        if (def.EnumMap.Any(kv => string.Equals(kv.Key, v, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(kv.Value, v, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || v.StartsWith("0b", StringComparison.OrdinalIgnoreCase) ||
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            return null;

        return $"'{v}' is not a value of field '{def.Name}'.";
    }

    /// <summary>
    /// One button per value of the device's button field, for building a whole remote (or button group) from a device.
    /// Only works when the field tagged as the button field is an enum with named values in the device's layout;
    /// otherwise Error says why. Values keep the enum map's order. Each button's override is the enum label (what the
    /// Button Inspector shows), or the raw key when two keys share a label.
    /// </summary>
    public static (IReadOnlyList<DeviceButtonValue> Buttons, string? Error) GetButtonValues(RemoteDevice device, ProtocolSignature? baseSignature)
    {
        var none = Array.Empty<DeviceButtonValue>();
        if (string.IsNullOrWhiteSpace(device.ButtonField))
            return (none, $"Device '{device.Name}' has no button field. Pick one in the Signal Generator and save the device again.");
        if (baseSignature == null)
            return (none, $"Protocol '{device.PresetId}' was not found or has no field definitions.");
        if (!string.IsNullOrWhiteSpace(device.FieldLayout) && baseSignature.FindFieldLayout(device.FieldLayout) == null)
            return (none, $"Field layout '{device.FieldLayout}' no longer exists in protocol '{baseSignature.Name}'.");

        var sig = baseSignature.WithFieldLayout(device.FieldLayout);
        var def = sig.Fields?.FirstOrDefault(f => string.Equals(f.Name, device.ButtonField, StringComparison.OrdinalIgnoreCase));
        if (def == null)
            return (none, $"Button field '{device.ButtonField}' is not in the device's protocol layout.");
        if (def.FieldType != PacketFieldType.Enum || def.EnumMap is not { Count: > 0 })
            return (none, $"Button field '{def.Name}' is not an enum with named values. Give it values in Protocol Studio.");

        var buttons = new List<DeviceButtonValue>();
        foreach (var kv in def.EnumMap)
        {
            string label = string.IsNullOrWhiteSpace(kv.Value) ? kv.Key : kv.Value.Trim();
            bool labelShared = def.EnumMap.Count(o => string.Equals(o.Value?.Trim(), label, StringComparison.OrdinalIgnoreCase)) > 1;
            buttons.Add(new DeviceButtonValue(kv.Key, label, labelShared ? kv.Key : label));
        }
        return (buttons, null);
    }

    /// <summary>Same as <see cref="GetButtonValues(RemoteDevice, ProtocolSignature?)"/>, against the protocol registry.</summary>
    public static (IReadOnlyList<DeviceButtonValue> Buttons, string? Error) GetButtonValues(RemoteDevice device) =>
        string.IsNullOrWhiteSpace(device.PresetId) || SignalGeneratorHelper.FindPreset(device.PresetId) == null
            ? (Array.Empty<DeviceButtonValue>(), $"Protocol '{device.PresetId}' was not found.")
            : GetButtonValues(device, SignalGeneratorHelper.FindSignatureForPreset(device.PresetId));

    /// <summary>The field a button most likely changes: one named like a button/key/command, else the last data field.</summary>
    public static string? GuessButtonField(IEnumerable<PacketFieldDefinition> fields)
    {
        var data = fields.Where(f => f.FieldType != PacketFieldType.Checksum).ToList();
        if (data.Count == 0) return null;

        string[] hints = { "button", "btn", "key", "cmd", "command", "function", "func" };
        var named = data.FirstOrDefault(f => hints.Any(h => f.Name.Contains(h, StringComparison.OrdinalIgnoreCase)));
        return (named ?? data[^1]).Name;
    }
}
