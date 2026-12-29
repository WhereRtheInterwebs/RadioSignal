using System;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using Xunit;

namespace RadioSignal.Tests;

public class RawIqReplayBuilderTests
{
    // 40 ms of alternating 1 ms tones, 10 ms of quiet noise either side, carrier 128.7 kHz above the tuned centre
    private static byte[] OffCentreFskCapture() => CaptureManager.SynthesizeFskRawIqBurst(
        new[] { 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000,
                1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000, 1000 },
        sampleRateMHz: 8.0, carrierOffsetKHz: 128.7, fskDeviationKHz: 10.5, signalAmplitude: 70, noiseStdDev: 3,
        repeats: 1, leadInMs: 10.0, leadOutMs: 10.0);

    [Fact]
    public void DetectBurst_FindsCarrierBetweenNoise()
    {
        var burst = RawIqReplayBuilder.DetectBurst(OffCentreFskCapture(), 8.0);

        Assert.NotNull(burst);
        Assert.InRange(burst!.Value.StartMs, 9.0, 11.0);
        Assert.InRange(burst.Value.EndMs, 49.0, 51.5);
    }

    [Fact]
    public void Prepare_SquelchesNoiseNormalizesAndKeepsTones()
    {
        byte[] capture = OffCentreFskCapture();
        double durationMs = capture.Length / 2 / 8000.0;

        var prepared = RawIqReplayBuilder.Prepare(capture, 8.0, 0, durationMs);

        Assert.True(prepared.SquelchApplied);
        Assert.InRange(prepared.Gain, 1.5, 1.9); // peak ~70 → ~120

        // First 8 ms (well inside the lead-in) is silence after squelch
        for (int k = 0; k < 8 * 8000 * 2; k++)
            Assert.Equal(0, prepared.IqBytes[k]);

        // Replaying at the capture centre keeps the transmitter's real tone pair
        var tones = FskCarrierEstimator.Estimate(prepared.IqBytes, 8_000_000.0);
        Assert.NotNull(tones);
        Assert.InRange(tones!.Value.CenterOffsetKHz, 127.0, 130.5);
        Assert.InRange(tones.Value.DeviationKHz, 9.5, 11.5);
    }

    [Fact]
    public void Prepare_TrimsToWindow()
    {
        var prepared = RawIqReplayBuilder.Prepare(OffCentreFskCapture(), 8.0, 5.0, 25.0, squelchNoise: false, normalize: false);

        Assert.Equal(20.0 * 8000 * 2, prepared.IqBytes.Length);
        Assert.Equal(1.0, prepared.Gain);
    }

    [Fact]
    public void Prepare_RejectsNonTxSampleRate()
    {
        Assert.Throws<ArgumentException>(() => RawIqReplayBuilder.Prepare(new byte[20_000], 2.0, 0, 1));
    }
}

public class TelecommandRawReplayTests : IDisposable
{
    private readonly string _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PA_RawReplay_" + Guid.NewGuid().ToString("N")[..8]);

    public TelecommandRawReplayTests() => System.IO.Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_dir))
            System.IO.Directory.Delete(_dir, recursive: true);
    }

    private string WriteCapture(string name, double sampleRateMHz)
    {
        byte[] iq = CaptureManager.SynthesizeFskRawIqBurst(new[] { 2000, 2000, 2000, 2000 }, sampleRateMHz: 8.0, carrierOffsetKHz: 100,
            fskDeviationKHz: 10, signalAmplitude: 70, noiseStdDev: 3, repeats: 1, leadInMs: 10, leadOutMs: 10);
        string path = System.IO.Path.Combine(_dir, name);
        System.IO.File.WriteAllBytes(path, iq);
        System.IO.File.WriteAllText(path + ".json",
            System.Text.Json.JsonSerializer.Serialize(new CaptureMetadata { FileName = name, CenterFrequencyMHz = 915, SampleRateMHz = sampleRateMHz }));
        return path;
    }

    [Fact]
    public void GetRawReplayIq_PreparesAndCachesCapture()
    {
        var service = new RadioSignalUI.Services.TelecommandStudioService(new RadioPipeline(915.0, () => null));
        string path = WriteCapture("remote.cs8", 8.0);

        var (iq, error) = service.GetRawReplayIq(path);

        Assert.Null(error);
        Assert.NotNull(iq);
        // Trimmed to the 8 ms burst ±2 ms, not the full 28 ms recording
        Assert.InRange(iq!.Length / 2 / 8000.0, 11.0, 13.0);
        Assert.Same(iq, service.GetRawReplayIq(path).Iq);
    }

    [Fact]
    public void GetRawReplayIq_RejectsNonTxSampleRate()
    {
        var service = new RadioSignalUI.Services.TelecommandStudioService(new RadioPipeline(915.0, () => null));
        string path = WriteCapture("slow.cs8", 2.0);

        var (iq, error) = service.GetRawReplayIq(path);

        Assert.Null(iq);
        Assert.Contains("MSPS", error);
    }
}
