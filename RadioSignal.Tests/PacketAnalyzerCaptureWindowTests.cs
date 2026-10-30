using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class PacketAnalyzerCaptureWindowTests : IDisposable
{
    private readonly string _testDir;

    public PacketAnalyzerCaptureWindowTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "PaCaptureWindowTests_" + Guid.NewGuid().ToString("N"));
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

    private static PacketAnalyzerService CreateService()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
        return new PacketAnalyzerService(new PacketHistoryManager(), repo);
    }

    private static byte[] Burst(double amplitude, double leadInMs, double leadOutMs)
    {
        // Princeton bursts are ~40 ms, so one fits inside the 100 ms window
        var timings = Timings.GeneratePrincetonTimings(0x5A5A5A).ToArray();
        return CaptureManager.SynthesizeRawIqBurst(
            timings,
            sampleRateMHz: 8.0,
            signalAmplitude: amplitude,
            noiseStdDev: 2.0,
            repeats: 1,
            leadInMs: leadInMs,
            leadOutMs: leadOutMs);
    }

    private async Task<string> WriteCaptureAsync(string name, params byte[][] parts)
    {
        string path = Path.Combine(_testDir, name);
        await File.WriteAllBytesAsync(path, parts.SelectMany(p => p).ToArray());
        return path;
    }

    [Fact]
    public async Task LongCapture_LoadsWindowAroundBurstInsteadOfFileHead()
    {
        // Burst sits ~400 ms in: past the 100 ms that used to be loaded from the head of the file
        string path = await WriteCaptureAsync("late_burst.cs8", Burst(95.0, leadInMs: 400.0, leadOutMs: 300.0));
        var svc = CreateService();

        await svc.LoadCaptureFileAsync(path, intoBottomSlicer: false);

        var win = svc.TopCaptureWindow;
        Assert.NotNull(win);
        Assert.Single(win!.Bursts);
        Assert.Equal(0, win.BurstIndex);
        Assert.InRange(win.StartMs, 300.0, 420.0);
        Assert.Equal(100.0, win.DurationMs, 1);
        Assert.Equal(PacketAnalyzerService.RawIqWindowSamples, svc.TopFrame!.RawSampleCount);
        Assert.NotEmpty(svc.TopFrame.Analysis.DecodedPackets);
    }

    [Fact]
    public async Task RequestedStart_IsHonouredAndClampedToCapture()
    {
        string path = await WriteCaptureAsync("offset.cs8", Burst(95.0, leadInMs: 400.0, leadOutMs: 300.0));
        var svc = CreateService();

        await svc.LoadCaptureFileAsync(path, intoBottomSlicer: false, windowStartMs: 10.0);
        Assert.Equal(10.0, svc.TopCaptureWindow!.StartMs, 1);
        Assert.Equal(-1, svc.TopCaptureWindow.BurstIndex);

        await svc.LoadCaptureFileAsync(path, intoBottomSlicer: false, windowStartMs: 1_000_000.0);
        Assert.Equal(svc.TopCaptureWindow!.TotalDurationMs - svc.TopCaptureWindow.DurationMs, svc.TopCaptureWindow.StartMs, 0);
    }

    [Fact]
    public async Task StepBurst_MovesBetweenBurstsAndStopsAtEnds()
    {
        // Weaker burst first, stronger second: the initial window goes to the stronger one
        string path = await WriteCaptureAsync("two_bursts.cs8",
            Burst(60.0, leadInMs: 150.0, leadOutMs: 250.0),
            Burst(100.0, leadInMs: 250.0, leadOutMs: 250.0));
        var svc = CreateService();

        await svc.LoadCaptureFileAsync(path, intoBottomSlicer: false);
        var win = svc.TopCaptureWindow!;
        Assert.Equal(2, win.Bursts.Count);
        Assert.Equal(1, win.BurstIndex);

        string msg = await svc.StepTopCaptureBurstAsync(1);
        Assert.Equal("Already at the last burst.", msg);
        Assert.Equal(1, svc.TopCaptureWindow!.BurstIndex);

        await svc.StepTopCaptureBurstAsync(-1);
        Assert.Equal(0, svc.TopCaptureWindow!.BurstIndex);
        Assert.InRange(svc.TopCaptureWindow.StartMs, 50.0, 170.0);
        Assert.Contains("@ 0.", svc.TopFrame!.SourceLabel);

        msg = await svc.StepTopCaptureBurstAsync(-1);
        Assert.Equal("Already at the first burst.", msg);

        await svc.StepTopCaptureBurstAsync(1);
        Assert.Equal(1, svc.TopCaptureWindow!.BurstIndex);
    }

    [Fact]
    public async Task ShortCapture_LoadsWholeFileWithoutWindow()
    {
        string path = await WriteCaptureAsync("short.cs8", Burst(95.0, leadInMs: 10.0, leadOutMs: 10.0));
        var svc = CreateService();

        await svc.LoadCaptureFileAsync(path, intoBottomSlicer: false);

        Assert.Null(svc.TopCaptureWindow);
        Assert.NotNull(svc.TopFrame);
    }

    [Fact]
    public void FindBurstInWindow_PicksLargestOverlap()
    {
        var bursts = new[]
        {
            new CaptureTimelineMarker { TimeMs = 0, DurationMs = 20 },
            new CaptureTimelineMarker { TimeMs = 50, DurationMs = 80 },
            new CaptureTimelineMarker { TimeMs = 500, DurationMs = 10 }
        };

        Assert.Equal(1, PacketAnalyzerService.FindBurstInWindow(bursts, 10, 100));
        Assert.Equal(-1, PacketAnalyzerService.FindBurstInWindow(bursts, 200, 100));
    }
}
