using System;
using System.Buffers.Binary;
using System.Collections.Generic;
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
                if (!ProcessBlock(_carry, nowUtc))
                {
                    // Misaligned: rescan the carried bytes (minus the bad header) together with what follows
                    var combined = new byte[BytesPerBlock - 1 + data.Length];
                    _carry.AsSpan(1).CopyTo(combined);
                    data.CopyTo(combined.AsSpan(BytesPerBlock - 1));
                    ProcessBuffer(combined, nowUtc);
                    return;
                }
            }

            int pos = 0;
            while (pos + BytesPerBlock <= data.Length)
            {
                if (ProcessBlock(data.Slice(pos, BytesPerBlock), nowUtc))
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
            PlaceSegment(loHz, -3 * eighth, -eighth);
            PlaceSegment(loHz, eighth, 3 * eighth);

            _blocksInPass++;
            return true;
        }

        private void PlaceSegment(double loHz, int fromBin, int toBin)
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
                    _currentPass[idx] = db;
            }
        }

        private void CompletePass(DateTime nowUtc)
        {
            // Fill any bins this pass missed (dropped USB blocks) from the previous pass
            for (int i = 0; i < BinCount; i++)
            {
                if (double.IsNegativeInfinity(_currentPass[i]))
                    _currentPass[i] = _lastPass[i];
            }

            NoiseFloorDb = EstimateNoiseFloor(_currentPass);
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
        }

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

            return new SweepFrame
            {
                Spectrum = spectrum,
                Peaks = FindPeaks(),
                StartMHz = StartMHz,
                StopMHz = StopMHz,
                BinWidthKHz = BinWidthHz / 1000.0,
                PassCount = PassCount,
                PassesPerSecond = PassesPerSecond,
                NoiseFloorDb = fallback,
                SourceLabel = sourceLabel
            };
        }

        private List<SweepPeak> FindPeaks()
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

                chosen.Add(idx);
                if (chosen.Count >= MaxPeaks)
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
                    DutyCycle = _totalWeight > 0f ? Math.Clamp(_presentWeight[idx] / _totalWeight, 0.0, 1.0) : 0.0
                });
            }
            return peaks;
        }
    }

    /// <summary>
    /// Generates synthetic firmware sweep blocks so sweep mode can be exercised without a HackRF:
    /// two steady carriers plus key-fob style bursts at 315 MHz and 433.92 MHz that are only on part of the time.
    /// </summary>
    public sealed class SweepSignalSimulator
    {
        private readonly Random _rng = new();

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

            var active = tones.FindAll(t => Math.Abs(t.FreqMHz - loMHz) < SweepSpectrumAssembler.SweepSampleRateMHz / 2);
            for (int n = 10; n < SweepSpectrumAssembler.SamplesPerBlock; n++)
            {
                double i = Gaussian() * 2.0;
                double q = Gaussian() * 2.0;
                foreach (var t in active)
                {
                    double phase = 2.0 * Math.PI * (t.FreqMHz - loMHz) / SweepSpectrumAssembler.SweepSampleRateMHz * n;
                    i += t.Amplitude * Math.Cos(phase);
                    q += t.Amplitude * Math.Sin(phase);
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
