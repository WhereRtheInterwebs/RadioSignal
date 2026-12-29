using System;
using System.Collections.Generic;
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
        public double LnaSet { get; private set; } = -1;
        public double LNAGainDb { set => LnaSet = value; }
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

            // All three given to the band (it takes only one by itself)
            await post.SetRadiosAsync(registry.Hosts.Select(h => h.Id).ToList());
            await post.StartAsync(simulate: false);
            // Giving it radios starts it too, in the background: the call above returns at once when that start came first
            await Until(() => post.IsRunning && !post.IsStarting, "the band to run");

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
            // One stretch, the whole band, on its one radio
            Assert.Single(post.Coverage!);
            Assert.Equal(ListeningPostService.BandRadioRole.Whole, Assert.Single(post.Radios).Role);
            Assert.Empty(post.CoverageGaps);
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
            await post.SetRadiosAsync(registry.Hosts.Select(h => h.Id).ToList());
            await post.StartAsync(simulate: false);
            // Giving it radios starts it too, in the background: the call above returns at once when that start came first
            await Until(() => post.IsRunning && !post.IsStarting, "the band to run");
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

    // ---- Bands and their radios (ListeningPostHub) ----

    private static async Task Until(Func<bool> condition, string what, double seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(30);
        Assert.True(condition(), what);
    }

    /// <summary>A hub over <paramref name="count"/> noise RTLs, the first of which is the main pipeline's radio.</summary>
    private static (ListeningPostHub Hub, RadioPipelines Pipelines, RadioRegistry Registry, RadioScheduler Scheduler, List<NoiseRtl> Radios, List<string> Ids) MakeHub(int count)
    {
        var registry = new RadioRegistry();
        var scheduler = new RadioScheduler(registry);
        var radios = Enumerable.Range(1, count).Select(i => new NoiseRtl($"rtl{i}")).ToList();
        foreach (var radio in radios)
            registry.Add(radio);
        var pipelines = new RadioPipelines(new RadioPipeline(98.0, registry, scheduler, () => null));
        var hub = new ListeningPostHub(new ListeningPostService(pipelines, recoverRecordings: false), pipelines);
        return (hub, pipelines, registry, scheduler, radios, registry.Hosts.Select(h => h.Id).ToList());
    }

    private static async Task CloseAll(ListeningPostHub hub, RadioPipelines pipelines, RadioScheduler scheduler, RadioRegistry registry)
    {
        foreach (var session in hub.All)
            await session.StopAsync();
        hub.Dispose();
        hub.Primary.Dispose();
        pipelines.Dispose();
        scheduler.Dispose();
        registry.Dispose();
    }

    [Fact]
    public async Task ABand_TakesOneRadio_LeavingTheOthersFree()
    {
        var (hub, pipelines, registry, scheduler, _, _) = MakeHub(2);
        try
        {
            await hub.Primary.StartAsync(simulate: false);
            Assert.Single(hub.Primary.RadioIds);
            Assert.Single(hub.Primary.Coverage!);
            Assert.NotEmpty(hub.Primary.CoverageGaps); // one RTL can't hear all of FM
            Assert.Single(scheduler.Leases);
        }
        finally
        {
            await CloseAll(hub, pipelines, scheduler, registry);
        }
    }

    [Fact]
    public async Task ASecondBand_TakesAFreeRadio_InsteadOfWaitingForTheFirstBandsOnes()
    {
        var (hub, pipelines, registry, scheduler, _, _) = MakeHub(2);
        try
        {
            await hub.Primary.StartAsync(simulate: false);
            var ten = await hub.AddAsync(ListeningPostBand.TenMetersFm);
            await Until(() => ten.IsRunning, "the second band listens");

            Assert.False(ten.IsSimulated);
            Assert.Single(ten.RadioIds);
            Assert.DoesNotContain(ten.RadioIds[0], hub.Primary.RadioIds);
            Assert.Equal(ListeningPostService.BandRadioRole.Whole, Assert.Single(ten.Radios).Role);
            Assert.Equal(2, scheduler.Leases.Count);
        }
        finally
        {
            await CloseAll(hub, pipelines, scheduler, registry);
        }
    }

    [Fact]
    public async Task WithEveryRadioInABand_ANewBandSaysSo_AndABandsOnlyRadioMovesTo_ItAndBack_WhereDropped()
    {
        var (hub, pipelines, registry, scheduler, _, _) = MakeHub(1);
        try
        {
            await hub.Primary.StartAsync(simulate: false);
            var ten = await hub.AddAsync(ListeningPostBand.TenMetersFm);
            await Until(() => ten.Status.Contains("another band"), "it says every radio is on another band");
            Assert.False(ten.IsRunning);
            Assert.False(ten.IsStarting);
            Assert.Empty(ten.RadioIds);
            // FM's only radio moves to 10 m: FM stays open with none, 10 m listens on it
            var option = Assert.Single(hub.RadioOptions(ten));
            Assert.Null(option.WhyNot);
            Assert.Null(await hub.AddRadioAsync(ten, option.Host.Id));
            await Until(() => ten.IsRunning, "10 m listens on FM's radio");
            Assert.Empty(hub.Primary.RadioIds);
            Assert.False(hub.Primary.IsRunning);
            Assert.Equal(ListeningPostService.NoRadioStatus, hub.Primary.Status);
            Assert.Equal(2, hub.All.Count);

            // Dropped back on FM at 100 MHz: FM listens again, tuned there; 10 m is left with none
            Assert.Null(await hub.AddRadioAsync(hub.Primary, option.Host.Id, 100.0));
            await Until(() => hub.Primary.IsRunning && hub.Primary.Coverage?.Count == 1, "FM listens again");
            Assert.Equal(100.0, hub.Primary.Coverage![0].Covers.LowMHz, 1);
            Assert.False(ten.IsRunning);
            Assert.Empty(ten.RadioIds);
            Assert.Single(scheduler.Leases);
        }
        finally
        {
            await CloseAll(hub, pipelines, scheduler, registry);
        }
    }

    [Fact]
    public async Task RadiosAreAdded_Removed_AndMovedBetweenBands_ABandLeftWithNoneStaysOpen()
    {
        var (hub, pipelines, registry, scheduler, _, ids) = MakeHub(3);
        try
        {
            var fm = hub.Primary;
            await fm.StartAsync(simulate: false);
            var ten = await hub.AddAsync(ListeningPostBand.TenMetersFm);
            await Until(() => ten.IsRunning, "10 m listens");
            string tenRadio = ten.RadioIds[0];
            string free = ids.Except(fm.RadioIds).Except(ten.RadioIds).Single();

            // The free radio added to FM where it was dropped (100 MHz): it joins live, the first radio not touched
            var firstLease = scheduler.Leases.Single(l => fm.RadioIds.Contains(l.Host.Id));
            var firstCovers = fm.Coverage![0].Covers;
            Assert.Null(await hub.AddRadioAsync(fm, free, 100.0));
            await Until(() => fm.Coverage?.Count == 2, "FM split over two radios");
            Assert.Equal(3, scheduler.Leases.Count);
            Assert.Contains(firstLease, scheduler.Leases);
            Assert.Equal(firstCovers, fm.Coverage![0].Covers);
            Assert.Equal(100.0, fm.Coverage![1].Covers.LowMHz, 1);
            Assert.True(fm.IsRunning);

            // 10 m's only radio given back: the band stays open with none, listening to nothing
            Assert.Null(await hub.RemoveRadioAsync(ten, tenRadio));
            await Until(() => !ten.IsRunning && !ten.IsStarting && scheduler.Leases.Count == 2, "10 m lets its radio go");
            Assert.Empty(ten.RadioIds);
            Assert.Equal(ListeningPostService.NoRadioStatus, ten.Status);
            Assert.Contains(ten, hub.All);
            Assert.Contains(firstLease, scheduler.Leases);

            // Given it again, 10 m listens on it
            Assert.Null(await hub.AddRadioAsync(ten, tenRadio));
            await Until(() => ten.IsRunning && ten.Coverage?.Count == 1, "10 m listens again");

            // One given back to FM is free again; 10 m's only radio moves to FM, leaving 10 m with none
            Assert.Null(await hub.RemoveRadioAsync(fm, free));
            await Until(() => fm.Coverage?.Count == 1, "FM on one radio again");
            Assert.Contains(firstLease, scheduler.Leases); // the radio left behind carried on, where it was
            Assert.Equal(firstCovers, fm.Coverage![0].Covers);
            Assert.True(fm.IsRunning);
            Assert.Null(await hub.AddRadioAsync(fm, tenRadio));
            Assert.Contains(tenRadio, fm.RadioIds);
            Assert.Empty(ten.RadioIds);
            await Until(() => !ten.IsRunning && fm.Coverage?.Count == 2 && scheduler.Leases.Count == 2, "FM on both radios, 10 m on none");
            Assert.Contains(firstLease, scheduler.Leases);
        }
        finally
        {
            await CloseAll(hub, pipelines, scheduler, registry);
        }
    }

    [Fact]
    public async Task ClosingThePagesOwnBand_HandsItTheNextBand_WithItsRadios()
    {
        var (hub, pipelines, registry, scheduler, _, _) = MakeHub(2);
        try
        {
            await hub.Primary.StartAsync(simulate: false);
            var ten = await hub.AddAsync(ListeningPostBand.TenMetersFm);
            await Until(() => ten.IsRunning, "10 m listens");
            var tenRadios = ten.RadioIds;

            await hub.RemoveAsync(hub.Primary);
            Assert.Empty(hub.Extra);
            Assert.Equal(ListeningPostBand.TenMetersFm.Id, hub.Primary.Band.Id);
            Assert.Equal(tenRadios, hub.Primary.RadioIds);
            await Until(() => hub.Primary.IsRunning, "the page's own session listens to 10 m");
            Assert.False(hub.Primary.IsSimulated);
            Assert.Single(scheduler.Leases);

            // The last band stays
            await hub.RemoveAsync(hub.Primary);
            Assert.Equal(ListeningPostBand.TenMetersFm.Id, hub.Primary.Band.Id);
        }
        finally
        {
            await CloseAll(hub, pipelines, scheduler, registry);
        }
    }

    [Fact]
    public async Task ARadiosGain_IsItsOwn_AndReachesItsStreamLive()
    {
        var (hub, pipelines, registry, scheduler, radios, _) = MakeHub(1);
        try
        {
            var post = hub.Primary;
            await post.SetBandAsync(ListeningPostBand.TenMetersFm);
            await post.StartAsync(simulate: false);
            string id = Assert.Single(post.RadioIds);

            post.SetGain(id, new ListeningPostGain(33.3, 0, true));
            var gain = post.GainOf(id);
            Assert.Equal(33.3, gain.LnaDb, 3);
            Assert.False(gain.Amp); // an RTL-SDR has no amplifier
            Assert.Equal(33.3, radios[0].LnaSet, 3);
        }
        finally
        {
            await CloseAll(hub, pipelines, scheduler, registry);
        }
    }
}
