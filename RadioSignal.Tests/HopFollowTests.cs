using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Dsp;
using RadioSignal.Hardware;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

public class HopFollowTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly ITestOutputHelper _out;

    public HopFollowTests(ITestOutputHelper output) => _out = output;

    private static (HopTracker Tracker, DateTime End) LearnFromSimulatedSweep(double seconds = 6)
    {
        var assembler = new SweepSpectrumAssembler(900, 940, 2048) { HopDetectionEnabled = true };
        var sim = new SweepSignalSimulator();
        var tunings = sim.TuningOrder(assembler.StartMHz, assembler.StopMHz).ToArray();
        var clock = T0;
        int blocks = (int)(seconds * 1000 / SweepSpectrumAssembler.NominalBlockMs);
        for (int b = 0; b < blocks; b++)
        {
            clock = clock.AddMilliseconds(SweepSpectrumAssembler.NominalBlockMs);
            assembler.ProcessBlock(sim.GenerateBlock(tunings[b % tunings.Length], clock), clock);
        }
        var frame = assembler.TakeFrame("test")!;
        var tracker = new HopTracker();
        tracker.LearnFromSweep(frame.Hopping);
        Assert.True(tracker.HasModel);
        return (tracker, clock);
    }

    private static readonly double[] SimChannels = Enumerable.Range(0, SweepSignalSimulator.HopperChannelCount)
        .Select(c => Math.Round(SweepSignalSimulator.HopperFirstChannelMHz + c * SweepSignalSimulator.HopperSpacingMHz, 4)).ToArray();

    [Fact]
    public void Plan_CoversA25MHzHopperWithTwo20MspsWindows_NoChannelOnDc()
    {
        var plan = HopFollowPlan.Build(SimChannels, SweepSignalSimulator.HopperSpacingMHz, 120, 20.0);
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.CentersMHz.Count);
        foreach (double f in SimChannels)
            Assert.True(plan.WindowFor(f, null) != null, $"{f} MHz not covered");
        foreach (double c in plan.CentersMHz)
            Assert.All(SimChannels, f => Assert.True(Math.Abs(f - c) >= plan.DcGuardMHz - 1e-9, $"{f} MHz on the DC spike of {c}"));
        // The current window is kept while it covers the channel (no needless retunes in the overlap)
        double overlapChannel = SimChannels.First(f => plan.Covers(0, f) && plan.Covers(1, f));
        Assert.Equal(0, plan.WindowFor(overlapChannel, 0));
        Assert.Equal(1, plan.WindowFor(overlapChannel, 1));
    }

    [Fact]
    public void Plan_NarrowHopper_FitsOneWindow_AndLowRateNeedsMore()
    {
        var narrow = SimChannels.Take(20).ToArray(); // ~9.7 MHz
        Assert.Single(HopFollowPlan.Build(narrow, SweepSignalSimulator.HopperSpacingMHz, 120, 20.0)!.CentersMHz);
        Assert.True(HopFollowPlan.Build(SimChannels, SweepSignalSimulator.HopperSpacingMHz, 120, 8.0)!.CentersMHz.Count >= 5);
        Assert.Null(HopFollowPlan.Build(SimChannels, SweepSignalSimulator.HopperSpacingMHz, 120, 2.0, maxWindows: 4));
    }

    [Fact]
    public void Tracker_KeepsChannelsSeenByEarlierSweeps()
    {
        var (tracker, end, first) = LearnFromSimulatedSweepWithAnalysis();
        var h0 = Assert.Single(first.Hoppers);
        Assert.Equal(SweepSignalSimulator.HopperChannelCount, h0.Channels.Count);
        // A later sweep whose analysis window only saw 12 of the channels (a long cycle, a short window): the 12 visited
        // from its latest observed hop on
        int anchorGrid = h0.Schedule.First(e => e.Observed && e.GridIndex != null).GridIndex!.Value;
        int at = h0.HopOrder.ToList().IndexOf(anchorGrid);
        var seenGrids = Enumerable.Range(0, 12).Select(k => h0.HopOrder[(at + k) % h0.HopOrder.Count]).ToList();
        var partial = new HopperInfo
        {
            Index = 0,
            SpacingKHz = h0.SpacingKHz,
            OriginMHz = h0.OriginMHz,
            FirstChannelMHz = h0.FirstChannelMHz,
            LastChannelMHz = h0.LastChannelMHz,
            ChannelBandwidthKHz = h0.ChannelBandwidthKHz,
            DwellMs = h0.DwellMs,
            HopPeriodMs = h0.HopPeriodMs,
            Channels = h0.Channels.Where(c => seenGrids.Contains(c.GridIndex)).ToList(),
            Schedule = h0.Schedule,
            HopOrder = seenGrids,
            Lock = HopLockState.Locked
        };
        tracker.LearnFromSweep(new HopAnalysis
        {
            Hoppers = new[] { partial },
            HopDetection = true,
            LatestPassUtc = first.LatestPassUtc,
            PassIntervalMs = first.PassIntervalMs
        });

        // The partial analysis did replace the model (its 12-hop order is now the one followed)...
        Assert.Equal(12, tracker.Snapshot(end).Hoppers[0].HopOrder.Count);
        Assert.Equal(SweepSignalSimulator.HopperChannelCount, tracker.Focus!.ChannelsMHz.Count);
        // ...but the tuned-in view still dims every channel the earlier sweep saw
        var h = Assert.Single(tracker.Snapshot(end).Hoppers);
        Assert.Equal(SweepSignalSimulator.HopperChannelCount, h.Channels.Count);
    }

    private static (HopTracker Tracker, DateTime End, HopAnalysis Analysis) LearnFromSimulatedSweepWithAnalysis(double seconds = 6)
    {
        var assembler = new SweepSpectrumAssembler(900, 940, 2048) { HopDetectionEnabled = true };
        var sim = new SweepSignalSimulator();
        var tunings = sim.TuningOrder(assembler.StartMHz, assembler.StopMHz).ToArray();
        var clock = T0;
        int blocks = (int)(seconds * 1000 / SweepSpectrumAssembler.NominalBlockMs);
        for (int b = 0; b < blocks; b++)
        {
            clock = clock.AddMilliseconds(SweepSpectrumAssembler.NominalBlockMs);
            assembler.ProcessBlock(sim.GenerateBlock(tunings[b % tunings.Length], clock), clock);
        }
        var frame = assembler.TakeFrame("test")!;
        var tracker = new HopTracker();
        tracker.LearnFromSweep(frame.Hopping);
        return (tracker, clock, frame.Hopping);
    }

    /// <summary>
    /// The hardware loop in simulated time: the scheduler retunes the simulated radio (the new centre takes effect half a
    /// millisecond after the command), the air is generated at whatever centre the radio had at each moment, and the reader
    /// cuts 25 ms buffers into pieces. Every hop should be received nearly whole, on its own channel.
    /// </summary>
    [Fact]
    public void FollowLoop_CapturesNearlyEveryHop_OnItsChannel()
    {
        const double rateMHz = 20.0;
        const int bufferSamples = 500_000; // 25 ms
        const double chunkMs = 0.25;
        var (tracker, start) = LearnFromSimulatedSweep();
        var follow = new HopFollowController();
        var plan = follow.UpdatePlan(tracker.Focus, rateMHz);
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.CentersMHz.Count);

        double fs = rateMHz * 1e6;
        long PosOf(DateTime u) => (long)Math.Round((u - T0).TotalSeconds * fs);
        DateTime TimeOf(long s) => T0.AddTicks((long)Math.Round(s / fs * TimeSpan.TicksPerSecond));

        double radioCenter = plan.CentersMHz[0];
        follow.Begin(radioCenter);
        // (time the radio's centre changes, new centre), applied as the air is generated
        var pendingTune = new List<(DateTime At, double Center)>();
        var rng = new Random(3);
        var pieces = new List<(DateTime Start, DateTime End, double Center, double? Channel)>();
        var now = start;
        long pos = PosOf(now);
        var buffer = new byte[bufferSamples * 2];
        int filled = 0;
        long bufferStart = pos;
        int chunk = (int)(chunkMs * 1000 * rateMHz);
        DateTime nextCheck = now;

        for (int step = 0; step < (int)(3000 / chunkMs); step++)
        {
            // Scheduler, polled every chunk (the real one sleeps until its next decision)
            if (now >= nextCheck)
            {
                var next = follow.NextRetune(tracker, now, out var recheck);
                if (next is { } n && n.AtUtc <= now.AddMilliseconds(chunkMs))
                {
                    follow.OnRetuned(n.AtUtc, n.AtUtc.AddMilliseconds(0.4), n.CenterMHz);
                    pendingTune.Add((n.AtUtc.AddMilliseconds(0.5), n.CenterMHz));
                    nextCheck = now;
                }
                else
                {
                    nextCheck = next is { } n2 ? (n2.AtUtc < recheck ? n2.AtUtc : recheck) : recheck;
                    if (nextCheck > now.AddMilliseconds(chunkMs))
                        nextCheck = nextCheck.AddMilliseconds(-chunkMs);
                }
            }

            // The air for the next chunk, at the radio's centre then (split where it changes)
            var chunkEnd = now.AddTicks((long)(chunkMs * TimeSpan.TicksPerMillisecond));
            int done = 0;
            while (done < chunk)
            {
                var segStart = now.AddTicks((long)(done / fs * TimeSpan.TicksPerSecond));
                var tune = pendingTune.Where(t => t.At <= segStart).ToList();
                foreach (var t in tune) { radioCenter = t.Center; pendingTune.Remove(t); }
                var nextTune = pendingTune.Where(t => t.At < chunkEnd).OrderBy(t => t.At).FirstOrDefault();
                int len = nextTune.At != default ? Math.Max(1, (int)((nextTune.At - segStart).TotalSeconds * fs)) : chunk - done;
                len = Math.Min(len, chunk - done);
                var seg = new byte[len * 2];
                for (int i = 0; i < seg.Length; i++)
                    seg[i] = unchecked((byte)(sbyte)rng.Next(-2, 3));
                SweepSignalSimulator.AddToLiveFrame(seg, radioCenter, rateMHz, segStart.AddTicks((long)(len / fs * TimeSpan.TicksPerSecond)));
                Buffer.BlockCopy(seg, 0, buffer, filled * 2, Math.Min(seg.Length, (bufferSamples - filled) * 2));
                int took = Math.Min(len, bufferSamples - filled);
                filled += took;
                done += len;
                if (filled == bufferSamples)
                {
                    foreach (var p in follow.Split(tracker, bufferStart, bufferSamples, rateMHz, TimeOf, PosOf))
                    {
                        var raw = buffer.AsSpan(2 * p.OffsetSamples, 2 * p.LengthSamples).ToArray();
                        tracker.ObserveLive(raw, p.CenterMHz, rateMHz, p.EndUtc, p.EndUtc, p.SkippedSamplesBefore);
                        var pStart = p.EndUtc.AddTicks(-(long)(p.LengthSamples / fs * TimeSpan.TicksPerSecond));
                        pieces.Add((pStart, p.EndUtc, p.CenterMHz, p.ChannelMHz));
                    }
                    bufferStart += bufferSamples;
                    filled = 0;
                    // (samples of the chunk past the buffer end are dropped: the chunk is small, and it only shifts the next buffer)
                    bufferStart += len - took;
                }
            }
            now = chunkEnd;
        }

        // Each hop (after a settling second): how much of its time on air was received on its own channel
        double dwell = 0.85 * SweepSignalSimulator.HopperDwellMs;
        int hops = 0, captured = 0;
        double from = (start.AddSeconds(1) - T0.Date).TotalMilliseconds, to = (now.AddMilliseconds(-50) - T0.Date).TotalMilliseconds;
        for (long slot = (long)Math.Ceiling(from / SweepSignalSimulator.HopperDwellMs); (slot + 1) * SweepSignalSimulator.HopperDwellMs < to; slot++)
        {
            double t0 = slot * SweepSignalSimulator.HopperDwellMs, t1 = t0 + dwell;
            double f = SweepSignalSimulator.HopperFrequencyAt(t0 + 1)!.Value;
            double got = 0;
            foreach (var p in pieces)
            {
                if (p.Channel is not double ch || Math.Abs(ch - f) > 0.01 || Math.Abs(f - p.Center) > SweepSignalSimulator.HopperSpacingMHz * 20)
                    continue;
                double a = Math.Max(t0, (p.Start - T0.Date).TotalMilliseconds), b = Math.Min(t1, (p.End - T0.Date).TotalMilliseconds);
                if (b > a) got += b - a;
            }
            hops++;
            if (got >= 0.8 * dwell) captured++;
        }
        _out.WriteLine($"{captured}/{hops} hops captured; {follow.Retunes} retunes; {follow.DiscardedSamples / fs * 1000:F1} ms discarded");
        var snap = Assert.Single(tracker.Snapshot(now).Hoppers);
        _out.WriteLine($"lock {snap.Lock} σ {snap.TimingUncertaintyMs} ms, syncs {snap.LiveSyncs}");
        Assert.True(hops > 50);
        Assert.True(captured >= 0.9 * hops, $"{captured}/{hops} hops captured");
        Assert.True(follow.Retunes > 10);
        // Each hop counted once (3 s of 20 ms hops, the first few before the lock settles may be missed)
        Assert.InRange(follow.FollowedHops, 130, 151);
    }
}

