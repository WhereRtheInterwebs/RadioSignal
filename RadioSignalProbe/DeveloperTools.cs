using RadioSignal.Diagnostics;
using RadioSignal.Hardware;

namespace RadioSignalProbe;

/// <summary>
/// Developer tools: throughput tests and DSP benchmarks from the app's bring-up on the phone. Hidden from the normal
/// screen; tap the version in Settings seven times to show the Developer card. The tests themselves are
/// <see cref="ProbeBenchmarks"/> in the shared library, which the Windows / Linux probe's <c>bench</c> command runs too.
/// </summary>
public partial class MainActivity
{
    private static readonly ProbeBenchmarks Bench = new(Log);

    private static IRadioDevice BenchRadio => _radio ?? throw new InvalidOperationException("Connect the radio first.");

    private static void RxTest(double rateMHz, bool channelize) => Bench.RxTest(BenchRadio, rateMHz, channelize);
    private static void PackedRxTest(double rateMHz, int channels) => Bench.PackedRxTest(BenchRadio, rateMHz, channels);
    private static void FftBenchmark() => Bench.FftBenchmark();
    private static void PackedBenchmark() => Bench.PackedBenchmark();
    private static void PackedBenchmark(double rateMHz) => Bench.PackedBenchmark(rateMHz);
    private static void DspBenchmark() => Bench.DspBenchmark();
    private static void ChannelizerSoak(int mode) => Bench.ChannelizerSoak(mode);
    private static void CopyBenchmark() => Bench.CopyBenchmark();
}
