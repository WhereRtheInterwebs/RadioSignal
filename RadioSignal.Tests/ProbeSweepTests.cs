using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Dsp;
using RadioSignal.Hardware;
using RadioSignal.Remote;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The frequency sweep on a remote probe: the phone assembles the passes (<see cref="SweepSpectrumAssembler"/> without
/// hop analysis) and sends <see cref="ProbeSweepUpdate"/>s; the desktop runs the hop analysis on their burst events.
/// The split must give the same answer as a local sweep while sending a small fraction of the raw blocks.
/// </summary>
public class ProbeSweepTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A HackRF stand-in whose sweep stream is <see cref="SweepSignalSimulator"/> blocks, paced like the firmware.</summary>
    private sealed class SweepRadio : IRadioDevice
    {
        public HackRfSweepConfig? LastSweep { get; private set; }
        public bool? LastAmp { get; private set; }
        public double SampleRateMHz { get; private set; }
        public SimSweepStream? Sweep { get; private set; }
        /// <summary>The sweep stream fails after this many reads (-1: never).</summary>
        public int FailAfterReads { get; init; } = -1;

        public string Name => "Sweep HackRF";
        public string Description => "Sweep HackRF (test)";
        public bool SupportsSweep => true;
        public bool SupportsTransmit => false;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get => SampleRateMHz; set => SampleRateMHz = value; }
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set => LastAmp = value; }
        public bool IsStreaming => Sweep is { Disposed: false };

        public IRadioRxStream StartRx(bool enableAmp) => throw new NotSupportedException();

        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp)
        {
            LastSweep = config;
            LastAmp = enableAmp;
            var (start, stop) = config.RangesMHz[0];
            return Sweep = new SimSweepStream(start, stop, FailAfterReads);
        }

        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class SimSweepStream : IRadioRxStream
    {
        private readonly SweepSignalSimulator _sim = new();
        private readonly ulong[] _tunings;
        private readonly int _failAfterReads;
        private int _next;
        private int _reads;

        public SimSweepStream(int startMHz, int stopMHz, int failAfterReads)
        {
            _tunings = _sim.TuningOrder(startMHz, stopMHz).ToArray();
            _failAfterReads = failAfterReads;
        }

        public bool Disposed { get; private set; }

        public void Read(byte[] buffer)
        {
            if (Disposed)
                throw new ObjectDisposedException(nameof(SimSweepStream));
            if (_failAfterReads >= 0 && _reads >= _failAfterReads)
                throw new IOException("HackRF stopped streaming");
            _reads++;
            int blocks = buffer.Length / SweepSpectrumAssembler.BytesPerBlock;
            // Firmware pace: one block per retune + 8192 samples
            Thread.Sleep(TimeSpan.FromMilliseconds(blocks * SweepSpectrumAssembler.NominalBlockMs));
            var now = DateTime.UtcNow;
            for (int b = 0; b < blocks; b++)
            {
                var t = now.AddMilliseconds((b - blocks) * SweepSpectrumAssembler.NominalBlockMs);
                _sim.GenerateBlock(_tunings[_next], t).CopyTo(buffer, b * SweepSpectrumAssembler.BytesPerBlock);
                _next = (_next + 1) % _tunings.Length;
            }
        }

        public long DroppedTransfers => 0;
        public double RingFill => 0.05;
        public RxTransferLog? TransferLog => null;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void ProbeAssembly_PlusDesktopHopAnalysis_MatchesALocalSweep()
    {
        // The same firmware blocks go through a local assembler (hop analysis included) and through the split: a
        // probe-side assembler whose updates are encoded, decoded, and analyzed by a desktop-side SweepHopAnalysis.
        var local = new SweepSpectrumAssembler(900, 940, 2048) { HopDetectionEnabled = true };
        var probe = new SweepSpectrumAssembler(900, 940, 2048, analyzeHops: false);
        var desktop = new SweepHopAnalysis(probe.BinWidthHz / 1000.0) { DetectionEnabled = true };
        var passes = new List<(long, DateTime, SweepEvent[])>();
        probe.PassCompleted += (p, t, e) => passes.Add((p, t, e));

        var sim = new SweepSignalSimulator();
        var tunings = sim.TuningOrder(probe.StartMHz, probe.StopMHz).ToArray();
        var clock = T0;
        long rawBytes = 0, sentBytes = 0;
        ProbeSweepUpdate? last = null;
        int blocks = (int)(6.0 * 1000 / SweepSpectrumAssembler.NominalBlockMs);
        for (int b = 0; b < blocks; b++)
        {
            clock = clock.AddMilliseconds(SweepSpectrumAssembler.NominalBlockMs);
            var block = sim.GenerateBlock(tunings[b % tunings.Length], clock);
            local.ProcessBlock(block, clock);
            probe.ProcessBlock(block, clock);
            rawBytes += block.Length;

            // ~10 updates a second of sweep time, as the probe sends them
            bool lastBlock = b == blocks - 1;
            if (b % 80 != 79 && !lastBlock)
                continue;
            var frame = probe.TakeFrame("probe");
            if (frame == null)
                continue;
            var update = ProbeSweepUpdate.FromFrame(frame, probe.FftSize, probe.BinCount, 4096, new List<(long, DateTime, SweepEvent[])>(passes), 0, 0);
            passes.Clear();
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
                update.Write(w);
            sentBytes += ms.Length;
            last = ProbeSweepUpdate.Read(ms.ToArray());

            // The decoded trace lands on the same frequencies, to the 0.01 dB the link carries
            Assert.Equal(frame.Spectrum.Length, last.Spectrum.Length);
            for (int i = 0; i < frame.Spectrum.Length; i++)
            {
                Assert.Equal(frame.Spectrum[i].x, last.Spectrum[i].x, 6);
                Assert.Equal(frame.Spectrum[i].y, last.Spectrum[i].y, 2);
            }
            foreach (var (pass, time, events) in last.Passes)
                desktop.AddPass(pass, time, events);
        }

        var localFrame = local.TakeFrame("local")!;
        var hopping = desktop.Refresh(clock);
        var peaks = SweepHopAnalysis.SelectPeaks(last!.Candidates, hopping, last.NoiseFloorDb);

        // The same hopper, learned on the desktop from the probe's events alone
        var localHopper = Assert.Single(localFrame.Hopping.Hoppers);
        var remoteHopper = Assert.Single(hopping.Hoppers);
        Assert.Equal(HopLockState.Locked, remoteHopper.Lock);
        Assert.Equal(localHopper.Channels.Count, remoteHopper.Channels.Count);
        Assert.Equal(localHopper.ChannelBandwidthKHz, remoteHopper.ChannelBandwidthKHz, 1);

        // The same peaks, tagged with the same hopper
        Assert.Equal(localFrame.Peaks.Count, peaks.Count);
        for (int i = 0; i < peaks.Count; i++)
        {
            Assert.Equal(localFrame.Peaks[i].FrequencyMHz, peaks[i].FrequencyMHz, 4);
            Assert.Equal(localFrame.Peaks[i].PowerDb, peaks[i].PowerDb, 0);
            Assert.Equal(localFrame.Peaks[i].HopperIndex, peaks[i].HopperIndex);
            Assert.Equal(localFrame.Peaks[i].DutyCycle, peaks[i].DutyCycle, 3);
        }
        Assert.Contains(peaks, p => p.IsHopperChannel);

        // What crossed the link: a few percent of the raw firmware blocks
        double ratio = (double)sentBytes / rawBytes;
        output.WriteLine($"split: sent {sentBytes:N0} of {rawBytes:N0} raw bytes ({ratio:P2})");
        Assert.True(ratio < 0.03, $"sent {sentBytes:N0} of {rawBytes:N0} raw bytes ({ratio:P2})");
    }

    [Fact]
    public void Merge_KeepsEveryPassAndTheMaxOfBothTraces()
    {
        var older = new ProbeSweepUpdate
        {
            StartMHz = 900, StopMHz = 920, FftSize = 2048, BinCount = 2048, Bucket = 1, PassCount = 3,
            Spectrum = new[] { new Models.ChartData { x = 1, y = -50 }, new Models.ChartData { x = 2, y = -20 } },
            Passes = new() { (1, T0, Array.Empty<SweepEvent>()), (2, T0, Array.Empty<SweepEvent>()) },
        };
        var newer = new ProbeSweepUpdate
        {
            StartMHz = 900, StopMHz = 920, FftSize = 2048, BinCount = 2048, Bucket = 1, PassCount = 5,
            Spectrum = new[] { new Models.ChartData { x = 1, y = -30 }, new Models.ChartData { x = 2, y = -40 } },
            Passes = new() { (3, T0, Array.Empty<SweepEvent>()) },
        };
        var merged = older.MergeNewer(newer);
        Assert.Equal(new long[] { 1, 2, 3 }, merged.Passes.Select(p => p.Pass));
        Assert.Equal(new[] { -30.0, -20.0 }, merged.Spectrum.Select(p => p.y));
        Assert.Equal(5, merged.PassCount);
    }

    [Fact]
    public void Read_RejectsATruncatedUpdate()
    {
        Assert.Throws<InvalidDataException>(() => ProbeSweepUpdate.Read(new byte[10]));
    }

    private static ProbeServer StartServer(IRadioDevice radio)
    {
        var server = new ProbeServer(radio, port: 0, log: _ => { });
        server.Start();
        return server;
    }

    [Fact]
    public async Task Pipeline_SweepsOnTheProbe_AndTheLinkCarriesAFractionOfTheBlocks()
    {
        var radio = new SweepRadio();
        using var server = StartServer(radio);
        var pipeline = new RadioPipeline(433.92, () => RemoteProbeRadio.Connect("127.0.0.1", server.Port)) { TxUseHardware = false };
        Assert.True(pipeline.IsHardwareConnected, pipeline.HardwareStatusMessage);
        // Hopper features are local only: asked for, they still read as off with a probe
        pipeline.SweepHopDetection = true;
        pipeline.HopFollowEnabled = true;
        Assert.False(pipeline.HopperFeaturesAvailable);
        Assert.False(pipeline.SweepHopDetection);
        Assert.False(pipeline.HopFollowEnabled);

        var frames = new List<SweepFrame>();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            await foreach (var frame in pipeline.StreamSweepAsync(420, 460, 2048, cts.Token, enableAmp: true))
            {
                frames.Add(frame);
                if (frames.Count == 15)
                    break;
            }
        }

        Assert.Equal(15, frames.Count);
        // The probe ran the firmware sweep over the range asked for, with the amplifier as asked
        Assert.NotNull(radio.LastSweep);
        Assert.Equal((420, 460), radio.LastSweep!.RangesMHz[0]);
        Assert.True(radio.LastSweep.Interleaved);

        var last = frames[^1];
        Assert.StartsWith("Probe Sweep", last.SourceLabel);
        Assert.Equal(420, last.StartMHz);
        Assert.Equal(460, last.StopMHz);
        Assert.Equal(20_000.0 / 2048, last.BinWidthKHz, 6);
        Assert.True(last.PassCount > 10, $"{last.PassCount} passes");
        // The steady 446.006 MHz carrier is a peak, found by the probe's max-hold and listed on the desktop
        var carrier = Assert.Single(last.Peaks, p => Math.Abs(p.FrequencyMHz - 446.006) < 0.02);
        Assert.True(carrier.SnrDb > 20, $"SNR {carrier.SnrDb}");
        Assert.InRange(last.Spectrum.MaxBy(p => p.y)!.x, 433.0, 447.0);
        // ...and the sweep ran without hopper detection: no hoppers learned, none tracked
        Assert.All(frames, f => Assert.False(f.Hopping.HopDetection));
        Assert.False(pipeline.HopTracker.HasModel);

        // The link carried a few percent of the raw blocks the probe read
        double ratio = (double)server.BytesSent / server.RadioBytesRead;
        output.WriteLine($"link: sent {server.BytesSent:N0} of {server.RadioBytesRead:N0} ({ratio:P2}) over {last.PassCount} passes");
        Assert.True(ratio < 0.05, $"sent {server.BytesSent:N0} of {server.RadioBytesRead:N0} ({ratio:P2})");

        // Leaving the sweep stopped it on the probe and turned the amplifier off
        await WaitUntil(() => radio.Sweep is { Disposed: true });
        await WaitUntil(() => radio.LastAmp == false);
    }

    [Fact]
    public async Task ProbeSweepFailure_EndsTheSweep_AndDisconnects()
    {
        var radio = new SweepRadio { FailAfterReads = 30 };
        using var server = StartServer(radio);
        var pipeline = new RadioPipeline(433.92, () => RemoteProbeRadio.Connect("127.0.0.1", server.Port)) { TxUseHardware = false };
        Assert.True(pipeline.IsHardwareConnected, pipeline.HardwareStatusMessage);
        pipeline.SweepHopDetection = true;
        pipeline.HopFollowEnabled = true;

        int frames = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var _ in pipeline.StreamSweepAsync(900, 940, 2048, cts.Token))
            frames++;

        Assert.False(cts.IsCancellationRequested, "the sweep should end on its own when the probe's radio fails");
        Assert.True(frames > 0);
        Assert.False(pipeline.IsHardwareConnected);
        // With the probe gone, the hopper choices made meanwhile come back
        Assert.True(pipeline.HopperFeaturesAvailable);
        Assert.True(pipeline.SweepHopDetection);
        Assert.True(pipeline.HopFollowEnabled);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }
}
