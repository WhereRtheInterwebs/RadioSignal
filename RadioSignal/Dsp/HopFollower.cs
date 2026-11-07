using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.Dsp
{
    /// <summary>The hopper the tracker focuses on: every channel it is known to use, its grid, width and timing.</summary>
    public sealed record HopFocus(IReadOnlyList<double> ChannelsMHz, double SpacingMHz, double BandwidthKHz, double PeriodMs, double DwellMs);

    /// <summary>One predicted hop: it starts at <see cref="StartUtc"/> on <see cref="FrequencyMHz"/> (null = not predictable).</summary>
    public readonly record struct PredictedHop(long N, DateTime StartUtc, double PeriodMs, double DwellMs, double? FrequencyMHz, double SigmaMs);

    /// <summary>
    /// Receive windows that together cover every channel of a hopper wider than one window: centre frequencies placed so
    /// each channel sits inside the baseband filter of at least one window and none sits on a window's DC spike.
    /// </summary>
    public sealed class HopFollowPlan
    {
        /// <summary>HackRF baseband filter default: 0.75 × the sample rate wide (15 MHz at 20 MSPS).</summary>
        public const double FilterFraction = 0.75;

        public IReadOnlyList<double> CentersMHz { get; }
        /// <summary>A channel centre is usable this far from a window centre at most...</summary>
        public double ReachMHz { get; }
        /// <summary>...and at least this far (clear of the DC spike).</summary>
        public double DcGuardMHz { get; }
        public double SampleRateMHz { get; }
        public int ChannelCount { get; }

        private HopFollowPlan(IReadOnlyList<double> centers, double reach, double dcGuard, double sampleRateMHz, int channels)
        {
            CentersMHz = centers;
            ReachMHz = reach;
            DcGuardMHz = dcGuard;
            SampleRateMHz = sampleRateMHz;
            ChannelCount = channels;
        }

        public bool Covers(int window, double frequencyMHz)
        {
            if (window < 0 || window >= CentersMHz.Count)
                return false;
            double d = Math.Abs(frequencyMHz - CentersMHz[window]);
            return d <= ReachMHz + 1e-9 && d >= DcGuardMHz - 1e-9;
        }

        /// <summary>The window index tuned to <paramref name="centerMHz"/> (null when it is not one of the plan's centres).</summary>
        public int? WindowAt(double centerMHz)
        {
            for (int w = 0; w < CentersMHz.Count; w++)
                if (Math.Abs(CentersMHz[w] - centerMHz) < 1e-4)
                    return w;
            return null;
        }

        /// <summary>
        /// The window to receive <paramref name="frequencyMHz"/> in: the current one when it covers it (no retune), else the
        /// covering window whose centre is nearest. Null when no window covers it.
        /// </summary>
        public int? WindowFor(double frequencyMHz, int? current)
        {
            if (current is int c && Covers(c, frequencyMHz))
                return c;
            int? best = null;
            double bestD = double.MaxValue;
            for (int w = 0; w < CentersMHz.Count; w++)
            {
                if (!Covers(w, frequencyMHz))
                    continue;
                double d = Math.Abs(frequencyMHz - CentersMHz[w]);
                if (d < bestD)
                {
                    bestD = d;
                    best = w;
                }
            }
            return best;
        }

        /// <summary>
        /// The fewest windows (up to <paramref name="maxWindows"/>) that cover every channel; null when the channels cannot be
        /// covered (sample rate too low for that many windows).
        /// </summary>
        public static HopFollowPlan? Build(IReadOnlyList<double> channelsMHz, double spacingMHz, double bandwidthKHz, double sampleRateMHz,
            int maxWindows = 8)
        {
            if (channelsMHz.Count == 0 || sampleRateMHz <= 0)
                return null;
            var channels = channelsMHz.OrderBy(f => f).ToArray();
            double bwMHz = Math.Max(bandwidthKHz / 1000.0, 0.05);
            double reach = FilterFraction * sampleRateMHz / 2.0 - bwMHz / 2.0;
            if (reach <= 0)
                return null;
            spacingMHz = spacingMHz > 0 ? spacingMHz : Math.Max(bwMHz, 0.1);
            // Keep the channel's own width and a little margin off the DC spike, if the grid leaves room between channels
            double dcGuard = Math.Min(bwMHz / 2.0 + 0.03, 0.45 * spacingMHz);
            double lo = channels[0], hi = channels[^1];

            for (int w = 1; w <= maxWindows; w++)
            {
                var centers = new double[w];
                // Room for the DC nudge below: a centre may move up to half a channel spacing
                double inner = Math.Max(0, reach - spacingMHz / 2.0);
                if (w == 1)
                    centers[0] = (lo + hi) / 2.0;
                else
                    for (int i = 0; i < w; i++)
                        centers[i] = lo + inner + i * (hi - lo - 2 * inner) / (w - 1);

                for (int i = 0; i < w; i++)
                    centers[i] = Nudge(centers[i], channels, dcGuard, spacingMHz);

                if (channels.All(f => centers.Any(c => { double d = Math.Abs(f - c); return d <= reach + 1e-9 && d >= dcGuard - 1e-9; })))
                    return new HopFollowPlan(centers.Select(c => Math.Round(c, 4)).ToArray(), reach, dcGuard, sampleRateMHz, channels.Length);
            }
            return null;
        }

        /// <summary>Moves a centre by the least amount (within half a spacing) that puts no channel on its DC spike.</summary>
        private static double Nudge(double center, double[] channels, double dcGuard, double spacingMHz)
        {
            double step = Math.Max(0.001, spacingMHz / 100.0);
            for (int k = 0; k * step <= spacingMHz / 2.0 + 1e-9; k++)
            {
                foreach (double c in k == 0 ? new[] { center } : new[] { center + k * step, center - k * step })
                    if (channels.All(f => Math.Abs(f - c) >= dcGuard))
                        return c;
            }
            return center;
        }
    }

    /// <summary>
    /// Follows the focused hopper across receive windows. Two halves, on two threads:
    /// <list type="bullet">
    /// <item>The scheduler (<see cref="NextRetune"/>) decides when the radio must move to another window so the next hop lands
    /// in the receive window, retuning in the quiet time between hops where it can.</item>
    /// <item>The reader (<see cref="Split"/>) cuts each received buffer at the retunes (dropping the samples received while
    /// the radio was retuning and settling) and at hop starts, so every piece has one centre frequency and one hopper channel
    /// (the DSP channel filter follows the hopper from hop to hop without a retune).</item>
    /// </list>
    /// Positions are sample indices in the stream; times convert to and from them with the stream's clock.
    /// </summary>
    public sealed class HopFollowController
    {
        /// <summary>One piece of a received buffer, to be processed as its own frame.</summary>
        public readonly record struct Piece(int OffsetSamples, int LengthSamples, double CenterMHz, double? ChannelMHz,
            long SkippedSamplesBefore, bool TuningChanged, DateTime EndUtc);

        private readonly object _gate = new();
        private readonly ConcurrentQueue<(DateTime IssuedUtc, DateTime DoneUtc, double CenterMHz)> _issued = new();
        private readonly List<(long Start, long End, double CenterMHz)> _retunes = new();
        private HopFollowPlan? _plan;
        private double _planRateMHz;
        private int _planChannels;
        private double _readerCenterMHz;
        private double? _readerChannelMHz;
        private long _nextPos = -1;
        private long _skipCarry;
        private bool _tuningChangedCarry;
        private DateTime _lastFollowedHopUtc = DateTime.MinValue;

        /// <summary>Samples dropped before a retune takes effect (it may land up to this early)...</summary>
        public double GuardBeforeMs { get; set; } = 0.5;
        /// <summary>...and after the retune command returned (PLL lock and filter settling).</summary>
        public double SettleMs { get; set; } = 2.0;
        /// <summary>A hop's piece starts this much before its predicted start, so the start of the burst is not cut off.</summary>
        public double HopLeadMs { get; set; } = 1.0;
        /// <summary>Retune up to this much earlier than the settling needs, when the hop before is over by then.</summary>
        public double EarlyMarginMs { get; set; } = 0.5;
        /// <summary>Pieces shorter than this are dropped (too short to decode or to scan for hops).</summary>
        public double MinPieceMs { get; set; } = 1.0;

        /// <summary>Where the radio is tuned now (the scheduler's view, ahead of the reader's).</summary>
        public double HardwareCenterMHz { get; private set; }
        public long Retunes { get; private set; }
        public long DiscardedSamples { get; private set; }
        public long FollowedHops { get; private set; }
        public DateTime? LastRetuneUtc { get; private set; }

        public HopFollowPlan? Plan
        {
            get { lock (_gate) return _plan; }
        }

        /// <summary>Starts following on a stream tuned to <paramref name="centerMHz"/>.</summary>
        public void Begin(double centerMHz)
        {
            lock (_gate)
            {
                HardwareCenterMHz = centerMHz;
                _readerCenterMHz = centerMHz;
                _readerChannelMHz = null;
                _retunes.Clear();
                while (_issued.TryDequeue(out _)) { }
                _nextPos = -1;
                _skipCarry = 0;
                _tuningChangedCarry = false;
                _lastFollowedHopUtc = DateTime.MinValue;
                Retunes = 0;
                DiscardedSamples = 0;
                FollowedHops = 0;
                LastRetuneUtc = null;
            }
        }

        /// <summary>Rebuilds the window plan when the hopper's channel list or the sample rate changed. Null = cannot follow.</summary>
        public HopFollowPlan? UpdatePlan(HopFocus? focus, double sampleRateMHz)
        {
            lock (_gate)
            {
                if (focus == null)
                    return _plan = null;
                if (_plan == null || _planRateMHz != sampleRateMHz || _planChannels != focus.ChannelsMHz.Count)
                {
                    _plan = HopFollowPlan.Build(focus.ChannelsMHz, focus.SpacingMHz, focus.BandwidthKHz, sampleRateMHz);
                    _planRateMHz = sampleRateMHz;
                    _planChannels = focus.ChannelsMHz.Count;
                }
                return _plan;
            }
        }

        /// <summary>
        /// Scheduler: the next retune needed (when, and where to), or null with the time to look again. A hop that needs another
        /// window is retuned for just in time for the radio to settle before it starts (the quiet time between hops, if any).
        /// </summary>
        public (DateTime AtUtc, double CenterMHz)? NextRetune(HopTracker tracker, DateTime nowUtc, out DateTime recheckUtc)
        {
            recheckUtc = nowUtc.AddMilliseconds(50);
            var plan = Plan;
            if (plan == null)
                return null;
            var hops = tracker.PredictHops(nowUtc.AddMilliseconds(-1), nowUtc.AddMilliseconds(1000), maxHops: 64);
            if (hops.Count == 0)
                return null;

            int? current = plan.WindowAt(HardwareCenterMHz);
            for (int i = 0; i < hops.Count; i++)
            {
                var h = hops[i];
                var end = h.StartUtc.AddMilliseconds(Math.Min(h.DwellMs, h.PeriodMs));
                if (end <= nowUtc)
                    continue; // already over
                if (h.FrequencyMHz is not double f || plan.WindowFor(f, current) is not int target)
                    continue; // channel unknown: no reason to move
                if (target == current)
                {
                    // In view: look again once it has started (the hop after it is decided then, with the latest clock)
                    recheckUtc = h.StartUtc > nowUtc ? h.StartUtc.AddMilliseconds(0.5) : end.AddMilliseconds(0.2);
                    return null;
                }
                double leadMs = GuardBeforeMs + SettleMs + Math.Min(1.5 * h.SigmaMs, 0.25 * h.PeriodMs) + 0.3;
                var latest = h.StartUtc.AddMilliseconds(-leadMs);
                var prevEnd = i > 0
                    ? hops[i - 1].StartUtc.AddMilliseconds(Math.Min(hops[i - 1].DwellMs, hops[i - 1].PeriodMs) + 0.3)
                    : h.StartUtc.AddMilliseconds(-h.PeriodMs + Math.Min(h.DwellMs, h.PeriodMs) + 0.3);
                // As late as the settling allows: the hop before it (in view, checked above) keeps all but its last few ms
                // even when its time on air is longer than learned (the sweep only bounds it). A little earlier, for a
                // scheduler that wakes late, only when that hop should be over by then.
                var early = latest.AddMilliseconds(-EarlyMarginMs);
                var at = prevEnd > early ? (prevEnd < latest ? prevEnd : latest) : early;
                if (at < nowUtc)
                    at = nowUtc;
                return (at, plan.CentersMHz[target]);
            }
            recheckUtc = hops[^1].StartUtc;
            return null;
        }

        /// <summary>Scheduler: the radio was retuned (the command was sent at <paramref name="issuedUtc"/> and returned at <paramref name="doneUtc"/>).</summary>
        public void OnRetuned(DateTime issuedUtc, DateTime doneUtc, double centerMHz)
        {
            lock (_gate)
            {
                HardwareCenterMHz = centerMHz;
                Retunes++;
                LastRetuneUtc = doneUtc;
            }
            _issued.Enqueue((issuedUtc, doneUtc, centerMHz));
        }

        /// <summary>
        /// Reader: cuts the buffer of <paramref name="samples"/> samples at stream position <paramref name="startPos"/> into
        /// pieces with one centre and one hopper channel each. <paramref name="timeOf"/> / <paramref name="posOf"/> convert
        /// stream positions to air time and back. With <paramref name="instantRetune"/> (simulation) the centre simply follows
        /// the hopper at each hop start; otherwise it changes only where the scheduler retuned the radio.
        /// </summary>
        public List<Piece> Split(HopTracker tracker, long startPos, int samples, double sampleRateMHz,
            Func<long, DateTime> timeOf, Func<DateTime, long> posOf, bool instantRetune = false)
        {
            var pieces = new List<Piece>();
            lock (_gate)
            {
                long endPos = startPos + samples;
                if (_nextPos >= 0 && startPos > _nextPos)
                    _skipCarry += startPos - _nextPos; // samples lost before this buffer (overrun)
                _nextPos = endPos;
                double samplesPerMs = sampleRateMHz * 1000.0;

                // Retunes the scheduler made, as stream positions: from just before the command to the end of settling
                while (_issued.TryDequeue(out var r))
                {
                    long s = posOf(r.IssuedUtc.AddMilliseconds(-GuardBeforeMs));
                    long e = posOf(r.DoneUtc.AddMilliseconds(SettleMs));
                    _retunes.Add((Math.Max(s, startPos), Math.Max(e, startPos), r.CenterMHz));
                }
                _retunes.Sort((a, b) => a.Start.CompareTo(b.Start));

                // Hop starts in this buffer (the hop on the air at its start sets the channel there)
                var hops = tracker.PredictHops(timeOf(startPos), timeOf(endPos));
                var events = new List<(long Pos, int Kind, int Index)>(); // kind 0 = hop start, 1 = retune
                for (int i = 0; i < hops.Count; i++)
                {
                    long p = posOf(hops[i].StartUtc.AddMilliseconds(-HopLeadMs));
                    events.Add((Math.Clamp(p, startPos, endPos), 0, i));
                }
                for (int i = 0; i < _retunes.Count; i++)
                    if (_retunes[i].Start < endPos)
                        events.Add((_retunes[i].Start, 1, i));
                events.Sort((a, b) => a.Pos != b.Pos ? a.Pos.CompareTo(b.Pos) : a.Kind.CompareTo(b.Kind));

                var plan = _plan;
                long cursor = startPos;
                long skipUntil = startPos;
                // A retune still settling from the previous buffer
                foreach (var r in _retunes.Where(r => r.Start <= startPos && r.End > startPos))
                    skipUntil = Math.Max(skipUntil, r.End);

                void ApplyHop(PredictedHop h)
                {
                    double? f = h.FrequencyMHz;
                    if (instantRetune && plan != null && f is double hf && plan.WindowFor(hf, plan.WindowAt(_readerCenterMHz)) is int w
                        && plan.CentersMHz[w] != _readerCenterMHz)
                    {
                        _readerCenterMHz = plan.CentersMHz[w];
                        _tuningChangedCarry = true;
                    }
                    // Only a channel inside this window can be filtered out of it
                    double? channel = f is double ff && plan != null && plan.WindowAt(_readerCenterMHz) is int cw && plan.Covers(cw, ff) ? ff : null;
                    if (channel != _readerChannelMHz)
                    {
                        _readerChannelMHz = channel;
                        _tuningChangedCarry = true;
                    }
                    // Each hop once (a retune re-applies the hop on the air), by its start time: hop numbers change when
                    // the clock is re-anchored
                    if (channel != null && h.StartUtc > _lastFollowedHopUtc.AddMilliseconds(0.5 * h.PeriodMs))
                    {
                        _lastFollowedHopUtc = h.StartUtc;
                        FollowedHops++;
                    }
                }

                // Lock lost: no channel to filter out any more
                if (hops.Count == 0 && _readerChannelMHz != null)
                {
                    _readerChannelMHz = null;
                    _tuningChangedCarry = true;
                }

                void Emit(long from, long to)
                {
                    from = Math.Max(from, skipUntil);
                    if (to <= from)
                        return;
                    if (from > cursor)
                    {
                        _skipCarry += from - cursor;
                        DiscardedSamples += from - cursor;
                    }
                    int len = (int)(to - from);
                    if (len < MinPieceMs * samplesPerMs)
                    {
                        // Too short to be useful: counted as skipped, and the next piece is not contiguous with the last
                        _skipCarry += len;
                        DiscardedSamples += len;
                        cursor = to;
                        return;
                    }
                    pieces.Add(new Piece((int)(from - startPos), len, _readerCenterMHz, _readerChannelMHz, _skipCarry,
                        _tuningChangedCarry, timeOf(to)));
                    _skipCarry = 0;
                    _tuningChangedCarry = false;
                    cursor = to;
                }

                // The hop already on the air at the buffer start
                if (hops.Count > 0 && posOf(hops[0].StartUtc.AddMilliseconds(-HopLeadMs)) <= startPos)
                    ApplyHop(hops[0]);

                foreach (var ev in events)
                {
                    if (ev.Kind == 0)
                    {
                        if (ev.Index == 0 && posOf(hops[0].StartUtc.AddMilliseconds(-HopLeadMs)) <= startPos)
                            continue; // applied above
                        Emit(cursor, ev.Pos);
                        ApplyHop(hops[ev.Index]);
                    }
                    else
                    {
                        var r = _retunes[ev.Index];
                        Emit(cursor, r.Start);
                        if (r.End > skipUntil)
                            skipUntil = r.End;
                        if (r.Start >= cursor)
                        {
                            _skipCarry += Math.Min(r.End, endPos) - Math.Max(r.Start, cursor);
                            DiscardedSamples += Math.Min(r.End, endPos) - Math.Max(r.Start, cursor);
                            cursor = Math.Min(r.End, endPos);
                        }
                        if (r.CenterMHz != _readerCenterMHz)
                        {
                            _readerCenterMHz = r.CenterMHz;
                            _tuningChangedCarry = true;
                            // The channel is re-decided against the new window: the hop on the air at the retune
                            var onAir = hops.LastOrDefault(h => posOf(h.StartUtc.AddMilliseconds(-HopLeadMs)) <= Math.Max(r.End, startPos));
                            if (onAir.StartUtc != default)
                                ApplyHop(onAir);
                            else
                                _readerChannelMHz = null;
                        }
                    }
                }
                Emit(cursor, endPos);
                // Retunes still settling at the buffer end are kept: the next buffer skips the rest
                _retunes.RemoveAll(r => r.End <= endPos);
            }
            return pieces;
        }
    }
}
