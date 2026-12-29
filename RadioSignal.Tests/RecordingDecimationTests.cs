using System;
using System.IO;
using System.Threading.Tasks;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using Xunit;

namespace RadioSignal.Tests;

public class RecordingDecimationTests : IDisposable
{
    private readonly string _testDir;

    public RecordingDecimationTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "RadioSignal_RecTests_" + Guid.NewGuid().ToString("N"));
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
    public async Task StartRecordingAsync_FilteredChannel_DecimatesDataAndMetadata()
    {
        var pipeline = new RadioPipeline(315.0, () => null);
        pipeline.SampleRateMHz = 8.0;
        pipeline.DsoSettings.DecimationFactor = 16;

        // Effective decimated rate should be 8000 / 16 = 500 kSPS = 0.5 MSPS
        Assert.Equal(500.0, pipeline.DsoSettings.EffectiveDecimatedSampleRateKHz);

        string targetFile = Path.Combine(_testDir, "test_decimated.cs8");
        await pipeline.Recorder.StartRecordingAsync(
            targetFile,
            CaptureRecordingMode.FilteredChannel,
            pipeline.CenterFrequencyMHz,
            pipeline.DsoSettings.EffectiveDecimatedSampleRateKHz / 1000.0);

        Assert.True(pipeline.Recorder.IsRecording);
        Assert.Equal(CaptureRecordingMode.FilteredChannel, pipeline.Recorder.Mode);

        // Synthesize 100,000 raw samples (200,000 bytes)
        byte[] rawBytes = new byte[200_000];
        // Populate with non-zero test signal
        for (int i = 0; i < rawBytes.Length; i += 2)
        {
            rawBytes[i] = 40;     // I
            rawBytes[i + 1] = 40; // Q
        }

        // Process frame with captureDecimatedIq = true (as done during FilteredChannel recording)
        var frame = pipeline.FrameProcessor.ProcessFrame(
            rawBytes,
            pipeline.DsoSettings,
            "Decimation Test",
            captureDecimatedIq: true);

        // Raw samples: 100,000. Decimation factor: 16 -> 6,250 decimated samples (12,500 bytes)
        int expectedDecimatedSamples = 100_000 / 16;
        Assert.Equal(expectedDecimatedSamples * 2, frame.DecimatedIqBytes.Length);

        // Write decimated chunk to recorder
        pipeline.Recorder.WriteChunk(frame.DecimatedIqBytes);

        var meta = await pipeline.Recorder.StopRecordingAsync();

        Assert.False(pipeline.Recorder.IsRecording);
        Assert.Equal(0.5, meta.SampleRateMHz);
        Assert.Equal(expectedDecimatedSamples, meta.SampleCount);

        long fileBytes = new FileInfo(targetFile).Length;
        Assert.Equal(frame.DecimatedIqBytes.Length, fileBytes);
        Assert.True(fileBytes < rawBytes.Length / 10, "Decimated file should be ~16x smaller than raw bytes");
    }

    [Fact]
    public async Task StartRecordingAsync_FullRaw_RecordsFullRawBytes()
    {
        var pipeline = new RadioPipeline(315.0, () => null);
        pipeline.SampleRateMHz = 8.0;
        pipeline.DsoSettings.DecimationFactor = 16;

        string targetFile = Path.Combine(_testDir, "test_full_raw.cs8");
        await pipeline.Recorder.StartRecordingAsync(
            targetFile,
            CaptureRecordingMode.FullRaw,
            pipeline.CenterFrequencyMHz,
            pipeline.SampleRateMHz);

        Assert.True(pipeline.Recorder.IsRecording);
        Assert.Equal(CaptureRecordingMode.FullRaw, pipeline.Recorder.Mode);

        byte[] rawBytes = new byte[200_000];
        for (int i = 0; i < rawBytes.Length; i += 2)
        {
            rawBytes[i] = 40;
            rawBytes[i + 1] = 40;
        }

        pipeline.Recorder.WriteChunk(rawBytes);
        var meta = await pipeline.Recorder.StopRecordingAsync();

        Assert.Equal(8.0, meta.SampleRateMHz);
        Assert.Equal(100_000, meta.SampleCount);

        long fileBytes = new FileInfo(targetFile).Length;
        Assert.Equal(rawBytes.Length, fileBytes);
    }
}
