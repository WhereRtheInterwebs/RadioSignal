using System.Text.RegularExpressions;
using RadioSignal.Protocols;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>One field of a packet, read with some layout.</summary>
/// <param name="Value">The plain value: a number without its unit, or a label.</param>
/// <param name="Text">As shown to people, with the unit.</param>
/// <param name="Number">The number, or null for a field that is a label or an address.</param>
public sealed record FieldReading(string Name, string Value, string Text, double? Number, ulong Raw, string Unit, PacketFieldDefinition Definition);

/// <summary>A packet read with one layout.</summary>
public sealed record PacketReading(string? Layout, IReadOnlyList<FieldReading> Fields, bool HasChecksum, bool ChecksumValid, bool HasLayout)
{
    public FieldReading? Field(string name) => Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Who sent a packet.</summary>
/// <param name="Conflict">Devices that claim it equally, when more than one does. It then belongs to none.</param>
public sealed record PacketMatch(WatchDevice? Device, PacketReading? Reading, IReadOnlyList<WatchDevice> Conflict)
{
    public static readonly PacketMatch None = new(null, null, Array.Empty<WatchDevice>());
}

/// <summary>What the inbox groups an unknown packet by.</summary>
/// <param name="Identity">The likely identity fields and their values; empty when it is grouped by exact bits.</param>
public sealed record SenderGuess(string Key, string? Layout, IReadOnlyDictionary<string, string> Identity);

/// <summary>Reads packets with layouts, and finds the device each came from.</summary>
public static partial class PacketMatcher
{
    /// <summary>
    /// The packet's fields as <paramref name="layout"/> has them (null: the protocol's own). Null when the protocol or the
    /// layout no longer exists: falling back to other fields would give wrong values.
    /// </summary>
    public static PacketReading? Read(string protocol, string? layout, string bits)
    {
        var signature = ProtocolDecoderEngine.FindSignature(protocol);
        if (signature == null || (layout != null && signature.FindFieldLayout(layout) == null))
            return null;
        var used = signature.WithFieldLayout(layout);
        var result = PacketDissectorEngine.Dissect(new DecodedPacket { ProtocolName = signature.Name, Binary = bits, BitCount = bits.Length }, used);
        var fields = result.Fields.Where(f => !f.IsChecksumField).Select(ToReading).ToList();
        return new PacketReading(layout, fields, result.HasChecksum, !result.HasChecksum || result.ChecksumValid, result.HasCustomSchema);
    }

    private static FieldReading ToReading(DissectedFieldValue f)
    {
        var def = f.Definition;
        bool number = def.FieldType is PacketFieldType.UnsignedInt or PacketFieldType.SignedIntTwosComplement;
        return new FieldReading(def.Name,
            def.FieldType == PacketFieldType.Boolean ? f.FormattedValue : f.EditableValue,
            def.FieldType == PacketFieldType.Enum ? f.EditableValue : f.FormattedValue,
            number ? f.NumericValue : null, f.RawUnsignedValue, def.Unit ?? "", def);
    }

    /// <summary>The value a device's identity keeps for a field.</summary>
    public static string IdentityValue(FieldReading field) => field.Value;

    /// <summary>A device whose protocol or layout was renamed or deleted: it matches nothing until it is fixed.</summary>
    public static bool IsLayoutMissing(WatchDevice device)
    {
        var signature = ProtocolDecoderEngine.FindSignature(device.Protocol);
        if (signature == null)
            return true;
        var used = device.Layout == null ? signature : signature.FindFieldLayout(device.Layout) == null ? null : signature.WithFieldLayout(device.Layout);
        if (used == null)
            return true;
        var fields = ProtocolDecoderEngine.EnsureDefaultDissectorSchema(used).Fields;
        // A protocol that describes no fields is read in plain slices, which are as good to tell a device by
        return device.Identity.Keys.Any(k => fields is { Length: > 0 }
            ? !fields.Any(f => string.Equals(f.Name, k, StringComparison.OrdinalIgnoreCase))
            : !PlainSlice().IsMatch(k));
    }

