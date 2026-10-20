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

    public static string GetGeneratorPlaceholder(string protocol) => protocol switch
    {
        "Princeton" => "0xCC24C1",
        "NiceFlo" => "0xABC",
        "EV1527" => "0xA5F01D",
        _ => "0xBB8"
    };

    public static (int[] Timings, string Label, int Code) PrepareSignal(string protocol, string codeInput)
    {
        int defaultCode = protocol switch
        {
            "Princeton" => 0xCC24C1,
            "NiceFlo" => 0xABC,
            "EV1527" => 0xA5F01D,
            _ => 0xBB8
        };

        int maxVal = protocol switch
        {
            "Princeton" or "EV1527" => 0xFFFFFF,
            _ => 0xFFF
        };

        int hexDigits = protocol switch
        {
            "Princeton" or "EV1527" => 6,
            _ => 3
        };

        int code = ParseHexOrInt(codeInput, defaultCode);
        code = Math.Clamp(code, 0, maxVal);

        int[] timings = protocol switch
        {
            "Princeton" => GeneratePrincetonTimings(code).ToArray(),
            "NiceFlo" => GenerateNiceFloTimings(code, 12).ToArray(),
            "EV1527" => GenerateEv1527Timings(code).ToArray(),
            _ => GenerateCameTimings(code).ToArray()
        };

        string protoName = protocol switch
        {
            "Princeton" => "Princeton",
            "NiceFlo" => "Nice FLO",
            "EV1527" => "EV1527",
            _ => "CAME"
        };

        string protocolLabel = $"{protoName} 0x{code.ToString($"X{hexDigits}")}";
        return (timings, protocolLabel, code);
    }
}
