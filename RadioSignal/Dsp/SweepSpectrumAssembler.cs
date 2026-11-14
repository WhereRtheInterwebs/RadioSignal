using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using MathNet.Numerics.IntegralTransforms;
using RadioSignal.Models;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// A strong spectral peak found in the sweep max-hold trace.
    /// </summary>
    public sealed class SweepPeak
    {
        /// <summary>Signals present in fewer than this fraction of recent passes are treated as bursts.</summary>
        public const double BurstDutyThreshold = 0.5;

        public double FrequencyMHz { get; init; }
        public double PowerDb { get; init; }
        public double SnrDb { get; init; }
        public DateTime LastSeenUtc { get; init; }

        /// <summary>Fraction (0–1) of passes over the last ~10 s in which this frequency was above the noise floor.</summary>
        public double DutyCycle { get; init; }

        public bool IsBurst => DutyCycle < BurstDutyThreshold;

        /// <summary>Index of the detected frequency hopper whose channel this peak sits on, or -1.</summary>
        public int HopperIndex { get; init; } = -1;

        /// <summary>On a hopper channel, but something other than the hopper also appears there.</summary>
        public bool IsHopperAnomaly { get; init; }

        public bool IsHopperChannel => HopperIndex >= 0;
    }

    /// <summary>
    /// User-selected sweep range and resolution (FFT size per 20 MSPS block).
    /// </summary>
    public sealed class SweepSettings
    {
        public double StartMHz { get; set; } = 300.0;
        public double StopMHz { get; set; } = 340.0;
        public int FftSize { get; set; } = 2048;
    }

    /// <summary>
    /// One display update of a HackRF frequency sweep: the max of every full pass completed since the previous
    /// update, plus the peaks found in the long-running max-hold trace.
    /// </summary>
    public sealed class SweepFrame
    {
        public ChartData[] Spectrum { get; init; } = Array.Empty<ChartData>();
        public IReadOnlyList<SweepPeak> Peaks { get; init; } = Array.Empty<SweepPeak>();
        public double StartMHz { get; init; }
        public double StopMHz { get; init; }
        public double BinWidthKHz { get; init; }
        public long PassCount { get; init; }
        public double PassesPerSecond { get; init; }
        public double NoiseFloorDb { get; init; }
        public string SourceLabel { get; init; } = "";

        /// <summary>Frequency-hopping analysis of the recent passes (detected hoppers, hop map, unexplained signals).</summary>
        public HopAnalysis Hopping { get; init; } = HopAnalysis.Empty;
    }

    /// <summary>
    /// Stitches HackRF firmware sweep blocks (hackrf_sweep style, interleaved tuning) into a full-span spectrum.
    ///
    /// The firmware retunes in 20 MHz steps at 20 MSPS and sends one 16384-byte block per tuning, headed by
    /// 0x7F 0x7F and the little-endian uint64 tuning frequency in Hz. The LO sits 7.5 MHz above that frequency, and
    /// only the two quarter-bands clear of the DC spike are kept: [f, f+5) and [f+10, f+15) MHz. Interleaved mode
    /// also tunes to f+5 MHz, filling the remaining gaps. A pass completes when the tuning returns to the start.
    ///
    /// Each block is only ~0.4 ms of signal, so bursty transmitters appear in some passes and not others;
    /// the display trace is the max of all passes since the last update, and <see cref="ResetMaxHold"/> clears
    /// the long-running max-hold used for peak detection.
    /// </summary>
    public sealed class SweepSpectrumAssembler
    {
        public const double SweepSampleRateMHz = 20.0;
        public const double TuneStepMHz = 20.0;
        public const double TuneOffsetMHz = 7.5;
        public const int BytesPerBlock = 16384;
        public const int SamplesPerBlock = BytesPerBlock / 2;
        public const int MinFrequencyMHz = 1;
        public const int MaxFrequencyMHz = 6000;

        /// <summary>FFT sizes allowed per block (8192-sample blocks lose their first samples to the header).</summary>
        public static readonly int[] SupportedFftSizes = { 256, 512, 1024, 2048, 4096 };

        private const double PeakThresholdDb = 10.0;
        private const double PeakSeparationKHz = 150.0;
        private const int MaxPeaks = 40;
        // Hopper channels are listed in addition to MaxPeaks so a 50-channel hopper cannot crowd out everything else
        private const int MaxHopperPeaks = 128;

        // Per-pass burst ("hop event") extraction for the hop analyzer. 15 dB keeps single-bin noise spikes out:
        // an unaveraged FFT bin exceeds its median by 15 dB with probability ~1e-10.
        private const double EventThresholdDb = 15.0;
        // Bins below threshold tolerated inside one event: at least 2 bins, and enough to bridge a ~60 kHz dip between FSK tones
        private const double EventMergeGapKHz = 60.0;
        private const int MaxEventsPerPass = 48;
        private const double HopAnalysisIntervalMs = 500.0;
        private const double WaterfallIntervalMs = 150.0;

        /// <summary>Typical time per firmware block (retune + 8192 samples), used to spread a USB read's blocks over time.</summary>
        public const double NominalBlockMs = 1.23;

        // A bin counts as "present" in a pass when it is this far above that pass's noise floor
        private const double PresenceThresholdDb = 6.0;
        private const double DutyWindowSeconds = 10.0;

        public int StartMHz { get; }
        public int StopMHz { get; }
        public int FftSize { get; }
        public int BinCount { get; }
        public double BinWidthHz { get; }
        public long PassCount { get; private set; }
        public double PassesPerSecond { get; private set; }
        public double NoiseFloorDb { get; private set; } = double.NaN;

        private readonly long _startHz;
        private readonly long _stopHz;
        private readonly float[] _window;
        private readonly Complex[] _fft;

        private readonly double[] _currentPass;
        private readonly double[] _lastPass;
        private readonly double[] _heldSinceTake;
        private readonly double[] _maxHold;
        private readonly DateTime[] _lastSeenUtc;
        // Exponentially time-weighted counts of passes where each bin was present / all passes (duty cycle = ratio)
        private readonly float[] _presentWeight;
        private float _totalWeight;
        private DateTime _lastPassUtc;
        private readonly byte[] _carry = new byte[BytesPerBlock];
        private int _carryLength;

        private bool _sweepStarted;
        private int _blocksInPass;
        private bool _hasNewPass;
        private long _passCountAtLastTake;
        private DateTime _lastTakeUtc;

        // Capture time of the block that produced each bin's value in the current pass
        private readonly long[] _binTicks;
        private readonly HopAnalyzer _hopAnalyzer;
        private HopAnalysis _hopAnalysis = HopAnalysis.Empty;
        private DateTime _lastHopAnalysisWallUtc;

        // One USB read holds many blocks captured over the preceding ~20 ms; spread their timestamps across that span
        private DateTime _lastBufferUtc;
        private DateTime _blockClockUtc;
        private double _blockStepMs;
        private DateTime _bufferEndUtc;

        public SweepSpectrumAssembler(double startMHz, double stopMHz, int fftSize)
        {
            (StartMHz, StopMHz) = NormalizeRange(startMHz, stopMHz);
            FftSize = NormalizeFftSize(fftSize);
            BinWidthHz = SweepSampleRateMHz * 1_000_000.0 / FftSize;

            _startHz = StartMHz * 1_000_000L;
            _stopHz = StopMHz * 1_000_000L;
            BinCount = (int)Math.Round((_stopHz - _startHz) / BinWidthHz);

            _window = new float[FftSize];
            double sum = 0;
            for (int i = 0; i < FftSize; i++)
            {
                double w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));
                _window[i] = (float)w;
                sum += w;
            }
            // Same coherent-gain normalization as FftProcessor so sweep dB matches the live wideband chart
            for (int i = 0; i < FftSize; i++)
                _window[i] = (float)(_window[i] / sum);

            _fft = new Complex[FftSize];
            _currentPass = new double[BinCount];
            _lastPass = new double[BinCount];
            _heldSinceTake = new double[BinCount];
            _maxHold = new double[BinCount];
            _lastSeenUtc = new DateTime[BinCount];
            _presentWeight = new float[BinCount];
            _binTicks = new long[BinCount];
            _hopAnalyzer = new HopAnalyzer(BinWidthHz / 1000.0);
            Array.Fill(_currentPass, double.NegativeInfinity);
            Array.Fill(_lastPass, double.NegativeInfinity);
            Array.Fill(_heldSinceTake, double.NegativeInfinity);
            Array.Fill(_maxHold, double.NegativeInfinity);
        }

        /// <summary>
        /// Clamps the range to whole MHz inside the HackRF tuning range and widens the stop frequency
        /// to a whole number of 20 MHz tuning steps, as the firmware requires.
        /// </summary>
        public static (int StartMHz, int StopMHz) NormalizeRange(double startMHz, double stopMHz)
        {
            if (stopMHz < startMHz)
                (startMHz, stopMHz) = (stopMHz, startMHz);

            int start = (int)Math.Floor(Math.Clamp(startMHz, MinFrequencyMHz, MaxFrequencyMHz - TuneStepMHz));
            int stop = (int)Math.Ceiling(Math.Clamp(stopMHz, start + 1, MaxFrequencyMHz));
            int steps = Math.Max(1, (int)Math.Ceiling((stop - start) / TuneStepMHz));
            stop = start + steps * (int)TuneStepMHz;
            if (stop > MaxFrequencyMHz)
            {
                stop = MaxFrequencyMHz;
                start = Math.Max(MinFrequencyMHz, stop - steps * (int)TuneStepMHz);
            }
            return (start, stop);
        }

        public static int NormalizeFftSize(int fftSize)
        {
            int best = SupportedFftSizes[0];
            foreach (int size in SupportedFftSizes)
            {
                if (size <= fftSize)
                    best = size;
            }
            return best;
        }

        /// <summary>
        /// Feeds raw sweep stream bytes. Tolerates blocks split across reads and resynchronizes on the
        /// 0x7F 0x7F header if the stream loses alignment (e.g. after a USB ring-buffer overrun).
        /// </summary>
        public void ProcessBuffer(ReadOnlySpan<byte> data, DateTime nowUtc)
        {
            StartBufferClock(_carryLength + data.Length, nowUtc);
            ProcessBufferCore(data);
        }

        private void StartBufferClock(int totalBytes, DateTime nowUtc)
        {
            int blocks = Math.Max(1, totalBytes / BytesPerBlock);
            double spanMs = _lastBufferUtc == default ? 0.0 : (nowUtc - _lastBufferUtc).TotalMilliseconds;
            // First read, clock jumps, or long stalls: assume the blocks arrived back to back at the nominal rate
            if (spanMs <= 0.0 || spanMs > 500.0)
                spanMs = blocks * NominalBlockMs;
            _blockStepMs = spanMs / blocks;
            _blockClockUtc = nowUtc.AddMilliseconds(-spanMs);
            _bufferEndUtc = nowUtc;
            _lastBufferUtc = nowUtc;
        }

        private DateTime NextBlockTime()
        {
            _blockClockUtc = _blockClockUtc.AddMilliseconds(_blockStepMs);
            return _blockClockUtc > _bufferEndUtc ? _bufferEndUtc : _blockClockUtc;
        }

        private void ProcessBufferCore(ReadOnlySpan<byte> data)
        {
            if (_carryLength > 0)
            {
                int need = BytesPerBlock - _carryLength;
                int take = Math.Min(need, data.Length);
                data.Slice(0, take).CopyTo(_carry.AsSpan(_carryLength));
                _carryLength += take;
                data = data.Slice(take);
                if (_carryLength < BytesPerBlock)
                    return;

                _carryLength = 0;
                if (!ProcessBlock(_carry, NextBlockTime()))
                {
                    // Misaligned: rescan the carried bytes (minus the bad header) together with what follows
                    var combined = new byte[BytesPerBlock - 1 + data.Length];
                    _carry.AsSpan(1).CopyTo(combined);
                    data.CopyTo(combined.AsSpan(BytesPerBlock - 1));
                    ProcessBufferCore(combined);
                    return;
                }
            }

            int pos = 0;
            while (pos + BytesPerBlock <= data.Length)
            {
                if (ProcessBlock(data.Slice(pos, BytesPerBlock), NextBlockTime()))
                {
                    pos += BytesPerBlock;
                    continue;
                }

                int next = FindHeader(data, pos + 1);
                if (next < 0)
                {
                    pos = data.Length;
                    break;
                }
                pos = next;
            }

            int remaining = data.Length - pos;
            if (remaining > 0)
            {
                data.Slice(pos).CopyTo(_carry);
                _carryLength = remaining;
            }
        }

        private int FindHeader(ReadOnlySpan<byte> data, int from)
        {
            for (int i = from; i + 10 <= data.Length; i++)
            {
                if (data[i] == 0x7F && data[i + 1] == 0x7F && IsPlausibleTuning(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i + 2, 8))))
                    return i;
            }
            // Keep a possible header prefix at the very end for the next read
            for (int i = Math.Max(from, data.Length - 9); i < data.Length; i++)
            {
                if (data[i] == 0x7F)
                    return i;
            }
            return -1;
        }

        private bool IsPlausibleTuning(ulong freqHz) =>
            freqHz >= (ulong)_startHz && freqHz < (ulong)_stopHz;

        /// <summary>
        /// Processes one 16384-byte firmware block. Returns false if the block does not start with a valid header.
        /// </summary>
        public bool ProcessBlock(ReadOnlySpan<byte> block, DateTime nowUtc)
        {
            if (block.Length < BytesPerBlock || block[0] != 0x7F || block[1] != 0x7F)
                return false;

            ulong tuningHz = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(2, 8));
            if (!IsPlausibleTuning(tuningHz))
                return false;

            if (tuningHz == (ulong)_startHz)
            {
                if (_sweepStarted && _blocksInPass > 0)
                    CompletePass(nowUtc);
                _sweepStarted = true;
            }

            // Discard partial data until the first pass begins at the start frequency
            if (!_sweepStarted)
                return true;

            // Use the end of the block, after the PLL has settled (as hackrf_sweep does)
            int sampleOffset = SamplesPerBlock - FftSize;
            for (int i = 0; i < FftSize; i++)
            {
                int b = 2 * (sampleOffset + i);
                float w = _window[i];
                _fft[i] = new Complex((sbyte)block[b] * w, (sbyte)block[b + 1] * w);
            }
            Fourier.Forward(_fft, FourierOptions.NoScaling);

            double loHz = tuningHz + TuneOffsetMHz * 1_000_000.0;
            int eighth = FftSize / 8;
            PlaceSegment(loHz, -3 * eighth, -eighth, nowUtc.Ticks);
            PlaceSegment(loHz, eighth, 3 * eighth, nowUtc.Ticks);

            _blocksInPass++;
            return true;
        }

        private void PlaceSegment(double loHz, int fromBin, int toBin, long blockTicks)
        {
            for (int s = fromBin; s < toBin; s++)
            {
                double absHz = loHz + s * BinWidthHz;
                long idx = (long)Math.Round((absHz - _startHz) / BinWidthHz);
                if (idx < 0 || idx >= BinCount)
                    continue;

                var c = _fft[s < 0 ? s + FftSize : s];
                double db = 10.0 * Math.Log10(c.Real * c.Real + c.Imaginary * c.Imaginary + 1e-12) + 55.0;
                if (db > _currentPass[idx])
                {
                    _currentPass[idx] = db;
                    _binTicks[idx] = blockTicks;
                }
            }
        }

        private void CompletePass(DateTime nowUtc)
        {
            // Floor and burst events come from this pass's own bins only (before back-filling missed bins)
            NoiseFloorDb = EstimateNoiseFloor(_currentPass);
            if (double.IsFinite(NoiseFloorDb))
                _hopAnalyzer.AddPass(PassCount, nowUtc, ExtractEvents(NoiseFloorDb + EventThresholdDb));

            // Fill any bins this pass missed (dropped USB blocks) from the previous pass
            for (int i = 0; i < BinCount; i++)
            {
                if (double.IsNegativeInfinity(_currentPass[i]))
                    _currentPass[i] = _lastPass[i];
            }

            double seenThreshold = NoiseFloorDb + PeakThresholdDb;
            double presentThreshold = NoiseFloorDb + PresenceThresholdDb;

            // Time-based decay keeps the duty-cycle window ~10 s regardless of how many passes/s the span allows
            double dt = _lastPassUtc == default ? 0.0 : Math.Max(0.0, (nowUtc - _lastPassUtc).TotalSeconds);
            float decay = (float)Math.Exp(-dt / DutyWindowSeconds);
            _totalWeight = _totalWeight * decay + 1f;
            _lastPassUtc = nowUtc;

            for (int i = 0; i < BinCount; i++)
            {
                double v = _currentPass[i];
                if (v > _heldSinceTake[i]) _heldSinceTake[i] = v;
                if (v > _maxHold[i]) _maxHold[i] = v;
                if (v > seenThreshold) _lastSeenUtc[i] = nowUtc;
                _presentWeight[i] = _presentWeight[i] * decay + (v > presentThreshold ? 1f : 0f);
                _lastPass[i] = v;
                _currentPass[i] = double.NegativeInfinity;
            }

            PassCount++;
            _blocksInPass = 0;
            _hasNewPass = true;
        }

        /// <summary>
        /// Splits the current pass into contiguous runs of bins above <paramref name="threshold"/> (tolerating small gaps)
        /// and reports each as one event: power-weighted centre, -10 dB width, peak power and the capture time of its peak.
        /// </summary>
        private SweepEvent[] ExtractEvents(double threshold)
        {
            var list = new List<SweepEvent>();
            int maxGapBins = Math.Max(2, (int)Math.Ceiling(EventMergeGapKHz * 1000.0 / BinWidthHz));
            int i = 0;
            while (i < BinCount)
            {
                if (!(_currentPass[i] > threshold))
                {
                    i++;
                    continue;
                }

                int start = i, end = i, peak = i, gap = 0;
                for (int j = i + 1; j < BinCount; j++)
                {
                    if (_currentPass[j] > threshold)
                    {
                        end = j;
                        gap = 0;
                        if (_currentPass[j] > _currentPass[peak]) peak = j;
                    }
                    else if (++gap > maxGapBins)
                    {
                        break;
                    }
                }

                // Width and centre span every bin within 10 dB of the peak, so a multi-lobe signal (e.g. 2-FSK, whose
                // two tones are separated by a dip) is measured as one channel instead of jumping between its lobes
                double peakDb = _currentPass[peak];
                double edge = Math.Max(threshold, peakDb - 10.0);
                int lo = -1, hi = -1;
                double wSum = 0, kSum = 0;
                for (int k = start; k <= end; k++)
                {
                    if (!(_currentPass[k] > edge))
                        continue;
                    if (lo < 0) lo = k;
                    hi = k;
                    double w = Math.Pow(10.0, (_currentPass[k] - peakDb) / 10.0);
                    wSum += w;
                    kSum += w * k;
                }
                double centreBin = wSum > 0 ? kSum / wSum : peak;

                list.Add(new SweepEvent(
                    PassCount,
                    new DateTime(_binTicks[peak], DateTimeKind.Utc),
                    (_startHz + centreBin * BinWidthHz) / 1_000_000.0,
                    (hi - lo + 1) * BinWidthHz / 1000.0,
                    peakDb));
                i = end + 1;
            }

            if (list.Count > MaxEventsPerPass)
            {
                list.Sort((a, b) => b.PowerDb.CompareTo(a.PowerDb));
                list.RemoveRange(MaxEventsPerPass, list.Count - MaxEventsPerPass);
            }
            return list.ToArray();
        }

        private static double EstimateNoiseFloor(double[] values)
        {
            int step = Math.Max(1, values.Length / 2048);
            var sample = new List<double>(values.Length / step + 1);
            for (int i = 0; i < values.Length; i += step)
            {
                if (double.IsFinite(values[i]))
                    sample.Add(values[i]);
            }
            if (sample.Count == 0)
                return double.NaN;
            sample.Sort();
            return sample[sample.Count / 2];
        }

        /// <summary>Clears the long-running max-hold trace and peak "last seen" times.</summary>
        public void ResetMaxHold()
        {
            Array.Fill(_maxHold, double.NegativeInfinity);
            Array.Clear(_lastSeenUtc);
            Array.Clear(_presentWeight);
            _totalWeight = 0f;
            _hopAnalyzer.Reset();
            _hopAnalysis = HopAnalysis.Empty;
            _hopGeneration++; // discard any analysis still running on the old data
        }

        /// <summary>Saves the hop analyzer's recent burst events (~20 s) as CSV.</summary>
        public void ExportHopEventsCsv(string path)
        {
            using var writer = new System.IO.StreamWriter(path);
            _hopAnalyzer.WriteEventsCsv(writer);
        }

        /// <summary>The most recent frequency-hopping analysis (refreshed by <see cref="TakeFrame"/>).</summary>
        public HopAnalysis HopAnalysis => _hopAnalysis;

        /// <summary>
        /// Returns the max of all passes completed since the previous call (reduced to at most
        /// <paramref name="maxPoints"/> by per-bucket max so narrow carriers survive), or null if no pass has finished.
        /// </summary>
        public SweepFrame? TakeFrame(string sourceLabel, int maxPoints = 4096)
        {
            if (!_hasNewPass)
                return null;
            _hasNewPass = false;

            // Measure pass rate across display updates (wall clock), which also holds for batched/simulated passes
            var nowUtc = DateTime.UtcNow;
            if (_lastTakeUtc != default)
            {
                double dt = (nowUtc - _lastTakeUtc).TotalSeconds;
                if (dt > 0)
                {
                    double rate = (PassCount - _passCountAtLastTake) / dt;
                    PassesPerSecond = PassesPerSecond <= 0 ? rate : PassesPerSecond * 0.8 + rate * 0.2;
                }
            }
            _lastTakeUtc = nowUtc;
            _passCountAtLastTake = PassCount;

            double fallback = double.IsFinite(NoiseFloorDb) ? NoiseFloorDb : 0.0;
            int bucket = Math.Max(1, (int)Math.Ceiling(BinCount / (double)Math.Max(16, maxPoints)));
            int points = (BinCount + bucket - 1) / bucket;
            var spectrum = new ChartData[points];
            double startMHz = StartMHz;
            double binMHz = BinWidthHz / 1_000_000.0;

            for (int p = 0; p < points; p++)
            {
                int from = p * bucket;
                int to = Math.Min(BinCount, from + bucket);
                double max = double.NegativeInfinity;
                for (int i = from; i < to; i++)
                {
                    if (_heldSinceTake[i] > max) max = _heldSinceTake[i];
                }
                if (!double.IsFinite(max)) max = fallback;

                // Fixed bucket-centre x values keep the chart's own peak-hold aligned between frames
                spectrum[p] = new ChartData
                {
                    x = Math.Round(startMHz + (from + (to - from) / 2.0) * binMHz, 4),
                    y = Math.Round(max, 2)
                };
            }

            Array.Fill(_heldSinceTake, double.NegativeInfinity);

            RefreshHopAnalysis(nowUtc);

            return new SweepFrame
            {
                Spectrum = spectrum,
                Peaks = FindPeaks(_hopAnalysis),
                Hopping = _hopAnalysis,
                StartMHz = StartMHz,
                StopMHz = StopMHz,
                BinWidthKHz = BinWidthHz / 1000.0,
                PassCount = PassCount,
                PassesPerSecond = PassesPerSecond,
                NoiseFloorDb = fallback,
                SourceLabel = sourceLabel
            };
        }

        /// <summary>
        /// Hop analysis covers ~30 s of bursts and takes tens of ms, so it runs a couple of times a second. With
        /// <see cref="BackgroundHopAnalysis"/> it runs on a snapshot off the caller's thread (keeping the USB read loop
        /// responsive) and the frame carries the most recent finished result.
        /// </summary>
        private void RefreshHopAnalysis(DateTime nowUtc)
        {
            if (_hopTask is { IsCompleted: true })
            {
                if (_hopTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && _hopTaskGeneration == _hopGeneration)
                    _hopAnalysis = _hopTask.Result;
                _hopTask = null;
            }

            bool detect = HopDetectionEnabled;
            double intervalMs = detect ? HopAnalysisIntervalMs : WaterfallIntervalMs;
            bool modeChanged = _hopAnalysis.HopDetection != detect;
            bool due = modeChanged || (nowUtc - _lastHopAnalysisWallUtc).TotalMilliseconds >= intervalMs || nowUtc < _lastHopAnalysisWallUtc;
            if (!due || _hopTask != null)
                return;
            _lastHopAnalysisWallUtc = nowUtc;

            // The waterfall alone is cheap (last few seconds, no fitting), so it runs inline; detection runs in the background
            if (!detect)
            {
                _hopAnalysis = _hopAnalyzer.AnalyzeWaterfallOnly();
                return;
            }
            if (!BackgroundHopAnalysis)
            {
                _hopAnalysis = _hopAnalyzer.Analyze();
                return;
            }
            var snapshot = _hopAnalyzer.Snapshot();
            _hopTaskGeneration = _hopGeneration;
            _hopTask = System.Threading.Tasks.Task.Run(snapshot.Analyze);
        }

        /// <summary>Run hop analysis on a background snapshot (live sweeps) instead of inline (tests, offline use).</summary>
        public bool BackgroundHopAnalysis { get; init; }

        /// <summary>
        /// Learn frequency hoppers (grid, timing, order, prediction) from the bursts. Off by default: only the waterfall
        /// is produced, which costs almost nothing. Can be switched while the sweep runs.
        /// </summary>
        public bool HopDetectionEnabled { get; set; }

        private System.Threading.Tasks.Task<HopAnalysis>? _hopTask;
        private int _hopGeneration;
        private int _hopTaskGeneration;

        private List<SweepPeak> FindPeaks(HopAnalysis hopping)
        {
            var peaks = new List<SweepPeak>();
            if (!double.IsFinite(NoiseFloorDb))
                return peaks;

            // Max-hold noise creeps up with every pass (the max of many noise samples), so judge peaks against
            // the max-hold trace's own median rather than a single pass's floor
            double holdFloor = EstimateNoiseFloor(_maxHold);
            double threshold = (double.IsFinite(holdFloor) ? Math.Max(holdFloor, NoiseFloorDb) : NoiseFloorDb) + PeakThresholdDb;
            var candidates = new List<int>();
            for (int i = 0; i < BinCount; i++)
            {
                if (_maxHold[i] > threshold)
                    candidates.Add(i);
            }
            candidates.Sort((a, b) => _maxHold[b].CompareTo(_maxHold[a]));

            int separationBins = Math.Max(1, (int)Math.Ceiling(PeakSeparationKHz * 1000.0 / BinWidthHz));
            var chosen = new List<int>();
            var hopperTags = new Dictionary<int, (int Hopper, bool Anomaly)>();
            int ordinaryCount = 0, hopperCount = 0;
            double hopperExtraTolKHz = hopping.Hoppers.Count > 0 ? 0.5 * hopping.Hoppers.Max(h => h.ChannelBandwidthKHz) : 0.0;
            foreach (int idx in candidates)
            {
                bool tooClose = false;
                foreach (int c in chosen)
                {
                    if (Math.Abs(c - idx) < separationBins)
                    {
                        tooClose = true;
                        break;
                    }
                }
                if (tooClose)
                    continue;

                // A max-hold peak can sit anywhere inside a hopper channel's bandwidth
                var match = hopping.Hoppers.Count > 0
                    ? hopping.FindHopperChannel((_startHz + idx * BinWidthHz) / 1_000_000.0, hopperExtraTolKHz)
                    : null;
                if (match is { } m)
                {
                    if (hopperCount >= MaxHopperPeaks)
                        continue;
                    hopperCount++;
                    hopperTags[idx] = (m.Hopper.Index, m.Channel.IsAnomalous);
                }
                else
                {
                    if (ordinaryCount >= MaxPeaks)
                        continue;
                    ordinaryCount++;
                }

                chosen.Add(idx);
                if (ordinaryCount >= MaxPeaks && hopperCount >= MaxHopperPeaks)
                    break;
            }

            foreach (int idx in chosen)
            {
                DateTime lastSeen = default;
                int from = Math.Max(0, idx - separationBins / 2);
                int to = Math.Min(BinCount - 1, idx + separationBins / 2);
                for (int i = from; i <= to; i++)
                {
                    if (_lastSeenUtc[i] > lastSeen) lastSeen = _lastSeenUtc[i];
                }

                peaks.Add(new SweepPeak
                {
                    FrequencyMHz = Math.Round((_startHz + idx * BinWidthHz) / 1_000_000.0, 4),
                    PowerDb = Math.Round(_maxHold[idx], 1),
                    SnrDb = Math.Round(_maxHold[idx] - NoiseFloorDb, 1),
                    LastSeenUtc = lastSeen,
                    DutyCycle = _totalWeight > 0f ? Math.Clamp(_presentWeight[idx] / _totalWeight, 0.0, 1.0) : 0.0,
                    HopperIndex = hopperTags.TryGetValue(idx, out var tag) ? tag.Hopper : -1,
                    IsHopperAnomaly = hopperTags.TryGetValue(idx, out var tag2) && tag2.Anomaly
                });
            }
            return peaks;
        }
    }

    /// <summary>
    /// Generates synthetic firmware sweep blocks so sweep mode can be exercised without a HackRF:
    /// two steady carriers plus key-fob style bursts at 315 MHz and 433.92 MHz that are only on part of the time,
    /// and in the 915 MHz ISM band a 50-channel FSK frequency hopper with a narrow "probe" burst sharing one of its channels.
    /// </summary>
    public sealed class SweepSignalSimulator
    {
        public const double HopperFirstChannelMHz = 902.2;
        public const double HopperSpacingMHz = 0.512;
        public const int HopperChannelCount = 50;
        public const double HopperDwellMs = 20.0;
        public const double HopperDeviationMHz = 0.05;
        public const double ProbeMHz = 916.0;
        public const double ProbePeriodMs = 3000.0;
        public const double ProbeBurstMs = 40.0;

        // Samples generated per block: the assembler only reads the last FftSize (≤ 4096) samples of each block
        private const int GeneratedSamples = 4096;

        /// <summary>The simulated hopper's fixed pseudo-random channel order.</summary>
        public static readonly int[] HopSequence = BuildHopSequence();

        private readonly Random _rng;

        /// <param name="seed">Seeds the noise and the hopper's deviation, for repeatable tests; null for a different run each time.</param>
        public SweepSignalSimulator(int? seed = null) => _rng = seed is int s ? new Random(s) : new Random();

        private static int[] BuildHopSequence()
        {
            var order = Enumerable.Range(0, HopperChannelCount).ToArray();
            var rng = new Random(915);
            for (int i = order.Length - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            return order;
        }

        /// <summary>The hopper's channel frequency at a time of day, or null between hops (it is silent 15% of each dwell).</summary>
        public static double? HopperFrequencyAt(double timeOfDayMs)
        {
            long slot = (long)Math.Floor(timeOfDayMs / HopperDwellMs);
            if (timeOfDayMs - slot * HopperDwellMs >= 0.85 * HopperDwellMs)
                return null;
            int ch = HopSequence[(int)(slot % HopperChannelCount)];
            return HopperFirstChannelMHz + ch * HopperSpacingMHz;
        }

        /// <summary>
        /// Adds the simulated hopper (and probe) to a live I/Q frame (interleaved signed 8-bit) tuned to
        /// <paramref name="centerMHz"/>, whose last sample is at <paramref name="endUtc"/>, so tuned mode sees the same air as the sweep.
        /// </summary>
        public static void AddToLiveFrame(byte[] iq, double centerMHz, double sampleRateMHz, DateTime endUtc, double amplitude = 40.0)
        {
            int samples = iq.Length / 2;
            double fs = sampleRateMHz * 1e6;
            double half = sampleRateMHz / 2.0;
            if (HopperFirstChannelMHz + HopperChannelCount * HopperSpacingMHz < centerMHz - half || HopperFirstChannelMHz > centerMHz + half)
                return;
            double endMs = endUtc.TimeOfDay.TotalMilliseconds;
            var rng = new Random(samples ^ (int)endMs);
            double phase = 0, probePhase = 0, devMHz = 0;
            int samplesPerSymbol = Math.Max(1, (int)(fs / 100_000));
            for (int n = 0; n < samples; n++)
            {
                double tMs = endMs - (samples - n) / fs * 1000.0;
                double i = 0, q = 0;
                if (HopperFrequencyAt(tMs) is double hop && Math.Abs(hop - centerMHz) < half)
                {
                    if (n % samplesPerSymbol == 0 || devMHz == 0)
                        devMHz = rng.Next(2) == 0 ? -HopperDeviationMHz : HopperDeviationMHz;
                    phase += 2 * Math.PI * (hop - centerMHz + devMHz) * 1e6 / fs;
                    i += amplitude * Math.Cos(phase);
                    q += amplitude * Math.Sin(phase);
                }
                if (((tMs % ProbePeriodMs) + ProbePeriodMs) % ProbePeriodMs < ProbeBurstMs && Math.Abs(ProbeMHz - centerMHz) < half)
                {
                    probePhase += 2 * Math.PI * (ProbeMHz - centerMHz) * 1e6 / fs;
                    i += 0.5 * amplitude * Math.Cos(probePhase);
                    q += 0.5 * amplitude * Math.Sin(probePhase);
                }
                if (i == 0 && q == 0)
                    continue;
                iq[2 * n] = unchecked((byte)(sbyte)Math.Clamp(Math.Round((sbyte)iq[2 * n] + i), -127, 127));
                iq[2 * n + 1] = unchecked((byte)(sbyte)Math.Clamp(Math.Round((sbyte)iq[2 * n + 1] + q), -127, 127));
            }
        }

        public IEnumerable<ulong> TuningOrder(int startMHz, int stopMHz)
        {
            for (long f = startMHz * 1_000_000L; f < stopMHz * 1_000_000L; f += (long)(SweepSpectrumAssembler.TuneStepMHz * 1_000_000))
            {
                yield return (ulong)f;
                yield return (ulong)(f + (long)(SweepSpectrumAssembler.TuneStepMHz * 1_000_000 / 4));
            }
        }

        public byte[] GenerateBlock(ulong tuningHz, DateTime nowUtc)
        {
            var block = new byte[SweepSpectrumAssembler.BytesPerBlock];
            block[0] = 0x7F;
            block[1] = 0x7F;
            BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(2, 8), tuningHz);

            double loMHz = tuningHz / 1_000_000.0 + SweepSpectrumAssembler.TuneOffsetMHz;
            double ms = nowUtc.TimeOfDay.TotalMilliseconds;
            var tones = new List<(double FreqMHz, double Amplitude)>
            {
                (100.1, 30.0),
                (446.006, 12.0)
            };
            if (ms % 1500 < 160) tones.Add((433.92, 60.0));
            if (ms % 2300 < 120) tones.Add((315.0, 45.0));
            if (ms % ProbePeriodMs < ProbeBurstMs) tones.Add((ProbeMHz, 25.0));

            double halfSpan = SweepSpectrumAssembler.SweepSampleRateMHz / 2;
            var active = tones.FindAll(t => Math.Abs(t.FreqMHz - loMHz) < halfSpan);

            // 2-FSK hopper: ±50 kHz deviation, 100 ksym/s (200 samples per symbol), phase continuous
            double? hopMHz = HopperFrequencyAt(ms);
            bool hopperActive = hopMHz is double h && Math.Abs(h - loMHz) < halfSpan;
            double hopPhase = 0.0, hopFreqMHz = 0.0;
            const int SamplesPerSymbol = 200;

            for (int n = SweepSpectrumAssembler.SamplesPerBlock - GeneratedSamples; n < SweepSpectrumAssembler.SamplesPerBlock; n++)
            {
                double i = Gaussian() * 2.0;
                double q = Gaussian() * 2.0;
                foreach (var t in active)
                {
                    double phase = 2.0 * Math.PI * (t.FreqMHz - loMHz) / SweepSpectrumAssembler.SweepSampleRateMHz * n;
                    i += t.Amplitude * Math.Cos(phase);
                    q += t.Amplitude * Math.Sin(phase);
                }
                if (hopperActive)
                {
                    if (n % SamplesPerSymbol == 0 || hopFreqMHz == 0.0)
                        hopFreqMHz = hopMHz!.Value - loMHz + (_rng.Next(2) == 0 ? -HopperDeviationMHz : HopperDeviationMHz);
                    hopPhase += 2.0 * Math.PI * hopFreqMHz / SweepSpectrumAssembler.SweepSampleRateMHz;
                    i += 50.0 * Math.Cos(hopPhase);
                    q += 50.0 * Math.Sin(hopPhase);
                }
                block[2 * n] = unchecked((byte)(sbyte)Math.Clamp(Math.Round(i), -127, 127));
                block[2 * n + 1] = unchecked((byte)(sbyte)Math.Clamp(Math.Round(q), -127, 127));
            }
            return block;
        }

        private double Gaussian()
        {
            double u1 = 1.0 - _rng.NextDouble();
            double u2 = _rng.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }
    }
}
