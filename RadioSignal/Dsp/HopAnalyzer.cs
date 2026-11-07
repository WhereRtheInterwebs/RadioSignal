using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace RadioSignal.Dsp
{
    /// <summary>One contiguous burst of energy seen in a single sweep pass.</summary>
    public readonly record struct SweepEvent(long Pass, DateTime TimeUtc, double FrequencyMHz, double BandwidthKHz, double PowerDb);

    public enum HopEventClass
    {
        /// <summary>Not explained by any detected hopper.</summary>
        Other,
        /// <summary>Explained by a detected hopper.</summary>
        Hopper,
        /// <summary>On a hopper channel, but not explainable by the hopper (wrong width/power, or on while the hopper was elsewhere).</summary>
        Suspect,
        /// <summary>A steady carrier or receiver spur (present in a large fraction of passes).</summary>
        Steady
    }

    public enum HopSequenceKind { Learning, Fixed, Random }

    /// <summary>A recent sweep event for the hop map, positioned by its age relative to the newest pass.</summary>
    public readonly record struct HopMapPoint(double FrequencyMHz, double BandwidthKHz, double AgeMs, double PowerDb, HopEventClass Class);

    /// <summary>Where and when the hopper is expected next. <see cref="FrequencyMHz"/> is null when only the timing is predictable.</summary>
    public sealed record HopPrediction(double? FrequencyMHz, double EtaMs, double Confidence);

    /// <summary>
    /// One hop in a hopper's timetable. <see cref="StartMs"/> is relative to <see cref="HopAnalysis.LatestPassUtc"/>
    /// (negative for the hop already seen). Channel is null when only the timing is predictable (random order).
    /// </summary>
    public sealed record HopScheduleEntry(int? GridIndex, double? FrequencyMHz, double StartMs, double DurationMs, double Confidence, bool Observed);

    /// <summary>
    /// How far the hopper can be followed: the order is being learned, it predicts hops, only the timing is known, or it
    /// stopped matching. Out of sweep mode (<see cref="HopTracker"/>): <see cref="Tracking"/> = recently re-synced from the
    /// live stream, <see cref="Coasting"/> = running on the learned clock alone with a growing timing uncertainty.
    /// </summary>
    public enum HopLockState { Learning, Locked, TimingOnly, Lost, Tracking, Coasting }

    public sealed class HopperChannel
    {
        public int GridIndex { get; init; }
        public double FrequencyMHz { get; init; }
        /// <summary>Visits (hops) to this channel in the analysis window.</summary>
        public int Hits { get; init; }
        public int Events { get; init; }
        public double MaxPowerDb { get; init; }
        /// <summary>Visits that overlapped (in time) a visit to another of the hopper's channels.</summary>
        public int OverlapHops { get; init; }
        public DateTime LastSeenUtc { get; init; }
        /// <summary>Something other than the hopper appears to share this channel.</summary>
        public bool IsAnomalous { get; init; }
        public string AnomalyReason { get; init; } = "";
    }

    public sealed class HopperInfo
    {
        public int Index { get; init; }
        public double SpacingKHz { get; init; }
        /// <summary>Grid origin: channel k sits at OriginMHz + k * SpacingKHz.</summary>
        public double OriginMHz { get; init; }
        public double FirstChannelMHz { get; init; }
        public double LastChannelMHz { get; init; }
        public int ChannelCount => Channels.Count;
        /// <summary>Grid slots between the first and last seen channel (seen + unseen).</summary>
        public int GridSlots { get; init; }
        /// <summary>Occupied width of one hop (spread of burst centres plus burst width).</summary>
        public double ChannelBandwidthKHz { get; init; }
        public double MeanPowerDb { get; init; }
        /// <summary>Fraction of hops that did not overlap another of its hops: one radio can only be on one channel.</summary>
        public double Exclusivity { get; init; }
        public int HopCount { get; init; }
        public double ObservedHopsPerSecond { get; init; }
        /// <summary>Median time on air per hop, or null when it cannot be measured yet.</summary>
        public double? DwellMs { get; init; }
        /// <summary>The hopper stays on a channel for less than one sweep pass, so dwell is only an upper bound.</summary>
        public bool DwellBelowResolution { get; init; }
        /// <summary>Median start-to-start interval between consecutive hops.</summary>
        public double? HopPeriodMs { get; init; }
        public HopSequenceKind Sequence { get; init; }
        /// <summary>For an arithmetic sequence: channels advanced per hop (e.g. +6).</summary>
        public int? StepChannels { get; init; }
        /// <summary>For an arithmetic sequence: the channel count it wraps at, once a wrap has been seen.</summary>
        public int? WrapChannels { get; init; }
        /// <summary>For an arithmetic sequence: slots on it the hopper jumps over (never uses).</summary>
        public int SkippedSlots { get; init; }
        /// <summary>Fraction of observed hop-to-hop transitions the learned order explains.</summary>
        public double SequenceDeterminism { get; init; }
        public int TransitionCount { get; init; }
        /// <summary>Hops before the order repeats.</summary>
        public int? CycleLength { get; init; }
        public HopPrediction? Next { get; init; }
        /// <summary>The hopper is transmitting right now.</summary>
        public bool ActiveNow { get; init; }
        /// <summary>When off air: predicted time until it transmits again (a clean window for capturing something else).</summary>
        public double? QuietForMs { get; init; }
        public IReadOnlyList<HopperChannel> Channels { get; init; } = Array.Empty<HopperChannel>();

        /// <summary>The last hop seen plus the next predicted hops (empty until the hop period is known; then at least the last hop).</summary>
        public IReadOnlyList<HopScheduleEntry> Schedule { get; init; } = Array.Empty<HopScheduleEntry>();
        /// <summary>Grid indices in the order the hopper visits them (one full cycle), or empty when the order is not known.</summary>
        public IReadOnlyList<int> HopOrder { get; init; } = Array.Empty<int>();
        /// <summary>Grid index of the most recent hop.</summary>
        public int? LastGridIndex { get; init; }
        /// <summary>Recent hop-to-hop transitions checked against the learned order, and how many it predicted.</summary>
        public int RecentChecked { get; init; }
        public int RecentHits { get; init; }
        public HopLockState Lock { get; init; }
        /// <summary>Time since the last hop was seen.</summary>
        public double SinceLastSeenMs { get; init; }
        /// <summary>Tracked out of sweep mode: one-sigma uncertainty of the predicted hop times right now.</summary>
        public double? TimingUncertaintyMs { get; init; }
        /// <summary>Tracked out of sweep mode: when a live hop last corrected the clock (null = not yet).</summary>
        public DateTime? LastSyncUtc { get; init; }
        /// <summary>Tracked out of sweep mode: live hops used to correct the clock.</summary>
        public int LiveSyncs { get; init; }
        /// <summary>Tracked out of sweep mode: hops recorded for learning the channel pattern in the receive window.</summary>
        public int LivePatternHops { get; init; }

        public double GridFrequencyMHz(int gridIndex) => Math.Round(OriginMHz + gridIndex * SpacingKHz / 1000.0, 4);

        internal double ToleranceMHz { get; init; }
        internal Dictionary<int, HopperChannel> ByGridIndex { get; init; } = new();

        /// <summary>Finds the hopper channel covering <paramref name="frequencyMHz"/>, within <paramref name="extraToleranceKHz"/> beyond its half-width.</summary>
        public HopperChannel? FindChannel(double frequencyMHz, double extraToleranceKHz = 0.0)
        {
            double spacingMHz = SpacingKHz / 1000.0;
            int k = (int)Math.Round((frequencyMHz - OriginMHz) / spacingMHz);
            double tol = Math.Min(ToleranceMHz + extraToleranceKHz / 1000.0, 0.5 * spacingMHz);
            if (Math.Abs(frequencyMHz - (OriginMHz + k * spacingMHz)) > tol)
                return null;
            return ByGridIndex.TryGetValue(k, out var ch) ? ch : null;
        }
    }

    /// <summary>A signal the detected hoppers do not explain.</summary>
    public sealed class ResidualSignal
    {
        public double FrequencyMHz { get; init; }
        /// <summary>Separate bursts (hops) seen in the analysis window.</summary>
        public int Hits { get; init; }
        public double MaxPowerDb { get; init; }
        public double BandwidthKHz { get; init; }
        public DateTime LastSeenUtc { get; init; }
        /// <summary>Sits on a hopper channel (found only because the hopper could not explain it).</summary>
        public bool OnHopperChannel { get; init; }
        /// <summary>A steady carrier or receiver spur rather than a burst.</summary>
        public bool IsSteady { get; init; }
    }

    public sealed class HopAnalysis
    {
        public static readonly HopAnalysis Empty = new();

        public IReadOnlyList<HopperInfo> Hoppers { get; init; } = Array.Empty<HopperInfo>();
        public IReadOnlyList<HopMapPoint> MapPoints { get; init; } = Array.Empty<HopMapPoint>();
        public IReadOnlyList<ResidualSignal> Residuals { get; init; } = Array.Empty<ResidualSignal>();
        /// <summary>Steady carriers and receiver spurs (e.g. HackRF clock harmonics), kept out of the burst analysis.</summary>
        public IReadOnlyList<ResidualSignal> Steady { get; init; } = Array.Empty<ResidualSignal>();
        public double PassIntervalMs { get; init; }
        public int EventCount { get; init; }
        /// <summary>Bursts discarded as receiver artifacts (overload splatter below a strong signal, sweep aliases).</summary>
        public int ArtifactCount { get; init; }
        public double WindowSeconds { get; init; }
        public double MapSeconds { get; init; }
        /// <summary>Sweep passes merged into each <see cref="MapPoints"/> row (more than 1 when there were too many bursts to send one row per pass).</summary>
        public int MapRowPasses { get; init; } = 1;
        /// <summary>Hopper detection ran (otherwise only the waterfall points are filled in, all as <see cref="HopEventClass.Other"/>).</summary>
        public bool HopDetection { get; init; }
        /// <summary>Time of the newest analysed pass (the "now" that ages and predictions are relative to).</summary>
        public DateTime LatestPassUtc { get; init; }

        /// <summary>Returns the hopper and channel covering a frequency, if any.</summary>
        public (HopperInfo Hopper, HopperChannel Channel)? FindHopperChannel(double frequencyMHz, double extraToleranceKHz = 0.0)
        {
            foreach (var h in Hoppers)
            {
                var ch = h.FindChannel(frequencyMHz, extraToleranceKHz);
                if (ch != null)
                    return (h, ch);
            }
            return null;
        }
    }

    /// <summary>
    /// Learns frequency-hopping transmitters from per-pass sweep bursts, without knowing anything about them in advance.
    ///
    /// Pipeline:
    /// 1. Clean each pass: drop receiver artifacts (overload splatter far below the pass's strongest signal, and the
    ///    sweep's ±20 MHz aliases), and set aside steady carriers / spurs.
    /// 2. Group bursts into hops: bursts in consecutive passes at nearly the same frequency are one visit to one channel
    ///    (a chirp or wide FSK signal wanders across its channel from pass to pass).
    /// 3. Fit an evenly spaced channel grid to the hop centres.
    /// 4. Confirm it is one radio: hops on its channels are similar in width/power and rarely overlap in time.
    /// 5. Learn timing (on-air time, hop period) and order: an arithmetic step (+N channels, wrapping at M) is learned after a
    ///    handful of hops; an arbitrary fixed table once each channel has been seen a few times.
    /// 6. Predict the next hop and the quiet window before it, and flag anything on its channels it cannot explain.
    ///
    /// The sweep revisits each frequency once per pass (~5 ms over 40 MHz), so timing resolution is one pass interval.
    /// </summary>
    public sealed class HopAnalyzer
    {
        public const double DefaultWindowSeconds = 30.0;
        public const double MapSeconds = 8.0;
        public const int MinHopperChannels = 6;

        // HackRF 8-bit ADC overload products sit ~15–30 dB below a strong signal across the whole capture; real bursts
        // much weaker than the strongest one in the same pass cannot be told apart from them.
        private const double DynamicRangeDb = 13.0;
        private const double AliasOffsetMHz = SweepSpectrumAssembler.SweepSampleRateMHz;
        private const double AliasToleranceMHz = 0.3;
        private const double SteadyDuty = 0.25;
        private const double HopLinkMHz = 0.26;
        private const int HopGapPasses = 2;
        // Packets within one channel visit can be separated by short silences (e.g. ~30 ms between a preamble and data)
        private const double HopGapMs = 80.0;
        private const int MinHopperHops = 8;
        private const double MaxSpacingMHz = 3.0;
        private const int MaxHoppers = 3;
        private const int MaxGridCandidates = 160;
        private const int MaxGridReferences = 24;
        private const int MinChannelEvents = 3;
        private const double GridPowerBandDb = 7.5;
        // Trying many spacings and reference channels inflates chance matches, so demand a clear excess
        private const double MinExcessChannels = 7.0;
        private const double MemberPowerWindowDb = 10.0;
        // How far beyond its known channels a hopper's grid may extend to claim newly visited channels
        private const int GridExtendSlots = 4;
        private const int MaxMapPoints = 3000;
        private const int MaxResiduals = 16;
        // One radio is on one channel at a time; unrelated bursts that merely line up overlap far more often
        private const double MinExclusivity = 0.85;
        // Predicted hops published per hopper, recent transitions used to judge the lock, longest hop order listed
        private const int ScheduleHops = 8;
        private const double ScheduleHorizonMs = 2500.0;
        private const int MaxScheduleHops = 400;
        private const int RecentTransitions = 12;
        private const int MaxOrderLength = 512;
        private const double WidthMismatchFactor = 2.5;
        private const double PowerMismatchDb = 15.0;

        private readonly double _binWidthKHz;
        private readonly double _windowSeconds;
        private readonly Queue<(long Pass, DateTime TimeUtc, SweepEvent[] Events)> _passes = new();
        private int _eventCount;
        private DateTime _latestPassUtc;
        // Shared with snapshots (analysis runs on a copy in the background), so what one analysis learns the next one keeps
        private BarredSlotMemory _barred = new();

        /// <summary>
        /// Channel slots a hopper was seen jumping over, by frequency, remembered for a few minutes across analyses.
        /// Forgotten as soon as the hopper is seen using one.
        /// </summary>
        private sealed class BarredSlotMemory
        {
            private const double ForgetMinutes = 5.0;
            private readonly object _gate = new();
            private readonly Dictionary<long, DateTime> _slots = new();

            private static long Key(double mhz) => (long)Math.Round(mhz * 100.0);

            public void Remember(DateTime now, IEnumerable<double> barredMHz, IEnumerable<double> usedMHz, double spacingMHz)
            {
                lock (_gate)
                {
                    foreach (double f in barredMHz)
                        _slots[Key(f)] = now;
                    foreach (double f in usedMHz)
                        foreach (var k in _slots.Keys.Where(k => Math.Abs(k / 100.0 - f) < 0.3 * spacingMHz).ToList())
                            _slots.Remove(k);
                    foreach (var k in _slots.Where(kv => (now - kv.Value).TotalMinutes > ForgetMinutes || kv.Value > now.AddMinutes(1)).Select(kv => kv.Key).ToList())
                        _slots.Remove(k);
                }
            }

            public List<int> Recall(DateTime now, Func<double, int> gridOf, Func<int, double> frequencyOf, double spacingMHz)
            {
                lock (_gate)
                {
                    var grids = new List<int>();
                    foreach (var (k, seen) in _slots)
                    {
                        if ((now - seen).TotalMinutes > ForgetMinutes || seen > now.AddMinutes(1))
                            continue;
                        double f = k / 100.0;
                        int g = gridOf(f);
                        if (Math.Abs(frequencyOf(g) - f) < 0.3 * spacingMHz)
                            grids.Add(g);
                    }
                    return grids;
                }
            }

            public void Clear()
            {
                lock (_gate) _slots.Clear();
            }
        }

        public HopAnalyzer(double binWidthKHz, double windowSeconds = DefaultWindowSeconds)
        {
            _binWidthKHz = binWidthKHz;
            _windowSeconds = windowSeconds;
        }

        public int EventCount => _eventCount;

        public void AddPass(long pass, DateTime passUtc, SweepEvent[] events)
        {
            _passes.Enqueue((pass, passUtc, events));
            _eventCount += events.Length;
            if (passUtc > _latestPassUtc)
                _latestPassUtc = passUtc;

            var cutoff = _latestPassUtc.AddSeconds(-_windowSeconds);
            while (_passes.Count > 0 && _passes.Peek().TimeUtc < cutoff)
                _eventCount -= _passes.Dequeue().Events.Length;
        }

        /// <summary>Writes every raw event in the analysis window as CSV (for offline analysis of real-world hoppers).</summary>
        public void WriteEventsCsv(TextWriter writer)
        {
            var inv = CultureInfo.InvariantCulture;
            writer.WriteLine("pass,time_ms,freq_mhz,bw_khz,power_db");
            DateTime t0 = _passes.Count > 0 ? _passes.Peek().TimeUtc : default;
            foreach (var p in _passes)
            {
                if (p.Events.Length == 0)
                {
                    // Keep empty passes so pass timing (and gaps) survive the export
                    writer.WriteLine(string.Format(inv, "{0},{1:F3},,,", p.Pass, (p.TimeUtc - t0).TotalMilliseconds));
                    continue;
                }
                foreach (var e in p.Events)
                {
                    writer.WriteLine(string.Format(inv, "{0},{1:F3},{2:F5},{3:F1},{4:F1}",
                        e.Pass, (e.TimeUtc - t0).TotalMilliseconds, e.FrequencyMHz, e.BandwidthKHz, e.PowerDb));
                }
            }
        }

        /// <summary>Reads events written by <see cref="WriteEventsCsv"/> back as passes (times relative to <paramref name="t0"/>).</summary>
        public static IEnumerable<(long Pass, DateTime TimeUtc, SweepEvent[] Events)> ReadEventsCsv(TextReader reader, DateTime t0)
        {
            var inv = CultureInfo.InvariantCulture;
            reader.ReadLine();
            long currentPass = long.MinValue;
            DateTime currentTime = t0;
            var current = new List<SweepEvent>();
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var parts = line.Split(',');
                if (parts.Length < 5)
                    continue;
                long pass = long.Parse(parts[0], inv);
                var time = t0.AddMilliseconds(double.Parse(parts[1], inv));
                if (pass != currentPass)
                {
                    if (currentPass != long.MinValue)
                        yield return (currentPass, currentTime, current.ToArray());
                    currentPass = pass;
                    currentTime = time;
                    current.Clear();
                }
                else if (time > currentTime)
                {
                    currentTime = time;
                }
                if (parts[2].Length > 0)
                {
                    current.Add(new SweepEvent(pass, time, double.Parse(parts[2], inv), double.Parse(parts[3], inv), double.Parse(parts[4], inv)));
                }
            }
            if (currentPass != long.MinValue)
                yield return (currentPass, currentTime, current.ToArray());
        }

        /// <summary>A copy of the current window that can be analysed on another thread while new passes keep arriving.</summary>
        public HopAnalyzer Snapshot()
        {
            var copy = new HopAnalyzer(_binWidthKHz, _windowSeconds);
            foreach (var p in _passes)
                copy._passes.Enqueue(p);
            copy._eventCount = _eventCount;
            copy._latestPassUtc = _latestPassUtc;
            copy._barred = _barred;
            return copy;
        }

        public void Reset()
        {
            _passes.Clear();
            _eventCount = 0;
            _latestPassUtc = default;
            _barred.Clear();
        }

        /// <summary>Matching tolerance for "same frequency": a few FFT bins, but never tighter than 30 kHz.</summary>
        private double ToleranceMHz => Math.Max(3.0 * _binWidthKHz, 30.0) / 1000.0;

        // ---------------------------------------------------------------------------------------------------------
        // Working types

        private sealed class Hop
        {
            public readonly List<int> Events = new();
            public readonly HashSet<long> Passes = new();
            public long FirstPass, LastPass;
            public DateTime Start, End;
            public double SumF;
            public double MeanF => SumF / Events.Count;

            public double CenterMHz;
            public double SpreadKHz;
            public double MaxPowerDb;
            public int? Grid;
            public HopEventClass Class = HopEventClass.Other;
        }

        private sealed class Cluster
        {
            public double CenterMHz;
            public List<int> Members = new();
            /// <summary>Median peak power of the member hops (grid fitting only combines channels of similar power).</summary>
            public double PowerDb;
            public int EventCount;
            /// <summary>Median occupied width of the member hops.</summary>
            public double SpreadMHz;
        }

        // ---------------------------------------------------------------------------------------------------------

        public HopAnalysis Analyze()
        {
            var passes = _passes.ToArray();
            var now = _latestPassUtc;
            double passIntervalMs = MedianPassIntervalMs(passes);
            double tolMHz = ToleranceMHz;

            // 1. Clean each pass
            var events = new List<SweepEvent>(_eventCount);
            int artifacts = 0;
            foreach (var p in passes)
            {
                if (p.Events.Length == 0)
                    continue;
                double passMax = p.Events.Max(e => e.PowerDb);
                foreach (var e in p.Events)
                {
                    if (e.PowerDb < passMax - DynamicRangeDb || IsAlias(e, p.Events))
                    {
                        artifacts++;
                        continue;
                    }
                    events.Add(e);
                }
            }

            var classes = new HopEventClass[events.Count];

            // Steady carriers / spurs: present in a large fraction of passes
            var freqs = events.Select(e => e.FrequencyMHz).ToList();
            var steadyClusters = new List<Cluster>();
            if (passes.Length > 0)
            {
                foreach (var c in ClusterValues(freqs, Enumerable.Range(0, events.Count), tolMHz))
                {
                    int distinctPasses = c.Members.Select(i => events[i].Pass).Distinct().Count();
                    if (c.Members.Count >= 20 && distinctPasses >= SteadyDuty * passes.Length)
                    {
                        steadyClusters.Add(c);
                        foreach (int i in c.Members)
                            classes[i] = HopEventClass.Steady;
                    }
                }
            }

            // 2. Group bursts into hops
            var hops = BuildHops(events, classes);

            // 3–6. Find hoppers on the hop centres
            var hoppers = new List<HopperInfo>();
            if (hops.Count >= MinHopperHops)
            {
                double medianSpreadMHz = Median(hops.Select(h => h.SpreadKHz).ToList()) / 1000.0;
                // The centre of a wide signal (e.g. a chirp wandering across its channel) is only known to a fraction of its width
                double centreTol = Math.Max(tolMHz, 0.25 * medianSpreadMHz);
                var centres = hops.Select(h => h.CenterMHz).ToList();
                var available = ClusterValues(centres, Enumerable.Range(0, hops.Count), centreTol);
                foreach (var c in available)
                {
                    c.PowerDb = Median(c.Members.Select(h => hops[h].MaxPowerDb).ToList());
                    c.EventCount = c.Members.Sum(h => hops[h].Events.Count);
                    c.SpreadMHz = Median(c.Members.Select(h => hops[h].SpreadKHz).ToList()) / 1000.0;
                }
                // A channel needs repeated activity: several hops, or one hop lasting several passes
                available = available
                    .Where(c => c.EventCount >= MinChannelEvents)
                    .OrderByDescending(c => c.EventCount)
                    .Take(MaxGridCandidates)
                    .OrderBy(c => c.CenterMHz)
                    .ToList();

                for (int n = 0; n < MaxHoppers && available.Count >= MinHopperChannels; n++)
                {
                    var fit = FitGrid(available, centreTol);
                    if (fit == null)
                        break;

                    foreach (var c in fit.Value.Matched)
                        available.Remove(c);

                    var hopper = BuildHopper(hoppers.Count, fit.Value.SpacingMHz, fit.Value.OriginMHz, fit.Value.Matched,
                        hops, events, classes, passIntervalMs, now, centreTol);
                    if (hopper != null)
                    {
                        hoppers.Add(hopper);
                        // Anything else inside its channels belongs to it, not to another grid
                        available.RemoveAll(c => hopper.FindChannel(c.CenterMHz) != null);
                    }
                }
            }

            return new HopAnalysis
            {
                Hoppers = hoppers,
                MapPoints = BuildMapPoints(events, classes, now, out int mapRowPasses),
                MapRowPasses = mapRowPasses,
                Residuals = BuildResiduals(hops, tolMHz),
                Steady = steadyClusters.Select(c => new ResidualSignal
                {
                    FrequencyMHz = Math.Round(c.CenterMHz, 4),
                    Hits = c.Members.Count,
                    MaxPowerDb = Math.Round(c.Members.Max(i => events[i].PowerDb), 1),
                    BandwidthKHz = Math.Round(Median(c.Members.Select(i => events[i].BandwidthKHz).ToList()), 1),
                    LastSeenUtc = c.Members.Max(i => events[i].TimeUtc),
                    IsSteady = true
                }).OrderBy(r => r.FrequencyMHz).ToList(),
                PassIntervalMs = passIntervalMs,
                EventCount = events.Count,
                ArtifactCount = artifacts,
                WindowSeconds = _windowSeconds,
                MapSeconds = MapSeconds,
                HopDetection = true,
                LatestPassUtc = now
            };
        }

        /// <summary>
        /// The cheap path: just the waterfall's recent bursts (receiver artifacts removed), with no hopper detection.
        /// Only the last <see cref="MapSeconds"/> are looked at.
        /// </summary>
        public HopAnalysis AnalyzeWaterfallOnly()
        {
            var passes = _passes.ToArray();
            var now = _latestPassUtc;
            var cutoff = now.AddSeconds(-MapSeconds);
            var events = new List<SweepEvent>();
            int artifacts = 0;
            int first = passes.Length;
            while (first > 0 && passes[first - 1].TimeUtc >= cutoff)
                first--;
            for (int p = first; p < passes.Length; p++)
            {
                var pass = passes[p].Events;
                if (pass.Length == 0)
                    continue;
                double passMax = pass.Max(e => e.PowerDb);
                foreach (var e in pass)
                {
                    if (e.PowerDb < passMax - DynamicRangeDb || IsAlias(e, pass))
                        artifacts++;
                    else
                        events.Add(e);
                }
            }

            return new HopAnalysis
            {
                MapPoints = BuildMapPoints(events, new HopEventClass[events.Count], now, out int mapRowPasses),
                MapRowPasses = mapRowPasses,
                PassIntervalMs = MedianPassIntervalMs(passes),
                EventCount = _eventCount,
                ArtifactCount = artifacts,
                WindowSeconds = _windowSeconds,
                MapSeconds = MapSeconds,
                HopDetection = false,
                LatestPassUtc = now
            };
        }

        /// <summary>A sweep alias: a weaker copy of a burst exactly one sweep step (20 MHz) away in the same pass.</summary>
        private static bool IsAlias(SweepEvent e, SweepEvent[] pass)
        {
            foreach (var o in pass)
            {
                if (o.PowerDb >= e.PowerDb + 3.0 &&
                    Math.Abs(Math.Abs(o.FrequencyMHz - e.FrequencyMHz) - AliasOffsetMHz) <= AliasToleranceMHz)
                    return true;
            }
            return false;
        }

        private static double MedianPassIntervalMs((long Pass, DateTime TimeUtc, SweepEvent[] Events)[] passes)
        {
            if (passes.Length < 2)
                return 0.0;
            var diffs = new List<double>(passes.Length);
            for (int i = 1; i < passes.Length; i++)
            {
                long dp = passes[i].Pass - passes[i - 1].Pass;
                if (dp <= 0) continue;
                diffs.Add((passes[i].TimeUtc - passes[i - 1].TimeUtc).TotalMilliseconds / dp);
            }
            return diffs.Count == 0 ? 0.0 : Median(diffs);
        }

        /// <summary>
        /// Links non-steady bursts across consecutive passes into hops: a burst joins the open hop whose mean frequency is
        /// within <see cref="HopLinkMHz"/> and that was seen within <see cref="HopGapPasses"/> passes.
        /// </summary>
        private static List<Hop> BuildHops(List<SweepEvent> events, HopEventClass[] classes)
        {
            var closed = new List<Hop>();
            var open = new List<Hop>();
            for (int i = 0; i < events.Count; i++)
            {
                if (classes[i] == HopEventClass.Steady)
                    continue;
                var e = events[i];

                for (int h = open.Count - 1; h >= 0; h--)
                {
                    if (e.Pass - open[h].LastPass > HopGapPasses && (e.TimeUtc - open[h].End).TotalMilliseconds > HopGapMs)
                    {
                        closed.Add(open[h]);
                        open.RemoveAt(h);
                    }
                }

                Hop? best = null;
                double bestDist = double.MaxValue;
                foreach (var hop in open)
                {
                    double d = Math.Abs(e.FrequencyMHz - hop.MeanF);
                    if (d <= HopLinkMHz && d < bestDist)
                    {
                        best = hop;
                        bestDist = d;
                    }
                }
                if (best == null)
                {
                    best = new Hop { FirstPass = e.Pass, Start = e.TimeUtc, End = e.TimeUtc };
                    open.Add(best);
                }
                best.Events.Add(i);
                best.Passes.Add(e.Pass);
                best.SumF += e.FrequencyMHz;
                best.LastPass = e.Pass;
                if (e.TimeUtc < best.Start) best.Start = e.TimeUtc;
                if (e.TimeUtc > best.End) best.End = e.TimeUtc;
            }
            closed.AddRange(open);

            foreach (var hop in closed)
            {
                var f = hop.Events.Select(i => events[i].FrequencyMHz).ToList();
                hop.CenterMHz = Median(f);
                f.Sort();
                double spreadMHz = f.Count >= 5 ? Percentile(f, 0.9) - Percentile(f, 0.1) : f[^1] - f[0];
                hop.SpreadKHz = spreadMHz * 1000.0 + Median(hop.Events.Select(i => events[i].BandwidthKHz).ToList());
                hop.MaxPowerDb = hop.Events.Max(i => events[i].PowerDb);
            }
            closed.Sort((a, b) => a.Start.CompareTo(b.Start));
            return closed;
        }

        /// <summary>Chains values within <paramref name="tol"/> of each other into clusters (capped at 3× tol wide).</summary>
        private static List<Cluster> ClusterValues(List<double> values, IEnumerable<int> indices, double tol)
        {
            var sorted = indices.OrderBy(i => values[i]).ToList();
            var clusters = new List<Cluster>();
            Cluster? current = null;
            double first = 0, last = 0;
            foreach (int i in sorted)
            {
                double v = values[i];
                if (current == null || v - last > tol || v - first > 3 * tol)
                {
                    current = new Cluster();
                    clusters.Add(current);
                    first = v;
                }
                current.Members.Add(i);
                last = v;
            }
            foreach (var c in clusters)
                c.CenterMHz = Median(c.Members.Select(i => values[i]).ToList());
            return clusters;
        }

        /// <summary>
        /// Finds the channel spacing and origin that put the most clusters on one evenly spaced grid. Spacing candidates
        /// come from neighbouring cluster gaps; the grid grows outwards from a reference channel with least-squares
        /// refinement, and is scored by matches weighted by fill so a finer sub-grid cannot win by catching strays.
        /// </summary>
        private static (double SpacingMHz, double OriginMHz, List<Cluster> Matched)? FitGrid(List<Cluster> clusters, double tolMHz)
        {
            (double S, double R, List<Cluster> M, double Score)? best = null;

            // A hopper is one radio: its channels arrive at similar power. Fitting within power bands keeps weaker
            // unrelated bursts from filling in a finer sub-grid (e.g. 1/3 of the true spacing) around a strong hopper.
            var bands = clusters.Select(c => Math.Round(c.PowerDb / 3.0) * 3.0).Distinct().ToList();
            foreach (double band in bands)
            {
                var sorted = clusters.Where(c => Math.Abs(c.PowerDb - band) <= GridPowerBandDb).OrderBy(c => c.CenterMHz).ToList();
                if (sorted.Count < MinHopperChannels)
                    continue;
                var refs = sorted.OrderByDescending(c => c.EventCount).Take(MaxGridReferences).ToList();
                // Centres of wide signals are only known to a fraction of their width
                double bandTol = Math.Max(tolMHz, 0.25 * Median(sorted.Select(c => c.SpreadMHz).ToList()));
                foreach (var candidate in FitGridInBand(sorted, refs, bandTol))
                {
                    if (best == null || candidate.Score > best.Value.Score + 1e-9 ||
                        (Math.Abs(candidate.Score - best.Value.Score) <= 1e-9 && candidate.S > best.Value.S))
                    {
                        best = candidate;
                    }
                }
            }

            return best == null ? null : (best.Value.S, best.Value.R, best.Value.M);
        }

        private static IEnumerable<(double S, double R, List<Cluster> M, double Score)> FitGridInBand(List<Cluster> sorted, List<Cluster> refs, double tolMHz)
        {
            var spacings = new List<double>();
            for (int i = 1; i < sorted.Count; i++)
            {
                double d = sorted[i].CenterMHz - sorted[i - 1].CenterMHz;
                // Real hoppers use tight grids (Bluetooth 1 MHz, ISM FHSS ~0.1–0.6 MHz). Wider "grids" are usually
                // the receiver's own clock spurs (e.g. HackRF harmonics every 5/10 MHz).
                if (d < 2 * tolMHz || d > MaxSpacingMHz)
                    continue;
                if (!spacings.Any(s => Math.Abs(s - d) <= tolMHz))
                    spacings.Add(d);
            }

            foreach (double s0 in spacings)
            {
                double tol = Math.Min(tolMHz, 0.2 * s0);
                foreach (var refCluster in refs)
                {
                    double s = s0, r = refCluster.CenterMHz;
                    List<Cluster> matched = new();
                    foreach (double reachSlots in GrowthSteps)
                    {
                        // Keep widening even when the neighbourhood is sparse (a slow hopper visits only some channels)
                        matched = MatchGrid(sorted, s, r, tol, refCluster.CenterMHz, reachSlots);
                        if (matched.Count >= 3)
                            (s, r) = FitLine(matched, s, r);
                    }
                    if (matched.Count < MinHopperChannels || s < 2 * tolMHz)
                        continue;

                    double slots = Math.Round((matched[^1].CenterMHz - matched[0].CenterMHz) / s) + 1;
                    double fill = matched.Count / slots;
                    // A slow hopper may only have visited some of its channels within the window
                    if (fill < 0.25)
                        continue;

                    // Score by matches beyond what chance gives: each candidate lands within ±tol of some grid line with
                    // probability 2·tol/s, so a loose tolerance on a fine grid "matches" random bursts too
                    double chance = sorted.Count * Math.Min(1.0, 2.0 * tol / s);
                    double excess = matched.Count - chance;
                    if (excess < MinExcessChannels)
                        continue;
                    yield return (s, r, matched, excess * Math.Sqrt(Math.Min(1.0, fill)));
                }
            }
        }

        private static readonly double[] GrowthSteps = { 3, 8, 20, 60, double.PositiveInfinity };

        private static List<Cluster> MatchGrid(List<Cluster> sorted, double s, double r, double tol, double centreMHz, double reachSlots)
        {
            var matched = new List<Cluster>();
            foreach (var c in sorted)
            {
                if (Math.Abs(c.CenterMHz - centreMHz) > (reachSlots + 0.5) * s)
                    continue;
                double k = Math.Round((c.CenterMHz - r) / s);
                if (Math.Abs(c.CenterMHz - (r + k * s)) <= tol)
                    matched.Add(c);
            }
            return matched;
        }

        /// <summary>Least-squares fit of f = origin + k * spacing over matched channels (k from the current grid).</summary>
        private static (double Spacing, double Origin) FitLine(List<Cluster> matched, double s, double r)
        {
            var ks = matched.Select(c => Math.Round((c.CenterMHz - r) / s)).ToArray();
            var fs = matched.Select(c => c.CenterMHz).ToArray();
            double kMean = ks.Average(), fMean = fs.Average();
            double sxx = 0, sxy = 0;
            for (int i = 0; i < ks.Length; i++)
            {
                sxx += (ks[i] - kMean) * (ks[i] - kMean);
                sxy += (ks[i] - kMean) * (fs[i] - fMean);
            }
            double spacing = sxx > 0 ? sxy / sxx : s;
            return (spacing, fMean - spacing * kMean);
        }

        private HopperInfo? BuildHopper(
            int index, double spacingMHz, double originMHz, List<Cluster> matched,
            List<Hop> hops, List<SweepEvent> events, HopEventClass[] classes, double passIntervalMs, DateTime now, double centreTol)
        {
            int GridIndexOf(double f) => (int)Math.Round((f - originMHz) / spacingMHz);

            // Family consistency: similar width and power across channels (a hopper is one radio)
            var chSpread = matched.ToDictionary(c => c, c => Median(c.Members.Select(h => hops[h].SpreadKHz).ToList()));
            var chPower = matched.ToDictionary(c => c, c => Median(c.Members.Select(h => hops[h].MaxPowerDb).ToList()));
            double familySpread = Median(chSpread.Values.ToList());
            double familyPower = Median(chPower.Values.ToList());
            var family = matched
                .Where(c => chSpread[c] >= familySpread / WidthMismatchFactor && chSpread[c] <= familySpread * WidthMismatchFactor)
                .Where(c => Math.Abs(chPower[c] - familyPower) <= PowerMismatchDb)
                .ToList();
            if (family.Count < MinHopperChannels)
                return null;
            // Channels cannot be packed closer than they are wide: a "grid" finer than the signal is one wide emission
            if (spacingMHz * 1000.0 < 0.8 * familySpread)
                return null;
            var familyGrid = family.Select(c => GridIndexOf(c.CenterMHz)).ToList();
            int minK = familyGrid.Min() - GridExtendSlots, maxK = familyGrid.Max() + GridExtendSlots;

            // Once the grid is known, any hop on it (anywhere within a channel's occupied width) belongs to the hopper,
            // including channels that were too sparse to help find the grid
            double tol = Math.Min(Math.Max(centreTol, 0.5 * familySpread / 1000.0), 0.45 * spacingMHz);
            var members = new List<Hop>();
            var weakerOnChannel = new List<Hop>();
            foreach (var hop in hops)
            {
                if (hop.Grid != null || hop.Class == HopEventClass.Suspect)
                    continue; // claimed by an earlier hopper
                int k = GridIndexOf(hop.CenterMHz);
                if (k < minK || k > maxK || Math.Abs(hop.CenterMHz - (originMHz + k * spacingMHz)) > tol)
                    continue;
                // The hopper is one radio at one distance: much weaker bursts on its channels are something else
                if (hop.MaxPowerDb < familyPower - MemberPowerWindowDb)
                    weakerOnChannel.Add(hop);
                else
                    members.Add(hop);
            }
            if (members.Count < MinHopperHops)
                return null;

            // The channels must fill a reasonable share of the grid they span (sparse coincidences do not)
            var memberGrid = members.Select(h => GridIndexOf(h.CenterMHz)).Distinct().ToList();
            if (memberGrid.Count < MinHopperChannels || memberGrid.Count / (double)(memberGrid.Max() - memberGrid.Min() + 1) < 0.25)
                return null;

            // One radio: hops on different channels should not be active in the same passes (one shared boundary pass is
            // allowed). Shared passes are counted, not spans, so a channel revisited after a short detour is not a clash.
            var conflicts = new List<(Hop A, Hop B)>();
            var sortedMembers = members.OrderBy(h => h.FirstPass).ToList();
            for (int i = 0; i < sortedMembers.Count; i++)
            {
                var a = sortedMembers[i];
                int ka = GridIndexOf(a.CenterMHz);
                for (int j = i + 1; j < sortedMembers.Count && sortedMembers[j].FirstPass <= a.LastPass; j++)
                {
                    var b = sortedMembers[j];
                    if (GridIndexOf(b.CenterMHz) == ka)
                        continue;
                    var (small, large) = a.Passes.Count <= b.Passes.Count ? (a, b) : (b, a);
                    if (small.Passes.Count(large.Passes.Contains) >= 2)
                        conflicts.Add((a, b));
                }
            }
            var conflicted = new HashSet<Hop>(conflicts.SelectMany(c => new[] { c.A, c.B }));
            double exclusivity = 1.0 - conflicted.Count / (double)members.Count;
            if (exclusivity < MinExclusivity)
                return null;

            foreach (var hop in members)
                hop.Grid = GridIndexOf(hop.CenterMHz);
            foreach (var hop in weakerOnChannel)
            {
                hop.Class = HopEventClass.Suspect;
                foreach (int i in hop.Events)
                    classes[i] = HopEventClass.Suspect;
            }

            // Per-channel statistics and anomalies
            var byGrid = members.GroupBy(h => h.Grid!.Value).OrderBy(g => g.Key).ToList();
            var conflictCountByGrid = new Dictionary<int, int>();
            foreach (var (a, b) in conflicts)
            {
                conflictCountByGrid[a.Grid!.Value] = conflictCountByGrid.GetValueOrDefault(a.Grid!.Value) + 1;
                conflictCountByGrid[b.Grid!.Value] = conflictCountByGrid.GetValueOrDefault(b.Grid!.Value) + 1;
            }
            var hitsByGrid = byGrid.ToDictionary(g => g.Key, g => g.Count());
            var weakerByGrid = weakerOnChannel.GroupBy(h => GridIndexOf(h.CenterMHz)).ToDictionary(g => g.Key, g => g.Count());
            double medHits = Median(byGrid.Select(g => (double)g.Count()).ToList());
            double medMax = Median(byGrid.Select(g => g.Max(h => h.MaxPowerDb)).ToList());
            double medConflictRate = Median(byGrid.Select(g => conflictCountByGrid.GetValueOrDefault(g.Key) / (double)g.Count()).ToList());
            double medOddFraction = Median(byGrid.Select(g => g.Count(h => IsOddWidth(h.SpreadKHz, familySpread)) / (double)g.Count()).ToList());
            var blamed = BlameConflicts(conflicts.Select(c => (c.A.Grid!.Value, c.B.Grid!.Value)).ToList(), hitsByGrid, medConflictRate);

            var channels = new List<HopperChannel>();
            foreach (var g in byGrid)
            {
                int hits = g.Count();
                double maxPower = g.Max(h => h.MaxPowerDb);
                int odd = g.Count(h => IsOddWidth(h.SpreadKHz, familySpread));
                var reasons = new List<string>();
                if (maxPower - medMax >= 6.0)
                    reasons.Add($"{maxPower - medMax:F0} dB hotter than its other channels");
                if (blamed.TryGetValue(g.Key, out int b))
                    reasons.Add($"on {b}× while the hopper was elsewhere");
                if (odd >= 2 && odd / (double)hits >= medOddFraction + 0.25)
                    reasons.Add($"{odd} bursts of a different width");
                if (hits >= 6 && hits >= 2.5 * medHits)
                    reasons.Add($"used {hits / Math.Max(1.0, medHits):F1}× more than its other channels");
                if (weakerByGrid.TryGetValue(g.Key, out int weaker) && weaker >= 2)
                    reasons.Add($"{weaker} weaker bursts that aren't the hopper");

                channels.Add(new HopperChannel
                {
                    GridIndex = g.Key,
                    FrequencyMHz = Math.Round(originMHz + g.Key * spacingMHz, 4),
                    Hits = hits,
                    Events = g.Sum(h => h.Events.Count),
                    MaxPowerDb = Math.Round(maxPower, 1),
                    OverlapHops = conflictCountByGrid.GetValueOrDefault(g.Key),
                    LastSeenUtc = g.Max(h => h.End),
                    IsAnomalous = reasons.Count > 0,
                    AnomalyReason = string.Join("; ", reasons)
                });
            }
            var channelByGrid = channels.ToDictionary(c => c.GridIndex);

            // Classify hops: on an anomalous channel, a hop that overlaps another channel's hop or has the wrong
            // width/power is something else sharing the channel
            foreach (var hop in members)
            {
                bool suspect = false;
                if (channelByGrid[hop.Grid!.Value].IsAnomalous)
                {
                    suspect = conflicted.Contains(hop) || IsOddWidth(hop.SpreadKHz, familySpread) || hop.MaxPowerDb - medMax >= 6.0;
                }
                hop.Class = suspect ? HopEventClass.Suspect : HopEventClass.Hopper;
                foreach (int i in hop.Events)
                    classes[i] = hop.Class;
            }

            // Timing and order use the hopper's own hops, with back-to-back visits to one channel merged
            var sequence = new List<(int Grid, DateTime Start, DateTime End)>();
            foreach (var hop in members.Where(h => h.Class == HopEventClass.Hopper).OrderBy(h => h.Start))
            {
                if (sequence.Count > 0 && sequence[^1].Grid == hop.Grid)
                    sequence[^1] = (hop.Grid!.Value, sequence[^1].Start, hop.End > sequence[^1].End ? hop.End : sequence[^1].End);
                else
                    sequence.Add((hop.Grid!.Value, hop.Start, hop.End));
            }

            var timing = AnalyzeTiming(sequence, passIntervalMs);
            // Barred slots seen in earlier windows: one cycle can be longer than the analysis window, so each window
            // only shows some of the jumps over them
            var usedGrids = sequence.Select(s => s.Grid).ToHashSet();
            var remembered = _barred.Recall(now, f => GridIndexOf(f), g => originMHz + g * spacingMHz, spacingMHz)
                .Where(g => !usedGrids.Contains(g)).ToList();
            var order = LearnOrder(sequence, timing.PeriodMs, remembered);
            _barred.Remember(now, order.Skipped.Select(g => originMHz + g * spacingMHz), usedGrids.Select(g => originMHz + g * spacingMHz), spacingMHz);

            HopPrediction? next = null;
            bool activeNow = false;
            double? quietForMs = null;
            if (sequence.Count > 0)
            {
                var last = sequence[^1];
                activeNow = (now - last.End).TotalMilliseconds <= Math.Max(2.5 * passIntervalMs, 10.0);
                if (timing.PeriodMs is double period && period > 0)
                {
                    double sinceStart = (now - last.Start).TotalMilliseconds;
                    int stepsAhead = Math.Max(1, (int)Math.Ceiling(sinceStart / period));
                    double eta = stepsAhead * period - sinceStart;
                    if (!activeNow && stepsAhead <= 3)
                        quietForMs = eta;

                    if (stepsAhead <= 6)
                    {
                        var (grid, confidence) = order.Predict(last.Grid, stepsAhead);
                        next = new HopPrediction(grid is int g ? Math.Round(originMHz + g * spacingMHz, 4) : null, eta, confidence);
                    }
                }
            }

            // Timetable: the last hop seen, then the predicted hops after it
            var schedule = new List<HopScheduleEntry>();
            int recentChecked = 0, recentHits = 0;
            double sinceLastMs = 0;
            var lockState = HopLockState.Learning;
            if (sequence.Count > 0)
            {
                var last = sequence[^1];
                double lastStartMs = (last.Start - now).TotalMilliseconds;
                double seenMs = (last.End - last.Start).TotalMilliseconds + passIntervalMs;
                double dwellMs = Math.Max(passIntervalMs, timing.DwellMs ?? seenMs);
                sinceLastMs = Math.Max(0, (now - last.End).TotalMilliseconds);
                schedule.Add(new HopScheduleEntry(last.Grid, Math.Round(originMHz + last.Grid * spacingMHz, 4), lastStartMs,
                    activeNow ? Math.Max(seenMs, dwellMs) : seenMs, 1.0, true));

                if (timing.PeriodMs is double period && period > 0 && sinceLastMs < 4.0 * period + dwellMs)
                {
                    // At least a few hops, and enough to reach past the next analysis (fast hoppers need many)
                    for (int s = 1, added = 0; s <= MaxScheduleHops; s++)
                    {
                        double start = lastStartMs + s * period;
                        if (added >= ScheduleHops && start > ScheduleHorizonMs)
                            break;
                        if (start + dwellMs < 0)
                            continue; // already over (missed by the sweep, or not there)
                        var (grid, confidence) = order.Predict(last.Grid, s);
                        schedule.Add(new HopScheduleEntry(grid, grid is int g ? Math.Round(originMHz + g * spacingMHz, 4) : null,
                            start, dwellMs, grid is null ? 0.0 : confidence, false));
                        added++;
                    }
                }

                // How well the learned order explains the latest hops (missed hops are stepped over using the period)
                if (order.Kind == HopSequenceKind.Fixed)
                {
                    for (int i = Math.Max(1, sequence.Count - RecentTransitions); i < sequence.Count; i++)
                    {
                        int steps = 1;
                        if (timing.PeriodMs is double p && p > 0)
                            steps = Math.Max(1, (int)Math.Round((sequence[i].Start - sequence[i - 1].Start).TotalMilliseconds / p));
                        if (steps > 6)
                            continue;
                        recentChecked++;
                        if (order.Predict(sequence[i - 1].Grid, steps).Grid == sequence[i].Grid)
                            recentHits++;
                    }
                }

                bool gone = timing.PeriodMs is double per && per > 0 && sinceLastMs > 3.0 * per + dwellMs;
                if (gone || (recentChecked >= 4 && recentHits < 0.6 * recentChecked))
                    lockState = HopLockState.Lost;
                else if (order.Kind == HopSequenceKind.Fixed && recentChecked >= 4 && recentHits >= 0.8 * recentChecked)
                    lockState = HopLockState.Locked;
                else if (order.Kind == HopSequenceKind.Random && timing.PeriodMs != null)
                    lockState = HopLockState.TimingOnly;
            }

            int firstGrid = channels.Min(c => c.GridIndex);
            int lastGrid = channels.Max(c => c.GridIndex);
            double spanSeconds = Math.Max(1e-3, (members.Max(h => h.End) - members.Min(h => h.Start)).TotalSeconds);
            return new HopperInfo
            {
                Index = index,
                SpacingKHz = Math.Round(spacingMHz * 1000.0, 2),
                OriginMHz = originMHz,
                FirstChannelMHz = Math.Round(originMHz + firstGrid * spacingMHz, 4),
                LastChannelMHz = Math.Round(originMHz + lastGrid * spacingMHz, 4),
                GridSlots = lastGrid - firstGrid + 1,
                ChannelBandwidthKHz = Math.Round(familySpread, 1),
                MeanPowerDb = Math.Round(familyPower, 1),
                Exclusivity = exclusivity,
                HopCount = members.Count,
                ObservedHopsPerSecond = sequence.Count / spanSeconds,
                DwellMs = timing.DwellMs,
                DwellBelowResolution = timing.BelowResolution,
                HopPeriodMs = timing.PeriodMs,
                Sequence = order.Kind,
                StepChannels = order.Step,
                WrapChannels = order.Wrap,
                SkippedSlots = order.Step != null ? order.Skipped.Count : 0,
                SequenceDeterminism = order.Determinism,
                TransitionCount = order.Transitions,
                CycleLength = order.Cycle,
                Next = next,
                ActiveNow = activeNow,
                QuietForMs = quietForMs,
                Channels = channels,
                Schedule = schedule,
                HopOrder = BuildHopOrder(order, channels.Count),
                LastGridIndex = sequence.Count > 0 ? sequence[^1].Grid : null,
                RecentChecked = recentChecked,
                RecentHits = recentHits,
                Lock = lockState,
                SinceLastSeenMs = sinceLastMs,
                ToleranceMHz = tol,
                ByGridIndex = channelByGrid
            };
        }

        /// <summary>
        /// One full cycle of the learned order. An arithmetic step needs its wrap length; a table is followed from its
        /// most-used channel until it comes back round. Empty when the order is unknown or covers too few channels.
        /// </summary>
        private static List<int> BuildHopOrder(OrderModel order, int channelCount)
        {
            var result = new List<int>();
            if (order.Kind != HopSequenceKind.Fixed)
                return result;

            if (order.Step is int)
            {
                if (order.Cycle is not int cycle || order.Wrap is null)
                    return result;
                int cur = order.MinGrid;
                for (int i = 0; i < Math.Min(cycle, MaxOrderLength); i++)
                {
                    result.Add(cur);
                    if (order.Predict(cur, 1).Grid is not int next)
                        break;
                    cur = next;
                }
                return result;
            }

            if (order.Table.Count == 0)
                return result;
            int start = order.Table.OrderByDescending(kv => kv.Value.Values.Sum()).First().Key;
            var seen = new HashSet<int>();
            int c = start;
            while (result.Count < MaxOrderLength && seen.Add(c))
            {
                result.Add(c);
                if (order.Predict(c, 1).Grid is not int next)
                    break;
                c = next;
            }
            // A chain that only covers a few channels is not a usable order yet
            if (result.Count < Math.Max(3, channelCount / 2))
                result.Clear();
            return result;
        }

        private static bool IsOddWidth(double widthKHz, double familyKHz) =>
            widthKHz < familyKHz / WidthMismatchFactor || widthKHz > familyKHz * WidthMismatchFactor;

        /// <summary>
        /// Decides which channels are to blame for hops that overlapped in time. The hopper is one radio, so overlaps are
        /// either hop boundaries (spread evenly, the baseline rate) or another device. Blame goes to the worst offender
        /// first; its overlaps are then explained, which clears channels that merely coincided with it.
        /// </summary>
        private static Dictionary<int, int> BlameConflicts(List<(int A, int B)> conflicts, Dictionary<int, int> hitsByGrid, double baselineRate)
        {
            var blamed = new Dictionary<int, int>();
            for (int round = 0; round < 5; round++)
            {
                var counts = new Dictionary<int, int>();
                foreach (var (a, b) in conflicts)
                {
                    if (blamed.ContainsKey(a) || blamed.ContainsKey(b))
                        continue;
                    counts[a] = counts.GetValueOrDefault(a) + 1;
                    counts[b] = counts.GetValueOrDefault(b) + 1;
                }
                if (counts.Count == 0)
                    break;

                var worst = counts.MaxBy(kv => kv.Value);
                double rate = worst.Value / (double)Math.Max(1, hitsByGrid.GetValueOrDefault(worst.Key));
                if (worst.Value < 3 || rate < baselineRate + 0.15)
                    break;
                blamed[worst.Key] = worst.Value;
            }
            return blamed;
        }

        private readonly record struct Timing(double? DwellMs, bool BelowResolution, double? PeriodMs);

        private static Timing AnalyzeTiming(List<(int Grid, DateTime Start, DateTime End)> sequence, double passIntervalMs)
        {
            if (sequence.Count < 4)
                return new Timing(null, false, null);

            var durations = sequence.Select(s => (s.End - s.Start).TotalMilliseconds).ToList();
            bool below = Median(durations) < 0.5 * passIntervalMs;
            double dwell = Median(durations) + passIntervalMs;

            var starts = new List<double>();
            for (int i = 1; i < sequence.Count; i++)
                starts.Add((sequence[i].Start - sequence[i - 1].Start).TotalMilliseconds);
            double period = Median(starts);
            // Refine with intervals that look like a single hop (missed hops show up as multiples)
            var single = starts.Where(d => d <= 1.5 * period).ToList();
            if (single.Count >= 3)
                period = Median(single);
            return new Timing(dwell, below, period > 0 ? period : null);
        }

        /// <summary>A learned hop order that can step forward from a channel.</summary>
        private sealed class OrderModel
        {
            public HopSequenceKind Kind = HopSequenceKind.Learning;
            public double Determinism;
            public int Transitions;
            public int? Step;
            public int? Wrap;
            public int? Cycle;
            public int MinGrid;
            public int MaxGrid;
            /// <summary>Slots on the arithmetic sequence the hopper jumps over (seen skipped, never seen in use).</summary>
            public HashSet<int> Skipped = new();
            public Dictionary<int, Dictionary<int, int>> Table = new();

            public (int? Grid, double Confidence) Predict(int fromGrid, int steps)
            {
                if (Kind != HopSequenceKind.Fixed)
                    return (null, 0.0);

                int cur = fromGrid;
                double confidence = 1.0;
                for (int s = 0; s < steps; s++)
                {
                    if (Step is int d)
                    {
                        // Barred slots are jumped over within the same hop
                        for (int guard = 0; guard < 64; guard++)
                        {
                            cur += d;
                            if (Wrap is int n)
                            {
                                if (cur > MinGrid + n - 1) cur -= n;
                                else if (cur < MinGrid) cur += n;
                            }
                            if (!Skipped.Contains(cur))
                                break;
                        }
                        confidence *= Determinism;
                        // A channel never seen in use may not exist (e.g. past the band edge): the step rule is a guess there
                        if (cur < MinGrid || cur > MaxGrid)
                            confidence *= 0.3;
                    }
                    else
                    {
                        if (!Table.TryGetValue(cur, out var next))
                            return (null, 0.0);
                        var best = next.MaxBy(kv => kv.Value);
                        confidence *= best.Value / (double)next.Values.Sum();
                        cur = best.Key;
                    }
                }
                return (cur, confidence);
            }
        }

        /// <summary>
        /// Learns the channel order from consecutive hops. Tries an arithmetic step first (k → k + d, wrapping at N:
        /// learnable from a handful of hops), then a successor table (any fixed pseudo-random order, needs repeats).
        /// </summary>
        private static OrderModel LearnOrder(List<(int Grid, DateTime Start, DateTime End)> sequence, double? periodMs, IReadOnlyCollection<int>? rememberedBarred = null)
        {
            var model = new OrderModel();
            if (sequence.Count == 0)
                return model;
            model.MinGrid = sequence.Min(s => s.Grid);
            model.MaxGrid = sequence.Max(s => s.Grid);

            // Only consecutive hops (no missed hop in between) count as transitions
            var transitions = new List<(int From, int To)>();
            for (int i = 1; i < sequence.Count; i++)
            {
                double gap = (sequence[i].Start - sequence[i - 1].Start).TotalMilliseconds;
                if (periodMs is double p && gap > 1.5 * p)
                    continue;
                transitions.Add((sequence[i - 1].Grid, sequence[i].Grid));
            }
            model.Transitions = transitions.Count;
            if (transitions.Count < 4)
                return model;

            // Arithmetic step: one dominant delta d; other deltas reveal the wrap length N (d − N) and channel slots the
            // hopper never uses: it jumps straight over them (2d, or 2d − N across the wrap). E.g. a radio stepping +6
            // around 53 slots with 3 of them barred repeats every 50 hops, and falls one hop behind a plain +6 rule at
            // every barred slot (a skip at the wrap also looks like a 47-slot wrap).
            var deltas = transitions.Select(t => t.To - t.From).ToList();
            var dominant = deltas.GroupBy(d => d).MaxBy(g => g.Count())!;
            int step = dominant.Key;
            int stepCount = dominant.Count();
            int? wrap = null;
            // The wrap length can't be shorter than the span of channels actually used (a hop missed at the wrap, or a
            // stray burst on a hopper channel, otherwise yields a too-short wrap that mispredicts every later wrap)
            int usedSpan = model.MaxGrid - model.MinGrid + 1;
            var wrapCandidates = deltas.Where(d => d != step && d != 2 * step)
                .SelectMany(d => new[] { step - d, 2 * step - d })
                .Where(n => Math.Abs(n) >= Math.Abs(step) + 1 && Math.Abs(n) >= usedSpan)
                .GroupBy(n => Math.Abs(n))
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .FirstOrDefault();
            if (wrapCandidates != null && step != 0)
                wrap = wrapCandidates.Key;

            // Classify every transition: a step, a wrap, or a step over an unused slot (which then is barred)
            var used = sequence.Select(s => s.Grid).ToHashSet();
            int WrapGrid(int g) => wrap is int n ? (g > model.MinGrid + n - 1 ? g - n : g < model.MinGrid ? g + n : g) : g;
            int explained = 0;
            var skipped = new HashSet<int>();
            if (step != 0)
            {
                int signedWrap = wrap is int w ? (step > 0 ? w : -w) : 0;
                foreach (var (from, to) in transitions)
                {
                    int d = to - from;
                    if (d == step || (wrap != null && d == step - signedWrap))
                    {
                        explained++;
                    }
                    else if (d == 2 * step || (wrap != null && d == 2 * step - signedWrap))
                    {
                        int slot = WrapGrid(from + step);
                        if (!used.Contains(slot))
                        {
                            skipped.Add(slot);
                            explained++;
                        }
                    }
                }
            }
            if (rememberedBarred != null)
                foreach (int g in rememberedBarred)
                    if (!used.Contains(g) && g >= model.MinGrid && (wrap is not int wn || g <= model.MinGrid + wn - 1))
                        skipped.Add(g);
            double arithmetic = explained / (double)transitions.Count;
            if (step != 0 && arithmetic >= 0.75 && stepCount >= 3)
            {
                model.Kind = HopSequenceKind.Fixed;
                model.Step = step;
                model.Wrap = wrap;
                model.Skipped = skipped;
                model.Determinism = arithmetic;
                if (wrap is int n)
                {
                    // Hops until the order repeats: the step's orbit through the wrap, minus the barred slots on it
                    int cycle = n / Gcd(n, Math.Abs(step));
                    int onOrbit = 0, g = model.MinGrid;
                    for (int i = 0; i < cycle; i++)
                    {
                        g = WrapGrid(g + step);
                        if (skipped.Contains(g)) onOrbit++;
                    }
                    model.Cycle = cycle - onOrbit;
                }
                return model;
            }

            // Successor table
            foreach (var (from, to) in transitions)
            {
                if (!model.Table.TryGetValue(from, out var next))
                    model.Table[from] = next = new Dictionary<int, int>();
                next[to] = next.GetValueOrDefault(to) + 1;
            }
            double determinism = model.Table.Values.Sum(d => d.Values.Max()) / (double)transitions.Count;
            double perSource = transitions.Count / (double)model.Table.Count;
            model.Determinism = determinism;
            if (transitions.Count < 10 || perSource < 2.0)
                return model; // still learning: too few repeats to judge a table

            model.Kind = determinism >= 0.6 ? HopSequenceKind.Fixed : HopSequenceKind.Random;
            if (model.Kind == HopSequenceKind.Fixed)
            {
                int start = model.Table.OrderByDescending(kv => kv.Value.Values.Sum()).First().Key;
                var seen = new HashSet<int>();
                int cur = start;
                for (int s = 1; s <= model.Table.Count + 1; s++)
                {
                    if (!model.Table.TryGetValue(cur, out var next))
                        break;
                    cur = next.MaxBy(kv => kv.Value).Key;
                    if (cur == start)
                    {
                        model.Cycle = s;
                        break;
                    }
                    if (!seen.Add(cur))
                        break;
                }
            }
            return model;
        }

        private static int Gcd(int a, int b)
        {
            while (b != 0)
                (a, b) = (b, a % b);
            return Math.Max(1, Math.Abs(a));
        }

        /// <summary>
        /// The waterfall's bursts from the last <see cref="MapSeconds"/>, newest first. When there are more than
        /// <see cref="MaxMapPoints"/> (narrow sweeps run many passes a second, and busy bands or steady spurs add a burst
        /// to every pass), consecutive passes are merged into taller rows instead of dropping the oldest bursts, so the
        /// waterfall always covers its whole time span. <paramref name="rowPasses"/> is the number of passes per row.
        /// </summary>
        private static List<HopMapPoint> BuildMapPoints(List<SweepEvent> events, HopEventClass[] classes, DateTime now, out int rowPasses)
        {
            double maxAge = MapSeconds * 1000.0;
            int first = events.Count;
            while (first > 0 && (now - events[first - 1].TimeUtc).TotalMilliseconds <= maxAge)
                first--;
            int count = events.Count - first;

            rowPasses = 1;
            if (count <= MaxMapPoints)
            {
                var points = new List<HopMapPoint>(count);
                for (int i = events.Count - 1; i >= first; i--)
                {
                    var e = events[i];
                    points.Add(new HopMapPoint(e.FrequencyMHz, e.BandwidthKHz, Math.Max(0.0, (now - e.TimeUtc).TotalMilliseconds), e.PowerDb, classes[i]));
                }
                return points;
            }

            rowPasses = (int)Math.Ceiling(count / (double)MaxMapPoints);
            while (true)
            {
                var merged = MergeMapRows(events, classes, first, now, rowPasses);
                if (merged.Count <= MaxMapPoints || rowPasses >= 1 << 16)
                    return merged.Count <= MaxMapPoints ? merged : merged.GetRange(0, MaxMapPoints);
                rowPasses *= 2;
            }
        }

        // Frequency cell for merging bursts within one waterfall row
        private const double MapMergeCellMHz = 0.01;

        /// <summary>Merges the bursts of every <paramref name="rowPasses"/> consecutive passes that share a frequency cell into one point.</summary>
        private static List<HopMapPoint> MergeMapRows(List<SweepEvent> events, HopEventClass[] classes, int first, DateTime now, int rowPasses)
        {
            // Class shown when merged bursts disagree: anything the hopper can't explain stays visible
            static int Rank(HopEventClass c) => c switch
            {
                HopEventClass.Suspect => 3,
                HopEventClass.Other => 2,
                HopEventClass.Hopper => 1,
                _ => 0
            };

            long newestPass = events[^1].Pass;
            var cells = new Dictionary<(long Row, long Col), int>();
            var points = new List<HopMapPoint>();
            for (int i = events.Count - 1; i >= first; i--)
            {
                var e = events[i];
                long row = Math.Max(0, newestPass - e.Pass) / rowPasses;
                long col = (long)Math.Round(e.FrequencyMHz / MapMergeCellMHz);
                double age = Math.Max(0.0, (now - e.TimeUtc).TotalMilliseconds);
                if (!cells.TryGetValue((row, col), out int idx))
                {
                    cells[(row, col)] = points.Count;
                    points.Add(new HopMapPoint(e.FrequencyMHz, e.BandwidthKHz, age, e.PowerDb, classes[i]));
                    continue;
                }

                // Newest first, so the row keeps its newest age (its top edge)
                var p = points[idx];
                bool stronger = e.PowerDb > p.PowerDb;
                points[idx] = new HopMapPoint(
                    stronger ? e.FrequencyMHz : p.FrequencyMHz,
                    Math.Max(p.BandwidthKHz, e.BandwidthKHz),
                    Math.Min(p.AgeMs, age),
                    Math.Max(p.PowerDb, e.PowerDb),
                    Rank(classes[i]) > Rank(p.Class) ? classes[i] : p.Class);
            }
            return points;
        }

        private static List<ResidualSignal> BuildResiduals(List<Hop> hops, double tolMHz)
        {
            var unexplained = Enumerable.Range(0, hops.Count).Where(i => hops[i].Class != HopEventClass.Hopper).ToList();
            var centres = hops.Select(h => h.CenterMHz).ToList();
            var result = ClusterValues(centres, unexplained, Math.Max(tolMHz, 0.06))
                .Where(c => c.Members.Count >= 2 || c.Members.Sum(h => hops[h].Events.Count) >= 3)
                .Select(c => new ResidualSignal
                {
                    FrequencyMHz = Math.Round(c.CenterMHz, 4),
                    Hits = c.Members.Count,
                    MaxPowerDb = Math.Round(c.Members.Max(h => hops[h].MaxPowerDb), 1),
                    BandwidthKHz = Math.Round(Median(c.Members.Select(h => hops[h].SpreadKHz).ToList()), 1),
                    LastSeenUtc = c.Members.Max(h => hops[h].End),
                    OnHopperChannel = c.Members.Any(h => hops[h].Class == HopEventClass.Suspect)
                })
                .ToList();

            // Most recent first: trigger a device and it rises to the top
            return result
                .OrderByDescending(r => r.LastSeenUtc)
                .ThenByDescending(r => r.Hits)
                .Take(MaxResiduals)
                .ToList();
        }

        private static double Percentile(List<double> sorted, double q)
        {
            if (sorted.Count == 0)
                return 0.0;
            double pos = q * (sorted.Count - 1);
            int lo = (int)Math.Floor(pos);
            int hi = Math.Min(sorted.Count - 1, lo + 1);
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
        }

        private static double Median(List<double> values)
        {
            if (values.Count == 0)
                return 0.0;
            values.Sort();
            int n = values.Count;
            return n % 2 == 1 ? values[n / 2] : 0.5 * (values[n / 2 - 1] + values[n / 2]);
        }
    }
}
