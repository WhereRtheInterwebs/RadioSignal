using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests;

public class LiveRxPipelineTests
{
    private const int SamplesPerFrame = 50_000;

    /// <summary>Stands in for the HackRF: paced reads, frame index stamped into each buffer, scripted overruns and stalls.</summary>
    private sealed class FakeRxSource : RadioPipeline.ILiveRxSource
    {
        private readonly ManualResetEventSlim _released = new(false);
        private int _reads;

        public int FrameMs { get; init; } = 2;
        /// <summary>Report one overrun just before this read (0-based); -1 for none.</summary>
        public int OverrunBeforeRead { get; init; } = -1;
        /// <summary>Block forever (until disposed) from this read on; -1 for never.</summary>
        public int StallFromRead { get; init; } = -1;

        public int Reads => Volatile.Read(ref _reads);
        public bool Disposed { get; private set; }
        public double RingFill => 0.25;

        public void Read(byte[] buffer)
        {
            int index = Reads;
            if (StallFromRead >= 0 && index >= StallFromRead)
            {
                _released.Wait();
                throw new ObjectDisposedException("fake RX stream");
            }
            if (FrameMs > 0)
                Thread.Sleep(FrameMs);
            Array.Fill(buffer, (byte)1);
            BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), index);
            Interlocked.Increment(ref _reads);
        }

        public int TakeOverruns() => Reads == OverrunBeforeRead ? 1 : 0;

        public void Dispose()
        {
            Disposed = true;
            _released.Set();
        }
    }

    private static RadioPipeline CreatePipeline(FakeRxSource source)
    {
        var pipeline = new RadioPipeline(433.92) { TxUseHardware = false };
        // The constructor grabs any HackRF that is plugged in: release it so only the fake feeds RX
        pipeline.DisconnectHardware("test uses a fake RX source");
        pipeline.RxSourceFactory = () => source;
        return pipeline;
    }

    private static int StampedReadIndex(DsoFrameResult frame) => BitConverter.ToInt32(frame.RawIqBytes, 0);

    [Fact]
    public async Task LiveStream_EachFrameOwnsItsSamples_InSequence()
    {
        var source = new FakeRxSource();
        var pipeline = CreatePipeline(source);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var frames = new List<DsoFrameResult>();
        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: SamplesPerFrame))
        {
            frames.Add(frame);
            if (frames.Count == 12) break;
        }

        Assert.Equal(Enumerable.Range(1, 12).Select(i => (long)i), frames.Select(f => f.Sequence));
        Assert.All(frames, f => Assert.False(f.SamplesDroppedBefore));
        Assert.All(frames, f => Assert.Equal(SamplesPerFrame * 2, f.RawIqBytes.Length));
        // Every frame kept its own samples: later reads never overwrote earlier frames' buffers
        Assert.Equal(Enumerable.Range(0, 12), frames.Select(StampedReadIndex));
        Assert.Equal(12, frames.Select(f => f.RawIqBytes).Distinct().Count());
        Assert.Same(frames[^1], pipeline.LatestFrame);
    }

    [Fact]
    public async Task LiveStream_StopsReaderAndReleasesSource_WhenConsumerStops()
    {
        var source = new FakeRxSource();
        var pipeline = CreatePipeline(source);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: SamplesPerFrame))
        {
            Assert.True(pipeline.IsLiveStreaming);
            if (frame.Sequence == 3) break;
        }

        Assert.True(source.Disposed);
        Assert.False(pipeline.IsLiveStreaming);
        int readsAtStop = source.Reads;
        await Task.Delay(100);
        Assert.Equal(readsAtStop, source.Reads);
    }

    [Fact]
    public async Task LiveStream_FlagsFrameAfterRingOverrun()
    {
        var source = new FakeRxSource { OverrunBeforeRead = 4 };
        var pipeline = CreatePipeline(source);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var frames = new List<DsoFrameResult>();
        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: SamplesPerFrame))
        {
            frames.Add(frame);
            if (frames.Count == 8) break;
        }

        // Read index 4 is frame 5: the samples queued before it were discarded
        Assert.Equal(new long[] { 5 }, frames.Where(f => f.SamplesDroppedBefore).Select(f => f.Sequence));
        Assert.Equal(1, pipeline.LiveSampleOverruns);
    }

    [Fact]
    public async Task LiveStream_SlowConsumer_NeverStallsReader_AndFlagsDroppedFrames()
    {
        // Unpaced: the radio delivers frames as fast as they can be processed (Thread.Sleep granularity on
        // Windows can be ~15 ms, which would make the read count depend on the machine's timer resolution)
        var source = new FakeRxSource { FrameMs = 0 };
        var pipeline = CreatePipeline(source);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var frames = new List<DsoFrameResult>();
        int readsBeforeStall = 0, readsAfterStall = 0;
        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: SamplesPerFrame))
        {
            frames.Add(frame);
            if (frames.Count == 1)
            {
                // A slow render: far longer than the 16-frame queue covers at this frame rate
                readsBeforeStall = source.Reads;
                await Task.Delay(600);
                readsAfterStall = source.Reads;
            }
            if (frames.Count == 30) break;
        }

        // The reader kept draining the radio while the consumer was stuck
        Assert.True(readsAfterStall - readsBeforeStall > 32, $"reader only managed {readsAfterStall - readsBeforeStall} reads during the stall");
        Assert.True(pipeline.LiveFramesDropped > 0);
        // The first frame after the backlog follows a gap; frames stay in order
        Assert.True(frames[1].SamplesDroppedBefore);
        Assert.True(frames[1].Sequence > 2);
        Assert.Equal(frames.Select(f => f.Sequence).OrderBy(s => s), frames.Select(f => f.Sequence));
    }

    [Fact]
    public async Task LiveStream_StalledRead_DisconnectsAndEnds()
    {
        var source = new FakeRxSource { StallFromRead = 3 };
        var pipeline = CreatePipeline(source);
        string? disconnectReason = null;
        pipeline.HardwareDisconnected += reason => disconnectReason = reason;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        int count = 0;
        var sw = Stopwatch.StartNew();
        await foreach (var _ in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: SamplesPerFrame))
            count++;

        Assert.Equal(3, count);
        Assert.False(cts.IsCancellationRequested, "stream should end on the stall timeout, not the test timeout");
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.0, 10.0);
        Assert.Contains("stalled", disconnectReason ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task LiveStream_UsesSettingsSnapshot_PerFrame()
    {
        var source = new FakeRxSource();
        var pipeline = CreatePipeline(source);
        pipeline.DsoSettings.DecimationFactor = 16;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: SamplesPerFrame))
        {
            // Each frame was processed with one consistent decimation, matching its sample counts
            Assert.Equal(frame.RawSampleCount / 16, frame.DecimatedSampleCount);
            if (frame.Sequence == 3) break;
        }
    }

    [Fact]
    public void DsoSettings_Clone_CopiesEverySettingIndependently()
    {
        var original = new DsoSettings
        {
            CenterFrequencyMHz = 868.3,
            SampleRateMHz = 10.0,
            EnableNarrowbandFirFilter = true,
            ChannelBandwidthKHz = 120.0,
            FrequencyOffsetKHz = -42.0,
            DecimationFactor = 25,
            DemodulationMode = DemodulationMode.FmFsk,
            InvertFskPolarity = true,
            TriggerMode = TriggerMode.Normal,
            UseManualTrigger = true,
            ManualTriggerDb = 51.5,
            HysteresisDb = 4.5,
            MinPulseWidthUs = 150.0,
            ZoomWindowMs = 75.0,
            FftPeakHold = false,
            ChartPointCount = 900,
            CaptureDecodedPacketRawWindow = false,
            AccumulateBurst = true,
            AutoFreezeOnPulse = true,
            UnknownCaptureWindowMs = 1200.0,
            AutoDecimation = false
        };

        var clone = original.Clone();

        Assert.NotSame(original, clone);
        foreach (var prop in typeof(DsoSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            Assert.Equal(prop.GetValue(original), prop.GetValue(clone));

        clone.DecimationFactor = 4;
        Assert.Equal(25, original.DecimationFactor);
    }

    [Theory]
    [InlineData(8.0, 16)]   // unchanged from the old fixed default at the usual rate
    [InlineData(20.0, 40)]
    [InlineData(10.0, 20)]
    [InlineData(2.0, 4)]
    [InlineData(0.25, 1)]
    public void AutoDecimation_HoldsAbout500kSps(double sampleRateMHz, int expected)
    {
        Assert.Equal(expected, DsoSettings.AutoDecimationFor(sampleRateMHz));

        var settings = new DsoSettings { SampleRateMHz = sampleRateMHz, DecimationFactor = 7 };
        Assert.True(settings.AutoDecimation);
        settings.ApplyAutoDecimation();
        Assert.Equal(expected, settings.DecimationFactor);
    }

    [Fact]
    public void AutoDecimation_Off_KeepsManualFactor()
    {
        var settings = new DsoSettings { SampleRateMHz = 20.0, DecimationFactor = 16, AutoDecimation = false };
        settings.ApplyAutoDecimation();
        Assert.Equal(16, settings.DecimationFactor);
    }

    [Fact]
    public void FrameProcessor_ConcurrentCallers_GetSameResultsAsSerial()
    {
        byte[] burst = CaptureManager.SynthesizeRawIqBurst(Timings.GenerateCameTimings(0xBB8).ToArray(), 8.0, 15.0, 92, 2.5, 3);
        // Different settings force the shared FIR tap cache to be rebuilt between calls
        var settingsList = new[]
        {
            new DsoSettings { ChannelBandwidthKHz = 500, FrequencyOffsetKHz = 15 },
            new DsoSettings { ChannelBandwidthKHz = 80, FrequencyOffsetKHz = 15 },
            new DsoSettings { ChannelBandwidthKHz = 250, FrequencyOffsetKHz = 0, DecimationFactor = 8 }
        };

        var serial = settingsList.Select(s => new DsoFrameProcessor().ProcessFrame(burst, s)).ToArray();

        var shared = new DsoFrameProcessor();
        var results = new DsoFrameResult[48];
        Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = 12 },
            i => results[i] = shared.ProcessFrame(burst, settingsList[i % settingsList.Length]));

        for (int i = 0; i < results.Length; i++)
        {
            var expected = serial[i % settingsList.Length];
            Assert.Equal(expected.DecimatedSampleCount, results[i].DecimatedSampleCount);
            Assert.Equal(expected.FilteredSpectrum.Select(p => p.y), results[i].FilteredSpectrum.Select(p => p.y));
            Assert.Equal(expected.Analysis.DecodedPackets.Select(p => p.Hex), results[i].Analysis.DecodedPackets.Select(p => p.Hex));
        }
    }

    private static DsoFrameResult TriggeredFrame(bool samplesDroppedBefore)
    {
        var pulses = Enumerable.Range(0, 10)
            .Select(i => new PulseSymbol(IsHigh: i % 2 == 0, DurationUs: 400.0, StartTimeMs: 20 + i * 0.8, EndTimeMs: 20 + (i + 1) * 0.8, SampleCount: 3200))
            .ToArray();
        return new DsoFrameResult
        {
            CaptureDurationMs = 62.5,
            Slicer = new SlicerResult { Triggered = true, ActiveDemodulation = DemodulationMode.AmOok, PeakPowerDb = 45, NoiseFloorDb = 15, Pulses = pulses },
            Analysis = new BurstAnalysisSummary { TotalPulses = 10 }
        }.WithDroppedSamples(samplesDroppedBefore);
    }

    [Fact]
    public void Accumulator_FinishesEarly_WhenSamplesWereDropped()
    {
        var accumulator = new UnknownBurstAccumulator();
        var processor = new DsoFrameProcessor();
        var settings = new DsoSettings();

        Assert.Null(accumulator.ProcessFrame(TriggeredFrame(false), new byte[1000], processor, settings, targetWindowMs: 500));
        Assert.True(accumulator.IsAccumulating);

        // The next frame is not contiguous: the 62.5 ms already collected is all that can be stitched
        var result = accumulator.ProcessFrame(TriggeredFrame(true), new byte[1000], processor, settings, targetWindowMs: 500);

        Assert.NotNull(result);
        Assert.Equal(1000, result!.RawBytes.Length);
        Assert.False(accumulator.IsAccumulating);
    }

    [Fact]
    public void Accumulator_StaysIdle_OnDiscontinuousFrameWhileIdle()
    {
        var accumulator = new UnknownBurstAccumulator();
        var quiet = new DsoFrameResult { CaptureDurationMs = 62.5 };

        Assert.Null(accumulator.ProcessFrame(quiet.WithDroppedSamples(true), new byte[1000], new DsoFrameProcessor(), new DsoSettings(), 200));
        Assert.False(accumulator.IsAccumulating);
    }
}

internal static class DsoFrameResultTestExtensions
{
    public static DsoFrameResult WithDroppedSamples(this DsoFrameResult frame, bool dropped)
    {
        frame.SamplesDroppedBefore = dropped;
        return frame;
    }
}