/// <summary>Real-time tests: run alone, since a busy CPU delays the retunes they measure.</summary>
[CollectionDefinition(nameof(RealTimeCollection), DisableParallelization = true)]
public sealed class RealTimeCollection
{
}

[Collection(nameof(RealTimeCollection))]
public class HopFollowLiveStreamTests
{
    private readonly ITestOutputHelper _out;

    public HopFollowLiveStreamTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// A retunable radio on the simulated air, in real time: transfers arrive on the air's schedule (logged like the HackRF's
    /// USB callbacks), and a retune takes effect 0.3 ms after the command.
    /// </summary>
    private sealed class RetunableFakeRadio : RadioPipeline.ILiveRxSource
    {
        private const int TransferSamples = 65_536;
        private readonly double _rateMHz;
        private readonly long _ticks0 = Stopwatch.GetTimestamp();
        private readonly DateTime _utc0 = DateTime.UtcNow;
        private readonly object _gate = new();
        private readonly List<(long Ticks, double Center)> _tunes = new();
        private readonly Random _rng = new(5);
        private byte[] _pending = Array.Empty<byte>();
        private int _pendingOffset;
        private long _air;

        public RetunableFakeRadio(double rateMHz, double centerMHz)
        {
            _rateMHz = rateMHz;
            _tunes.Add((0, centerMHz));
        }

