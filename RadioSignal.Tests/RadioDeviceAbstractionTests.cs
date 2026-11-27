using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Dsp;
using RadioSignal.Hardware;
using RadioSignal.Transmit;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// <see cref="RadioPipeline"/> drives any <see cref="IRadioDevice"/>, not just a local HackRF: connecting applies the
/// current tuning, setters reach the radio, live RX and TX run through the radio's streams, and the RF amplifier
/// rules hold. A fake radio records everything the pipeline does to it.
/// </summary>
public class RadioDeviceAbstractionTests
{
    private const int SamplesPerFrame = 50_000;

    private sealed class FakeRadio : IRadioDevice
    {
        public ConcurrentQueue<string> Log { get; } = new();
        public List<bool> AmpWrites { get; } = new();
        public double? CarrierMHz { get; private set; }
        public double? LnaDb { get; private set; }
        public double? VgaDb { get; private set; }
        public double? TxVgaDb { get; private set; }
        public double? FilterMHz { get; private set; }
        public bool Disposed { get; private set; }
        public FakeRxStream? Rx { get; private set; }
        public FakeTxStream? Tx { get; private set; }
        public bool? RxStartedWithAmp { get; private set; }
        public bool? TxStartedWithAmp { get; private set; }
        /// <summary>Throw this from the next carrier-frequency set (once).</summary>
        public Exception? FailNextCarrierSet { get; set; }

        public string Name => "Fake Probe";
        public string Description => "Fake Probe (test)";
        public bool SupportsSweep => false;
        public bool SupportsTransmit { get; init; } = true;

        public double CarrierFrequencyMHz
        {
            set
            {
                if (FailNextCarrierSet is { } ex)
                {
                    FailNextCarrierSet = null;
                    throw ex;
                }
                CarrierMHz = value;
                Log.Enqueue($"freq {value}");
            }
        }

        public double SampleFrequencyMHz { get; set; }
        public double FilterBandwidthMHz { set => FilterMHz = value; }
        public double LNAGainDb { set => LnaDb = value; }
        public double VGAGainDb { set => VgaDb = value; }
        public double TXVGAGainDb { set => TxVgaDb = value; }

        public bool AMPEnable
        {
            set
            {
                lock (AmpWrites)
                    AmpWrites.Add(value);
            }
        }

        public bool IsStreaming => (Rx is { Disposed: false }) || (Tx is { Disposed: false });