    /// <summary>What <see cref="PacketDissectorEngine.Dissect"/> calls the fields of a protocol that has none.</summary>
    [GeneratedRegex(@"^(Byte|Nibble) \d+$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainSlice();

    /// <summary>
    /// The device that sent a packet: the one whose identity fields, read with its own layout, have the values it was
    /// given. With several, the one with the most identity bits wins; a tie is a conflict.
    /// </summary>
    public static PacketMatch Match(IReadOnlyList<WatchDevice> devices, string protocol, string bits)
    {
        List<(WatchDevice Device, PacketReading Reading, int Bits)>? found = null;
        foreach (var device in devices)
        {
            if (!string.Equals(device.Protocol, protocol, StringComparison.OrdinalIgnoreCase) || device.Identity.Count == 0)
                continue;
            var reading = Read(protocol, device.Layout, bits);
            if (reading == null || !reading.ChecksumValid)
                continue;
            int identityBits = 0;
            bool all = true;
            foreach (var (name, value) in device.Identity)
            {
                var field = reading.Field(name);
                if (field == null || !string.Equals(IdentityValue(field), value, StringComparison.OrdinalIgnoreCase))
                {
                    all = false;
                    break;
                }
                identityBits += field.Definition.BitLength;
            }
            if (all)
                (found ??= new()).Add((device, reading, identityBits));
        }
        if (found == null)
            return PacketMatch.None;
        int most = found.Max(f => f.Bits);
        var best = found.Where(f => f.Bits == most).ToList();
        return best.Count == 1
            ? new PacketMatch(best[0].Device, best[0].Reading, Array.Empty<WatchDevice>())
            : new PacketMatch(null, null, best.Select(b => b.Device).ToArray());
    }

    [GeneratedRegex(@"\b(address|addr|id|serial|channel|house ?code|unit ?code)\b", RegexOptions.IgnoreCase)]
    private static partial Regex IdentityName();

    /// <summary>Whether a field called this probably says which device a packet is from.</summary>
    public static bool LooksLikeIdentity(string fieldName) =>
        IdentityName().IsMatch(Regex.Replace(fieldName, "(?<=[a-z])(?=[A-Z])|[_-]", " "));

    /// <summary>The protocol's own fields first, then its layouts in order.</summary>
    public static IReadOnlyList<string?> LayoutsOf(string protocol)
    {
        var signature = ProtocolDecoderEngine.FindSignature(protocol);
        return signature == null
            ? Array.Empty<string?>()
            : new string?[] { null }.Concat(signature.FieldLayouts.Select(l => (string?)l.Name)).ToArray();
    }

    /// <summary>
    /// Which unknown sender a packet belongs to: the likely identity fields of the first layout that has any and whose
    /// checksum passes. Grouping by exact bits, the last resort, would give a weather station a new entry with
    /// every change of temperature.
    /// </summary>
    public static SenderGuess Guess(string protocol, string bits)
    {
        foreach (var layout in LayoutsOf(protocol))
        {
            var reading = Read(protocol, layout, bits);
            if (reading == null || !reading.HasLayout || !reading.ChecksumValid)
                continue;
            var identity = reading.Fields.Where(f => LooksLikeIdentity(f.Name)).DistinctBy(f => f.Name)
                .ToDictionary(f => f.Name, IdentityValue);
            if (identity.Count > 0)
                return new SenderGuess(KeyOf(protocol, layout, identity), layout, identity);
        }
        return new SenderGuess($"{protocol}|bits|{bits}", null, new Dictionary<string, string>());
    }

    public static string KeyOf(string protocol, string? layout, IReadOnlyDictionary<string, string> identity) =>
        $"{protocol}|{layout}|{string.Join("|", identity.OrderBy(i => i.Key, StringComparer.Ordinal).Select(i => $"{i.Key}={i.Value}"))}";
}