        public RxTransferLog TransferLog { get; } = new();
        public Action<double> Retune => c =>
        {
            lock (_gate) _tunes.Add((Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3 / 10_000, c));
        };
        public int Retunes { get { lock (_gate) return _tunes.Count - 1; } }
        public double RingFill => 0;
        public int TakeOverruns() => 0;
        public void Dispose() { }

        private long TicksOfSample(long s) => _ticks0 + (long)(s / (_rateMHz * 1e6) * Stopwatch.Frequency);
        private DateTime UtcOfTicks(long t) => _utc0.AddTicks((long)((t - _ticks0) * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));

        private double CenterAt(long ticks)
        {
            lock (_gate) return _tunes.Last(t => t.Ticks <= ticks).Center;
        }

        private void NextTransfer()
        {
            long endTicks = TicksOfSample(_air + TransferSamples);
            while (Stopwatch.GetTimestamp() < endTicks)
                Thread.Sleep(1);
            var data = new byte[TransferSamples * 2];
            for (int i = 0; i < data.Length; i++)
                data[i] = unchecked((byte)(sbyte)_rng.Next(-2, 3));
            // The air at whatever centre the radio had at each moment (split where a retune took effect)
            const int Step = 1024;
            for (int s = 0; s < TransferSamples; s += Step)
            {
                long t = TicksOfSample(_air + s + Step);
                var part = new byte[Step * 2];
                Buffer.BlockCopy(data, 2 * s, part, 0, part.Length);
                SweepSignalSimulator.AddToLiveFrame(part, CenterAt(TicksOfSample(_air + s)), _rateMHz, UtcOfTicks(t));
                Buffer.BlockCopy(part, 0, data, 2 * s, part.Length);
            }
            _air += TransferSamples;
            TransferLog.Record(data.Length, 0, endTicks);
            _pending = data;
            _pendingOffset = 0;
        }

