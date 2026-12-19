using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Hardware;
using RadioSignal.ListeningPost;
using RadioSignal.Radios;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The Listening Post on radios too narrow for the band: it splits the band over them, each with an engine of its own,
/// and still sends the page one frame per block with the band's spectrum.
/// </summary>
public class ListeningPostSegmentTests
{
    /// <summary>An RTL-SDR-like radio that streams quiet noise at about real time.</summary>
    private sealed class NoiseRtl : IRadioDevice
    {
        public NoiseRtl(string serial) => Serial = serial;
        public RadioKind Kind => RadioKind.RtlSdr;
        public string? Serial { get; }
        public RadioCapabilities Capabilities { get; } = new()
        {
            Receive = new FrequencyRange(24, 1766),
            MinSampleRateMHz = 0.25,
            MaxSampleRateMHz = 3.2,
            UsableBandwidthFraction = 0.85,
        };
        public string Name => "RTL-SDR";
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => false;
        public double TunedMHz { get; private set; }
        public double CarrierFrequencyMHz { set => TunedMHz = value; }
        public double SampleFrequencyMHz { get; set; } = 2.4;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => new NoiseStream(SampleFrequencyMHz);
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class NoiseStream : IRadioRxStream
    {
        private readonly double _rateMHz;
        private readonly Random _random = new(7);
        private volatile bool _disposed;
        public NoiseStream(double rateMHz) => _rateMHz = rateMHz;
        public void Read(byte[] buffer)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(NoiseStream));
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = (byte)(sbyte)_random.Next(-3, 4);
            Thread.Sleep((int)(buffer.Length / 2 / (_rateMHz * 1e6) * 1000)); // about real time
            if (_disposed)
                throw new ObjectDisposedException(nameof(NoiseStream));
        }
        public long DroppedTransfers => 0;
        public double RingFill => 0;
        public RxTransferLog? TransferLog => null;
        public void Dispose() => _disposed = true;
    }

    [Fact]
    public async Task FmOnThreeRtls_IsSplitIntoThreeSegments_WithAGap_AndFramesKeepComing()
    {
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        var radios = Enumerable.Range(1, 3).Select(i => new NoiseRtl($"rtl{i}")).ToList();
        foreach (var radio in radios)
            registry.Add(radio);
        var primary = new RadioPipeline(98.0, registry, scheduler, () => null); // takes the first RTL as its radio
        using var pipelines = new RadioPipelines(primary);
        var post = new ListeningPostService(pipelines, recoverRecordings: false);
        try
        {
            int frames = 0;
            byte[]? last = null;
            post.FrameReady += payload =>
            {
                Interlocked.Increment(ref frames);
                last = payload;
            };
            Assert.Equal(ListeningPostBand.FmBroadcast.Id, post.Band.Id);

            await post.StartAsync(simulate: false);

            var coverage = post.Coverage;
            Assert.NotNull(coverage);
            Assert.Equal(3, coverage!.Count);
            Assert.Single(post.CoverageGaps);
            Assert.False(post.IsSimulated);
            Assert.Equal(3, scheduler.Leases.Count);
            Assert.All(scheduler.Leases, l => Assert.Equal("Listening Post", l.Request.Owner));
            // Every RTL tuned to its own stretch, between channels
            var tuned = radios.Select(r => r.TunedMHz).OrderBy(f => f).ToList();
            Assert.Equal(3, tuned.Distinct().Count());
            Assert.All(tuned, f => Assert.InRange(f, 88, 108));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref frames) < 5 && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.True(frames >= 5, $"{frames} frames");
            Assert.Equal(2, last![0]); // frame version
            Assert.Contains("RTL-SDR", post.SourceLabel);
        }
        finally
        {
            await post.StopAsync();
            post.Dispose();
        }
        Assert.Empty(scheduler.Leases);
    }

    [Fact]
    public async Task AWideRadio_StillTakesTheBandWhole()
    {
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        registry.Add(new NoiseRtl("rtl1"));
        var primary = new RadioPipeline(98.0, registry, scheduler, () => null);
        using var pipelines = new RadioPipelines(primary);
        var post = new ListeningPostService(pipelines, recoverRecordings: false);
        try
        {
            // 10 m FM is set to 2 MSPS: one RTL takes it as defined
            await post.SetBandAsync(ListeningPostBand.TenMetersFm);
            await post.StartAsync(simulate: false);
            Assert.Null(post.Coverage);
            Assert.False(post.IsSimulated);
        }
        finally
        {
            await post.StopAsync();
            post.Dispose();
        }
    }

    [Fact]
    public async Task ASegmentMoved_RetunesItsRadioLive_AndTheOthersKeepRunning()
    {
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        var radios = Enumerable.Range(1, 2).Select(i => new NoiseRtl($"rtl{i}")).ToList();
        foreach (var radio in radios)
            registry.Add(radio);
        var primary = new RadioPipeline(98.0, registry, scheduler, () => null);
        using var pipelines = new RadioPipelines(primary);
        var post = new ListeningPostService(pipelines, recoverRecordings: false);
        try
        {
            int frames = 0;
            post.FrameReady += _ => Interlocked.Increment(ref frames);
            await post.StartAsync(simulate: false);
            var before = post.Coverage!;
            Assert.Equal(2, before.Count);
            var leases = scheduler.Leases.ToList();
            var tunedBefore = radios.Select(r => r.TunedMHz).ToList();

            // The second radio dragged up to 100 MHz
            Assert.True(post.MoveSegment(1, 100.0));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (post.Coverage![1].Covers == before[1].Covers && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            var after = post.Coverage!;
            Assert.Equal(100.0, after[1].Covers.LowMHz, 6);
            Assert.Equal(before[0].Covers, after[0].Covers);
            // Retuned on the same leases: nothing was stopped or reopened
            Assert.Equal(leases, scheduler.Leases.ToList());
            Assert.Equal(1, radios.Select((r, i) => r.TunedMHz != tunedBefore[i]).Count(changed => changed));
            Assert.Contains(radios, r => Math.Abs(r.TunedMHz - 101.0) < 0.15);
            // The gap is now on both sides of it
            Assert.Equal(2, post.CoverageGaps.Count);

            // Frames keep coming after the move
            int at = Volatile.Read(ref frames);
            deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref frames) < at + 5 && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.True(frames >= at + 5, $"{frames - at} frames after the move");

            // Already there, onto the other radio, or out of range: refused
            Assert.False(post.MoveSegment(1, 100.0));
            Assert.False(post.MoveSegment(1, before[0].Covers.LowMHz));
            Assert.False(post.MoveSegment(5, 95.0));
        }
        finally
        {
            await post.StopAsync();
            post.Dispose();
        }
        Assert.Empty(scheduler.Leases);
    }
}
