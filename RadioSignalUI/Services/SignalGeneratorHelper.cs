using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RadioSignal.Capture;
using RadioSignal.Protocols;
using static RadioSignal.Timings;

namespace RadioSignalUI.Services;

public static class SignalGeneratorHelper
{
    public static int ParseHexOrInt(string input, int fallback)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;

        string s = input.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hexVal))
                return hexVal;
        }

        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int decVal))
            return decVal;

        if (int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rawHex))
            return rawHex;

        return fallback;
    }

    public static ulong ParseHexOrUlong(string input, ulong fallback)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;

        string s = input.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ulong.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hexVal))
                return hexVal;
        }

        if (ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong decVal))
            return decVal;

        if (ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong rawHex))
            return rawHex;

        return fallback;
    }

    public static string GetGeneratorPlaceholder(string protocol)
    {
        var preset = FindPreset(protocol);
        if (preset != null)
            return preset.DefaultCodeHex;

        return protocol switch
        {
            "Princeton" => "0xCC24C1",
            "NiceFlo" => "0xABC",
            "EV1527" => "0xA5F01D",
            "Acurite606" => "0x3E80771D",
            "FSK_Manchester" => "0xA5C30F",
            "FSK_NRZ" => "0xDEADBEEF",
            "FSK_CAME" => "0xBB8",
            _ => "0x123456"
        };
    }

    public record SignalTimingPreset(
        string Id,
        string DisplayName,
        double DefaultFrequencyMHz,
        bool IsFsk,
        double FskDeviationKHz,
        int SyncMarkUs,
        int SyncSpaceUs,
        int Bit0MarkUs,
        int Bit0SpaceUs,
        int Bit1MarkUs,
        int Bit1SpaceUs,
        int TrailingGapUs,
        int DefaultBitLength,
        string DefaultCodeHex,
        int PilotMarkUs = 0,
        int PilotSpaceUs = 0,
        string Category = "General",
        bool IsLowFirst = false,
        bool InvertFsk = false,
        bool HasNoRfDefaults = false,
        string? SignatureName = null
    );

    public static IReadOnlyList<SignalTimingPreset> Presets => GetAllPresets();

    public static SignalTimingPreset FromProtocolSignature(ProtocolSignature sig)
    {
        int shortUs = Math.Max(50, (int)Math.Round(sig.TeShortUs));
        int longUs = Math.Max(50, (int)Math.Round(sig.TeLongUs));

        // Cell-coded styles: PrepareSignal synthesizes them from the signature (preamble, sync word, payload). The mark/space
        // fields only describe one bit cell for display. FSK NRZ defaults to 2-FSK; Manchester can be either, OOK by default.
        if (sig.FramingStyle is PhysicalFramingStyle.FskNrz or PhysicalFramingStyle.Manchester)
        {
            bool isNrz = sig.FramingStyle == PhysicalFramingStyle.FskNrz;
            int cellUs = Math.Max(1, (int)Math.Round(sig.TeShortUs));
            int bits = sig.ValidBitLengths.Length > 0 ? sig.ValidBitLengths[0] : 32;
            return new SignalTimingPreset(
                Id: sig.Name,
                DisplayName: $"{sig.Name} ({bits}b) [{(isNrz ? "2-FSK NRZ" : "Manchester")}]",
                DefaultFrequencyMHz: 433.92,
                IsFsk: isNrz,
                FskDeviationKHz: isNrz ? 30.0 : 0,
                SyncMarkUs: 0,
                SyncSpaceUs: 0,
                Bit0MarkUs: isNrz ? 0 : cellUs,
                Bit0SpaceUs: cellUs,
                Bit1MarkUs: cellUs,
                Bit1SpaceUs: isNrz ? 0 : cellUs,
                TrailingGapUs: 0,
                DefaultBitLength: bits,
                DefaultCodeHex: bits == 32 ? "0xDEADBEEF" : "0x123456",
                Category: "Sensors & Home Automation",
                HasNoRfDefaults: true,
                SignatureName: sig.Name);
        }

        // Gap-encoded styles cannot be expressed as a PWM mark/space matrix: PrepareSignal synthesizes them from the signature itself.
        if (sig.FramingStyle is PhysicalFramingStyle.IrPulseDistance or PhysicalFramingStyle.Ppm)
        {
            bool isIr = sig.FramingStyle == PhysicalFramingStyle.IrPulseDistance;
            int bits = sig.ValidBitLengths.Length > 0 ? sig.ValidBitLengths[0] : 32;
            int markUs = Math.Max(50, (int)Math.Round(sig.PpmMarkUs));
            int space0 = isIr == sig.LongHighIsOne ? shortUs : longUs;
            int space1 = isIr == sig.LongHighIsOne ? longUs : shortUs;

            return new SignalTimingPreset(
                Id: sig.Name,
                DisplayName: $"{sig.Name} ({bits}b) [{(isIr ? "IR" : "PPM")}]",
                DefaultFrequencyMHz: 433.92,
                IsFsk: false,
                FskDeviationKHz: 0,
                SyncMarkUs: isIr ? (int)Math.Round(sig.HeaderMarkUs) : 0,
                SyncSpaceUs: isIr ? (int)Math.Round(sig.HeaderSpaceUs) : (int)Math.Round(sig.SyncMinUs),
                Bit0MarkUs: markUs,
                Bit0SpaceUs: space0,
                Bit1MarkUs: markUs,
                Bit1SpaceUs: space1,
                TrailingGapUs: 0,
                DefaultBitLength: bits,
                DefaultCodeHex: bits == 32 ? "0xDEADBEEF" : "0x123456",
                Category: isIr ? "IR Remotes" : "Sensors & Home Automation",
                HasNoRfDefaults: true,
                SignatureName: sig.Name);
        }
        int syncSpaceUs = sig.Name.Contains("CAME", StringComparison.OrdinalIgnoreCase)
            ? 15000
            : (int)Math.Round(shortUs * 31.0);
        if (syncSpaceUs <= 0) syncSpaceUs = shortUs * 28;

        string category = "Sensors & Home Automation";
        if (sig.Name.Contains("rc-switch", StringComparison.OrdinalIgnoreCase) ||
            sig.Name.Contains("HT6P20B", StringComparison.OrdinalIgnoreCase))
        {
            category = "rc-switch Relays & Sockets";
        }
        else if (sig.Name.Contains("CAME", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Nice", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Princeton", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Linear", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Chamberlain", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Holtek", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("SMC5326", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("PT2240", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("An-Motors", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Alutech", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Marantec", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Hormann", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("FAAC", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("BFT", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("Somfy", StringComparison.OrdinalIgnoreCase) ||
                 sig.Name.Contains("KeeLoq", StringComparison.OrdinalIgnoreCase))
        {
            category = "Gates & Garage Remotes";
        }

        double defaultFreq = (sig.Name.Contains("Linear", StringComparison.OrdinalIgnoreCase) ||
                              sig.Name.Contains("Chamberlain", StringComparison.OrdinalIgnoreCase))
            ? 315.0
            : 433.92;

        int syncMarkUs;
        int pilotMarkUs;
        int pilotSpaceUs = 0;
        bool isLowFirst;
        int bit0Mark, bit0Space, bit1Mark, bit1Space;

        if (sig.HasPilotPulseAfterSync)
        {
            syncMarkUs = 0;
            pilotMarkUs = shortUs;
            isLowFirst = true;
            syncSpaceUs = sig.Name.Contains("CAME", StringComparison.OrdinalIgnoreCase)
                ? 15000
                : Math.Max(12000, (int)sig.SyncMinUs);

            if (sig.LongHighIsOne)
            {
                bit0Space = longUs; bit0Mark = shortUs;
                bit1Space = shortUs; bit1Mark = longUs;
            }
            else
            {
                bit0Space = shortUs; bit0Mark = longUs;
                bit1Space = longUs; bit1Mark = shortUs;
            }
        }
        else
        {
            syncMarkUs = shortUs;
            pilotMarkUs = 0;
            isLowFirst = false;

            if (sig.LongHighIsOne)
            {
                bit0Mark = shortUs; bit0Space = longUs;
                bit1Mark = longUs; bit1Space = shortUs;
            }
            else
            {
                bit0Mark = longUs; bit0Space = shortUs;
                bit1Mark = shortUs; bit1Space = longUs;
            }
        }

        int defaultBits = sig.ValidBitLengths.Length > 0 ? sig.ValidBitLengths[0] : 24;

        string defaultHex = defaultBits switch
        {
            <= 10 => "0x2A1",
            12 => "0xABC",
            20 => "0xA5F01",
            24 => (sig.Name.Contains("Princeton") ? "0xCC24C1" : (sig.Name.Contains("EV1527") ? "0xA5F01D" : "0x123456")),
            32 => "0xDEADBEEF",
            36 => "0x123456789",
            39 => "0x123456789A",
            40 => "0x123456789A",
            52 => "0x123456789ABCD",
            56 => "0x123456789ABCDE",
            64 => "0x123456789ABCDEF0",
            66 => "0x123456789ABCDEF01",
            _ => "0x123456"
        };

        return new SignalTimingPreset(
            Id: sig.Name,
            DisplayName: $"{sig.Name} ({defaultBits}b) [OOK]",
            DefaultFrequencyMHz: defaultFreq,
            IsFsk: false,
            FskDeviationKHz: 0,
            SyncMarkUs: syncMarkUs,
            SyncSpaceUs: syncSpaceUs,
            Bit0MarkUs: bit0Mark,
            Bit0SpaceUs: bit0Space,
            Bit1MarkUs: bit1Mark,
            Bit1SpaceUs: bit1Space,
            TrailingGapUs: 0,
            DefaultBitLength: defaultBits,
            DefaultCodeHex: defaultHex,
            PilotMarkUs: pilotMarkUs,
            PilotSpaceUs: pilotSpaceUs,
            Category: category,
            IsLowFirst: isLowFirst,
            SignatureName: sig.Name
        );
    }

    public static IReadOnlyList<SignalTimingPreset> GetAllPresets()
    {
        var list = new List<SignalTimingPreset>();

        // 1. Digital FSK & Weather
        list.Add(new SignalTimingPreset(
            Id: "FSK_Manchester",
            DisplayName: "2-FSK Manchester (24-bit) [2-FSK]",
            DefaultFrequencyMHz: 433.92,
            IsFsk: true,
            FskDeviationKHz: 30.0,
            SyncMarkUs: 0,
            SyncSpaceUs: 0,
            Bit0MarkUs: 250,
            Bit0SpaceUs: 250,
            Bit1MarkUs: 250,
            Bit1SpaceUs: 250,
            TrailingGapUs: 0,
            DefaultBitLength: 24,
            DefaultCodeHex: "0xA5C30F",
            Category: "Digital FSK & Weather"
        ));

        list.Add(new SignalTimingPreset(
            Id: "FSK_NRZ",
            DisplayName: "2-FSK NRZ (32-bit) [2-FSK]",
            DefaultFrequencyMHz: 433.92,
            IsFsk: true,
            FskDeviationKHz: 30.0,
            SyncMarkUs: 0,
            SyncSpaceUs: 0,
            Bit0MarkUs: 200,
            Bit0SpaceUs: 200,
            Bit1MarkUs: 200,
            Bit1SpaceUs: 200,
            TrailingGapUs: 0,
            DefaultBitLength: 32,
            DefaultCodeHex: "0xDEADBEEF",
            Category: "Digital FSK & Weather"
        ));

        list.Add(new SignalTimingPreset(
            Id: "Acurite606",
            DisplayName: "AcuRite 606TX (32-bit PPM) [OOK]",
            DefaultFrequencyMHz: 433.92,
            IsFsk: false,
            FskDeviationKHz: 0,
            SyncMarkUs: 0,
            SyncSpaceUs: 8850,
            Bit0MarkUs: 800,
            Bit0SpaceUs: 1770,
            Bit1MarkUs: 800,
            Bit1SpaceUs: 3850,
            TrailingGapUs: 8850,
            DefaultBitLength: 32,
            DefaultCodeHex: "0x3E80771D",
            Category: "Digital FSK & Weather",
            SignatureName: "AcuRite 606TX"
        ));

        // 2. Dynamic Presets from Ingested Signatures
        foreach (var sig in ProtocolDecoderEngine.KnownSignatures)
        {
            if (string.Equals(sig.Name, "AcuRite 606TX", StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(FromProtocolSignature(sig));
        }

        // 3. Custom Raw PWM Matrix
        list.Add(new SignalTimingPreset(
            Id: "Custom",
            DisplayName: "Custom (Raw Bit Timings / PWM)",
            DefaultFrequencyMHz: 433.92,
            IsFsk: false,
            FskDeviationKHz: 30.0,
            SyncMarkUs: 400,
            SyncSpaceUs: 12000,
            Bit0MarkUs: 350,
            Bit0SpaceUs: 1050,
            Bit1MarkUs: 1050,
            Bit1SpaceUs: 350,
            TrailingGapUs: 0,
            DefaultBitLength: 24,
            DefaultCodeHex: "0x123456",
            Category: "Custom"
        ));

        return list;
    }

    public static SignalTimingPreset? FindPreset(string protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol))
            return null;

        var all = Presets;

        // Exact ID or DisplayName match
        var match = all.FirstOrDefault(p =>
            string.Equals(p.Id, protocol, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.DisplayName, protocol, StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;

        // Common shorthand/legacy aliases
        if (protocol.Equals("Princeton", StringComparison.OrdinalIgnoreCase))
            return all.FirstOrDefault(p => p.Id.StartsWith("Princeton", StringComparison.OrdinalIgnoreCase));
        if (protocol.Equals("NiceFlo", StringComparison.OrdinalIgnoreCase))
            return all.FirstOrDefault(p => p.Id.StartsWith("Nice FLO", StringComparison.OrdinalIgnoreCase));
        if (protocol.Equals("Came", StringComparison.OrdinalIgnoreCase))
            return all.FirstOrDefault(p => p.Id.Equals("CAME", StringComparison.OrdinalIgnoreCase));
        if (protocol.Equals("EV1527", StringComparison.OrdinalIgnoreCase))
            return all.FirstOrDefault(p => p.Id.Equals("EV1527", StringComparison.OrdinalIgnoreCase));

        // Prefix match
        return all.FirstOrDefault(p => p.Id.StartsWith(protocol, StringComparison.OrdinalIgnoreCase));
    }

    public static string ConvertToBitString(string codeInput, string format, int? bitLength = null)
    {
        if (string.IsNullOrWhiteSpace(codeInput))
            return bitLength.HasValue ? new string('0', bitLength.Value) : "0";

        string trimmed = codeInput.Trim();

        // If explicitly in binary mode or matches 0s and 1s only without 0x prefix
        if (format.Equals("BIN", StringComparison.OrdinalIgnoreCase) ||
            (!trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && trimmed.All(c => c == '0' || c == '1')))
        {
            string pure = new string(trimmed.Where(c => c == '0' || c == '1').ToArray());
            if (string.IsNullOrEmpty(pure)) pure = "0";
            if (bitLength.HasValue && pure.Length < bitLength.Value)
                pure = pure.PadLeft(bitLength.Value, '0');
            return pure;
        }

        // Hex wider than 64 bits: expand nibble by nibble
        string digits = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (digits.Length > 16 && digits.All(Uri.IsHexDigit))
        {
            string wide = string.Concat(digits.Select(c => Convert.ToString(Convert.ToInt32(c.ToString(), 16), 2).PadLeft(4, '0')));
            int wideLen = bitLength ?? wide.Length;
            wide = wide.PadLeft(wideLen, '0');
            return wide.Length > wideLen ? wide[^wideLen..] : wide;
        }

        // Hex or integer
        ulong val = ParseHexOrUlong(trimmed, 0);
        int targetLen = bitLength ?? Math.Max(1, trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? (trimmed.Length - 2) * 4
            : (int)Math.Ceiling(Math.Log2(val + 1)));

        if (targetLen <= 0) targetLen = 1;
        string bin = Convert.ToString((long)val, 2).PadLeft(targetLen, '0');
        if (bin.Length > targetLen)
            bin = bin[^targetLen..];
        return bin;
    }

    public static int[] GenerateCustomTimings(
        string bitString,
        int syncMarkUs,
        int syncSpaceUs,
        int bit0MarkUs,
        int bit0SpaceUs,
        int bit1MarkUs,
        int bit1SpaceUs,
        int trailingGapUs,
        int preambleRepeats = 0,
        int preambleMarkUs = 0,
        int preambleSpaceUs = 0,
        int pilotMarkUs = 0,
        int pilotSpaceUs = 0,
        bool isLowFirst = false)
    {
        var timings = new List<int>();

        // Alternating convention: [OFF, ON, OFF, ON...]
        if (isLowFirst)
        {
            // Framing style for pilot pulse after sync (CAME, Nice FLO, Holtek):
            // 1. Initial Sync LOW gap
            timings.Add(Math.Max(5000, syncSpaceUs));
            // 2. Pilot HIGH pulse
            timings.Add(Math.Max(50, pilotMarkUs));

            // 3. Bits: (LOW, HIGH) pairs
            for (int i = 0; i < bitString.Length; i++)
            {
                char bit = bitString[i];
                int space = (bit == '1') ? bit1SpaceUs : bit0SpaceUs;
                int mark = (bit == '1') ? bit1MarkUs : bit0MarkUs;

                if (i == bitString.Length - 1 && trailingGapUs > 0)
                {
                    timings.Add(space);
                    timings.Add(mark);
                    timings.Add(trailingGapUs);
                    return timings.ToArray();
                }

                timings.Add(space);
                timings.Add(mark);
            }

            return timings.ToArray();
        }

        // Standard high-first PWM framing:
        // Initial OFF
        if (syncMarkUs <= 0 && syncSpaceUs > 0 && preambleRepeats <= 0)
        {
            timings.Add(syncSpaceUs);
        }
        else
        {
            timings.Add(0); // 0 µs initial OFF
        }

        // 1. Preamble alternating pulses (e.g. 500µs HIGH, 500µs LOW x N)
        if (preambleRepeats > 0 && preambleMarkUs > 0)
        {
            for (int p = 0; p < preambleRepeats; p++)
            {
                timings.Add(preambleMarkUs);
                timings.Add(Math.Max(0, preambleSpaceUs));
            }
        }

        // 2. Sync pulse
        if (syncMarkUs > 0)
        {
            timings.Add(syncMarkUs);
            timings.Add(Math.Max(0, syncSpaceUs));
        }
        else if (syncSpaceUs > 0 && timings.Count > 1)
        {
            timings.Add(syncSpaceUs);
        }

        // 3. Pilot pulse
        if (pilotMarkUs > 0)
        {
            timings.Add(pilotMarkUs);
            timings.Add(Math.Max(0, pilotSpaceUs));
        }

        // 4. Bits: (HIGH, LOW) pairs
        for (int i = 0; i < bitString.Length; i++)
        {
            char bit = bitString[i];
            int mark = (bit == '1') ? bit1MarkUs : bit0MarkUs;
            int space = (bit == '1') ? bit1SpaceUs : bit0SpaceUs;

            if (i == bitString.Length - 1 && trailingGapUs > 0)
            {
                space += trailingGapUs;
            }

            timings.Add(mark);
            timings.Add(space);
        }

        return timings.ToArray();
    }

    /// <summary>The protocol signature (with its dissector field schema) a preset synthesizes from; null for the FSK demos and Custom.</summary>
    public static ProtocolSignature? FindSignatureForPreset(string presetId)
    {
        var preset = FindPreset(presetId);
        if (preset?.SignatureName == null)
            return null;
        var sig = ProtocolDecoderEngine.FindSignature(preset.SignatureName);
        return sig != null ? ProtocolDecoderEngine.EnsureDefaultDissectorSchema(sig) : null;
    }

    /// <summary>The preset that synthesizes from the named signature; null when the Signal Generator has none (drafts, unmatched packets).</summary>
    public static SignalTimingPreset? FindPresetForSignature(string? signatureName)
    {
        if (string.IsNullOrWhiteSpace(signatureName))
            return null;
        var matches = Presets
            .Where(p => string.Equals(p.SignatureName, signatureName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.FirstOrDefault(p => string.Equals(p.Id, signatureName, StringComparison.OrdinalIgnoreCase))
            ?? matches.FirstOrDefault();
    }

    /// <summary>
    /// Describes a signature-synthesized payload as a Signal Generator recipe, so a .sub saved by the Packet Analyzer
    /// can be opened with Edit in the Signal Generator. Null when no preset synthesizes from this signature.
    /// </summary>
    public static TcGeneratorMetadata? BuildGeneratorMetadata(
        ProtocolSignature sig,
        string bits,
        double frequencyMHz,
        bool isFsk,
        double fskDeviationKHz,
        int repeats,
        string fileName)
    {
        var preset = FindPresetForSignature(sig.Name);
        if (preset == null || string.IsNullOrEmpty(bits))
            return null;

        return new TcGeneratorMetadata
        {
            PresetId = preset.Id,
            FrequencyMHz = frequencyMHz,
            IsFsk = isFsk,
            FskDeviationKHz = fskDeviationKHz,
            InvertFsk = false,
            SyncMarkUs = preset.SyncMarkUs,
            SyncSpaceUs = preset.SyncSpaceUs,
            Bit0MarkUs = preset.Bit0MarkUs,
            Bit0SpaceUs = preset.Bit0SpaceUs,
            Bit1MarkUs = preset.Bit1MarkUs,
            Bit1SpaceUs = preset.Bit1SpaceUs,
            TrailingGapUs = preset.TrailingGapUs,
            PilotMarkUs = preset.PilotMarkUs,
            PilotSpaceUs = preset.PilotSpaceUs,
            // FIELDS keeps the payload as hex, like HEX
            CodeFormat = HasFieldSchema(FindSignatureForPreset(preset.Id)) ? "FIELDS" : "HEX",
            CodeInput = BinaryToHex(bits),
            BitLength = bits.Length,
            CustomFileName = System.IO.Path.GetFileNameWithoutExtension(fileName),
            Repeats = Math.Max(1, repeats)
        };
    }

    /// <summary>True when the signature carries an editable field schema that PackAndSynthesize can write.</summary>
    public static bool HasFieldSchema(ProtocolSignature? sig) => sig?.Fields is { Length: > 0 };

    /// <summary>Dissects a raw payload bitstring against a signature (fields, checksum validity) without a capture.</summary>
    public static DissectedPacketResult DissectBits(ProtocolSignature sig, string bits) =>
        PacketDissectorEngine.Dissect(new DecodedPacket
        {
            ProtocolName = sig.Name,
            IsKnownSignature = true,
            Binary = bits,
            Hex = BinaryToHex(bits),
            BitCount = bits.Length
        }, sig);

    /// <summary>
    /// Writes edited field values into a payload and recomputes its checksum, using the Packet Dissector's synthesis engine.
    /// A payload whose length the signature does not accept is packed at the signature's default length.
    /// </summary>
    public static string PackFields(ProtocolSignature sig, IReadOnlyDictionary<string, string> fieldValues, string baseBits) =>
        PacketDissectorEngine.PackAndSynthesize(sig, fieldValues, baseBits).Binary;

    /// <summary>Converts a bitstring of any length into a left-padded 0x-prefixed hex string.</summary>
    public static string BinaryToHex(string bits)
    {
        if (string.IsNullOrEmpty(bits)) return "0x0";
        string padded = bits.PadLeft((bits.Length + 3) / 4 * 4, '0');
        var sb = new System.Text.StringBuilder("0x", 2 + padded.Length / 4);
        for (int i = 0; i < padded.Length; i += 4)
            sb.Append(Convert.ToByte(padded.Substring(i, 4), 2).ToString("X"));
        return sb.ToString();
    }

    /// <summary>
    /// Synthesizes a preset's code verbatim (no checksum fix-up). Signature-backed presets use the same
    /// synthesizer as the Packet Dissector; bitLength overrides the preset's default payload length.
    /// </summary>
    public static (int[] Timings, string Label, ulong Code, bool IsFsk) PrepareSignal(string protocol, string codeInput, int? bitLength = null)
    {
        // 1. Specialized protocols
        if (string.Equals(protocol, "FSK_Manchester", StringComparison.OrdinalIgnoreCase))
        {
            ulong code = ParseHexOrUlong(codeInput, 0xA5C30FUL);
            return (GenerateManchesterTimings(code, 24, 250).ToArray(), $"2-FSK Manchester 0x{code:X6}", code, true);
        }
        if (string.Equals(protocol, "FSK_NRZ", StringComparison.OrdinalIgnoreCase))
        {
            ulong code = ParseHexOrUlong(codeInput, 0xDEADBEEFUL);
            return (GenerateFskNrzPacketTimings(code, 32, 200).ToArray(), $"2-FSK NRZ 0x{code:X8}", code, true);
        }
        if (string.Equals(protocol, "FSK_CAME", StringComparison.OrdinalIgnoreCase))
        {
            ulong code = ParseHexOrUlong(codeInput, 0xBB8UL);
            return (GenerateCameTimings((int)code).ToArray(), $"2-FSK CAME 0x{code:X3}", code, true);
        }

        // Direct Level1 proven timings for core remotes (only at their native payload length)
        if ((bitLength is null or 12) &&
            (string.Equals(protocol, "CAME", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(protocol, "CAME (12b) [OOK]", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(protocol, "CAME 12bit", StringComparison.OrdinalIgnoreCase)))
        {
            ulong code = ParseHexOrUlong(codeInput, 0xBB8UL);
            return (GenerateCameTimings((int)code).ToArray(), $"CAME 0x{code:X3}", code, false);
        }
        if ((bitLength is null or 24) &&
            (string.Equals(protocol, "Princeton", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(protocol, "Princeton (24b) [OOK]", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(protocol, "Princeton (PT2262)", StringComparison.OrdinalIgnoreCase)))
        {
            ulong code = ParseHexOrUlong(codeInput, 0xCC24C1UL);
            return (GeneratePrincetonTimings((int)code).ToArray(), $"Princeton 0x{code:X6}", code, false);
        }

        // 2. Ingested & Preset Protocols
        var preset = FindPreset(protocol);
        if (preset != null && preset.Id != "Custom")
        {
            int bits = bitLength is > 0 ? bitLength.Value : preset.DefaultBitLength;
            string bitStr = ConvertToBitString(codeInput, "HEX", bits);
            ulong code = 0;
            try { code = Convert.ToUInt64(bitStr, 2); } catch { }

            int hexDigits = Math.Max(1, (bits + 3) / 4);
            string hexVal = (code > 0 || bitStr.Length <= 64) ? code.ToString($"X{hexDigits}") : codeInput.Replace("0x", "");
            string label = $"{preset.Id} 0x{hexVal}";

            if (preset.SignatureName != null && ProtocolDecoderEngine.FindSignature(preset.SignatureName) is { } sig)
            {
                // Same synthesizer as Protocol Studio / Packet Dissector TX (sync, pilot, stop mark, gap-coded bits)
                return (PacketDissectorEngine.SynthesizeTimingsForSignature(sig, bitStr, repeats: 1), label, code, preset.IsFsk);
            }

            int[] timings = GenerateCustomTimings(
                bitStr,
                preset.SyncMarkUs,
                preset.SyncSpaceUs,
                preset.Bit0MarkUs,
                preset.Bit0SpaceUs,
                preset.Bit1MarkUs,
                preset.Bit1SpaceUs,
                preset.TrailingGapUs,
                pilotMarkUs: preset.PilotMarkUs,
                pilotSpaceUs: preset.PilotSpaceUs,
                isLowFirst: preset.IsLowFirst);

            return (timings, label, code, preset.IsFsk);
        }

        // 3. Fallback to CAME
        ulong fallbackCode = ParseHexOrUlong(codeInput, 0xBB8UL);
        return (GenerateCameTimings((int)fallbackCode).ToArray(), $"CAME 0x{fallbackCode:X3}", fallbackCode, false);
    }
}