        public void Read(byte[] buffer)
        {
            int filled = 0;
            while (filled < buffer.Length)
            {
                if (_pendingOffset >= _pending.Length)
                    NextTransfer();
                int n = Math.Min(buffer.Length - filled, _pending.Length - _pendingOffset);
                Buffer.BlockCopy(_pending, _pendingOffset, buffer, filled, n);
                filled += n;
                _pendingOffset += n;
            }
        }
    }

    [Fact]
    public async Task LiveStream_FollowsTheHopper_RetuningTheRadio()
    {
        const double rateMHz = 10.0; // 4 windows for the 25 MHz hopper: retunes nearly every hop
        var assembler = new SweepSpectrumAssembler(900, 940, 2048) { HopDetectionEnabled = true };
        var sim = new SweepSignalSimulator();
        var tunings = sim.TuningOrder(assembler.StartMHz, assembler.StopMHz).ToArray();
        var clock = DateTime.UtcNow.AddSeconds(-6);
        for (int b = 0; b < (int)(6000 / SweepSpectrumAssembler.NominalBlockMs); b++)
        {
            clock = clock.AddMilliseconds(SweepSpectrumAssembler.NominalBlockMs);
            assembler.ProcessBlock(sim.GenerateBlock(tunings[b % tunings.Length], clock), clock);
        }

        var pipeline = new RadioPipeline(910.0) { TxUseHardware = false };
        pipeline.DisconnectHardware("test uses a fake RX source");
        pipeline.SweepHopDetection = true;
        pipeline.HopTracker.LearnFromSweep(assembler.TakeFrame("test")!.Hopping);
        pipeline.SampleRateMHz = rateMHz;
        pipeline.DsoSettings.ApplyAutoDecimation();
        pipeline.HopFollowEnabled = true;
        var radio = new RetunableFakeRadio(rateMHz, 910.0);
        pipeline.RxSourceFactory = () => radio;

        var frames = new List<DsoFrameResult>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: 250_000))
                frames.Add(frame);
        }
        catch (OperationCanceledException) { }

        var followed = frames.Where(f => f.FollowingHopper && f.SampleEndUtc != null).ToList();
        _out.WriteLine($"{frames.Count} frames, {followed.Count} followed, {radio.Retunes} retunes, plan {string.Join("/", pipeline.HopFollow.Plan?.CentersMHz ?? Array.Empty<double>())}");
        _out.WriteLine(pipeline.HopTracker.LastFrameSummary);
        Assert.True(followed.Count > 20, $"{followed.Count} followed frames");
        Assert.True(radio.Retunes > 20, $"{radio.Retunes} retunes");

        // Hops after the first second: received whole on their own channel?
        int hops = 0, captured = 0;
        var startUtc = followed[0].SampleEndUtc!.Value.AddSeconds(1);
        var endUtc = followed[^1].SampleEndUtc!.Value.AddMilliseconds(-50);
        double dwell = 0.85 * SweepSignalSimulator.HopperDwellMs;
        for (long slot = (long)Math.Ceiling(startUtc.TimeOfDay.TotalMilliseconds / SweepSignalSimulator.HopperDwellMs);
             (slot + 1) * SweepSignalSimulator.HopperDwellMs < endUtc.TimeOfDay.TotalMilliseconds; slot++)
        {
            double t0 = slot * SweepSignalSimulator.HopperDwellMs, t1 = t0 + dwell;
            double f = SweepSignalSimulator.HopperFrequencyAt(t0 + 1)!.Value;
            double got = 0;
            foreach (var fr in followed)
            {
                var s = fr.Settings!;
                if (!s.EnableNarrowbandFirFilter || Math.Abs(s.CenterFrequencyMHz + s.FrequencyOffsetKHz / 1000.0 - f) > 0.01)
                    continue;
                double b = fr.SampleEndUtc!.Value.TimeOfDay.TotalMilliseconds, a = b - fr.CaptureDurationMs;
                double o = Math.Min(t1, b) - Math.Max(t0, a);
                if (o > 0) got += o;
            }
            hops++;
            if (got >= 0.7 * dwell) captured++;
        }
        _out.WriteLine($"{captured}/{hops} hops captured (70% or more of their time on air, on their channel)");
        Assert.True(hops > 50);
        Assert.True(captured >= 0.8 * hops, $"{captured}/{hops} hops captured");
    }

    [Fact]
    public void TransferLog_MapsPositionsToTimeAndBack_AcrossDrops()
    {
        var log = new RxTransferLog();
        double bytesPerSecond = 40e6; // 20 MSPS
        long freq = System.Diagnostics.Stopwatch.Frequency;
        long TicksAt(double ms) => (long)(ms * freq / 1000.0);
        const int transfer = 262_144; // 6.5536 ms
        double transferMs = transfer / bytesPerSecond * 1000;
        // 20 transfers, the 10th dropped, callbacks up to 0.8 ms late
        var rng = new Random(1);
        for (int i = 1; i <= 20; i++)
        {
            double arrive = i * transferMs + rng.NextDouble() * 0.8 + (i == 5 ? 0 : 0.05);
            log.Record(i == 10 ? 0 : transfer, i == 10 ? transfer : 0, 1_000_000 + TicksAt(arrive));
        }
        // Ring position 3 transfers in (before the drop): on air at 3 transfers
        double t = (log.TicksOfRingPosition(3L * transfer, bytesPerSecond) - 1_000_000) * 1000.0 / freq;
        Assert.InRange(t, 3 * transferMs - 0.1, 3 * transferMs + 0.2);
        // After the drop the ring is one transfer behind the air
        t = (log.TicksOfRingPosition(12L * transfer, bytesPerSecond) - 1_000_000) * 1000.0 / freq;
        Assert.InRange(t, 13 * transferMs - 0.1, 13 * transferMs + 0.2);
        long ring = log.RingPositionAtTicks(1_000_000 + TicksAt(15 * transferMs), bytesPerSecond);
        Assert.InRange(ring, 14L * transfer - 10_000, 14L * transfer + 10_000);
    }
}
