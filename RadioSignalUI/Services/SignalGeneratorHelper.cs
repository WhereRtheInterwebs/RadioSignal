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
        "FSK_Manchester" => "0xA5C30F",
        "FSK_NRZ" => "0xDEADBEEF",
        "FSK_CAME" => "0xBB8",
        _ => "0xBB8"
    };

    public static (int[] Timings, string Label, ulong Code, bool IsFsk) PrepareSignal(string protocol, string codeInput)
    {
        ulong defaultCode = protocol switch
        {
            "Princeton" => 0xCC24C1UL,
            "NiceFlo" => 0xABCUL,
            "EV1527" => 0xA5F01DUL,
            "FSK_Manchester" => 0xA5C30FUL,
            "FSK_NRZ" => 0xDEADBEEFUL,
            "FSK_CAME" => 0xBB8UL,
            _ => 0xBB8UL
        };

        ulong maxVal = protocol switch
        {
            "FSK_NRZ" => 0xFFFFFFFFUL,
            "Princeton" or "EV1527" or "FSK_Manchester" => 0xFFFFFFUL,
            _ => 0xFFFUL
        };

        int hexDigits = protocol switch
        {
            "FSK_NRZ" => 8,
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
            "FSK_Manchester" => "2-FSK Manchester",
            "FSK_NRZ" => "2-FSK NRZ",
            "FSK_CAME" => "2-FSK CAME",
            _ => "CAME"
        };

        string protocolLabel = $"{protoName} 0x{code.ToString($"X{hexDigits}")}";
        return (timings, protocolLabel, code, isFsk);
    }
}
