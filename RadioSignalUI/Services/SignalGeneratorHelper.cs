using System;
using System.Globalization;
using System.Linq;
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

    public static string GetGeneratorPlaceholder(string protocol) => protocol switch
    {
        "Princeton" => "0xCC24C1",
        "NiceFlo" => "0xABC",
        "EV1527" => "0xA5F01D",
        "Acurite606" => "0x3E80771D",
        "FSK_Manchester" => "0xA5C30F",
        "FSK_NRZ" => "0xDEADBEEF",
        "FSK_CAME" => "0xBB8",
        _ => "0xBB8"
    };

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
        int PilotSpaceUs = 0
    );

    public static readonly SignalTimingPreset[] Presets = new[]
    {
        new SignalTimingPreset(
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
            DefaultCodeHex: "0xA5C30F"
        ),
        new SignalTimingPreset(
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
            DefaultCodeHex: "0xDEADBEEF"
        ),
        new SignalTimingPreset(
            Id: "Came",
            DisplayName: "CAME (12-bit) [OOK]",
            DefaultFrequencyMHz: 433.92,
            IsFsk: false,
            FskDeviationKHz: 0,
            SyncMarkUs: 0,
            SyncSpaceUs: 15000,
            Bit0MarkUs: 334,
            Bit0SpaceUs: 667,
            Bit1MarkUs: 664,
            Bit1SpaceUs: 343,
            TrailingGapUs: 0,
            DefaultBitLength: 12,
            DefaultCodeHex: "0xBB8",
            PilotMarkUs: 321,
            PilotSpaceUs: 0
        ),
        new SignalTimingPreset(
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
            PilotMarkUs: 0,
            PilotSpaceUs: 0
        ),
        new SignalTimingPreset(
            Id: "EV1527",
            DisplayName: "EV1527 (24-bit) [OOK]",
            DefaultFrequencyMHz: 433.92,
            IsFsk: false,
            FskDeviationKHz: 0,
            SyncMarkUs: 350,
            SyncSpaceUs: 10850,
            Bit0MarkUs: 350,
            Bit0SpaceUs: 1050,
            Bit1MarkUs: 1050,
            Bit1SpaceUs: 350,
            TrailingGapUs: 0,
            DefaultBitLength: 24,
            DefaultCodeHex: "0xA5F01D",
            PilotMarkUs: 0,
            PilotSpaceUs: 0
        ),
        new SignalTimingPreset(
            Id: "NiceFlo",
            DisplayName: "Nice FLO (12-bit) [OOK]",
            DefaultFrequencyMHz: 433.92,
            IsFsk: false,
            FskDeviationKHz: 0,
            SyncMarkUs: 0,
            SyncSpaceUs: 25200,
            Bit0MarkUs: 1400,
            Bit0SpaceUs: 700,
            Bit1MarkUs: 700,
            Bit1SpaceUs: 1400,
            TrailingGapUs: 0,
            DefaultBitLength: 12,
            DefaultCodeHex: "0xABC",
            PilotMarkUs: 700,
            PilotSpaceUs: 0
        ),
        new SignalTimingPreset(
            Id: "Princeton",
            DisplayName: "Princeton / PT2262 (24-bit) [OOK]",
            DefaultFrequencyMHz: 433.92,
            IsFsk: false,
            FskDeviationKHz: 0,
            SyncMarkUs: 400,
            SyncSpaceUs: 12400,
            Bit0MarkUs: 390,
            Bit0SpaceUs: 1170,
            Bit1MarkUs: 1170,
            Bit1SpaceUs: 390,
            TrailingGapUs: 0,
            DefaultBitLength: 24,
            DefaultCodeHex: "0xCC24C1",
            PilotMarkUs: 0,
            PilotSpaceUs: 0
        ),
        new SignalTimingPreset(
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
            PilotMarkUs: 0,
            PilotSpaceUs: 0
        )
    };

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
        int pilotSpaceUs = 0)
    {
        var timings = new List<int>();

        // Alternating convention: [OFF, ON, OFF, ON...]
        // If there's an initial pre-sync space without sync mark or preamble:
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
            // Sync space after preamble
            timings.Add(syncSpaceUs);
        }

        // 3. Pilot pulse
        if (pilotMarkUs > 0)
        {
            timings.Add(pilotMarkUs);
            timings.Add(Math.Max(0, pilotSpaceUs));
        }

        // 4. Bits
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

    public static (int[] Timings, string Label, ulong Code, bool IsFsk) PrepareSignal(string protocol, string codeInput)
    {
        ulong defaultCode = protocol switch
        {
            "Princeton" => 0xCC24C1UL,
            "NiceFlo" => 0xABCUL,
            "EV1527" => 0xA5F01DUL,
            "Acurite606" => 0x3E80771DUL,
            "FSK_Manchester" => 0xA5C30FUL,
            "FSK_NRZ" => 0xDEADBEEFUL,
            "FSK_CAME" => 0xBB8UL,
            _ => 0xBB8UL
        };

        ulong maxVal = protocol switch
        {
            "FSK_NRZ" or "Acurite606" => 0xFFFFFFFFUL,
            "Princeton" or "EV1527" or "FSK_Manchester" => 0xFFFFFFUL,
            _ => 0xFFFUL
        };

        int hexDigits = protocol switch
        {
            "FSK_NRZ" or "Acurite606" => 8,
            "Princeton" or "EV1527" or "FSK_Manchester" => 6,
            _ => 3
        };

        ulong code = ParseHexOrUlong(codeInput, defaultCode);
        if (code > maxVal) code = maxVal;

        bool isFsk = protocol.StartsWith("FSK_", StringComparison.OrdinalIgnoreCase);

        int[] timings = protocol switch
        {
            "Princeton" => GeneratePrincetonTimings((int)code).ToArray(),
            "NiceFlo" => GenerateNiceFloTimings((int)code, 12).ToArray(),
            "EV1527" => GenerateEv1527Timings((int)code).ToArray(),
            "Acurite606" => GenerateAcurite606RawTimings(code).ToArray(),
            "FSK_Manchester" => GenerateManchesterTimings(code, 24, 250).ToArray(),
            "FSK_NRZ" => GenerateFskNrzPacketTimings(code, 32, 200).ToArray(),
            "FSK_CAME" => GenerateCameTimings((int)code).ToArray(),
            _ => GenerateCameTimings((int)code).ToArray()
        };

        string protoName = protocol switch
        {
            "Princeton" => "Princeton",
            "NiceFlo" => "Nice FLO",
            "EV1527" => "EV1527",
            "Acurite606" => "AcuRite 606TX",
            "FSK_Manchester" => "2-FSK Manchester",
            "FSK_NRZ" => "2-FSK NRZ",
            "FSK_CAME" => "2-FSK CAME",
            _ => "CAME"
        };

        string protocolLabel = $"{protoName} 0x{code.ToString($"X{hexDigits}")}";
        return (timings, protocolLabel, code, isFsk);
    }
}
