using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// A max-hold peak before hopper tagging: what <see cref="SweepSpectrumAssembler"/> finds in its trace. A remote
    /// probe sends these instead of the trace itself; <see cref="SweepHopAnalysis.SelectPeaks"/> turns them into
    /// <see cref="SweepPeak"/>s once the hop analysis (which may run on another machine) is known.
    /// </summary>
    public readonly record struct SweepPeakCandidate(double FrequencyMHz, double PowerDb, DateTime LastSeenUtc, double DutyCycle);

    /// <summary>
    /// The frequency-hopping half of a sweep: feeds each pass's burst events to a <see cref="HopAnalyzer"/>, runs the
    /// analysis a couple of times a second, and tags peaks that sit on a hopper's channels. A local sweep runs it inside
    /// <see cref="SweepSpectrumAssembler"/>; with a remote probe the phone assembles the passes and the desktop runs this
    /// on the events it sends, so the heavy analysis stays off the phone and nothing but events crosses the link.
    /// </summary>
    public sealed class SweepHopAnalysis
    {
        /// <summary>Ordinary peaks listed per frame.</summary>
        public const int MaxPeaks = 40;

        /// <summary>Hopper channels are listed in addition to <see cref="MaxPeaks"/>, so a 50-channel hopper cannot crowd out everything else.</summary>
        public const int MaxHopperPeaks = 128;

        /// <summary>
        /// Candidates to keep before tagging: enough for both quotas with room to spare, since which candidates are
        /// hopper channels is only known after tagging.
        /// </summary>
        public const int CandidateLimit = 256;

        private const double HopAnalysisIntervalMs = 500.0;
        private const double WaterfallIntervalMs = 150.0;

        private readonly HopAnalyzer _analyzer;
        private HopAnalysis _current = HopAnalysis.Empty;
        private DateTime _lastRunWallUtc;
        private Task<HopAnalysis>? _task;
        private int _generation;
        private int _taskGeneration;

        public SweepHopAnalysis(double binWidthKHz) => _analyzer = new HopAnalyzer(binWidthKHz);

        /// <summary>Run hop detection on a background snapshot (live sweeps) instead of inline (tests, offline use).</summary>
        public bool Background { get; set; }

        /// <summary>
        /// Learn frequency hoppers (grid, timing, order, prediction) from the bursts. Off: only the waterfall is
        /// produced, which costs almost nothing. Can be switched while the sweep runs.
        /// </summary>
        public bool DetectionEnabled { get; set; }

        /// <summary>The most recent analysis (refreshed by <see cref="Refresh"/>).</summary>
        public HopAnalysis Current => _current;

        /// <summary>One completed pass: its index, completion time and the bursts it caught.</summary>
        public void AddPass(long pass, DateTime passUtc, SweepEvent[] events) => _analyzer.AddPass(pass, passUtc, events);

        /// <summary>
        /// Hop analysis covers ~30 s of bursts and takes tens of ms, so it runs a couple of times a second. With
        /// <see cref="Background"/> it runs on a snapshot off the caller's thread (keeping the USB read loop
        /// responsive) and this returns the most recent finished result.
        /// </summary>
        public HopAnalysis Refresh(DateTime nowUtc)
        {
            if (_task is { IsCompleted: true })
            {
                if (_task.Status == TaskStatus.RanToCompletion && _taskGeneration == _generation)
                    _current = _task.Result;
                _task = null;
            }

            bool detect = DetectionEnabled;
            double intervalMs = detect ? HopAnalysisIntervalMs : WaterfallIntervalMs;
            bool modeChanged = _current.HopDetection != detect;
            bool due = modeChanged || (nowUtc - _lastRunWallUtc).TotalMilliseconds >= intervalMs || nowUtc < _lastRunWallUtc;
            if (!due || _task != null)
                return _current;
            _lastRunWallUtc = nowUtc;

            // The waterfall alone is cheap (last few seconds, no fitting), so it runs inline; detection runs in the background
            if (!detect)
            {
                _current = _analyzer.AnalyzeWaterfallOnly();
                return _current;
            }
            if (!Background)
            {
                _current = _analyzer.Analyze();
                return _current;
            }
            var snapshot = _analyzer.Snapshot();
            _taskGeneration = _generation;
            _task = Task.Run(snapshot.Analyze);
            return _current;
        }

        /// <summary>Forgets every pass (max-hold reset).</summary>
        public void Reset()
        {
            _analyzer.Reset();
            _current = HopAnalysis.Empty;
            _generation++; // discard any analysis still running on the old data
        }

        /// <summary>Saves the analyzer's recent burst events (~20 s) as CSV.</summary>
        public void ExportEventsCsv(string path)
        {
            using var writer = new System.IO.StreamWriter(path);
            _analyzer.WriteEventsCsv(writer);
        }

        /// <summary>
        /// Picks the listed peaks from <paramref name="candidates"/> (strongest first, already spaced apart): up to
        /// <see cref="MaxPeaks"/> ordinary ones plus up to <see cref="MaxHopperPeaks"/> on a hopper's channels, tagged
        /// with their hopper.
        /// </summary>
        public static List<SweepPeak> SelectPeaks(IReadOnlyList<SweepPeakCandidate> candidates, HopAnalysis hopping, double noiseFloorDb)
        {
            var peaks = new List<SweepPeak>();
            if (!double.IsFinite(noiseFloorDb))
                return peaks;

            int ordinaryCount = 0, hopperCount = 0;
            // A max-hold peak can sit anywhere inside a hopper channel's bandwidth
            double hopperExtraTolKHz = hopping.Hoppers.Count > 0 ? 0.5 * hopping.Hoppers.Max(h => h.ChannelBandwidthKHz) : 0.0;
            foreach (var c in candidates)
            {
                var match = hopping.Hoppers.Count > 0 ? hopping.FindHopperChannel(c.FrequencyMHz, hopperExtraTolKHz) : null;
                int hopper = -1;
                bool anomaly = false;
                if (match is { } m)
                {
                    if (hopperCount >= MaxHopperPeaks)
                        continue;
                    hopperCount++;
                    hopper = m.Hopper.Index;
                    anomaly = m.Channel.IsAnomalous;
                }
                else
                {
                    if (ordinaryCount >= MaxPeaks)
                        continue;
                    ordinaryCount++;
                }

                peaks.Add(new SweepPeak
                {
                    FrequencyMHz = Math.Round(c.FrequencyMHz, 4),
                    PowerDb = Math.Round(c.PowerDb, 1),
                    SnrDb = Math.Round(c.PowerDb - noiseFloorDb, 1),
                    LastSeenUtc = c.LastSeenUtc,
                    DutyCycle = c.DutyCycle,
                    HopperIndex = hopper,
                    IsHopperAnomaly = anomaly
                });
                if (ordinaryCount >= MaxPeaks && hopperCount >= MaxHopperPeaks)
                    break;
            }
            return peaks;
        }
    }
}
