using System;
using System.Linq;
using RadioSignal.Dsp;
using Xunit;

namespace RadioSignal.Tests;

public class HopTrackerTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private const double LiveRateMHz = 8.0;
    private const int FrameSamples = 500_000; // 62.5 ms at 8 MSPS, like the live stream

    /// <summary>Sweeps the simulated 915 MHz band for a few seconds and hands the learned hopper to a tracker.</summary>
    private static (HopTracker Tracker, DateTime End) LearnFromSimulatedSweep(double seconds = 6)
    {
        var assembler = new SweepSpectrumAssembler(900, 940, 2048) { HopDetectionEnabled = true };
        var sim = new SweepSignalSimulator();
        var tunings = sim.TuningOrder(assembler.StartMHz, assembler.StopMHz).ToArray();
        var clock = T0;
        var tracker = new HopTracker();
        int blocks = (int)(seconds * 1000 / SweepSpectrumAssembler.NominalBlockMs);
        for (int b = 0; b < blocks; b++)
        {
            clock = clock.AddMilliseconds(SweepSpectrumAssembler.NominalBlockMs);
            assembler.ProcessBlock(sim.GenerateBlock(tunings[b % tunings.Length], clock), clock);
        }
        var frame = assembler.TakeFrame("test")!;
        var hopper = Assert.Single(frame.Hopping.Hoppers);
        Assert.Equal(HopLockState.Locked, hopper.Lock);
        tracker.LearnFromSweep(frame.Hopping);
        Assert.True(tracker.HasModel);
        return (tracker, clock);
    }

    private static byte[] LiveFrame(double centerMHz, DateTime trueEndUtc, Random rng)
    {
        var iq = new byte[FrameSamples * 2];
        for (int i = 0; i < iq.Length; i++)
            iq[i] = unchecked((byte)(sbyte)Math.Round(rng.NextDouble() * 4 - 2));
        SweepSignalSimulator.AddToLiveFrame(iq, centerMHz, LiveRateMHz, trueEndUtc);
        return iq;
    }

    /// <summary>Feeds contiguous live frames; <paramref name="clockErrorMs"/> is how far the receiver's timestamps are off.</summary>
    private static DateTime StreamLive(HopTracker tracker, DateTime start, double seconds, double centerMHz, double clockErrorMs = 0,
        int dropAtFrame = -1, double dropMs = 0)
    {
        var rng = new Random(7);
        var end = start;
        int frames = (int)(seconds * 1000 / (FrameSamples / (LiveRateMHz * 1000)));
        for (int f = 0; f < frames; f++)
        {
            end = end.AddMilliseconds(FrameSamples / (LiveRateMHz * 1000));
            // USB overflow: some samples never arrive, so the air moves on further than the sample count says
            if (f == dropAtFrame)
                end = end.AddMilliseconds(dropMs);
            tracker.ObserveLive(LiveFrame(centerMHz, end, rng), centerMHz, LiveRateMHz, end.AddMilliseconds(clockErrorMs));
        }
        return end;
    }

    /// <summary>Predicted hops (mid-dwell) land on the channel the simulator actually uses then.</summary>
    private static void AssertPredictionsMatch(HopperInfo h, DateTime anchorUtc, double clockErrorMs, int minHops = 6)
    {
        var predicted = h.Schedule.Where(e => e.StartMs > 0).Take(40).ToList();
        Assert.True(predicted.Count >= minHops, $"{predicted.Count} predicted hops");
        int hits = 0;
        foreach (var e in predicted)
        {
            // The tracker's clock runs clockErrorMs ahead of the true air time
            var at = anchorUtc.AddMilliseconds(e.StartMs + 0.4 * SweepSignalSimulator.HopperDwellMs - clockErrorMs);
            var truth = SweepSignalSimulator.HopperFrequencyAt(at.TimeOfDay.TotalMilliseconds);
            if (truth is double f && e.FrequencyMHz is double p && Math.Abs(f - p) < 0.05)
                hits++;
        }
        Assert.True(hits >= predicted.Count - 1, $"{hits}/{predicted.Count} predicted hops on the right channel");
    }

    [Fact]
    public void LiveFrames_ResyncTheClock_AndKeepPredictingTheChannel()
    {
        var (tracker, end) = LearnFromSimulatedSweep();
        // Tuned to 914 MHz at 8 MSPS: about 15 of the 50 channels are in the receive window
        end = StreamLive(tracker, end, 3.0, 914.0);

        var h = Assert.Single(tracker.Snapshot(end).Hoppers);
        Assert.Equal(HopLockState.Tracking, h.Lock);
        Assert.True(h.LiveSyncs >= 20, $"{h.LiveSyncs} live syncs");
        Assert.InRange(h.TimingUncertaintyMs!.Value, 0, 3.0);
        Assert.InRange(h.HopPeriodMs!.Value, 19.9, 20.1);
        // A reader that keeps up loses nothing
        Assert.InRange(tracker.SampleLossFraction!.Value, 0, 0.01);
        // The channel pattern in the receive window repeats with the simulator's 50-hop sequence, learned from the live stream
        Assert.Equal(SweepSignalSimulator.HopperChannelCount, h.CycleLength);
        AssertPredictionsMatch(h, end, 0);
    }

    [Fact]
    public void ReceiverClockOffset_Islearned()
    {
        var (tracker, end) = LearnFromSimulatedSweep();
        // The live stream's timestamps run 6 ms late (USB buffering): the tracker has to move its clock to match
        end = StreamLive(tracker, end, 3.0, 914.0, clockErrorMs: 6.0);

        var h = Assert.Single(tracker.Snapshot(end.AddMilliseconds(6.0)).Hoppers);
        Assert.Equal(HopLockState.Tracking, h.Lock);
        AssertPredictionsMatch(h, end.AddMilliseconds(6.0), 6.0);
    }

    [Fact]
    public void ClockOffByWholeHops_IsRenumberedFromTheChannelsSeen()
    {
        var (tracker, end) = LearnFromSimulatedSweep();
        // 40 ms = exactly two of the simulator's hops: the timing syncs perfectly, only the channels show the numbering is off
        end = StreamLive(tracker, end, 1.5, 914.0, clockErrorMs: 40.0);

        var h = Assert.Single(tracker.Snapshot(end.AddMilliseconds(40.0)).Hoppers);
        Assert.Equal(HopLockState.Tracking, h.Lock);
        AssertPredictionsMatch(h, end.AddMilliseconds(40.0), 40.0);
    }

    [Fact]
    public void DroppedSamples_DoNotCostTheLock()
    {
        var (tracker, end) = LearnFromSimulatedSweep();
        end = StreamLive(tracker, end, 2.0, 914.0);
        // 40 ms of samples lost mid-stream (two of the simulator's 20 ms hops): the sample clock must catch up rather than
        // leave every later hop start outside the sync gate
        end = StreamLive(tracker, end, 2.0, 914.0, dropAtFrame: 3, dropMs: 40.0);

        var h = Assert.Single(tracker.Snapshot(end).Hoppers);
        Assert.Equal(HopLockState.Tracking, h.Lock);
        Assert.InRange(h.TimingUncertaintyMs!.Value, 0, 3.0);
        AssertPredictionsMatch(h, end, 0);
    }

    [Fact]
    public void At20Msps_AReaderThatCantKeepUp_StillSyncs()
    {
        var (tracker, end) = LearnFromSimulatedSweep();
        // 500k samples at 20 MSPS = 25 ms per frame, but the reader only comes back every ~37 ms: the HackRF drops the rest.
        // Every frame starts after a gap, and the read time jitters by a few ms.
        const double rate = 20.0;
        const int frameSamples = 500_000;
        double frameMs = frameSamples / (rate * 1000);
        var rng = new Random(11);
        for (int f = 0; f < 120; f++)
        {
            end = end.AddMilliseconds(frameMs + 10 + rng.NextDouble() * 5);
            var iq = new byte[frameSamples * 2];
            for (int i = 0; i < iq.Length; i++)
                iq[i] = unchecked((byte)(sbyte)Math.Round(rng.NextDouble() * 4 - 2));
            SweepSignalSimulator.AddToLiveFrame(iq, 914.0, rate, end);
            tracker.ObserveLive(iq, 914.0, rate, end.AddMilliseconds(rng.NextDouble() * 3));
        }

        var h = Assert.Single(tracker.Snapshot(end).Hoppers);
        Assert.Equal(HopLockState.Tracking, h.Lock);
        Assert.True(h.LiveSyncs >= 20, $"{h.LiveSyncs} live syncs");
        Assert.True(h.LastSyncUtc > end.AddMilliseconds(-200), $"last sync {(end - h.LastSyncUtc!.Value).TotalMilliseconds:F0} ms ago");
        // 10–15 ms lost per 35–40 ms of air: about a third
        Assert.InRange(tracker.SampleLossFraction!.Value, 0.25, 0.40);
        AssertPredictionsMatch(h, end, 0);
    }

    [Fact]
    public void WithoutLiveHops_ItStaysSure_ThenCoasts_ThenLosesTheLock()
    {
        var (tracker, end) = LearnFromSimulatedSweep();
        end = StreamLive(tracker, end, 2.0, 914.0);
        // Then tuned far away (433 MHz): no hopper channel in the window, nothing to re-sync from
        end = StreamLive(tracker, end, 0.5, 433.92);

        // 25 hops without a sync: the learnt clock is still sure enough to call it tracking
        var soon = Assert.Single(tracker.Snapshot(end).Hoppers);
        Assert.Equal(HopLockState.Tracking, soon.Lock);
        Assert.NotEmpty(soon.Schedule);

        // Much later the uncertainty has grown: first no longer tracking, then lost
        var after = Assert.Single(tracker.Snapshot(end.AddSeconds(30)).Hoppers);
        Assert.NotEqual(HopLockState.Tracking, after.Lock);
        Assert.True(after.TimingUncertaintyMs > soon.TimingUncertaintyMs);

        var later = Assert.Single(tracker.Snapshot(end.AddMinutes(5)).Hoppers);
        Assert.Equal(HopLockState.Lost, later.Lock);
        Assert.Empty(later.Schedule);
        Assert.True(later.TimingUncertaintyMs > soon.TimingUncertaintyMs);
    }

    [Fact]
    public void NearAt_ReportsWhenTheHopperIsOnTheWatchedChannel()
    {
        var (tracker, end) = LearnFromSimulatedSweep();
        end = StreamLive(tracker, end, 2.0, 914.0);

        int agree = 0, total = 0;
        for (int k = 0; k < 50; k++)
        {
            var at = end.AddMilliseconds(5 + k * SweepSignalSimulator.HopperDwellMs + 0.4 * SweepSignalSimulator.HopperDwellMs);
            var truth = SweepSignalSimulator.HopperFrequencyAt(at.TimeOfDay.TotalMilliseconds);
            var r = tracker.NearAt(at, SweepSignalSimulator.ProbeMHz, 1);
            Assert.NotNull(r);
            bool truthNear = truth is double f && Math.Abs(f - SweepSignalSimulator.ProbeMHz) <= 1.5 * SweepSignalSimulator.HopperSpacingMHz;
            total++;
            if (r!.Value.Near == truthNear) agree++;
        }
        Assert.True(agree >= total - 1, $"{agree}/{total}");
    }
}