        public IRadioRxStream StartRx(bool enableAmp)
        {
            RxStartedWithAmp = enableAmp;
            return Rx = new FakeRxStream();
        }

        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) =>
            throw new NotSupportedException("fake radio has no sweep");

        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz)
        {
            TxStartedWithAmp = enableAmp;
            return Tx = new FakeTxStream(sampleRateMHz);
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeRxStream : IRadioRxStream
    {
        private int _reads;
        public bool Disposed { get; private set; }
        public int Reads => Volatile.Read(ref _reads);

        public void Read(byte[] buffer)
        {
            if (Disposed)
                throw new ObjectDisposedException(nameof(FakeRxStream));
            Thread.Sleep(2);
            Array.Fill(buffer, (byte)1);
            BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), Reads);
            Interlocked.Increment(ref _reads);
        }

        public long DroppedTransfers => 0;
        public double RingFill => 0.5;
        public RxTransferLog? TransferLog => null;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeTxStream : IRadioTxStream
    {
        public FakeTxStream(double sampleRateMHz) => SampleRateMHz = sampleRateMHz;
        public double SampleRateMHz { get; }
        public long BytesWritten { get; private set; }
        public bool Disposed { get; private set; }
        public long QueuedBytes => 0; // radiates instantly
        public bool IdleExpected { get; set; }
        public void Write(byte[] buffer, int offset, int count) => BytesWritten += count;
        public IReadOnlyList<(long AtByte, long Bytes)> TakeUnderruns() => Array.Empty<(long, long)>();
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Connecting_AppliesTheCurrentTuningAndGains()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio);

        Assert.True(pipeline.IsHardwareConnected);
        Assert.Equal("Fake Probe", pipeline.RadioName);
        Assert.Equal("Fake Probe Connected", pipeline.HardwareStatusMessage);
        Assert.Equal(433.92, radio.CarrierMHz);
        Assert.Equal(8.0, radio.SampleFrequencyMHz);
        Assert.Equal(40, radio.LnaDb);
        Assert.Equal(0, radio.VgaDb);
        Assert.Equal(10, radio.TxVgaDb);
    }

    [Fact]
    public void NoRadio_LeavesSimulationMode()
    {
        var pipeline = new RadioPipeline(433.92, () => null);
        Assert.False(pipeline.IsHardwareConnected);
        Assert.Null(pipeline.RadioName);
        Assert.Contains("No HackRF detected", pipeline.HardwareStatusMessage);
    }

    [Fact]
    public void OpenerThatThrows_IsReportedNotRethrown()
    {
        var pipeline = new RadioPipeline(433.92, () => throw new IOException("probe unreachable"));
        Assert.False(pipeline.IsHardwareConnected);
        Assert.Contains("probe unreachable", pipeline.HardwareStatusMessage);
    }

    [Fact]
    public void Setters_ReachTheRadio_InvalidValuesAreIgnored_FailuresDisconnect()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio);

        pipeline.CenterFrequencyMHz = 915.0;
        pipeline.LNAGainDb = 24;
        pipeline.FilterBandwidthMHz = 5.0;
        Assert.Equal(915.0, radio.CarrierMHz);
        Assert.Equal(24, radio.LnaDb);
        Assert.Equal(5.0, radio.FilterMHz);

        // A value the radio cannot take is ignored; the radio stays connected
        radio.FailNextCarrierSet = new ArgumentOutOfRangeException("value", "too high");
        pipeline.CenterFrequencyMHz = 99_999;
        Assert.True(pipeline.IsHardwareConnected);
        Assert.False(radio.Disposed);

        // Any other failure means the radio is gone: disconnect and dispose it
        string? disconnected = null;
        pipeline.HardwareDisconnected += m => disconnected = m;
        radio.FailNextCarrierSet = new IOException("link lost");
        pipeline.CenterFrequencyMHz = 433.92;
        Assert.False(pipeline.IsHardwareConnected);
        Assert.True(radio.Disposed);
        Assert.Contains("Fake Probe disconnected", disconnected);
    }

    [Fact]
    public void ConnectRadio_RejectsASecondRadio_AndDisposesIt()
    {
        var first = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => first);
        var second = new FakeRadio();

        Assert.False(pipeline.ConnectRadio(second));
        Assert.True(second.Disposed);
        Assert.False(first.Disposed);
        Assert.Equal("Fake Probe", pipeline.RadioName);

        pipeline.DisconnectHardware("swap");
        var third = new FakeRadio();
        Assert.True(pipeline.ConnectRadio(third));
        Assert.True(first.Disposed);
        Assert.Equal(433.92, third.CarrierMHz);
    }

    [Fact]
    public void ConnectRadio_ThatFailsToConfigure_IsReleased()
    {
        var radio = new FakeRadio { FailNextCarrierSet = new IOException("dead on arrival") };
        var pipeline = new RadioPipeline(433.92, () => null);

        Assert.False(pipeline.ConnectRadio(radio));
        Assert.False(pipeline.IsHardwareConnected);
        Assert.True(radio.Disposed);
    }

    [Fact]
    public async Task LiveRx_ReadsTheRadiosStream_AndTurnsTheAmpOffAfterwards()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio) { TxUseHardware = false };
        pipeline.AMPEnable = true; // requested while idle: must not reach the radio until a stream asks
        Assert.Empty(radio.AmpWrites);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var frames = new List<DsoFrameResult>();
        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: SamplesPerFrame))
        {
            frames.Add(frame);
            if (frames.Count == 5) break;
        }

        Assert.Equal(5, frames.Count);
        Assert.Equal(Enumerable.Range(0, 5), frames.Select(f => BitConverter.ToInt32(f.RawIqBytes, 0)));
        Assert.NotNull(radio.Rx);
        Assert.True(radio.Rx!.Disposed);
        Assert.False(radio.RxStartedWithAmp);
        lock (radio.AmpWrites)
            Assert.False(radio.AmpWrites.Last()); // amplifier off once RX stops
        Assert.True(pipeline.IsHardwareConnected);
    }

    [Fact]
    public async Task Transmit_GoesThroughTheRadiosTxStream()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio) { TxUseHardware = true, TxRecordFile = false };
        Assert.Equal(TxOutputMode.HackRf, pipeline.ResolveTxOutputMode());

        int[] timings = Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();
        await pipeline.TransmitCode(timings, FrequencyMHz: 433.92, repeats: 2, interBurstGapMs: 5);

        Assert.NotNull(radio.Tx);
        Assert.True(radio.Tx!.BytesWritten > 0);
        Assert.True(radio.Tx.Disposed);
        Assert.False(radio.TxStartedWithAmp);
        Assert.Equal(8.0, radio.Tx.SampleRateMHz);
        lock (radio.AmpWrites)
            Assert.False(radio.AmpWrites.Last());
    }

    [Fact]
    public async Task RawRxLease_TunesTheRadio_HoldsIt_AndRestoresItOnDispose()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio);

        var lease = await pipeline.OpenRawRxAsync(98.0, 20.0, 20.0);
        Assert.NotNull(lease);
        Assert.Equal(98.0, radio.CarrierMHz);
        Assert.Equal(20.0, radio.SampleFrequencyMHz);
        Assert.Equal(20.0, radio.FilterMHz);
        Assert.False(radio.RxStartedWithAmp);
        Assert.Same(radio.Rx, lease!.Stream);

        // The radio is held: a second consumer waits until the lease is disposed
        using (var cts = new CancellationTokenSource(200))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.OpenRawRxAsync(98.0, 20.0, 20.0, cancellationToken: cts.Token));

        lease.Dispose();
        lease.Dispose(); // harmless twice
        Assert.True(radio.Rx!.Disposed);
        Assert.Equal(433.92, radio.CarrierMHz);
        Assert.Equal(8.0, radio.SampleFrequencyMHz);
        lock (radio.AmpWrites)
            Assert.False(radio.AmpWrites.Last());

        using var again = await pipeline.OpenRawRxAsync(98.0, 20.0, 20.0);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task RawRxLease_OwnGains_NeverTouchThePipelines()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio) { LNAGainDb = 24, VGAGainDb = 16 };

        var lease = await pipeline.OpenRawRxAsync(1090, 4, 3.5, owner: "ADS-B", lnaGainDb: 40, vgaGainDb: 20);
        Assert.NotNull(lease);
        Assert.Equal(40, radio.LnaDb);
        Assert.Equal(20, radio.VgaDb);

        Assert.True(lease!.SetGains(32, 30, amp: true));
        Assert.Equal(32, radio.LnaDb);
        Assert.Equal(30, radio.VgaDb);
        Assert.Equal(24, pipeline.LNAGainDb);
        Assert.Equal(16, pipeline.VGAGainDb);

        lease.Dispose();
        Assert.Equal(24, radio.LnaDb);
        Assert.Equal(16, radio.VgaDb);
        lock (radio.AmpWrites)
            Assert.False(radio.AmpWrites.Last());
    }

    [Fact]
    public async Task ATransmission_PreemptsTheListeningLease_WhichCanResumeAfter()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio) { TxUseHardware = true, TxRecordFile = false };

        var lease = await pipeline.OpenRawRxAsync(98.0, 20.0, 20.0);
        Assert.NotNull(lease);
        // What the Listening Post does: give the radio up when asked
        lease!.PreemptRequested.Register(lease.Dispose);

        int[] timings = Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();
        await pipeline.TransmitCode(timings, FrequencyMHz: 433.92, repeats: 2).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(lease.IsPreempted);
        Assert.StartsWith("Transmit needs", lease.PreemptReason);
        Assert.True(radio.Tx!.BytesWritten > 0);

        using var resumed = await pipeline.OpenRawRxAsync(98.0, 20.0, 20.0).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(resumed);
        Assert.False(resumed!.IsPreempted);
    }

    [Fact]
    public async Task TheOscilloscope_PreemptsTheListeningLease()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio);
        var lease = await pipeline.OpenRawRxAsync(98.0, 20.0, 20.0);
        lease!.PreemptRequested.Register(lease.Dispose);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, SamplesPerFrame))
            break;

        Assert.True(lease.IsPreempted);
        Assert.Equal("Oscilloscope needs Fake Probe", lease.PreemptReason);
    }

    [Fact]
    public async Task WithTwoRadios_ListeningOnOne_IsNotInterruptedByTransmittingOnTheOther()
    {
        var main = new FakeRadio();
        var second = new FakeRadio();
        using var registry = new RadioSignal.Radios.RadioRegistry();
        using var scheduler = new RadioSignal.Radios.RadioScheduler(registry);
        var primary = new RadioPipeline(433.92, registry, scheduler, () => null) { TxUseHardware = true, TxRecordFile = false };
        primary.ConnectRadio(main);
        var secondHost = registry.Add(second);
        using var pipelines = new RadioSignal.Radios.RadioPipelines(primary);

        // Background listening goes to the radio the main pipeline doesn't use
        var request = new RadioSignal.Radios.RadioRequest { Priority = RadioSignal.Radios.RadioPriority.Background, Preemptible = true };
        var placed = scheduler.Place(request, h => h.Id == primary.RadioIdInUse ? 1 : 0);
        Assert.Same(secondHost, placed);
        var own = pipelines.For(placed!);
        Assert.NotNull(own);
        Assert.NotSame(primary, own);
        Assert.Same(own, pipelines.For(placed!)); // one pipeline per radio

        var lease = await own!.OpenRawRxAsync(98.0, 20.0, 20.0);
        Assert.NotNull(lease);
        Assert.Same(second.Rx, lease!.Stream);
        Assert.Equal(98.0, second.CarrierMHz);

        int[] timings = Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();
        await primary.TransmitCode(timings, FrequencyMHz: 433.92, repeats: 2).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(main.Tx!.BytesWritten > 0);
        Assert.Null(second.Tx);
        Assert.False(lease.IsPreempted);
        Assert.False(second.Rx!.Disposed);
        lease.Dispose();
    }

    [Fact]
    public void ARadiosOwnPipeline_GivesTheRadioBackOpen_AndGoesWhenTheRadioDoes()
    {
        var main = new FakeRadio();
        var second = new FakeRadio();
        using var registry = new RadioSignal.Radios.RadioRegistry();
        using var scheduler = new RadioSignal.Radios.RadioScheduler(registry);
        var primary = new RadioPipeline(433.92, registry, scheduler, () => null);
        primary.ConnectRadio(main);
        var host = registry.Add(second);
        using var pipelines = new RadioSignal.Radios.RadioPipelines(primary);

        var own = pipelines.For(host)!;
        Assert.False(host.IsIdle);
        Assert.Same(primary, pipelines.For(registry.FindByDevice(main)!));

        own.Dispose();
        Assert.True(host.IsIdle);
        Assert.False(second.Disposed);

        var again = pipelines.For(host)!;
        Assert.True(again.IsHardwareConnected);
        registry.Remove(second);
        Assert.False(again.IsHardwareConnected);
        Assert.Empty(pipelines.Others);
    }

    [Fact]
    public async Task EveryTuning_IsCorrectedByTheRadiosOwnFrequencyError()
    {
        var radio = new FakeRadio();
        var pipeline = new RadioPipeline(433.92, () => radio);
        var host = pipeline.Registry.FindByDevice(radio)!;
        pipeline.Registry.UpdateProfile(host.Profile with
        {
            Correction = new RadioSignal.Radios.FrequencyCorrection(10, RadioSignal.Radios.CorrectionSource.Manual, DateTime.UtcNow),
        });
        Assert.Equal(10, pipeline.CorrectionPpm);

        pipeline.CenterFrequencyMHz = 100.0;
        Assert.Equal(100.001, radio.CarrierMHz!.Value, 9);
        Assert.Equal(100.0, pipeline.CenterFrequencyMHz); // callers keep speaking in true frequencies

        using (var lease = await pipeline.OpenRawRxAsync(98.0, 20.0, 20.0))
            Assert.Equal(98.0 * (1 + 10e-6), radio.CarrierMHz!.Value, 9);
        Assert.Equal(100.001, radio.CarrierMHz!.Value, 9); // back on the pipeline's own tuning, corrected
    }

    [Fact]
    public async Task RawRxLease_IsNull_WithoutARadio_AndLeavesTheRadioFree()
    {
        var pipeline = new RadioPipeline(433.92, () => null);
        Assert.Null(await pipeline.OpenRawRxAsync(98.0, 20.0, 20.0));
        using var cts = new CancellationTokenSource(2000);
        Assert.Null(await pipeline.OpenRawRxAsync(98.0, 20.0, 20.0, cancellationToken: cts.Token));
    }
}
