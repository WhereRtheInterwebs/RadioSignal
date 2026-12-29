using System;
using System.IO;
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

        var pipeline = new RadioPipeline(433.92, () => null);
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

        var pipeline = new RadioPipeline(433.92, () => null);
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

        var pipeline = new RadioPipeline(27.145, () => null);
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

    [Fact]
    public void TestCustomFskInvertPolarity()
    {
        int[] timings = SignalGeneratorHelper.GenerateCustomTimings(
            bitString: "1010",
            syncMarkUs: 0,
            syncSpaceUs: 0,
            bit0MarkUs: 300,
            bit0SpaceUs: 300,
            bit1MarkUs: 300,
            bit1SpaceUs: 300,
            trailingGapUs: 0);

        var pipeline = new RadioPipeline(433.92, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        pipeline.DsoSettings.InvertFskPolarity = false;

        var frameNorm = pipeline.InjectSyntheticBurst(
            timings,
            "Normal 2-FSK",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.1,
            repeats: 1,
            isFsk: true,
            fskDeviationKHz: 30.0,
            invertFsk: false,
            leadInMs: 1.0);

        var frameInv = pipeline.InjectSyntheticBurst(
            timings,
            "Inverted 2-FSK",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.1,
            repeats: 1,
            isFsk: true,
            fskDeviationKHz: 30.0,
            invertFsk: true,
            leadInMs: 1.0);

        // Find the peak frequency during the initial mark burst
        var normPeak = frameNorm.Slicer.BurstWindowEnvelope.Max(p => p.y);
        var normMin = frameNorm.Slicer.BurstWindowEnvelope.Min(p => p.y);
        var invPeak = frameInv.Slicer.BurstWindowEnvelope.Max(p => p.y);
        var invMin = frameInv.Slicer.BurstWindowEnvelope.Min(p => p.y);

        _output.WriteLine($"Normal: Peak={normPeak:F1} kHz, Min={normMin:F1} kHz, StartMs={frameNorm.Slicer.BurstStartMs} ms");
        _output.WriteLine($"Inverted: Peak={invPeak:F1} kHz, Min={invMin:F1} kHz, StartMs={frameInv.Slicer.BurstStartMs} ms");

        // Verify both normal and inverted start at 0.0 ms (preserving the 1 ms flatline lead-in)
        Assert.Equal(0.0, frameNorm.Slicer.BurstStartMs);
        Assert.Equal(0.0, frameInv.Slicer.BurstStartMs);
        Assert.Equal(frameNorm.Slicer.BurstWindowEnvelope[0].x, frameInv.Slicer.BurstWindowEnvelope[0].x);

        // Lead-in flatline (at 0.5 ms) should be near 0 kHz in both
        var normLeadIn = frameNorm.Slicer.BurstWindowEnvelope.First(p => p.x >= 0.5);
        var invLeadIn = frameInv.Slicer.BurstWindowEnvelope.First(p => p.x >= 0.5);
        Assert.InRange(Math.Abs(normLeadIn.y), 0.0, 5.0);
        Assert.InRange(Math.Abs(invLeadIn.y), 0.0, 5.0);

        // At 1.1 ms (after 1 ms lead-in), the first timing interval (Mark) is active:
        // In normal it pulls high frequency (+30 kHz), in inverted it pulls low frequency (-30 kHz)
        var normBurstSample = frameNorm.Slicer.BurstWindowEnvelope.First(p => p.x >= 1.1);
        var invBurstSample = frameInv.Slicer.BurstWindowEnvelope.First(p => p.x >= 1.1);

        _output.WriteLine($"Sample at {normBurstSample.x:F3}ms: Normal={normBurstSample.y:F1} kHz, Inverted={invBurstSample.y:F1} kHz");

        Assert.True(normBurstSample.y > 15.0, $"Expected normal mark to pull positive frequency, got {normBurstSample.y:F1} kHz");
        Assert.True(invBurstSample.y < -15.0, $"Expected inverted mark to pull negative frequency, got {invBurstSample.y:F1} kHz");
    }

    [Fact]
    public void TestCustomFskMetadataWithInvert()
    {
        var meta = new TcGeneratorMetadata
        {
            PresetId = "Custom",
            FrequencyMHz = 433.92,
            IsFsk = true,
            FskDeviationKHz = 40.0,
            InvertFsk = true
        };

        Assert.True(meta.InvertFsk);
        Assert.True(meta.IsFsk);
        Assert.Equal(40.0, meta.FskDeviationKHz);
    }

    [Fact]
    public void FskTraceHasNoSpikeWhereCarrierDrops()
    {
        var prep = SignalGeneratorHelper.PrepareSignal("FSK_Manchester", "0xA5C30F");

        var pipeline = new RadioPipeline(433.92, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        pipeline.DsoSettings.ZoomWindowMs = 30.0;
        var frame = pipeline.InjectSyntheticBurst(
            prep.Timings,
            "2-FSK Manchester",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.8,
            repeats: 1,
            isFsk: true,
            fskDeviationKHz: 30.0,
            leadInMs: 1.0,
            leadOutMs: 50.0);

        // Noise samples just past the carrier's end used to read as a -124 kHz spike
        foreach (var trace in new[] { frame.Slicer.BurstWindowEnvelope, frame.Slicer.FullCaptureEnvelope })
        {
            Assert.InRange(trace.Min(p => p.y), -40.0, -20.0);
            Assert.InRange(trace.Max(p => p.y), 20.0, 40.0);
        }
    }

    [Fact]
    public void GeneratedSubFileKeepsExactFskDeviation()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rs_fskdev_" + Guid.NewGuid().ToString("N"));
        try
        {
            var prep = SignalGeneratorHelper.PrepareSignal("FSK_Manchester", "0xA5C30F");
            string path = CaptureManager.ExportFlipperSubFileFromAlternating(
                prep.Timings,
                433.92,
                repeats: 1,
                customName: "fsk30",
                directory: dir,
                isFsk: true,
                fskDeviationKHz: 30.0,
                generatorOptions: new TcGeneratorMetadata { PresetId = "FSK_Manchester", IsFsk = true, FskDeviationKHz = 30.0 });

            // The Flipper preset can only say 47.6 kHz; the sidecar carries the real 30 kHz
            Assert.Contains("FuriHalSubGhzPreset2FSKDev476Async", File.ReadAllText(path));
            var sub = CaptureManager.ImportFlipperSubFile(path);
            Assert.True(sub.IsFsk);
            Assert.Equal(30.0, sub.FskDeviationKHz);

            // Without a sidecar (e.g. a file from a real Flipper) the preset value still applies
            File.Delete(path + ".json");
            Assert.Equal(47.6, CaptureManager.ImportFlipperSubFile(path).FskDeviationKHz);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void InvertedFskSaveBakesInversionIntoTimings()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rs_fskinv_" + Guid.NewGuid().ToString("N"));
        try
        {
            var prep = SignalGeneratorHelper.PrepareSignal("FSK_Manchester", "0xA5C30F");
            string path = CaptureManager.ExportFlipperSubFileFromAlternating(
                prep.Timings,
                433.92,
                repeats: 1,
                customName: "fskinv",
                directory: dir,
                isFsk: true,
                fskDeviationKHz: 30.0,
                invertFsk: true,
                generatorOptions: new TcGeneratorMetadata { PresetId = "FSK_Manchester", IsFsk = true, FskDeviationKHz = 30.0, InvertFsk = true });

            // The generator's toggle is kept so Edit can rebuild the same signal
            Assert.True(CaptureManager.TryLoadMetadata(path)!.GeneratorOptions!.InvertFsk);

            var pipeline = new RadioPipeline(433.92, () => null);
            pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
            var onScreen = pipeline.InjectSyntheticBurst(
                prep.Timings, "on screen", 0.0, 0.1, 1, isFsk: true, fskDeviationKHz: 30.0, invertFsk: true, leadInMs: 1.0, leadOutMs: 10.0);

            var sub = CaptureManager.ImportFlipperSubFile(path);
            Assert.False(sub.InvertFsk);
            var reloaded = pipeline.InjectSyntheticBurst(
                sub.AlternatingTimingsUs, "reloaded", 0.0, 0.1, 1, isFsk: true, fskDeviationKHz: sub.FskDeviationKHz, invertFsk: false, leadInMs: 1.0, leadOutMs: 10.0);

            // Played back without inversion, the file reproduces the inverted waveform that was on screen
            var expected = onScreen.Slicer.Pulses;
            var actual = reloaded.Slicer.Pulses;
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].IsHigh, actual[i].IsHigh);
                Assert.InRange(actual[i].DurationUs, expected[i].DurationUs - 20, expected[i].DurationUs + 20);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
