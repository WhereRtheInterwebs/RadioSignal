using System;
using System.Linq;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignalUI.Services;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

public class CustomFskTests
{
    private readonly ITestOutputHelper _output;

    public CustomFskTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void TestCustomFskSlicerOutput()
    {
        // Custom 2-FSK timings with trailingGapUs = 0
        int[] timings = SignalGeneratorHelper.GenerateCustomTimings(
            bitString: "10101010",
            syncMarkUs: 0,
            syncSpaceUs: 0,
            bit0MarkUs: 250,
            bit0SpaceUs: 250,
            bit1MarkUs: 250,
            bit1SpaceUs: 250,
            trailingGapUs: 0,
            preambleRepeats: 0,
            preambleMarkUs: 0,
            preambleSpaceUs: 0,
            pilotMarkUs: 0,
            pilotSpaceUs: 0);

        _output.WriteLine($"Timings ({timings.Length}): " + string.Join(", ", timings));

        var pipeline = new RadioPipeline(433.92);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        var frame = pipeline.InjectSyntheticBurst(
            timings,
            "Custom 2-FSK",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.8,
            repeats: 1,
            isFsk: true,
            fskDeviationKHz: 30.0);

        _output.WriteLine($"Slicer Pulses ({frame.Slicer.Pulses.Length}):");
        foreach (var p in frame.Slicer.Pulses)
        {
            _output.WriteLine($"  IsHigh: {p.IsHigh}, DurationUs: {p.DurationUs:F1}, StartMs: {p.StartTimeMs:F3}, EndMs: {p.EndTimeMs:F3}");
        }

        var firstPulse = frame.Slicer.Pulses.First();
        Assert.True(firstPulse.IsHigh);
        Assert.True(firstPulse.StartTimeMs <= 0.05, $"Expected first pulse to start near 0.0ms, but was {firstPulse.StartTimeMs:F3}ms");

        var lastPulse = frame.Slicer.Pulses.Last();
        Assert.False(lastPulse.IsHigh);
        // Without tail guard, last bit space should be around 250 us, not holding low for milliseconds
        Assert.InRange(lastPulse.DurationUs, 200, 300);
    }

    [Fact]
    public void TestCustomFskWithTailGuard()
    {
        // Custom 2-FSK timings with trailingGapUs = 4000
        int[] timings = SignalGeneratorHelper.GenerateCustomTimings(
            bitString: "10101010",
            syncMarkUs: 0,
            syncSpaceUs: 0,
            bit0MarkUs: 250,
            bit0SpaceUs: 250,
            bit1MarkUs: 250,
            bit1SpaceUs: 250,
            trailingGapUs: 4000,
            preambleRepeats: 0,
            preambleMarkUs: 0,
            preambleSpaceUs: 0,
            pilotMarkUs: 0,
            pilotSpaceUs: 0);

        var pipeline = new RadioPipeline(433.92);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        var frame = pipeline.InjectSyntheticBurst(
            timings,
            "Custom 2-FSK with Tail Guard",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.8,
            repeats: 1,
            isFsk: true,
            fskDeviationKHz: 30.0);

        _output.WriteLine($"Slicer Pulses With Tail Guard ({frame.Slicer.Pulses.Length}):");
        foreach (var p in frame.Slicer.Pulses)
        {
            _output.WriteLine($"  IsHigh: {p.IsHigh}, DurationUs: {p.DurationUs:F1}, StartMs: {p.StartTimeMs:F3}, EndMs: {p.EndTimeMs:F3}");
        }
        var lastPulse = frame.Slicer.Pulses.Last();
        Assert.False(lastPulse.IsHigh);
        // Should be around 250 + 4000 = 4250 us
        Assert.InRange(lastPulse.DurationUs, 4100, 4400);
    }

    [Fact]
    public void TestCarForwardSubParsingAndSlicing()
    {
        string[] lines = new[]
        {
            "Filetype: Flipper SubGhz RAW File",
            "Version: 1",
            "Frequency: 27145000",
            "Preset: FuriHalSubGhzPreset2FSKDev476Async",
            "Protocol: RAW",
            "RAW_Data: 1400 -460 1400 -460 1400 -460 1400 -460 460 -460 460 -460 460 -460 460 -460 460 -460 460 -460 460 -460 460 -460 460 -460 460 -460"
        };

        var sub = CaptureManager.ParseFlipperSubContent(lines);
        _output.WriteLine($"Car Forward Parsed Timings ({sub.AlternatingTimingsUs.Length}): " + string.Join(", ", sub.AlternatingTimingsUs));

        // Index 0 should be 0 (0us initial OFF), NOT 5000us!
        Assert.Equal(0, sub.AlternatingTimingsUs[0]);
        // Index 1 should be the first pulse 1400us
        Assert.Equal(1400, sub.AlternatingTimingsUs[1]);

        var pipeline = new RadioPipeline(27.145);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        var frame = pipeline.InjectSyntheticBurst(
            sub.AlternatingTimingsUs,
            "Car Forward",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.8,
            repeats: 1,
            isFsk: true,
            fskDeviationKHz: sub.FskDeviationKHz,
            leadInMs: 0.0,
            leadOutMs: 0.0);

        _output.WriteLine($"Car Forward Pulses ({frame.Slicer.Pulses.Length}):");
        foreach (var p in frame.Slicer.Pulses)
        {
            _output.WriteLine($"  IsHigh: {p.IsHigh}, DurationUs: {p.DurationUs:F1}, StartMs: {p.StartTimeMs:F3}, EndMs: {p.EndTimeMs:F3}");
        }

        var firstPulse = frame.Slicer.Pulses.First();
        Assert.True(firstPulse.IsHigh);
        Assert.InRange(firstPulse.DurationUs, 1350, 1450);
        Assert.True(firstPulse.StartTimeMs <= 0.05, $"Expected first pulse at 0.0ms, got {firstPulse.StartTimeMs:F3}ms");
    }
}
