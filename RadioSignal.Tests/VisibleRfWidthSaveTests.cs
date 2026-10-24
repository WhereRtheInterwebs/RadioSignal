using System;
using System.IO;
using System.Text.Json;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class VisibleRfWidthSaveTests : IDisposable
{
    private readonly string _testDir;

    public VisibleRfWidthSaveTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "RadioSignal_VisibleSaveTests_" + Guid.NewGuid().ToString("N"));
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
    public void SaveRawCs8Capture_WithVisibleWindow_SlicesExactTimeRange()
    {
        // 2 MSPS, 10 ms = 20,000 samples = 40,000 bytes
        double sampleRateMHz = 2.0;
        double centerFreqMHz = 433.92;
        byte[] rawBuffer = new byte[40_000];
        for (int i = 0; i < rawBuffer.Length; i++)
        {
            rawBuffer[i] = (byte)(i % 256);
        }

        // Visible window: 2.0 ms to 6.0 ms = 4.0 ms
        // 4.0 ms at 2 MSPS = 8,000 samples = 16,000 bytes
        // Start sample: 2.0 * 2,000 = 4,000 -> Start byte: 8,000
        string savedPath = CaptureExportHelper.SaveRawCs8Capture(
            rawBuffer,
            centerFreqMHz,
            sampleRateMHz,
            "visible_slice_test",
            startMs: 2.0,
            endMs: 6.0,
            directory: _testDir);

        Assert.True(File.Exists(savedPath));
        Assert.True(File.Exists(savedPath + ".json"));

        byte[] savedBytes = File.ReadAllBytes(savedPath);
        Assert.Equal(16_000, savedBytes.Length);

        // Verify content matches offset 8,000
        for (int i = 0; i < savedBytes.Length; i++)
        {
            Assert.Equal(rawBuffer[8_000 + i], savedBytes[i]);
        }

        // Verify metadata
        string metaJson = File.ReadAllText(savedPath + ".json");
        var meta = JsonSerializer.Deserialize<CaptureMetadata>(metaJson);
        Assert.NotNull(meta);
        Assert.Equal(8_000, meta!.SampleCount);
        Assert.Equal(4.0, meta.DurationMs);
        Assert.Equal(centerFreqMHz, meta.CenterFrequencyMHz);
        Assert.Equal(sampleRateMHz, meta.SampleRateMHz);
    }

    [Fact]
    public void SaveRawCs8Capture_WithoutVisibleWindow_SavesFullBuffer()
    {
        double sampleRateMHz = 1.0;
        double centerFreqMHz = 315.0;
        byte[] rawBuffer = new byte[10_000];
        for (int i = 0; i < rawBuffer.Length; i++)
        {
            rawBuffer[i] = 42;
        }

        string savedPath = CaptureExportHelper.SaveRawCs8Capture(
            rawBuffer,
            centerFreqMHz,
            sampleRateMHz,
            "full_buffer_test",
            startMs: null,
            endMs: null,
            directory: _testDir);

        Assert.True(File.Exists(savedPath));
        byte[] savedBytes = File.ReadAllBytes(savedPath);
        Assert.Equal(10_000, savedBytes.Length);
    }

    [Fact]
    public void ExportCurrentFlipperSubDetailed_WithVisibleWindow_FiltersAndClipsPulses()
    {
        // Construct pulses:
        // Pulse 0: High, 0.0 to 5.0 ms (duration 5,000 us) -> outside visible window
        // Pulse 1: Low,  5.0 to 12.0 ms (duration 7,000 us) -> straddles startMs=10.0 ms (visible: 10.0 to 12.0 ms = 2,000 us)
        // Pulse 2: High, 12.0 to 18.0 ms (duration 6,000 us) -> completely inside (6,000 us)
        // Pulse 3: Low,  18.0 to 25.0 ms (duration 7,000 us) -> straddles endMs=20.0 ms (visible: 18.0 to 20.0 ms = 2,000 us)
        // Pulse 4: High, 25.0 to 30.0 ms (duration 5,000 us) -> outside visible window
        var pulses = new[]
        {
            new PulseSymbol(IsHigh: true,  DurationUs: 5000.0, StartTimeMs: 0.0,  EndTimeMs: 5.0,  SampleCount: 500),
            new PulseSymbol(IsHigh: false, DurationUs: 7000.0, StartTimeMs: 5.0,  EndTimeMs: 12.0, SampleCount: 700),
            new PulseSymbol(IsHigh: true,  DurationUs: 6000.0, StartTimeMs: 12.0, EndTimeMs: 18.0, SampleCount: 600),
            new PulseSymbol(IsHigh: false, DurationUs: 7000.0, StartTimeMs: 18.0, EndTimeMs: 25.0, SampleCount: 700),
            new PulseSymbol(IsHigh: true,  DurationUs: 5000.0, StartTimeMs: 25.0, EndTimeMs: 30.0, SampleCount: 500),
        };

        var frame = new DsoFrameResult
        {
            Slicer = new SlicerResult
            {
                ActiveDemodulation = DemodulationMode.AmOok,
                Pulses = pulses
            }
        };

        var (subPath, isFsk, pulseCount, durMs) = CaptureExportHelper.ExportCurrentFlipperSubDetailed(
            frame,
            centerFrequencyMHz: 315.0,
            captureFileName: "flipper_visible_test",
            startMs: 10.0,
            endMs: 20.0,
            directory: _testDir);

        Assert.NotEmpty(subPath);
        Assert.True(File.Exists(subPath));
        Assert.False(isFsk);
        Assert.Equal(3, pulseCount);
        Assert.Equal(10.0, Math.Round(durMs, 1)); // 2ms + 6ms + 2ms = 10ms

        // Verify Flipper .sub file content
        var subData = CaptureManager.ImportFlipperSubFile(subPath);
        Assert.Equal(315.0, subData.FrequencyMHz);

        // Timings in .sub should reflect:
        // Pulse 1: Low 2,000 us -> -2000
        // Pulse 2: High 6,000 us -> 6000
        // Pulse 3: Low 2,000 us -> -2000
        // Alternating timings in subData: [2000, 6000, 2000]
        Assert.Equal(3, subData.AlternatingTimingsUs.Length);
        Assert.Equal(2000, subData.AlternatingTimingsUs[0]);
        Assert.Equal(6000, subData.AlternatingTimingsUs[1]);
        Assert.Equal(2000, subData.AlternatingTimingsUs[2]);
    }

    [Fact]
    public void ExportCurrentFlipperSubDetailed_WhenNoPulsesInVisibleWindow_ReturnsEmpty()
    {
        var pulses = new[]
        {
            new PulseSymbol(IsHigh: true, DurationUs: 2000.0, StartTimeMs: 1.0, EndTimeMs: 3.0, SampleCount: 200)
        };

        var frame = new DsoFrameResult
        {
            Slicer = new SlicerResult
            {
                Pulses = pulses
            }
        };

        // Window with no pulses: 10.0 ms to 20.0 ms
        var (subPath, _, pulseCount, _) = CaptureExportHelper.ExportCurrentFlipperSubDetailed(
            frame,
            centerFrequencyMHz: 315.0,
            captureFileName: "empty_window_test",
            startMs: 10.0,
            endMs: 20.0,
            directory: _testDir);

        Assert.Empty(subPath);
        Assert.Equal(0, pulseCount);
    }
}
