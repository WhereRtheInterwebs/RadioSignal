using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RadioSignal.Diagnostics;
using RadioSignal.Hardware;

namespace RadioSignalProbe.Host;

/// <summary>
/// <c>radiosignal-probe bench</c>: the Android app's developer tests (<see cref="ProbeBenchmarks"/>) on this machine,
/// so a board's numbers compare with a phone's. The radios must be free: stop the probe service first.
/// </summary>
internal static class BenchCommand
{
    public const string Help = """
          radiosignal-probe bench [all]            Every test below that fits the radios plugged in (stop the service first)
          radiosignal-probe bench dsp|fft|copy     One CPU benchmark (no radio)
          radiosignal-probe bench packedbench [MSPS]
          radiosignal-probe bench rx hackrf|rtl <MSPS> [channel]
          radiosignal-probe bench packed hackrf|rtl <MSPS> <channels>
        """;

    private static readonly ProbeBenchmarks Bench = new(Log);

    public static bool Accepts(IReadOnlyList<string> words) => words.Count >= 1 && words[0] == "bench";

    public static int Run(IReadOnlyList<string> words, string? serial)
    {
        string test = words.Count > 1 ? words[1].ToLowerInvariant() : "all";
        double Rate(int i, double fallback) =>
            words.Count > i ? double.Parse(words[i], CultureInfo.InvariantCulture) : fallback;
        Environment_();
        switch (test)
        {
            case "all": return All(serial);
            case "dsp": Bench.DspBenchmark(); break;
            case "fft": Bench.FftBenchmark(); break;
            case "copy": Bench.CopyBenchmark(); break;
            case "packedbench": Bench.PackedBenchmark(Rate(2, 20)); break;
            case "rx" when words.Count >= 4:
            {
                using var radio = Open(words[2], serial);
                if (radio == null) return 1;
                Bench.RxTest(radio, Rate(3, 0), words.Count > 4 && words[4] == "channel");
                break;
            }
            case "packed" when words.Count >= 5:
            {
                using var radio = Open(words[2], serial);
                if (radio == null) return 1;
                Bench.PackedRxTest(radio, Rate(3, 0), int.Parse(words[4], CultureInfo.InvariantCulture));
                break;
            }
            default:
                Console.Error.WriteLine("Unknown bench test.\n" + Help);
                return 2;
        }
        Thermal();
        return 0;
    }

    /// <summary>The CPU benchmarks, then each radio's set from the phone's Developer card, plus the HackRF at the
    /// low rates a Pi-class board would really run it.</summary>
    private static int All(string? serial)
    {
        Step(Bench.DspBenchmark);
        Step(() => Bench.PackedBenchmark(20));
        Step(() => Bench.PackedBenchmark(2.4));
        Step(Bench.FftBenchmark);
        Step(Bench.CopyBenchmark);

        using (var hackrf = Open("hackrf", serial, quiet: true))
        {
            if (hackrf != null)
            {
                foreach (double rate in new[] { 2.4, 10, 20 })
                    Step(() => Bench.RxTest(hackrf, rate, channelize: false));
                foreach (double rate in new[] { 2.4, 10, 20 })
                    Step(() => Bench.RxTest(hackrf, rate, channelize: true));
                Step(() => Bench.PackedRxTest(hackrf, 2.4, 5));
                Step(() => Bench.PackedRxTest(hackrf, 10, 5));
                Step(() => Bench.PackedRxTest(hackrf, 20, 5));
                Step(() => Bench.PackedRxTest(hackrf, 20, 25));
            }
        }
        using (var rtl = Open("rtl", serial, quiet: true))
        {
            if (rtl != null)
            {
                foreach (double rate in new[] { 2.4, 3.2 })
                    Step(() => Bench.RxTest(rtl, rate, channelize: false));
                Step(() => Bench.RxTest(rtl, 2.4, channelize: true));
                Step(() => Bench.RxTest(rtl, 3.2, channelize: true));
                Step(() => Bench.PackedRxTest(rtl, 2.4, 5));
                Step(() => Bench.PackedRxTest(rtl, 2.4, 10));
            }
        }
        return 0;
    }

