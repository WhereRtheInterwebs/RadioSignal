using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Transmit;
using Xunit;

namespace RadioSignal.Tests;

public class TransmitSinkTests : IDisposable
{
    private const double SampleRate = 8_000_000.0;
    private readonly string _testDir;

    public TransmitSinkTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "TxSinkTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }
        catch { }
    }

    // The constructor grabs any HackRF that is plugged in: release it so RX uses the simulator and the
    // radio stays free, and keep TX off hardware even if something reconnects it
    private RadioPipeline CreatePipeline(bool recordFile)
    {
        var pipeline = new RadioPipeline(433.92)
        {
            TxUseHardware = false,
            TxRecordFile = recordFile,
            TxCaptureDirectory = _testDir
        };
        pipeline.DisconnectHardware("test uses simulated RX");
        return pipeline;
    }

    private static CaptureMetadata ReadSidecar(string cs8Path) =>
        JsonSerializer.Deserialize<CaptureMetadata>(File.ReadAllText(cs8Path + ".json"))!;

    [Fact]
    public void TxModulator_Ook_ProducesDcCarrierDuringOnPulses()
    {
        // 1 ms OFF, 1 ms ON, 2 ms OFF
        byte[] buf = TxModulator.GenerateTxBuffer(new[] { 1000, 1000, 2000 }, SampleRate, false, 30.0, 0, out _);

        Assert.Equal(64_000, buf.Length);
        Assert.All(buf.Take(16_000), b => Assert.Equal(0, b));
        for (int s = 8_000; s < 16_000; s++)
        {
            Assert.Equal(127, (sbyte)buf[s * 2]);
            Assert.Equal(0, (sbyte)buf[s * 2 + 1]);
        }
        Assert.All(buf.Skip(32_000), b => Assert.Equal(0, b));
    }

    [Fact]
    public void GenerateTxBuffer_ForwardsToTxModulator()
    {
        int[] timings = Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();
        byte[] viaPipeline = RadioPipeline.GenerateTxBuffer(timings, SampleRate, true, 30.0, 5, out long durA, invertFsk: true);
        byte[] viaModulator = TxModulator.GenerateTxBuffer(timings, SampleRate, true, 30.0, 5, out long durB, invertFsk: true);

        Assert.Equal(durA, durB);
        Assert.Equal(viaModulator, viaPipeline);
    }

    [Theory]
    [InlineData(new[] { 1000, 500, 2000 }, new[] { 1000, 500, 1000 })] // longer trailing gap: 2000 between frames
    [InlineData(new[] { 2000, 500, 1000 }, new[] { 2000, 500, 0 })]    // longer leading gap: 2000 between frames
    [InlineData(new[] { 0, 500, 1000 }, new[] { 0, 500, 1000 })]       // starts ON: nothing doubled
    [InlineData(new[] { 1000, 500 }, new[] { 1000, 500 })]             // ends ON: nothing doubled
    public void TrimTrailingGapForRepeat_LeavesTheLargerGapBetweenFrames(int[] timings, int[] expected)
    {
        int[] original = timings.ToArray();
        Assert.Equal(expected, TxModulator.TrimTrailingGapForRepeat(timings));
        Assert.Equal(original, timings);
    }

    [Fact]
    public async Task FileOutput_WritesExactTxBytesAndSidecar()
    {
        var pipeline = CreatePipeline(recordFile: true);
        int[] timings = { 1000, 1000, 2000 };

        await pipeline.TransmitCode(timings, FrequencyMHz: 433.92, repeats: 3, interBurstGapMs: 10);

        var session = pipeline.LastTxSession;
        Assert.NotNull(session);
        Assert.Equal("Loopback + File", session!.SinkName);
        Assert.Equal(TxOutputMode.LoopbackWithFileTap, session.Mode);
        string path = Assert.Single(session.FilePaths);
        Assert.StartsWith("tx_433.920MHz_", Path.GetFileName(path));
        Assert.Empty(session.Stats.Underruns);

        // Repeated, so the 1 ms leading OFF is taken out of the 2 ms trailing one: one gap between frames, not both
        byte[] burst = TxModulator.GenerateTxBuffer(new[] { 1000, 1000, 1000 }, SampleRate, false, 30.0, 10, out _);
        byte[] file = await File.ReadAllBytesAsync(path);

        // 3 MB prime (3 bursts + zero cushion) + 1 MB drain cushion
        Assert.Equal(4 * 1024 * 1024, file.Length);
        for (int r = 0; r < 3; r++)
            Assert.True(file.AsSpan(r * burst.Length, burst.Length).SequenceEqual(burst), $"burst {r} differs");
        Assert.True(file.AsSpan(3 * burst.Length).IndexOfAnyExcept((byte)0) < 0, "expected silence after the bursts");

        var meta = ReadSidecar(path);
        Assert.Equal(433.92, meta.CenterFrequencyMHz, 3);
        Assert.Equal(8.0, meta.SampleRateMHz, 3);
        Assert.Equal(file.Length / 2, meta.SampleCount);
        Assert.Contains("0 underruns", meta.Description);
    }

    [Fact]
    public async Task FileOutput_OneShotLongerThanPrime_NeverStarvesRingBeforeDrain()
    {
        var pipeline = CreatePipeline(recordFile: true);
        int[] timings = { 1000, 1000, 2000 };

        // 40 × 13 ms (the trailing OFF gives up the leading 1 ms on repeats) = 520 ms of air time, far past the 3 MB (~196 ms) prime
        await pipeline.TransmitCode(timings, FrequencyMHz: 433.92, repeats: 40, interBurstGapMs: 10);

        var session = pipeline.LastTxSession!;
        byte[] burst = TxModulator.GenerateTxBuffer(new[] { 1000, 1000, 1000 }, SampleRate, false, 30.0, 10, out _);
        Assert.True(burst.Length * 40L > 3 * 1024 * 1024, "sequence must exceed the prime buffer");
        Assert.Empty(session.Stats.Underruns);

        // The step's repeats don't all fit in the prime, so: 3 MB silent prime + all 40 bursts streamed
        // + 1 MB drain cushion, with no underrun zero-fill anywhere
        byte[] file = await File.ReadAllBytesAsync(Assert.Single(session.FilePaths));
        Assert.Equal(3L * 1024 * 1024 + 40L * burst.Length + 1024 * 1024, file.Length);
    }

    [Fact]
    public async Task VirtualClock_StalledProducer_IsRecordedAsSingleUnderrunWithZeroFill()
    {
        var sink = new LoopbackTxSink(new TxLoopbackBus(), 0, 0, recordToFile: true, recordDirectory: _testDir);
        sink.Open(new TxSessionInfo(433.92, 8.0, 10, false, "stall test"));

        byte[] signal = Enumerable.Repeat((byte)0x7F, 256 * 1024).ToArray(); // ~16 ms of air time
        sink.Write(signal, 0, signal.Length);
        await Task.Delay(120); // producer stalls well past the queued 16 ms
        sink.Write(signal, 0, signal.Length);
        await sink.DisposeAsync();

        var underrun = Assert.Single(sink.Stats.Underruns);
        Assert.InRange(underrun.AtMs, 16.0, 16.5);
        Assert.InRange(underrun.DurationMs, 80.0, 400.0);

        byte[] file = await File.ReadAllBytesAsync(Assert.Single(sink.OutputFiles));
        long gapBytes = (long)Math.Round(underrun.DurationMs * 16_000.0);
        Assert.InRange(file.Length, 2L * signal.Length + gapBytes - 4, 2L * signal.Length + gapBytes + 4); // ms rounding
        Assert.True(file.AsSpan(signal.Length, (int)gapBytes - 4).IndexOfAnyExcept((byte)0) < 0, "underrun gap should be silent");
        Assert.Equal(0x7F, file[^1]);
    }

    [Fact]
    public async Task FileOutput_MultiFrequencySequence_WritesOneSegmentPerFrequency()
    {
        var pipeline = CreatePipeline(recordFile: true);
        var steps = new List<TxSequenceStep>
        {
            new() { StepType = TxSequenceStepType.Signal, TimingsUs = new[] { 500, 500, 1000 }, FrequencyMHz = 433.92, Label = "A" },
            new() { StepType = TxSequenceStepType.Signal, TimingsUs = new[] { 500, 500, 1000 }, FrequencyMHz = 315.0, Label = "B" }
        };

        await pipeline.TransmitSequence(steps);

        var files = pipeline.LastTxSession!.FilePaths;
        Assert.Equal(2, files.Count);
        Assert.Equal(433.92, ReadSidecar(files[0]).CenterFrequencyMHz, 3);
        Assert.Equal(315.0, ReadSidecar(files[1]).CenterFrequencyMHz, 3);
        Assert.Empty(pipeline.LastTxSession.Stats.Underruns);

        // Each segment starts with the same 1 MB silence lead-in, so the stream restarts after a retune with headroom
        // rather than with only its 2 ms burst queued: then the burst, then the 1 MB drain cushion
        byte[] burst = TxModulator.GenerateTxBuffer(new[] { 500, 500, 1000 }, SampleRate, false, 30.0, 0, out _);
        foreach (string file in files)
        {
            byte[] bytes = await File.ReadAllBytesAsync(file);
            Assert.Equal(2 * 1024 * 1024 + burst.Length, bytes.Length);
            Assert.True(bytes.AsSpan(0, 1024 * 1024).IndexOfAnyExcept((byte)0) < 0, $"{Path.GetFileName(file)}: no silent lead-in");
        }
    }

    [Fact]
    public async Task LoopbackOutput_RealTxIqDecodesInOscilloscope()
    {
        var pipeline = CreatePipeline(recordFile: false);
        int[] timings = Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();

        await pipeline.TransmitCode(timings, repeats: 3);

        Assert.True(pipeline.LastTxSession!.IsLoopback);
        Assert.StartsWith("Loopback TX", pipeline.LastCaptureSourceLabel);
        var frame = pipeline.LatestFrame;
        Assert.NotNull(frame);
        Assert.Contains(frame!.Analysis.DecodedPackets, p => p.Hex.Contains("CC24C1", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LoopbackOutput_FeedsLiveSimulatedStream()
    {
        var pipeline = CreatePipeline(recordFile: false);
        int[] timings = Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var labels = new List<string>();
        var rxTask = Task.Run(async () =>
        {
            await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: 500_000))
            {
                labels.Add(frame.SourceLabel);
                if (frame.SourceLabel == "Loopback TX" && frame.Analysis.DecodedPackets.Any(p => p.Hex.Contains("CC24C1", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        });

        while (!pipeline.TxLoopback.HasConsumer && !cts.IsCancellationRequested)
            await Task.Delay(10);
        await pipeline.TransmitCode(timings, repeats: 5);

        bool decodedLive;
        try { decodedLive = await rxTask; }
        catch (OperationCanceledException) { decodedLive = false; }
        cts.Cancel();

        Assert.True(decodedLive, $"no live loopback decode; frame sources: {string.Join(", ", labels.Distinct())}");
    }
}
