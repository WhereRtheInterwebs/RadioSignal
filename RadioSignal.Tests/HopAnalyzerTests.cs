using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Dsp;
using Xunit;

namespace RadioSignal.Tests;

public class HopAnalyzerTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const double BinKHz = 9.77;

    /// <summary>
    /// Feeds synthetic sweep passes every <paramref name="passMs"/>: one hopper event when <paramref name="hopperAt"/>
    /// returns a frequency, plus any <paramref name="extra"/> events (frequency, bandwidth kHz, power dB) at that time.
    /// </summary>
    private static HopAnalysis Run(
        Func<double, double?> hopperAt,
        double seconds = 20.0,
        double passMs = 5.0,
        Func<double, IEnumerable<(double F, double Bw, double P)>>? extra = null)
    {
        var analyzer = new HopAnalyzer(BinKHz);
        var rng = new Random(7);
        long pass = 0;
        for (double t = 0; t < seconds * 1000.0; t += passMs, pass++)
        {
            var time = T0.AddMilliseconds(t);
            var events = new List<SweepEvent>();
            if (hopperAt(t) is double f)
                events.Add(new SweepEvent(pass, time, f + (rng.NextDouble() - 0.5) * 0.004, 180 + rng.Next(-20, 21), 80 + rng.NextDouble() * 2));
            if (extra != null)
            {
                foreach (var (ef, bw, p) in extra(t))
                    events.Add(new SweepEvent(pass, time, ef, bw, p));
            }
            analyzer.AddPass(pass, time, events.ToArray());
        }
        return analyzer.Analyze();
    }

    private static readonly int[] RandomChannels = BuildRandomChannels();

    private static int[] BuildRandomChannels()
    {
        var rng = new Random(42);
        var channels = new int[4096];
        for (int i = 0; i < channels.Length; i++)
        {
            int ch;
            do ch = rng.Next(SweepSignalSimulator.HopperChannelCount);
            while (i > 0 && ch == channels[i - 1]);
            channels[i] = ch;
        }
        return channels;
    }

    private static double? RandomHopper(double ms)
    {
        long slot = (long)Math.Floor(ms / SweepSignalSimulator.HopperDwellMs);
        if (ms - slot * SweepSignalSimulator.HopperDwellMs >= 0.85 * SweepSignalSimulator.HopperDwellMs)
            return null;
        int ch = RandomChannels[slot % RandomChannels.Length];
        return SweepSignalSimulator.HopperFirstChannelMHz + ch * SweepSignalSimulator.HopperSpacingMHz;
    }

    [Fact]
    public void FixedSequenceHopper_LearnsGridDwellSequenceAndPredictsNextHop()
    {
        var result = Run(SweepSignalSimulator.HopperFrequencyAt);

        var hopper = Assert.Single(result.Hoppers);
        Assert.Equal(SweepSignalSimulator.HopperChannelCount, hopper.ChannelCount);
        Assert.InRange(hopper.SpacingKHz, 510, 514);
        Assert.InRange(hopper.FirstChannelMHz, 902.19, 902.21);
        Assert.InRange(hopper.LastChannelMHz, 927.27, 927.31);
        Assert.True(hopper.Exclusivity > 0.95, $"exclusivity {hopper.Exclusivity:P0}");

        Assert.False(hopper.DwellBelowResolution);
        Assert.InRange(hopper.DwellMs!.Value, 12, 28);
        Assert.InRange(hopper.HopPeriodMs!.Value, 18, 22);

        Assert.Equal(HopSequenceKind.Fixed, hopper.Sequence);
        Assert.True(hopper.SequenceDeterminism > 0.9, $"determinism {hopper.SequenceDeterminism:P0}");
        Assert.Equal(SweepSignalSimulator.HopperChannelCount, hopper.CycleLength);

        // The prediction must match the simulator's actual next channel
        Assert.NotNull(hopper.Next);
        Assert.NotNull(hopper.Next!.FrequencyMHz);
        double predictedAtMs = (result.LatestPassUtc - T0).TotalMilliseconds + hopper.Next.EtaMs;
        double? actual = SweepSignalSimulator.HopperFrequencyAt(predictedAtMs + 2.0);
        Assert.NotNull(actual);
        Assert.Equal(actual!.Value, hopper.Next.FrequencyMHz!.Value, 2);

        // Timetable: every predicted hop matches the simulator at its predicted time
        Assert.Equal(HopLockState.Locked, hopper.Lock);
        Assert.True(hopper.RecentHits >= hopper.RecentChecked - 1, $"{hopper.RecentHits}/{hopper.RecentChecked}");
        Assert.True(hopper.Schedule[0].Observed);
        var predicted = hopper.Schedule.Skip(1).ToList();
        Assert.True(predicted.Count >= 6, $"{predicted.Count} predicted hops");
        foreach (var e in predicted)
        {
            double at = (result.LatestPassUtc - T0).TotalMilliseconds + e.StartMs + 2.0;
            Assert.Equal(SweepSignalSimulator.HopperFrequencyAt(at)!.Value, e.FrequencyMHz!.Value, 2);
        }

        // Hop order is one full cycle through every channel, consistent with the timetable
        Assert.Equal(SweepSignalSimulator.HopperChannelCount, hopper.HopOrder.Count);
        Assert.Equal(hopper.HopOrder.Count, hopper.HopOrder.Distinct().Count());
        int pos = hopper.HopOrder.ToList().IndexOf(hopper.Schedule[0].GridIndex!.Value);
        Assert.Equal(hopper.HopOrder[(pos + 1) % hopper.HopOrder.Count], predicted[0].GridIndex);

        Assert.All(hopper.Channels, c => Assert.False(c.IsAnomalous, $"{c.FrequencyMHz}: {c.AnomalyReason}"));
        Assert.Empty(result.Residuals);
    }

    // Like the Lymow mower: +6 slots per hop around 53 slots, but 3 slots are barred and jumped over, so the order
    // repeats every 50 hops and a plain "+6, wrap at 53" rule falls one hop behind at every barred slot
    private static readonly int[] BarredSlots = { 7, 20, 41 };
    private const double SkipPeriodMs = 300.0;

    private static int SkipHopperSlot(long hop)
    {
        int k = 0;
        for (long i = 0; i < hop % 50; i++)
            do k = (k + 6) % 53; while (BarredSlots.Contains(k));
        return k;
    }

    private static double? SkipHopper(double ms)
    {
        long hop = (long)Math.Floor(ms / SkipPeriodMs);
        if (ms - hop * SkipPeriodMs >= 0.6 * SkipPeriodMs)
            return null;
        return 902.5 + SkipHopperSlot(hop) * 0.512;
    }

    [Fact]
    public void ArithmeticHopper_JumpingOverBarredSlots_IsPredictedWithoutFallingBehind()
    {
        var result = Run(SkipHopper, seconds: 30.0);

        var hopper = Assert.Single(result.Hoppers);
        Assert.Equal(HopSequenceKind.Fixed, hopper.Sequence);
        Assert.Equal(6, hopper.StepChannels);
        Assert.Equal(53, hopper.WrapChannels);
        Assert.Equal(50, hopper.CycleLength);
        Assert.Equal(50, hopper.HopOrder.Count);
        Assert.Equal(HopLockState.Locked, hopper.Lock);

        // Every predicted hop (including ones across a barred slot) lands on the right channel
        foreach (var e in hopper.Schedule.Skip(1))
        {
            double at = (result.LatestPassUtc - T0).TotalMilliseconds + e.StartMs + 5.0;
            Assert.Equal(SkipHopper(at)!.Value, e.FrequencyMHz!.Value, 2);
        }
        // ...and the order, walked a whole cycle from the current hop, matches the hopper's own sequence
        int pos = hopper.HopOrder.ToList().IndexOf(hopper.Schedule[0].GridIndex!.Value);
        long hopNow = (long)Math.Floor(((result.LatestPassUtc - T0).TotalMilliseconds + hopper.Schedule[0].StartMs + 5.0) / SkipPeriodMs);
        for (int i = 0; i < 50; i++)
            Assert.Equal(902.5 + SkipHopperSlot(hopNow + i) * 0.512, hopper.GridFrequencyMHz(hopper.HopOrder[(pos + i) % 50]), 2);
    }

    [Fact]
    public void BarredSlots_AreRememberedAcrossAnalyses_WhenTheCycleIsLongerThanTheWindow()
    {
        // One hop per second like the mower: the 50-hop cycle (50 s) is longer than the 30 s analysis window, so no single
        // window shows all three jumps over barred slots
        const double periodMs = 1000.0;
        double? Hopper(double ms)
        {
            long hop = (long)Math.Floor(ms / periodMs);
            return ms - hop * periodMs < 0.35 * periodMs ? 902.5 + SkipHopperSlot(hop) * 0.512 : null;
        }

        var analyzer = new HopAnalyzer(BinKHz);
        var rng = new Random(3);
        HopAnalysis result = HopAnalysis.Empty;
        long pass = 0;
        for (double t = 0; t < 130_000; t += 5.0, pass++)
        {
            var time = T0.AddMilliseconds(t);
            var events = Hopper(t) is double f
                ? new[] { new SweepEvent(pass, time, f + (rng.NextDouble() - 0.5) * 0.004, 180, 80) }
                : Array.Empty<SweepEvent>();
            analyzer.AddPass(pass, time, events);
            if (pass % 2000 == 0 && t > 0)
                result = analyzer.Analyze(); // the sweep re-analyses every few seconds
        }
        result = analyzer.Analyze();

        var hopper = Assert.Single(result.Hoppers);
        Assert.Equal(50, hopper.CycleLength);
        Assert.Equal(50, hopper.HopOrder.Count);
        int pos = hopper.HopOrder.ToList().IndexOf(hopper.Schedule[0].GridIndex!.Value);
        long hopNow = (long)Math.Floor(((result.LatestPassUtc - T0).TotalMilliseconds + hopper.Schedule[0].StartMs + 5.0) / periodMs);
        for (int i = 0; i < 50; i++)
            Assert.Equal(902.5 + SkipHopperSlot(hopNow + i) * 0.512, hopper.GridFrequencyMHz(hopper.HopOrder[(pos + i) % 50]), 2);
    }

    [Fact]
    public void RandomSequenceHopper_IsDetectedButOnlyTimingIsPredictable()
    {
        var result = Run(RandomHopper);

        var hopper = Assert.Single(result.Hoppers);
        Assert.True(hopper.ChannelCount >= 45, $"{hopper.ChannelCount} channels");
        Assert.Equal(HopSequenceKind.Random, hopper.Sequence);
        Assert.Null(hopper.CycleLength);
        if (hopper.Next != null)
            Assert.Null(hopper.Next.FrequencyMHz);
        Assert.Equal(HopLockState.TimingOnly, hopper.Lock);
        Assert.Empty(hopper.HopOrder);
        Assert.All(hopper.Schedule.Skip(1), e => Assert.Null(e.FrequencyMHz));
    }

    [Fact]
    public void DeviceSharingAHopperChannel_IsFlaggedAndListedAsNotTheHopper()
    {
        // A narrow 40 ms "probe" burst every 3 s, 24 kHz below hopper channel 27 (916.024 MHz)
        var result = Run(SweepSignalSimulator.HopperFrequencyAt, extra: t =>
            t % SweepSignalSimulator.ProbePeriodMs < SweepSignalSimulator.ProbeBurstMs
                ? new[] { (SweepSignalSimulator.ProbeMHz, 20.0, 70.0) }
                : Array.Empty<(double, double, double)>());

        var hopper = Assert.Single(result.Hoppers);
        var anomalous = hopper.Channels.Where(c => c.IsAnomalous).ToList();
        var channel = Assert.Single(anomalous);
        Assert.InRange(channel.FrequencyMHz, 916.0, 916.05);

        var residual = Assert.Single(result.Residuals, r => r.OnHopperChannel);
        Assert.InRange(residual.FrequencyMHz, 915.98, 916.03);
        Assert.True(residual.Hits >= 5, $"{residual.Hits} bursts");

        Assert.Contains(result.MapPoints, p => p.Class == HopEventClass.Suspect);
    }

    /// <summary>
    /// 20 s of real HackRF sweep bursts (900–940 MHz) from a Lymow mower's RTK link: one hop per second, +6 channels per
    /// hop wrapping at 53, ~512 kHz grid, 230–670 ms on air per hop. The capture also contains overload splatter across
    /// the whole span, ±20 MHz sweep aliases, HackRF clock spurs (900/920/940 MHz) and unrelated activity at 936–939 MHz.
    /// </summary>
    private static HopAnalysis AnalyzeCapture(string fileName)
    {
        var analyzer = new HopAnalyzer(BinKHz);
        using (var reader = new System.IO.StreamReader(System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", fileName)))
        {
            foreach (var (pass, time, events) in HopAnalyzer.ReadEventsCsv(reader, T0))
                analyzer.AddPass(pass, time, events);
        }
        return analyzer.Analyze();
    }

    /// <summary>
    /// A second, 30 s live capture with busier activity elsewhere (936–939 MHz, and weaker ~84 dB bursts that may be a
    /// second device). The mower must still be the first, fully learned hopper.
    /// </summary>
    [Fact]
    public void RealLymowCapture2_MowerIsFoundFirstAndFullylearned()
    {
        var result = AnalyzeCapture("lymow_915_sweep_events_2.csv");

        var hopper = result.Hoppers[0];
        Assert.True(hopper.ChannelCount >= 25, $"{hopper.ChannelCount} channels");
        Assert.InRange(hopper.MeanPowerDb, 95, 100);
        Assert.InRange(hopper.SpacingKHz, 505, 515);
        Assert.InRange(hopper.HopPeriodMs!.Value, 950, 1050);
        Assert.Equal(6, hopper.StepChannels);
        Assert.Equal(53, hopper.WrapChannels);
        Assert.Equal(1.0, hopper.Exclusivity, 2);

        // The mower's order: 53 channels stepping +6
        Assert.Equal(53, hopper.HopOrder.Count);
        Assert.Equal((hopper.HopOrder[0] + 6 - hopper.HopOrder.Min()) % 53 + hopper.HopOrder.Min(), hopper.HopOrder[1]);
    }

    [Fact]
    public void RealLymowCapture_LearnsStepSequenceAndOneSecondPeriod()
    {
        var result = AnalyzeCapture("lymow_915_sweep_events.csv");

        var hopper = Assert.Single(result.Hoppers);
        Assert.InRange(hopper.SpacingKHz, 505, 520);
        Assert.InRange(hopper.FirstChannelMHz, 902.3, 902.6);
        Assert.True(hopper.ChannelCount >= 15, $"{hopper.ChannelCount} channels");
        Assert.InRange(hopper.HopPeriodMs!.Value, 950, 1050);
        Assert.InRange(hopper.DwellMs!.Value, 150, 800);
        Assert.Equal(HopSequenceKind.Fixed, hopper.Sequence);
        Assert.Equal(6, hopper.StepChannels);
        Assert.Equal(53, hopper.WrapChannels);
        Assert.NotNull(hopper.Next?.FrequencyMHz);

        // Clock spurs are reported as steady, not as bursts
        Assert.Contains(result.Steady, r => Math.Abs(r.FrequencyMHz - 920.0) < 0.02);
        Assert.DoesNotContain(result.Residuals, r => Math.Abs(r.FrequencyMHz - 920.0) < 0.02);

        // A weaker transmitter (probably the RTK base station) shares the mower's channel grid
        Assert.Contains(hopper.Channels, c => c.AnomalyReason.Contains("weaker bursts"));
        Assert.True(result.ArtifactCount > 10_000, $"{result.ArtifactCount} artifacts");
    }

    [Fact]
    public void Waterfall_WithManyBurstsPerPass_StillCoversTheWholeSpan()
    {
        // A narrow, busy sweep: 2 ms passes with 8 steady carriers is ~32,000 bursts in the 8 s map, far over the cap
        var analyzer = new HopAnalyzer(BinKHz);
        long pass = 0;
        for (double t = 0; t < 12_000; t += 2.0, pass++)
        {
            var time = T0.AddMilliseconds(t);
            var events = Enumerable.Range(0, 8).Select(i => new SweepEvent(pass, time, 865.0 + i * 0.5, 20, 60 + i)).ToArray();
            analyzer.AddPass(pass, time, events);
        }

        var result = analyzer.AnalyzeWaterfallOnly();
        Assert.True(result.MapPoints.Count <= 3000, $"{result.MapPoints.Count} points");
        Assert.True(result.MapRowPasses > 1);
        // Oldest row reaches (almost) the bottom of the map instead of stopping part way down
        Assert.True(result.MapPoints.Max(p => p.AgeMs) > result.MapSeconds * 1000.0 * 0.95, $"oldest {result.MapPoints.Max(p => p.AgeMs)} ms");
        // Every carrier is still in the newest row
        Assert.Equal(8, result.MapPoints.Where(p => p.AgeMs < result.PassIntervalMs * result.MapRowPasses).Select(p => p.FrequencyMHz).Distinct().Count());
    }

    [Fact]
    public void Assembler_WithDetectionOff_OnlyFillsTheWaterfall()
    {
        var assembler = new SweepSpectrumAssembler(900, 940, 2048);
        var sim = new SweepSignalSimulator();
        var tunings = sim.TuningOrder(assembler.StartMHz, assembler.StopMHz).ToArray();
        var clock = T0;
        for (int b = 0; b < (int)(2000 / SweepSpectrumAssembler.NominalBlockMs); b++)
        {
            clock = clock.AddMilliseconds(SweepSpectrumAssembler.NominalBlockMs);
            assembler.ProcessBlock(sim.GenerateBlock(tunings[b % tunings.Length], clock), clock);
        }

        var frame = assembler.TakeFrame("test")!;
        Assert.False(frame.Hopping.HopDetection);
        Assert.Empty(frame.Hopping.Hoppers);
        Assert.NotEmpty(frame.Hopping.MapPoints);
        Assert.All(frame.Hopping.MapPoints, p => Assert.Equal(HopEventClass.Other, p.Class));
        Assert.DoesNotContain(frame.Peaks, p => p.IsHopperChannel);
    }

    [Fact]
    public void ManySimultaneousCarriers_OnAGrid_AreNotAHopper()
    {
        var result = Run(_ => null, seconds: 5, extra: _ =>
            Enumerable.Range(0, 10).Select(k => (902.0 + k * 1.0, 50.0, 60.0)));

        Assert.Empty(result.Hoppers);
    }

    [Fact]
    public void Assembler_DetectsSimulatedHopperFromRawSweepBlocks()
    {
        var assembler = new SweepSpectrumAssembler(900, 940, 2048) { HopDetectionEnabled = true };
        var sim = new SweepSignalSimulator();
        var tunings = sim.TuningOrder(assembler.StartMHz, assembler.StopMHz).ToArray();

        var clock = T0;
        int blocks = (int)(6000 / SweepSpectrumAssembler.NominalBlockMs);
        for (int b = 0; b < blocks; b++)
        {
            clock = clock.AddMilliseconds(SweepSpectrumAssembler.NominalBlockMs);
            assembler.ProcessBlock(sim.GenerateBlock(tunings[b % tunings.Length], clock), clock);
        }

        var frame = assembler.TakeFrame("test");
        Assert.NotNull(frame);
        var hopper = Assert.Single(frame!.Hopping.Hoppers);
        Assert.True(hopper.ChannelCount >= 45, $"{hopper.ChannelCount} channels");
        Assert.InRange(hopper.SpacingKHz, 508, 516);
        Assert.InRange(hopper.ChannelBandwidthKHz, 40, 400);

        // Hopper channels are tagged so the peak list can hide them
        Assert.Contains(frame.Peaks, p => p.IsHopperChannel);

        // The simulated probe (narrow, 916.0 MHz, 40 ms every 3 s) sits on hopper channel 27 but is still found
        Assert.Contains(frame.Hopping.Residuals, r => r.OnHopperChannel && Math.Abs(r.FrequencyMHz - SweepSignalSimulator.ProbeMHz) < 0.06);
        Assert.Contains(hopper.Channels, c => c.IsAnomalous && Math.Abs(c.FrequencyMHz - SweepSignalSimulator.ProbeMHz) < 0.06);
    }
}
