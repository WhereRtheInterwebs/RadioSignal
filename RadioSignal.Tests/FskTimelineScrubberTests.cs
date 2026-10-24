using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RadioSignal.Capture;
using RadioSignalUI.Services;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

public class FskTimelineScrubberTests : IDisposable
{
    private readonly string _testDir;
    private readonly ITestOutputHelper _output;

    public FskTimelineScrubberTests(ITestOutputHelper output)
    {
        _output = output;
        _testDir = Path.Combine(Path.GetTempPath(), "FskScrubberTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDir))
            {
                Directory.Delete(_testDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task BuildTimelineOverviewAsync_DetectsFskActivityAndCreatesMarkers()
    {
        // Synthesize an FSK raw I/Q burst with 15ms lead-in, 30ms alternating burst (+/- 30 kHz), and 15ms lead-out
        int[] timings = new int[] { 300, 300, 300, 300, 300, 300, 300, 300, 300, 300 }; // ~3ms per repeat
        byte[] rawIq = CaptureManager.SynthesizeFskRawIqBurst(
            timings,
            sampleRateMHz: 8.0,
            carrierOffsetKHz: 0.0,
            fskDeviationKHz: 35.0,
            signalAmplitude: 90.0,
            noiseStdDev: 2.0,
            repeats: 10,
            leadInMs: 15.0,
            leadOutMs: 15.0);

        string testCapturePath = Path.Combine(_testDir, "fsk_test.cs8");
        await File.WriteAllBytesAsync(testCapturePath, rawIq);

        var overview = await CaptureManager.BuildTimelineOverviewAsync(
            testCapturePath,
            bucketCount: 100,
            fallbackCenterFreqMHz: 433.92,
            fallbackSampleRateMHz: 8.0);

        _output.WriteLine($"FSK: Duration={overview.TotalDurationMs}ms, BaselineNoise={overview.BaselineNoiseFloorDb}, MaxPeak={overview.MaxPeakDb}, Trigger={overview.SuggestedTriggerDb}, MaxDev={overview.MaxFreqDevKHz}, HasFsk={overview.HasFskActivity}, Markers={overview.Markers.Count}");
        foreach (var b in overview.Buckets.Take(25))
        {
            _output.WriteLine($"  Bucket t={b.TimeMs:F1}ms: Peak={b.PeakDb:F1}, Noise={b.NoiseFloorDb:F1}, Dev={b.FreqDevKHz:F1}, Trig={b.Triggered}");
        }

        // Verify FSK modulation was detected
        Assert.NotNull(overview);
        Assert.True(overview.HasFskActivity, "Expected HasFskActivity to be true for FSK capture.");
        Assert.InRange(overview.MaxFreqDevKHz, 20.0, 50.0);

        // Verify buckets have frequency deviation populated during the burst
        var fskBuckets = overview.Buckets.Where(b => b.FreqDevKHz >= 10.0f).ToList();
        Assert.NotEmpty(fskBuckets);

        // Verify that FSK markers were created
        Assert.NotEmpty(overview.Markers);
        var fskMarker = overview.Markers.FirstOrDefault(m => m.Label.Contains("FSK", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(fskMarker);
        Assert.InRange(fskMarker.TimeMs, 10.0, 30.0);
    }

    [Fact]
    public async Task BuildTimelineOverviewAsync_OokSignalHasNoFskActivity()
    {
        // Synthesize an OOK raw I/Q burst
        int[] timings = new int[] { 400, 800, 400, 800, 400, 800 };
        byte[] rawIq = CaptureManager.SynthesizeRawIqBurst(
            timings,
            sampleRateMHz: 8.0,
            carrierOffsetKHz: 0.0,
            signalAmplitude: 90.0,
            noiseStdDev: 2.0,
            repeats: 5,
            leadInMs: 10.0,
            leadOutMs: 10.0);

        string testCapturePath = Path.Combine(_testDir, "ook_test.cs8");
        await File.WriteAllBytesAsync(testCapturePath, rawIq);

        var overview = await CaptureManager.BuildTimelineOverviewAsync(
            testCapturePath,
            bucketCount: 100,
            fallbackCenterFreqMHz: 433.92,
            fallbackSampleRateMHz: 8.0);

        _output.WriteLine($"OOK: Duration={overview.TotalDurationMs}ms, BaselineNoise={overview.BaselineNoiseFloorDb}, MaxPeak={overview.MaxPeakDb}, Trigger={overview.SuggestedTriggerDb}, MaxDev={overview.MaxFreqDevKHz}, HasFsk={overview.HasFskActivity}, Markers={overview.Markers.Count}");
        foreach (var b in overview.Buckets.Where(b => b.FreqDevKHz > 0).Take(10))
        {
            _output.WriteLine($"  OOK Dev Bucket t={b.TimeMs:F1}ms: Peak={b.PeakDb:F1}, Noise={b.NoiseFloorDb:F1}, Dev={b.FreqDevKHz:F1}");
        }

        Assert.NotNull(overview);
        // OOK is AM without frequency shifts, so HasFskActivity should be false
        Assert.False(overview.HasFskActivity, "OOK signal should not register as FSK activity.");
        Assert.NotEmpty(overview.Markers);
        Assert.All(overview.Markers, m => Assert.False(m.Label.Contains("FSK", StringComparison.OrdinalIgnoreCase)));
    }
}