    /// <summary>One test, logging its failure instead of ending the run (a radio may refuse a rate).</summary>
    private static void Step(Action test)
    {
        try { test(); }
        catch (Exception ex) { Log($"  failed: {ex.Message}\n"); }
        Thermal();
    }

    private static IRadioDevice? Open(string kind, string? serial, bool quiet = false)
    {
        Func<string, bool>? skip = serial is { Length: > 0 } s ? id => !id.EndsWith(s, StringComparison.OrdinalIgnoreCase) : null;
        try
        {
            IRadioDevice? radio = kind.ToLowerInvariant() switch
            {
                "hackrf" => HackRfDevice.OpenFirst(skip),
                "rtl" or "rtlsdr" or "rtl-sdr" => RtlSdrDevice.IsLibraryAvailable ? RtlSdrDevice.OpenFirst(skip) : null,
                _ => throw new ArgumentException($"Unknown radio \"{kind}\": hackrf or rtl."),
            };
            if (radio == null)
                Log($"No free {kind} (not plugged in, or the probe service has it: sudo systemctl stop radiosignal-probe).\n");
            else
                Log($"Opened {radio.Description}\n");
            return radio;
        }
        catch (Exception ex) when (quiet)
        {
            Log($"Can't open {kind}: {ex.Message}\n");
            return null;
        }
    }

    private static void Environment_()
    {
        string model = OperatingSystem.IsLinux() && File.Exists("/proc/device-tree/model")
            ? File.ReadAllText("/proc/device-tree/model").TrimEnd('\0', '\n')
            : Environment.MachineName;
        Log($"radiosignal-probe {ProbeUpdater.Version} bench on {model}");
        Log($"  {RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} cores, " +
            $"{RuntimeInformation.FrameworkDescription}, Vector128 {(Vector128.IsHardwareAccelerated ? "accelerated" : "not accelerated")}");
        Log($"  libhackrf {Try(() => HackRfDevice.LibraryRelease)}, librtlsdr {(RtlSdrDevice.IsLibraryAvailable ? "present" : "missing")}");
        Thermal();
        Log("");
    }

    /// <summary>On Linux: the SoC temperature, clock and (on a Pi) whether it throttled, since a Pi 3 slows itself
    /// past ~80 °C and would make later tests look slower than they are.</summary>
    private static void Thermal()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var parts = new List<string>();
        if (Read("/sys/class/thermal/thermal_zone0/temp") is { } milli && double.TryParse(milli, CultureInfo.InvariantCulture, out double t))
            parts.Add($"{t / 1000:0.0} °C");
        if (Read("/sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq") is { } khz && double.TryParse(khz, CultureInfo.InvariantCulture, out double f))
            parts.Add($"cpufreq {f / 1000:0} MHz");
        // A Pi's supply monitor (rpi_volt): under 4.63 V the firmware holds the ARM clock at 600 MHz, while cpufreq
        // still reports the clock it asked for. A HackRF on a Pi 3's own USB ports is enough to cause it.
        foreach (string hwmon in Directory.Exists("/sys/class/hwmon") ? Directory.EnumerateDirectories("/sys/class/hwmon") : [])
            if (Read(Path.Combine(hwmon, "name")) == "rpi_volt" && Read(Path.Combine(hwmon, "in0_lcrit_alarm")) is { } alarm)
                parts.Add(alarm == "1" ? "UNDER-VOLTAGE: the CPU runs at 600 MHz, results are low" : "supply ok");
        if (parts.Count > 0)
            Log($"  [{string.Join(", ", parts)}]");
    }

    private static string? Read(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch (Exception) { return null; }
    }

    private static string Try(Func<string> get)
    {
        try { return get(); }
        catch (Exception ex) { return $"unavailable ({ex.Message})"; }
    }

    private static void Log(string line) => Console.WriteLine(line);
}
