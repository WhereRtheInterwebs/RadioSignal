using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Keeps counting a learned frequency hopper after the sweep stops (e.g. while tuned to one channel for decoding).
    ///
    /// The sweep's <see cref="HopAnalyzer"/> learns the channel grid, the hop order and the hop period. This tracker turns that
    /// into a clock: hop n starts at <c>anchor + a + b·n</c> on channel <c>order[(p0 + n) mod N]</c>. While tuned, each live
    /// I/Q frame is scanned with short FFTs on the hopper channels inside the receive window; every hop seen starting there
    /// corrects the clock. (a, b) are fitted by a small Bayesian line fit (prior: the sweep's anchor and period), so the
    /// timing uncertainty is known: it grows while no hop is seen ("coasting") and shrinks with each one ("tracking").
    /// </summary>
    public sealed class HopTracker
    {
        // Short FFTs over the live stream: 256 points every ~0.5 ms
        private const int FftSize = 256;
        private const double SlotMs = 0.5;
        // A channel is "on" this far above the frame's noise floor
        private const double OnThresholdDb = 12.0;
        // ...and within this range of the frame's strongest signal (ADC overload products sit ~15–30 dB below it)
        private const double SplatterRangeDb = 14.0;
        // A hop start needs this many active slots within the window after it (lone 0.5 ms blips are noise)
        private const int MinBurstSlots = 3;
        private const double BurstWindowMs = 20.0;
        // A hop start counts only once this much quiet was received on its channel since the last gap or retune
        private const double StartAfterGapMs = 2.0;
        // Smallest accepted clock correction window (the sweep's and the live stream's timestamps differ by ~10–20 ms)
        private const double MinGateMs = 30.0;
        // Live sample clock: frame times from the sample count, offset = the smallest (read time − sample time) recently
        private const double SampleClockWindowMs = 2_000.0;
        // Dropped samples: a read later than this (or than ~one USB transfer of the HackRF) behind the sample clock
        private const double ClockDropMs = 8.0;
        private const int UsbTransferSamples = 131_072;
        // Frames can be this far apart (dropped samples) and still count as one continuous reception, at most
        private const double MaxCoverageGapMs = 100.0;
        // Hop starts agreeing on the same offset that count as a receiver clock step
        private const int ClockStepAgreeing = 4;
        // Tracking (rather than coasting) while the timing uncertainty stays below this, even between syncs
        private const double TrackingSigmaMs = 10.0;
        // Live pattern learning: hops remembered, longest cycle searched, schedule length once the cycle is known
        private const int NoChannel = int.MinValue;
        private const int MaxSeenHops = 600;
        private const int MaxCycle = 200;
        private const int LiveScheduleHops = 60;
        // Clock fit: the sweep anchor's timing error, the sweep period's error per hop, one live measurement's error
        private const double SweepAnchorSigmaMs = 20.0;
        private const double SweepPeriodSigmaMs = 2.0;
        private const double LiveSigmaMs = 3.0;
        private const int MaxObservations = 60;
        // Live hop starts after which the prior anchor no longer constrains the clock fit
        private const int LiveAnchorObservations = 6;
        // Tracking = a live hop corrected the clock within this many hops
        private const int TrackingHops = 12;
        private const int RecentChecks = 12;
        private const double ScheduleHorizonMs = 2500.0;
        private const int ScheduleHops = 8;
        private const int MaxScheduleHops = 400;
        // Hop renumbering: votes remembered, and how many must agree on a shift
        private const int AlignVoteWindow = 8;
        private const int AlignMinVotes = 3;

        private readonly object _gate = new();
        private readonly List<Model> _models = new();
        private HopAnalysis? _lastSweep;
        private Complex[]? _fftBuf;
        private double[]? _window;

        private sealed class Model
        {
            public required HopperInfo Source;
            public required int[] Order;          // grid indices in hop order
            public required Dictionary<int, int> PositionOf;
            public required int P0;               // order position of hop n = 0
            public required DateTime AnchorUtc;   // hop n = 0 starts at AnchorUtc + A
            public double PriorPeriodMs;
            public double PriorPeriodSigmaMs;
            public double PriorAnchorMs;
            public double PriorAnchorSigmaMs;
            public double DwellMs;
            // Fitted clock: hop n starts at AnchorUtc + A + B·n (ms); Cov is the 2×2 posterior covariance
            public double A, B;
            public double CovAA, CovAB, CovBB;
            public readonly List<(double N, double T)> Obs = new();
            public long LastSyncN = long.MinValue;
            public DateTime? LastSyncUtc;
            public int Syncs;
            public readonly Dictionary<int, DateTime> LiveSeen = new();
            // Every channel this hopper is known to use: each sweep only lists the channels it saw in its analysis window
            // (30 s), which for a long cycle is not all of them, so the channels of earlier sweeps and of the order are kept
            public readonly HashSet<int> KnownGrids = new();
            // Recent votes for how many hops the order is shifted from the clock's hop numbers (see AlignHopNumbers)
            public readonly List<int> AlignVotes = new();
            public readonly Queue<bool> Checks = new();
            public readonly Queue<double> Residuals = new();
            // Live activity: last on-air time per channel, the span of continuous reception, hops being checked
            public readonly Dictionary<int, double> LastActiveAbs = new();
            public readonly Dictionary<int, List<double>> RecentActive = new();
            public readonly List<(double T, int Grid)> Candidates = new();
            public double CoveredUntilAbs, CoverageStartAbs, LastGapEndAbs;
            public readonly Dictionary<long, (double CoveredMs, bool Active, double WindowMs)> HopChecks = new();
            // Live-learned pattern: per hop, the channel active in the receive window (NoChannel = none), and its cycle
            public readonly Dictionary<long, (double CoveredMs, Dictionary<int, int> Counts)> HopActivity = new();
            public readonly Dictionary<long, int> Seen = new();
            public int? LiveCycle;
            public double ViewCenterMHz, ViewHalfMHz;
            // Re-acquisition: recent hop starts the clock could not explain (hop number, residual, time)
            public readonly List<(long N, double Residual, double T)> PendingShifts = new();
            public int Rejects;

            public int ChannelAt(long n) => Order[(int)(((P0 + n) % Order.Length + Order.Length) % Order.Length)];
            public double StartMs(double n) => A + B * n;

            public double SigmaMs(double n)
            {
                double v = CovAA + 2 * n * CovAB + n * n * CovBB;
                return Math.Sqrt(Math.Max(0, v));
            }

            /// <summary>Beyond this timing uncertainty the hop windows overlap too much to say which channel is on.</summary>
            public double LostSigmaMs => Math.Min(0.25 * B, Math.Max(0.5 * DwellMs, 10.0));
        }

        /// <summary>Diagnostics: when set (env HOPTRACK_DUMP), per-frame channel activity is appended to this CSV.</summary>
        public static string? DumpPath { get; set; } = Environment.GetEnvironmentVariable("HOPTRACK_DUMP");

        /// <summary>What the last live frame showed (for diagnostics).</summary>
        public string LastFrameSummary { get; private set; } = "";

        /// <summary>A learned hopper the tracker can follow.</summary>
        public bool HasModel
        {
            get { lock (_gate) return _models.Count > 0; }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _models.Clear();
                _lastSweep = null;
            }
        }

        /// <summary>
        /// Takes over the hoppers the sweep has locked onto (fixed order, known period). Called with every sweep analysis;
        /// while sweeping the sweep's own timing is authoritative, so the models are re-anchored each time.
        /// </summary>
        public void LearnFromSweep(HopAnalysis analysis)
        {
            if (!analysis.HopDetection)
                return;
            lock (_gate)
            {
                if (ReferenceEquals(analysis, _lastSweep))
                    return;
                _lastSweep = analysis;
                foreach (var h in analysis.Hoppers)
                {
                    if (h.Lock != HopLockState.Locked || h.HopPeriodMs is not double period || period <= 0 || h.HopOrder.Count < 3)
                        continue;
                    var anchor = h.Schedule.FirstOrDefault(e => e.Observed && e.GridIndex != null);
                    if (anchor == null)
                        continue;
                    var order = h.HopOrder.ToArray();
                    var pos = new Dictionary<int, int>();
                    for (int i = 0; i < order.Length; i++)
                        pos.TryAdd(order[i], i);
                    if (!pos.TryGetValue(anchor.GridIndex!.Value, out int p0))
                        continue;

                    var model = new Model
                    {
                        Source = h,
                        Order = order,
                        PositionOf = pos,
                        P0 = p0,
                        AnchorUtc = analysis.LatestPassUtc.AddMilliseconds(anchor.StartMs),
                        PriorPeriodMs = period,
                        PriorPeriodSigmaMs = Math.Min(SweepPeriodSigmaMs, 0.01 * period),
                        PriorAnchorSigmaMs = Math.Min(SweepAnchorSigmaMs, Math.Max(analysis.PassIntervalMs, 0.25 * period)),
                        DwellMs = Math.Clamp(h.DwellMs ?? 0.5 * period, 1.0, period)
                    };
                    // The same hopper learned earlier (same spacing, channels on the same grid even if its origin moved as more
                    // channels were seen) is replaced; keep what the live stream saw of its channels
                    foreach (var c in h.Channels)
                        model.KnownGrids.Add(c.GridIndex);
                    model.KnownGrids.UnionWith(order);
                    foreach (var old in _models.Where(m => SameGrid(m.Source, h)).ToList())
                    {
                        int shift = (int)Math.Round((old.Source.OriginMHz - h.OriginMHz) / (h.SpacingKHz / 1000.0));
                        foreach (var kv in old.LiveSeen)
                            model.LiveSeen[kv.Key + shift] = kv.Value;
                        foreach (int g in old.KnownGrids)
                            model.KnownGrids.Add(g + shift);
                        _models.Remove(old);
                    }
                    Fit(model);
                    _models.Add(model);
                    DumpLine($"L,{(model.AnchorUtc - DateTime.UnixEpoch).TotalMilliseconds:F1},{period:F2},{p0},{order.Length}");
                }
                // Hoppers the sweep no longer reports stay tracked: the live stream may still be following them
            }
        }

        private long _samplesTotal;
        private double _lastReadAbs, _streamCenterMHz, _streamRateMHz;
        private readonly Queue<(double ReadAbs, double Offset)> _clockOffsets = new();
        // (read time, read time − sample time) over the last few seconds, for the loss estimate
        private readonly Queue<(double ReadAbs, double Offset)> _lossHistory = new();
        private const double LossWindowMs = 5_000.0;

        /// <summary>
        /// Share of the live stream lost to dropped samples over the last few seconds (0–1), or null before there is enough
        /// stream to tell: how much faster the wall clock ran than the samples received. (A one-off stall doesn't count: the
        /// reads after it catch up.)
        /// </summary>
        public double? SampleLossFraction
        {
            get
            {
                lock (_gate)
                {
                    if (_lossHistory.Count < 4)
                        return null;
                    var (r0, o0) = _lossHistory.Peek();
                    var (r1, o1) = _lossHistory.Last();
                    if (r1 - r0 < 1_000.0)
                        return null;
                    return Math.Clamp((o1 - o0) / (r1 - r0), 0.0, 1.0);
                }
            }
        }

        /// <summary>
        /// The time of a frame's last sample. A read returns some (varying) time after its samples arrived, so stamping
        /// frames with the read time jitters by several ms. The stream is continuous, so the sample count is the better clock:
        /// time = offset + samples / rate, with the offset the smallest (read time − sample time) seen recently. Restarts after
        /// a retune, a gap, or dropped samples.
        /// </summary>
        private DateTime SampleClock(DateTime readUtc, int samples, double centerMHz, double sampleRateMHz)
        {
            double readAbs = (readUtc - DateTime.UnixEpoch).TotalMilliseconds;
            double frameMs = samples / (sampleRateMHz * 1e3);
            bool restart = _samplesTotal == 0 || centerMHz != _streamCenterMHz || sampleRateMHz != _streamRateMHz
                || readAbs < _lastReadAbs || readAbs - _lastReadAbs > 4 * frameMs + 200.0;
            if (restart)
            {
                _samplesTotal = 0;
                _clockOffsets.Clear();
                _lossHistory.Clear();
                _streamCenterMHz = centerMHz;
                _streamRateMHz = sampleRateMHz;
            }
            _samplesTotal += samples;
            _lastReadAbs = readAbs;
            double sampleMs = _samplesTotal / (sampleRateMHz * 1e3);
            double offset = readAbs - sampleMs;
            // Samples dropped (USB overflow, or the reader is slower than the stream, as at 20 MSPS): the sample count fell
            // behind the air for good. A read can only be late by about one USB transfer; anything later means samples were
            // lost before this frame, so re-base on it at once. (A read delayed by a stall instead only mistimes this frame:
            // the next on-time read brings the minimum back.) The lost time shows up as a gap before this frame.
            double reference = _clockOffsets.Count > 0 ? _clockOffsets.Min(o => o.Offset) : offset;
            double lateMs = Math.Max(ClockDropMs, 1.25 * UsbTransferSamples / (sampleRateMHz * 1e3));
            if (offset - reference > lateMs)
                _clockOffsets.Clear();
            _lossHistory.Enqueue((readAbs, offset));
            while (_lossHistory.Count > 2 && _lossHistory.Peek().ReadAbs < readAbs - LossWindowMs)
                _lossHistory.Dequeue();
            _clockOffsets.Enqueue((readAbs, offset));
            while (_clockOffsets.Count > 1 && _clockOffsets.Peek().ReadAbs < readAbs - SampleClockWindowMs)
                _clockOffsets.Dequeue();
            double best = _clockOffsets.Min(o => o.Offset);
            return DateTime.UnixEpoch.AddMilliseconds(best + sampleMs);
        }

        private static bool SameGrid(HopperInfo a, HopperInfo b)
        {
            if (Math.Abs(a.SpacingKHz - b.SpacingKHz) > 0.02 * b.SpacingKHz)
                return false;
            double slots = (a.OriginMHz - b.OriginMHz) / (b.SpacingKHz / 1000.0);
            bool aligned = Math.Abs(slots - Math.Round(slots)) < 0.25;
            bool overlap = a.FirstChannelMHz <= b.LastChannelMHz + 1.0 && b.FirstChannelMHz <= a.LastChannelMHz + 1.0;
            return aligned && overlap;
        }

        /// <summary>
        /// Scans one live frame (interleaved signed 8-bit I/Q, the last sample received at <paramref name="endUtc"/>) for the
        /// tracked hoppers' channels and corrects their clocks. <paramref name="sampleEndUtc"/>, when the caller knows it, is
        /// the exact air time of the frame's last sample (used instead of the sample clock estimated from read times; the
        /// stream may then retune between frames). Returns the time used for the frame's last sample (null = not scanned).
        /// </summary>
        public DateTime? ObserveLive(ReadOnlySpan<byte> iq, double centerMHz, double sampleRateMHz, DateTime endUtc, DateTime? sampleEndUtc = null,
            long skippedSamplesBefore = 0)
        {
            lock (_gate)
            {
                if (_models.Count == 0 || sampleRateMHz <= 0)
                    return null;
                int samples = iq.Length / 2;
                double fs = sampleRateMHz * 1e6;
                // The sample clock still runs with exact times: it measures the share of samples lost. Samples the caller
                // skipped on purpose (while retuning) are not lost, and a retune is no new stream.
                var clocked = SampleClock(endUtc, (int)Math.Min(int.MaxValue, samples + Math.Max(0, skippedSamplesBefore)),
                    sampleEndUtc != null && _samplesTotal > 0 ? _streamCenterMHz : centerMHz, sampleRateMHz);
                endUtc = sampleEndUtc ?? clocked;
                int step = Math.Max(FftSize, (int)Math.Round(fs * SlotMs / 1000.0));
                int slots = (samples - FftSize) / step + 1;
                if (slots < 4)
                    return endUtc;
                double frameMs = samples / fs * 1000.0;
                double binHz = fs / FftSize;

                // Power spectrum of each slot (dB), bins shifted so bin FftSize/2 is the centre frequency
                var power = new float[slots, FftSize];
                _fftBuf ??= new Complex[FftSize];
                _window ??= Enumerable.Range(0, FftSize).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1))).ToArray();
                for (int s = 0; s < slots; s++)
                {
                    int o = s * step;
                    for (int i = 0; i < FftSize; i++)
                    {
                        int b = 2 * (o + i);
                        _fftBuf[i] = new Complex((sbyte)iq[b] * _window[i], (sbyte)iq[b + 1] * _window[i]);
                    }
                    Fft(_fftBuf);
                    for (int k = 0; k < FftSize; k++)
                    {
                        var c = _fftBuf[(k + FftSize / 2) % FftSize];
                        power[s, k] = (float)(10.0 * Math.Log10(c.Real * c.Real + c.Imaginary * c.Imaginary + 1e-9));
                    }
                }

                // Noise floor: median of a sample of all bins (most of the window is quiet)
                var sample = new List<float>(slots * 16);
                for (int s = 0; s < slots; s += Math.Max(1, slots / 32))
                    for (int k = 0; k < FftSize; k += 8)
                        sample.Add(power[s, k]);
                sample.Sort();
                // On = clearly above the noise, and not far below the frame's strongest signal: a strong nearby transmitter
                // overloads the HackRF's 8-bit ADC and splatters weaker copies across the whole window
                float peak = float.MinValue;
                for (int s = 0; s < slots; s++)
                    for (int k = 0; k < FftSize; k++)
                        if (Math.Abs(k - FftSize / 2) > 1 && power[s, k] > peak) peak = power[s, k];
                double threshold = Math.Max(sample[sample.Count / 2] + OnThresholdDb, peak - SplatterRangeDb);

                // Slot s covers samples [s·step, s·step + FftSize): its time relative to AnchorUtc of each model
                double SlotTimeFromEndMs(int s) => -(samples - (s * step + FftSize / 2)) / fs * 1000.0;

                foreach (var m in _models)
                    ObserveModel(m, power, slots, centerMHz, binHz, threshold, endUtc, frameMs, SlotTimeFromEndMs, step / fs * 1000.0);
                return endUtc;
            }
        }

        /// <summary>The model followed when focusing on one hopper: the one the live stream confirms most.</summary>
        private Model? Primary() => _models.Count == 0 ? null : _models.MaxBy(m => m.Syncs);

        /// <summary>
        /// The tracked hopper to focus on (the best-confirmed one): every channel it is known to use, its grid spacing,
        /// occupied width, hop period and time on air. Null without a model.
        /// </summary>
        public HopFocus? Focus
        {
            get
            {
                lock (_gate)
                {
                    var m = Primary();
                    if (m == null || m.KnownGrids.Count == 0)
                        return null;
                    return new HopFocus(
                        m.KnownGrids.OrderBy(g => g).Select(m.Source.GridFrequencyMHz).ToArray(),
                        m.Source.SpacingKHz / 1000.0,
                        m.Source.ChannelBandwidthKHz,
                        m.B,
                        m.DwellMs);
                }
            }
        }

        /// <summary>
        /// The focused hopper's hops overlapping [<paramref name="fromUtc"/>, <paramref name="toUtc"/>): start, channel (null
        /// when not predictable) and the timing uncertainty. Empty while the lock is lost (timing uncertainty beyond a hop).
        /// </summary>
        public IReadOnlyList<PredictedHop> PredictHops(DateTime fromUtc, DateTime toUtc, int maxHops = 400)
        {
            lock (_gate)
            {
                var result = new List<PredictedHop>();
                var m = Primary();
                if (m == null || m.B <= 0 || toUtc <= fromUtc)
                    return result;
                double t0 = (fromUtc - m.AnchorUtc).TotalMilliseconds;
                double t1 = (toUtc - m.AnchorUtc).TotalMilliseconds;
                // From the hop on the air at fromUtc
                for (long n = (long)Math.Floor((t0 - m.A) / m.B); m.StartMs(n) < t1 && result.Count < maxHops; n++)
                {
                    double sigma = m.SigmaMs(n);
                    if (sigma > m.LostSigmaMs)
                        break;
                    int? grid = GridAt(m, n);
                    result.Add(new PredictedHop(n, m.AnchorUtc.AddTicks((long)Math.Round(m.StartMs(n) * TimeSpan.TicksPerMillisecond)),
                        m.B, m.DwellMs, grid is int g ? m.Source.GridFrequencyMHz(g) : null, sigma));
                }
                return result;
            }
        }

        private void ObserveModel(Model m, float[,] power, int slots, double centerMHz, double binHz, double threshold,
            DateTime endUtc, double frameMs, Func<int, double> slotFromEndMs, double slotMs)
        {
            var h = m.Source;
            double endMs = (endUtc - m.AnchorUtc).TotalMilliseconds;
            double halfBwHz = Math.Max(h.ChannelBandwidthKHz * 1000.0 / 2.0, binHz);
            double usableHz = binHz * FftSize * 0.42;
            var on = new Dictionary<int, bool[]>();

            foreach (int grid in m.KnownGrids)
            {
                double offHz = (h.GridFrequencyMHz(grid) - centerMHz) * 1e6;
                if (Math.Abs(offHz) > usableHz)
                    continue;
                int k0 = (int)Math.Floor((offHz - halfBwHz) / binHz) + FftSize / 2;
                int k1 = (int)Math.Ceiling((offHz + halfBwHz) / binHz) + FftSize / 2;
                // Skip the HackRF's DC spike
                if (k0 <= FftSize / 2 + 1 && k1 >= FftSize / 2 - 1)
                {
                    if (k1 - k0 < 4) continue;
                }
                k0 = Math.Clamp(k0, 0, FftSize - 1);
                k1 = Math.Clamp(k1, 0, FftSize - 1);
                var flags = new bool[slots];
                for (int s = 0; s < slots; s++)
                {
                    float best = float.MinValue;
                    for (int k = k0; k <= k1; k++)
                    {
                        if (Math.Abs(k - FftSize / 2) <= 1) continue;
                        if (power[s, k] > best) best = power[s, k];
                    }
                    flags[s] = best > threshold;
                }
                on[grid] = flags;
            }
            if (on.Count == 0)
                return;

            // 1. Channels seen on air (for the Seen column)
            foreach (var (grid, flags) in on)
                if (flags.Any(f => f))
                    m.LiveSeen[grid] = endUtc;
            if (DumpPath != null)
            {
                double endAbsD = (endUtc - DateTime.UnixEpoch).TotalMilliseconds;
                var sb = new System.Text.StringBuilder();
                double nD = (endUtc - m.AnchorUtc).TotalMilliseconds;
                sb.Append(System.FormattableString.Invariant($"F,{endAbsD:F1},{frameMs:F1},{m.ChannelAt((long)Math.Floor((nD - m.A) / m.B))},{(nD - m.A) / m.B:F3}\n"));
                foreach (var (grid, flags) in on)
                    for (int s = 0; s < slots; s++)
                        if (flags[s])
                            sb.Append(System.FormattableString.Invariant($"A,{endAbsD + slotFromEndMs(s):F1},{grid}\n"));
                try { System.IO.File.AppendAllText(DumpPath, sb.ToString()); } catch { }
            }
            {
                double nNow = (endMs - m.A) / m.B;
                long nc = (long)Math.Floor(nNow);
                var onNow = on.Where(kv => kv.Value.Count(f => f) > 0).Select(kv => $"{kv.Key}:{kv.Value.Count(f => f)}");
                LastFrameSummary = $"slots={slots} thr={threshold:F1} inView={on.Count} pred={m.ChannelAt(nc)}@{(nNow - nc) * m.B:F0}ms σ={m.SigmaMs(nNow):F1} on=[{string.Join(",", onNow)}] syncs={m.Syncs} rejects={m.Rejects} checks={m.Checks.Count(c => c)}/{m.Checks.Count} pending={m.PendingShifts.Count}";
            }

            // Times on the absolute clock (ms since the Unix epoch), so they survive a re-anchor
            double endAbs = (endUtc - DateTime.UnixEpoch).TotalMilliseconds;
            double frameStartAbs = endAbs - frameMs;
            double anchorAbs = (m.AnchorUtc - DateTime.UnixEpoch).TotalMilliseconds;
            int len = m.Order.Length;
            double quietMs = Math.Min(0.5 * len * m.B, Math.Max(0.3 * m.B, 5.0));
            double needObservedMs = Math.Min(quietMs, 100.0);
            double persistMs = Math.Min(0.4 * m.DwellMs, 150.0);
            // Continuous coverage: this frame follows the previous one. Small gaps (samples dropped because the reader can't
            // keep up, e.g. at 20 MSPS) can't hide a whole quiet stretch, so they don't break it; a hop start that may have
            // fallen into the gap just before this frame is not trusted (below).
            double gapMs = frameStartAbs - m.CoveredUntilAbs;
            double maxGapMs = Math.Max(10.0, Math.Min(0.25 * quietMs, MaxCoverageGapMs));
            if (gapMs > maxGapMs || frameStartAbs < m.CoverageStartAbs)
                m.CoverageStartAbs = frameStartAbs;
            bool gapBefore = gapMs > 2.0;
            if (gapBefore || m.ViewCenterMHz != centerMHz)
                m.LastGapEndAbs = frameStartAbs; // a gap, or a retune: what this channel did just before is unknown
            m.CoveredUntilAbs = Math.Max(m.CoveredUntilAbs, endAbs);

            // 2. Hop starts: the first activity on a channel after it has been quiet. Many hoppers do not hold a carrier for
            //    the whole dwell but send packets inside it, so a hop is "activity after a long silence", not one long run.
            //    Only counted when the silence before it was actually observed (continuous frames), and only once it is known
            //    to persist like a hop (still active a good part of a dwell later): other devices' short packets on the same
            //    channels must not move the clock. That needs data after the start, so candidates wait for later frames.
            foreach (var (grid, flags) in on)
            {
                m.LastActiveAbs.TryGetValue(grid, out double lastActive);
                if (!m.RecentActive.TryGetValue(grid, out var recent))
                    m.RecentActive[grid] = recent = new List<double>();
                for (int s = 0; s < slots; s++)
                {
                    if (!flags[s])
                        continue;
                    double tAbs = endAbs + slotFromEndMs(s) - slotMs / 2;
                    recent.Add(tAbs);
                    bool afterSilence = lastActive == 0 || tAbs - lastActive > quietMs;
                    bool silenceSeen = tAbs - m.CoverageStartAbs >= needObservedMs;
                    // Active soon after a gap (or a retune): it may have started unseen, inside the gap. Taking the first
                    // slot seen as the start would pull the clock late (and, following the hopper, later each retune)
                    bool startSeen = tAbs - m.LastGapEndAbs >= StartAfterGapMs;
                    if (afterSilence && silenceSeen && startSeen)
                        m.Candidates.Add((tAbs, grid));
                    lastActive = tAbs;
                }
                if (lastActive != 0)
                    m.LastActiveAbs[grid] = lastActive;
                recent.RemoveAll(t => t < endAbs - 2000.0);
            }

            // Decide the candidates whose follow-up has been received
            var starts = new List<double>();
            for (int i = m.Candidates.Count - 1; i >= 0; i--)
            {
                var (t0, grid) = m.Candidates[i];
                if (t0 + persistMs + BurstWindowMs > endAbs)
                    continue;
                m.Candidates.RemoveAt(i);
                if (endAbs - t0 > 2000.0 || !m.RecentActive.TryGetValue(grid, out var recent))
                    continue;
                int early = recent.Count(t => t >= t0 && t <= t0 + BurstWindowMs);
                bool persists = recent.Any(t => t >= t0 + 0.8 * persistMs && t <= t0 + persistMs + BurstWindowMs);
                if (early >= MinBurstSlots && persists)
                    starts.Add(t0);
            }
            // In time order, so the earliest copy of each hop is the one that syncs
            starts.Sort();
            foreach (double tAbs in starts)
                Sync(m, tAbs - (m.AnchorUtc - DateTime.UnixEpoch).TotalMilliseconds, endUtc);

            // 3. What the receive window shows at each hop: the most active channel early in the hop (or none). Accumulated
            //    across frames and recorded once the window has passed and was mostly received. This is what the watch needs
            //    (the hopper, its mirror image or an alias landing near the tuned channel), and it reveals the real cycle.
            anchorAbs = (m.AnchorUtc - DateTime.UnixEpoch).TotalMilliseconds;
            double sigma = m.SigmaMs((endAbs - anchorAbs - m.A) / m.B);
            m.ViewCenterMHz = centerMHz;
            m.ViewHalfMHz = usableHz / 1e6;
            if (sigma < 0.1 * m.B)
            {
                double fStart = frameStartAbs - anchorAbs, fEnd = endAbs - anchorAbs;
                double w0Off = Math.Max(2.0 * sigma, 0.01 * m.B), w1Off = Math.Max(w0Off + 5.0, Math.Min(0.6 * m.DwellMs, 0.15 * m.B + w0Off));
                long n0 = (long)Math.Floor((fStart - w1Off - m.A) / m.B);
                for (long n = n0; m.StartMs(n) + w0Off < fEnd; n++)
                {
                    double o0 = Math.Max(m.StartMs(n) + w0Off, fStart), o1 = Math.Min(m.StartMs(n) + w1Off, fEnd);
                    if (o1 <= o0)
                        continue;
                    if (!m.HopActivity.TryGetValue(n, out var acc))
                        m.HopActivity[n] = acc = (0.0, new Dictionary<int, int>());
                    foreach (var (grid, flags) in on)
                    {
                        int c = 0;
                        for (int s = 0; s < slots; s++)
                        {
                            double t = fEnd + slotFromEndMs(s);
                            if (t >= o0 && t <= o1 && flags[s]) c++;
                        }
                        if (c > 0)
                            acc.Counts[grid] = acc.Counts.GetValueOrDefault(grid) + c;
                    }
                    m.HopActivity[n] = (acc.CoveredMs + (o1 - o0), acc.Counts);
                }
                foreach (long n in m.HopActivity.Keys.Where(k => m.StartMs(k) + w1Off <= fEnd).ToList())
                {
                    var acc = m.HopActivity[n];
                    m.HopActivity.Remove(n);
                    // Mostly received (dropped samples leave holes)
                    if (acc.CoveredMs < 0.6 * (w1Off - w0Off))
                        continue;
                    double windowSlots = acc.CoveredMs / slotMs;
                    var best = acc.Counts.Count > 0 ? acc.Counts.MaxBy(kv => kv.Value) : default;
                    int seen = acc.Counts.Count > 0 && best.Value >= Math.Max(MinBurstSlots, 0.15 * windowSlots) ? best.Key : NoChannel;
                    // Judge the prediction made before this hop was seen (the lock state)
                    var predicted = PredictedGrid(m, n);
                    if (predicted.Known && (predicted.Grid != NoChannel || seen != NoChannel))
                    {
                        m.Checks.Enqueue(predicted.Grid == seen);
                        while (m.Checks.Count > RecentChecks)
                            m.Checks.Dequeue();
                    }
                    m.Seen[n] = seen;
                    if (m.Seen.Count > MaxSeenHops)
                        m.Seen.Remove(m.Seen.Keys.Min());
                    if (seen != NoChannel && AlignHopNumbers(m, n, seen))
                        break; // renumbered: the hops still being collected belong to the old numbering
                    var cycle = FindCycle(m);
                    if (cycle != m.LiveCycle)
                        m.Checks.Clear(); // judged against the sweep's order rule until now: start judging the learned pattern afresh
                    m.LiveCycle = cycle;
                }
            }
            LastFrameSummary += $" cycle={m.LiveCycle?.ToString() ?? "-"} seenHops={m.Seen.Count}";
            LastFrameSummary += $" cov={endAbs - m.CoverageStartAbs:F0}ms models={_models.Count} res=[{string.Join(",", m.Residuals)}]";
        }

        /// <summary>
        /// A burst seen starting at <paramref name="tMs"/> (relative to the anchor) after its channel was quiet. Only its timing
        /// is used: a strong hopper also shows up on neighbouring channels, as the receiver's mirror image and as aliases of
        /// hops outside the window, so the channel it appears on is not reliable, but every copy starts when the hop starts.
        /// The channel order (from the sweep) is checked separately against the predicted channels in view.
        /// </summary>
        private void Sync(Model m, double tMs, DateTime nowUtc)
        {
            double n = Math.Round((tMs - m.A) / m.B);
            // Later starts within a hop already synced (a neighbour's splatter ramping up, a second packet) add nothing
            if ((long)n == m.LastSyncN)
                return;
            double residual = tMs - m.StartMs(n);
            double sigma = m.SigmaMs(n);
            m.Residuals.Enqueue(Math.Round(residual));
            while (m.Residuals.Count > 10) m.Residuals.Dequeue();
            double gate = Math.Min(0.3 * m.B, Math.Max(MinGateMs, 4.0 * sigma));

            if (Math.Abs(residual) <= gate)
            {
                m.Obs.Add((n, tMs));
                while (m.Obs.Count > MaxObservations)
                    m.Obs.RemoveAt(0);
                m.LastSyncN = (long)n;
                m.LastSyncUtc = nowUtc;
                m.Syncs++;
                m.Rejects = 0;
                m.PendingShifts.Clear();
                Fit(m);
                DumpLine($"S,{tMs:F1},{n},{residual:F1},{m.A:F2},{m.B:F3},sync,{m.Obs.Count}");
                return;
            }

            // Not where the clock expected it. Only once the lock is lost: if three hops agree on the same clock shift,
            // the hopper re-phased (power cycle, or the sweep anchor was off): re-anchor on the latest.
            m.Rejects++;
            m.PendingShifts.RemoveAll(p => p.N == (long)n);
            m.PendingShifts.Add(((long)n, residual, tMs));
            while (m.PendingShifts.Count > 6)
                m.PendingShifts.RemoveAt(0);
            bool lost = sigma > m.LostSigmaMs || (m.Checks.Count >= 4 && m.Checks.Count(c => c) * 2 < m.Checks.Count);
            var agreeing = m.PendingShifts.Where(p => Math.Abs(p.Residual - residual) < 10.0).ToList();

            // Still locked, but several hops in a row start by the same small offset: the receiver's clock stepped
            // (samples dropped, a clock adjustment). Shift the clock and keep the hop numbering and the learnt pattern.
            if (!lost && agreeing.Count >= ClockStepAgreeing && Math.Abs(residual) <= 0.3 * m.B)
            {
                double shift = agreeing.Average(p => p.Residual);
                m.PriorAnchorMs = m.A + shift;
                m.PriorAnchorSigmaMs = Math.Max(Math.Sqrt(Math.Max(m.CovAA, 0)), LiveSigmaMs);
                m.PriorPeriodMs = m.B;
                m.PriorPeriodSigmaMs = Math.Max(Math.Sqrt(Math.Max(m.CovBB, 0)), 0.05);
                m.Obs.Clear();
                foreach (var p in agreeing)
                    m.Obs.Add((p.N, p.T));
                m.LastSyncN = (long)n;
                m.LastSyncUtc = nowUtc;
                m.Syncs++;
                m.PendingShifts.Clear();
                m.Rejects = 0;
                Fit(m);
                DumpLine($"S,{tMs:F1},{n},{residual:F1},{m.A:F2},{m.B:F3},clockstep,{m.Obs.Count}");
                return;
            }

            if (lost && agreeing.Count >= 3)
            {
                double periodSigma = Math.Max(Math.Sqrt(Math.Max(m.CovBB, 0)), 0.2);
                int len = m.Order.Length;
                m.P0 = (int)(((m.P0 + (long)n) % len + len) % len);
                m.AnchorUtc = m.AnchorUtc.AddMilliseconds(tMs);
                m.PriorPeriodMs = m.B;
                m.PriorPeriodSigmaMs = periodSigma;
                m.PriorAnchorMs = 0;
                m.PriorAnchorSigmaMs = LiveSigmaMs;
                m.Obs.Clear();
                foreach (var p in agreeing)
                    m.Obs.Add((p.N - n, p.T - tMs));
                m.LastSyncN = 0;
                m.LastSyncUtc = nowUtc;
                m.Syncs++;
                m.Checks.Clear();
                m.HopChecks.Clear();
                m.HopActivity.Clear();
                m.Seen.Clear();
                m.LiveCycle = null;
                m.PendingShifts.Clear();
                m.Rejects = 0;
                Fit(m);
                DumpLine($"S,{tMs:F1},{n},{residual:F1},{m.A:F2},{m.B:F3},reanchor,{m.Obs.Count}");
            }
        }

        /// <summary>
        /// The sweep's anchor is only good to ~20 ms, so the clock can be right to the millisecond and still be a whole number
        /// of hops off: timing alone cannot tell, but the channels can. Each hop seen on a channel votes for how many hops
        /// the sweep's order is shifted from the clock's numbering; once several agree on the same nonzero shift, the hops are
        /// renumbered (the live-learned pattern, recorded under the old numbering, starts afresh). Returns true when it did.
        /// </summary>
        private static bool AlignHopNumbers(Model m, long n, int grid)
        {
            if (!m.PositionOf.TryGetValue(grid, out int pos))
                return false;
            int len = m.Order.Length;
            int cur = (int)(((m.P0 + n) % len + len) % len);
            int k = ((pos - cur) % len + len) % len;
            if (k > len / 2)
                k -= len;
            m.AlignVotes.Add(k);
            while (m.AlignVotes.Count > AlignVoteWindow)
                m.AlignVotes.RemoveAt(0);
            var best = m.AlignVotes.GroupBy(v => v).MaxBy(g => g.Count())!;
            int aligned = m.AlignVotes.Count(v => v == 0);
            if (best.Key == 0 || best.Count() < AlignMinVotes || best.Count() < 2 * aligned)
                return false;

            m.P0 = ((m.P0 + best.Key) % len + len) % len;
            m.AlignVotes.Clear();
            m.Seen.Clear();
            m.HopActivity.Clear();
            m.Checks.Clear();
            m.LiveCycle = null;
            DumpLine($"R,{n},{best.Key},{m.P0}");
            return true;
        }

        private static bool InView(Model m, int grid) =>
            m.ViewHalfMHz > 0 && Math.Abs(m.Source.GridFrequencyMHz(grid) - m.ViewCenterMHz) <= m.ViewHalfMHz;

        /// <summary>
        /// What the receive window should show at hop n: from the live-learned cycle (the same position one cycle earlier) when
        /// known, else the sweep's order if its channel is in view. Known = false when there is nothing to judge by.
        /// </summary>
        private static (bool Known, int Grid, bool Live) PredictedGrid(Model m, long n)
        {
            if (m.LiveCycle is int c)
            {
                // Majority of the same position in the last few cycles (one hop mis-recorded during a clock glitch must
                // not be copied forward), ties going to the most recent
                var votes = new List<(int Grid, long Age)>();
                for (long k = n - c; k >= n - 4L * c; k -= c)
                    if (m.Seen.TryGetValue(k, out int g)) votes.Add((g, n - k));
                if (votes.Count == 0)
                    for (long k = n + c; k <= n + 4L * c; k += c)
                        if (m.Seen.TryGetValue(k, out int g)) votes.Add((g, k - n));
                if (votes.Count > 0)
                {
                    var best = votes.GroupBy(v => v.Grid)
                        .OrderByDescending(gr => gr.Count())
                        .ThenBy(gr => gr.Min(v => v.Age))
                        .First();
                    return (true, best.Key, true);
                }
            }
            int sweep = m.ChannelAt(n);
            return InView(m, sweep) ? (true, sweep, false) : (false, NoChannel, false);
        }

        /// <summary>The channel the hopper (or what it puts into the receive window) is on at hop n, or null when unknown.</summary>
        private static int? GridAt(Model m, long n)
        {
            var p = PredictedGrid(m, n);
            if (p.Live)
            {
                if (p.Grid != NoChannel) return p.Grid;
                // Nothing in the window at this position: the sweep's order is only usable if it agrees (out of view)
                int sweep = m.ChannelAt(n);
                return InView(m, sweep) ? null : sweep;
            }
            return m.ChannelAt(n);
        }

        /// <summary>The repeat length of the channel pattern seen in the receive window (null until a full cycle was seen twice).</summary>
        private static int? FindCycle(Model m)
        {
            if (m.Seen.Count < 20 || (m.LiveCycle != null && m.Seen.Count % 10 != 0))
                return m.LiveCycle;
            long first = m.Seen.Keys.Min(), last = m.Seen.Keys.Max();
            int? best = null;
            double bestScore = double.MinValue;
            for (int c = 2; c <= Math.Min(MaxCycle, (last - first) * 2 / 3); c++)
            {
                int match = 0, mismatch = 0;
                foreach (var (n, g) in m.Seen)
                {
                    if (!m.Seen.TryGetValue(n + c, out int g2) || (g == NoChannel && g2 == NoChannel))
                        continue;
                    if (g == g2) match++; else mismatch++;
                }
                if (match < 4 || mismatch > 0.15 * (match + mismatch))
                    continue;
                double score = match - 3.0 * mismatch;
                if (score > bestScore + 0.5)
                {
                    bestScore = score;
                    best = c;
                }
            }
            return best ?? m.LiveCycle;
        }

        private static void DumpLine(FormattableString line)
        {
            if (DumpPath == null) return;
            try { System.IO.File.AppendAllText(DumpPath, FormattableString.Invariant(line) + "\n"); } catch { }
        }

        /// <summary>Line fit t = A + B·n with a Gaussian prior (A ≈ prior anchor ± its sigma, B ≈ period ± period sigma).</summary>
        private static void Fit(Model m)
        {
            // Once the live stream has timed enough hops, they alone place the clock: the prior anchor sits at hop 0, possibly
            // many hops back, where an error in the sweep's period has moved the hop numbering by a hop or two. Held tightly
            // there, it would tilt the fitted period and leave the newest hops consistently mistimed.
            double anchorSigma = m.Obs.Count >= LiveAnchorObservations ? Math.Max(m.PriorAnchorSigmaMs, 1000.0) : m.PriorAnchorSigmaMs;
            double paa = 1.0 / (anchorSigma * anchorSigma);
            double pbb = 1.0 / (m.PriorPeriodSigmaMs * m.PriorPeriodSigmaMs);
            double l00 = paa, l01 = 0, l11 = pbb;
            double r0 = m.PriorAnchorMs * paa, r1 = m.PriorPeriodMs * pbb;
            double w = 1.0 / (LiveSigmaMs * LiveSigmaMs);
            foreach (var (n, t) in m.Obs)
            {
                l00 += w; l01 += w * n; l11 += w * n * n;
                r0 += w * t; r1 += w * n * t;
            }
            double det = l00 * l11 - l01 * l01;
            if (det <= 0)
                return;
            m.CovAA = l11 / det;
            m.CovAB = -l01 / det;
            m.CovBB = l00 / det;
            m.A = m.CovAA * r0 + m.CovAB * r1;
            m.B = m.CovAB * r0 + m.CovBB * r1;
        }

        /// <summary>
        /// The tracked hoppers at <paramref name="nowUtc"/>, in the same shape as the sweep's analysis (timetable relative to
        /// <see cref="HopAnalysis.LatestPassUtc"/> = now), so the chart overlay and watch readout work unchanged.
        /// </summary>
        public HopAnalysis Snapshot(DateTime nowUtc)
        {
            lock (_gate)
            {
                var hoppers = new List<HopperInfo>();
                foreach (var m in _models)
                    hoppers.Add(SnapshotModel(m, nowUtc, hoppers.Count));
                return new HopAnalysis
                {
                    Hoppers = hoppers,
                    HopDetection = true,
                    LatestPassUtc = nowUtc,
                    WindowSeconds = _lastSweep?.WindowSeconds ?? HopAnalyzer.DefaultWindowSeconds,
                    PassIntervalMs = _lastSweep?.PassIntervalMs ?? 0
                };
            }
        }

        /// <summary>Is the hopper near <paramref name="frequencyMHz"/> (within <paramref name="channels"/> channels) at a moment?</summary>
        public (bool Near, double SigmaMs)? NearAt(DateTime utc, double frequencyMHz, int channels)
        {
            lock (_gate)
            {
                foreach (var m in _models)
                {
                    double t = (utc - m.AnchorUtc).TotalMilliseconds;
                    long n = (long)Math.Floor((t - m.A) / m.B);
                    double sigma = m.SigmaMs(n);
                    if (sigma > m.LostSigmaMs)
                        continue;
                    bool onAir = t - m.StartMs(n) < m.DwellMs;
                    if (GridAt(m, n) is not int grid)
                        return (false, sigma);
                    double f = m.Source.GridFrequencyMHz(grid);
                    bool near = onAir && Math.Abs(f - frequencyMHz) <= (channels + 0.5) * m.Source.SpacingKHz / 1000.0;
                    return (near, sigma);
                }
                return null;
            }
        }

        private HopperInfo SnapshotModel(Model m, DateTime nowUtc, int index)
        {
            var h = m.Source;
            double nowMs = (nowUtc - m.AnchorUtc).TotalMilliseconds;
            long nCur = (long)Math.Floor((nowMs - m.A) / m.B);
            double sigma = m.SigmaMs(nCur);

            int checks = m.Checks.Count, hits = m.Checks.Count(c => c);
            HopLockState state;
            bool channelsWrong = checks >= 4 && hits * 2 < checks;
            if (sigma > m.LostSigmaMs)
                state = HopLockState.Lost;
            else if (channelsWrong && m.LiveCycle == null)
                // The timing holds but the sweep's order rule does not match the window: still learning the real pattern
                state = HopLockState.Learning;
            else if (channelsWrong)
                state = HopLockState.Lost;
            else if (m.LastSyncN != long.MinValue && (nCur - m.LastSyncN <= TrackingHops || sigma <= Math.Min(TrackingSigmaMs, 0.5 * m.LostSigmaMs)))
                // Recently synced, or synced before and the clock is still that sure (the hopper is often outside the
                // receive window for a dozen hops or more)
                state = HopLockState.Tracking;
            else
                state = HopLockState.Coasting;

            var schedule = new List<HopScheduleEntry>();
            if (state != HopLockState.Lost)
            {
                double conf = Math.Clamp(1.0 - sigma / m.LostSigmaMs, 0.0, 1.0);
                // Once the pattern is learned live it no longer follows the sweep's order rule, so list enough hops for the
                // watch's "near in N hops" to look a whole cycle ahead
                int minHops = m.LiveCycle is int cyc ? Math.Max(LiveScheduleHops, cyc + 1) : ScheduleHops;
                for (long n = nCur; schedule.Count < MaxScheduleHops; n++)
                {
                    double start = m.StartMs(n) - nowMs;
                    if (schedule.Count >= minHops && start > ScheduleHorizonMs)
                        break;
                    int? grid = GridAt(m, n);
                    schedule.Add(new HopScheduleEntry(grid, grid is int g ? h.GridFrequencyMHz(g) : null, start, m.DwellMs, conf, n == m.LastSyncN));
                }
            }

            // Channels the latest sweep did not list but an earlier one (or the order) did: still the hopper's
            var listed = h.Channels.Select(c => c.GridIndex).ToHashSet();
            var allChannels = h.Channels.Concat(m.KnownGrids.Where(g => !listed.Contains(g)).Select(g => new HopperChannel
            {
                GridIndex = g,
                FrequencyMHz = h.GridFrequencyMHz(g)
            })).OrderBy(c => c.GridIndex);
            var channels = allChannels.Select(c => m.LiveSeen.TryGetValue(c.GridIndex, out var seen) && seen > c.LastSeenUtc
                ? new HopperChannel
                {
                    GridIndex = c.GridIndex,
                    FrequencyMHz = c.FrequencyMHz,
                    Hits = c.Hits,
                    Events = c.Events,
                    MaxPowerDb = c.MaxPowerDb,
                    OverlapHops = c.OverlapHops,
                    LastSeenUtc = seen,
                    IsAnomalous = c.IsAnomalous,
                    AnomalyReason = c.AnomalyReason
                }
                : c).ToList();

            DateTime lastSeen = channels.Count > 0 ? channels.Max(c => c.LastSeenUtc) : nowUtc;
            return new HopperInfo
            {
                Index = index,
                SpacingKHz = h.SpacingKHz,
                OriginMHz = h.OriginMHz,
                FirstChannelMHz = h.FirstChannelMHz,
                LastChannelMHz = h.LastChannelMHz,
                GridSlots = h.GridSlots,
                ChannelBandwidthKHz = h.ChannelBandwidthKHz,
                MeanPowerDb = h.MeanPowerDb,
                Exclusivity = h.Exclusivity,
                HopCount = h.HopCount,
                ObservedHopsPerSecond = h.ObservedHopsPerSecond,
                DwellMs = m.DwellMs,
                DwellBelowResolution = h.DwellBelowResolution,
                HopPeriodMs = Math.Round(m.B, 2),
                Sequence = h.Sequence,
                StepChannels = h.StepChannels,
                WrapChannels = h.WrapChannels,
                SkippedSlots = h.SkippedSlots,
                SequenceDeterminism = h.SequenceDeterminism,
                TransitionCount = h.TransitionCount,
                Channels = channels,
                Schedule = schedule,
                // The chart looks ahead through the order when it has one; once the live pattern differs, the timetable is the truth
                HopOrder = m.LiveCycle != null ? Array.Empty<int>() : m.Order,
                CycleLength = m.LiveCycle ?? h.CycleLength,
                LastGridIndex = GridAt(m, nCur),
                RecentChecked = checks,
                RecentHits = hits,
                Lock = state,
                SinceLastSeenMs = Math.Max(0, (nowUtc - lastSeen).TotalMilliseconds),
                TimingUncertaintyMs = Math.Round(sigma, 1),
                LastSyncUtc = m.LastSyncUtc,
                LiveSyncs = m.Syncs,
                LivePatternHops = m.Seen.Count,
                ActiveNow = schedule.Count > 0 && schedule[0].StartMs <= 0 && -schedule[0].StartMs < m.DwellMs,
                ToleranceMHz = h.ToleranceMHz,
                ByGridIndex = channels.ToDictionary(c => c.GridIndex)
            };
        }

        /// <summary>In-place radix-2 FFT.</summary>
        private static void Fft(Complex[] a)
        {
            int n = a.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) (a[i], a[j]) = (a[j], a[i]);
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                var wl = new Complex(Math.Cos(ang), Math.Sin(ang));
                for (int i = 0; i < n; i += len)
                {
                    var w = Complex.One;
                    for (int k = 0; k < len / 2; k++)
                    {
                        var u = a[i + k];
                        var v = a[i + k + len / 2] * w;
                        a[i + k] = u + v;
                        a[i + k + len / 2] = u - v;
                        w *= wl;
                    }
                }
            }
        }
    }
}
