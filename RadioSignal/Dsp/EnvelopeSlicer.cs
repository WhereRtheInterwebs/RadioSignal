using System;
using System.Buffers;
using System.Collections.Generic;
using RadioSignal.Models;

namespace RadioSignal.Dsp
{
    public enum TriggerMode
    {
        Auto,
        Normal,
        Single
    }

    public enum DemodulationMode
    {
        Auto,
        AmOok,
        FmFsk
    }

    /// <summary>
    /// Represents a single high or low pulse interval extracted by the hysteresis slicer at full decimated sample resolution.
    /// </summary>
    public readonly record struct PulseSymbol(
        bool IsHigh,
        double DurationUs,
        double StartTimeMs,
        double EndTimeMs,
        int SampleCount);

    /// <summary>
    /// Complete result of slicing &amp; oscilloscope triggering on a capture buffer.
    /// </summary>
    public sealed class SlicerResult
    {
        public DemodulationMode ActiveDemodulation { get; init; } = DemodulationMode.AmOok;
        public string YUnit { get; init; } = "dB";
        public bool Triggered { get; init; }
        public double NoiseFloorDb { get; init; }
        public double PeakPowerDb { get; init; }
        public double SnrDb => Math.Max(0, Math.Round(PeakPowerDb - NoiseFloorDb, 1));
        public double HighThresholdDb { get; init; }
        public double LowThresholdDb { get; init; }
        public double FskDeviationKHz { get; init; }
        public double FskCenterOffsetKHz { get; init; }
        public double FskMarkFreqKHz { get; init; }
        public double FskSpaceFreqKHz { get; init; }

        /// <summary>
        /// Bit length (µs) of fast FSK detected in the frame, whose slicing then follows it instead of the default
        /// smoothing and glitch filter; 0 when none was detected.
        /// </summary>
        public double FskSymbolUs { get; init; }
        public double BurstStartMs { get; init; }
        public double BurstEndMs { get; init; }
        public double EffectiveSampleRateHz { get; init; }

        /// <summary>
        /// Peak-preserving decimated envelope of the entire capture buffer (for overview chart).
        /// </summary>
        public ChartData[] FullCaptureEnvelope { get; init; } = Array.Empty<ChartData>();

        /// <summary>
        /// Clean digital logic trace synchronized with FullCaptureEnvelope across the entire capture buffer.
        /// </summary>
        public ChartData[] FullDigitalSlicerTrace { get; init; } = Array.Empty<ChartData>();

        /// <summary>
        /// High-resolution envelope of the isolated/triggered burst window (locked onto the code).
        /// </summary>
        public ChartData[] BurstWindowEnvelope { get; init; } = Array.Empty<ChartData>();

        /// <summary>
        /// Clean digital logic trace (High/Low levels mapped onto dB axis) synchronized with BurstWindowEnvelope.
        /// </summary>
        public ChartData[] DigitalSlicerTrace { get; init; } = Array.Empty<ChartData>();

        /// <summary>
        /// The analog trace the charts above are bucketed from, one value per decimated sample (smoothed envelope dB,
        /// or AFC-centred FSK kHz), sample i at i / <see cref="EffectiveSampleRateHz"/>. Lets a zoomed chart show
        /// real samples (<see cref="ChartDetail.SpliceVisibleDetail"/>). Null when the buffer is longer than
        /// <see cref="MaxAnalogTraceSamples"/>.
        /// </summary>
        public float[]? AnalogTrace { get; init; }

        /// <summary>Longest buffer whose <see cref="AnalogTrace"/> is kept (16 MB of floats).</summary>
        public const int MaxAnalogTraceSamples = 4_000_000;

        internal static float[]? CopyAnalogTrace(ReadOnlySpan<float> values) =>
            values.Length is > 0 and <= MaxAnalogTraceSamples ? values.ToArray() : null;

        /// <summary>
        /// Full-resolution pulse and gap durations extracted from the decimated envelope.
        /// </summary>
        public PulseSymbol[] Pulses { get; init; } = Array.Empty<PulseSymbol>();
    }

    /// <summary>
    /// High-resolution Envelope Detector, Oscilloscope Trigger, Burst Isolator, and Schmitt-Trigger Hysteresis Slicer.
    /// </summary>
    public sealed class EnvelopeSlicer
    {
        /// <summary>
        /// Point budget for the Full Capture overview traces. High enough (~50 µs per point on a 200 ms window)
        /// that the analog trace still lines up with the edge-exact digital trace when the user zooms in.
        /// </summary>
        public const int FullCaptureChartPoints = 4000;

        /// <summary>
        /// Processes pre-computed decimated envelope power (dB) or complex samples into isolated bursts,
        /// Schmitt-trigger sliced digital pulses, and high-resolution oscilloscope chart traces.
        /// </summary>
        public SlicerResult ProcessEnvelopeDb(
            ReadOnlySpan<float> rawPowerDb,
            double effectiveSampleRateHz,
            double? manualTriggerDb = null,
            double hysteresisDb = 2.5,
            double minPulseUs = 80.0,
            double preTriggerMs = 1.5,
            double zoomWindowMs = 30.0,
            int chartPoints = 1200)
        {
            int n = rawPowerDb.Length;
            if (n == 0 || effectiveSampleRateHz <= 0 || double.IsNaN(effectiveSampleRateHz) || double.IsInfinity(effectiveSampleRateHz))
            {
                return new SlicerResult { EffectiveSampleRateHz = Math.Max(1.0, effectiveSampleRateHz) };
            }

            var smoothedDb = ArrayPool<float>.Shared.Rent(n);
            try
            {
                // 1. Apply a short matched moving-average filter (~24 µs) to smooth carrier/noise ripple while keeping 300µs pulse edges sharp
                int smoothWindow = Math.Clamp((int)Math.Round(effectiveSampleRateHz * 24e-6), 1, 20);
                if (smoothWindow <= 1)
                {
                    rawPowerDb.CopyTo(smoothedDb);
                }
                else
                {
                    double runningSum = 0;
                    for (int i = 0; i < n; i++)
                    {
                        runningSum += rawPowerDb[i];
                        if (i >= smoothWindow)
                            runningSum -= rawPowerDb[i - smoothWindow];
                        int count = Math.Min(i + 1, smoothWindow);
                        smoothedDb[i] = (float)(runningSum / count);
                    }
                }

                // 2. Measure Noise Floor, Noise Ripple (Spread), and Sustained Signal Peak
                var (noiseFloorDb, noiseCeilingDb, peakPowerDb, maxSampleIdx) = AnalyzeEnvelopeStatistics(smoothedDb.AsSpan(0, n));
                double snrDb = Math.Max(0.0, peakPowerDb - noiseFloorDb);
                double noiseRippleDb = Math.Max(0.8, noiseCeilingDb - noiseFloorDb);

                // 3. Determine whether a real signal burst is present above the noise ceiling
                bool signalPresent = manualTriggerDb.HasValue
                    ? peakPowerDb >= manualTriggerDb.Value
                    : (snrDb >= Math.Max(4.5, noiseRippleDb * 2.2) && (peakPowerDb - noiseCeilingDb) >= 2.2);

                double highThresholdDb;
                double lowThresholdDb;

                if (manualTriggerDb.HasValue)
                {
                    highThresholdDb = manualTriggerDb.Value;
                    lowThresholdDb = highThresholdDb - Math.Clamp(hysteresisDb, 0.5, 12.0);

                    // Ensure LowThreshold never falls below the background noise floor + 1 dB,
                    // yet keep at least 0.5 dB hysteresis below highThresholdDb
                    double minSafeLowDb = Math.Min(highThresholdDb - 0.5, noiseFloorDb + 1.0);
                    if (lowThresholdDb < minSafeLowDb)
                        lowThresholdDb = minSafeLowDb;
                }
                else if (signalPresent)
                {
                    // Place Schmitt trigger at ~45% of SNR above noise floor,
                    // but clamp to at most 5.5 dB below the sustained peak power to avoid measuring filter ringing tails when SNR is high.
                    double headroomFactor = snrDb >= 14.0 ? 0.45 : 0.48;
                    double centerDb = Math.Max(noiseFloorDb + snrDb * headroomFactor, peakPowerDb - 5.5);
                    double halfHyst = Math.Clamp(snrDb * 0.08, 1.0, 2.2);
                    highThresholdDb = centerDb + halfHyst;
                    lowThresholdDb = centerDb - halfHyst;

                    // Ensure HighThreshold is always safely above the noise grass ceiling
                    if (highThresholdDb < noiseCeilingDb + 1.8)
                        highThresholdDb = noiseCeilingDb + 1.8;
                    if (lowThresholdDb < noiseFloorDb + 1.0)
                        lowThresholdDb = noiseFloorDb + 1.0;
                }
                else
                {
                    // Pure noise: park threshold safely above the noise ceiling so noise never false-triggers
                    highThresholdDb = Math.Max(noiseFloorDb + 6.0, noiseCeilingDb + 3.0);
                    lowThresholdDb = highThresholdDb - 2.0;
                }

                // 4. Run Schmitt-Trigger Slicer with glitch rejection at full decimated sample resolution
                int minGlitchSamples = Math.Max(1, (int)Math.Round((minPulseUs * 1e-6) * effectiveSampleRateHz));
                int minNotchSamples = Math.Max(minGlitchSamples, (int)Math.Round(130e-6 * effectiveSampleRateHz));
                var digitalState = ArrayPool<bool>.Shared.Rent(n);
                try
                {
                    bool state = false;
                    for (int i = 0; i < n; i++)
                    {
                        float val = smoothedDb[i];
                        if (!state && val >= highThresholdDb)
                            state = true;
                        else if (state && val <= lowThresholdDb)
                            state = false;

                        digitalState[i] = state;
                    }

                    // Glitch suppression pass: remove any state blips shorter than minGlitchSamples,
                    // and bridge narrow carrier dropouts (LOW notches < ~130 µs inside HIGH marks)
                    SuppressGlitches(digitalState.AsSpan(0, n), minGlitchSamples, minNotchSamples);

                    // 5. Find the first and last sliced HIGH pulse in the capture
                    int firstHighIdx = -1;
                    int lastHighIdx = -1;
                    int highPulseCount = 0;
                    bool prevHigh = false;

                    for (int i = 0; i < n; i++)
                    {
                        bool isH = digitalState[i];
                        if (isH)
                        {
                            if (firstHighIdx < 0)
                                firstHighIdx = i;
                            lastHighIdx = i;
                            if (!prevHigh)
                                highPulseCount++;
                        }
                        prevHigh = isH;
                    }

                    bool triggered = signalPresent &&
                                     firstHighIdx >= 0 &&
                                     highPulseCount >= 4 &&
                                     (lastHighIdx - firstHighIdx) >= minGlitchSamples * 3;

                    int preTriggerSamples = (int)Math.Round((preTriggerMs * 1e-3) * effectiveSampleRateHz);
                    int zoomSamples = Math.Max(256, (int)Math.Round((zoomWindowMs * 1e-3) * effectiveSampleRateHz));

                    // 6. Extract High-Resolution PulseSymbols across the full buffer (0..n-1) so leading/trailing silence is preserved
                    // and the decoder can distinguish true packet boundaries from buffer-edge truncations.
                    var pulses = (firstHighIdx >= 0 && highPulseCount >= 4)
                        ? ExtractPulses(
                            digitalState.AsSpan(0, n),
                            0,
                            n - 1,
                            effectiveSampleRateHz)
                        : Array.Empty<PulseSymbol>();

                    int triggerHighIdx = firstHighIdx;
                    if (pulses.Length >= 7)
                    {
                        for (int pIdx = 0; pIdx < pulses.Length; pIdx++)
                        {
                            if (!pulses[pIdx].IsHigh) continue;
                            double windowLimitMs = pulses[pIdx].StartTimeMs + 50.0;
                            int nearbyHighCount = 1;
                            for (int k = pIdx + 1; k < pulses.Length && pulses[k].StartTimeMs <= windowLimitMs; k++)
                            {
                                if (pulses[k].IsHigh)
                                    nearbyHighCount++;
                            }
                            if (nearbyHighCount >= 4)
                            {
                                triggerHighIdx = Math.Clamp((int)Math.Round((pulses[pIdx].StartTimeMs * 1e-3) * effectiveSampleRateHz), 0, n - 1);
                                break;
                            }
                        }
                    }

                    int burstStartIdx;
                    int burstEndIdx;

                    if (triggerHighIdx >= 0)
                    {
                        // Lock zoom window onto the first burst rising edge!
                        burstStartIdx = Math.Max(0, triggerHighIdx - preTriggerSamples);
                        burstEndIdx = Math.Min(n - 1, burstStartIdx + zoomSamples);
                    }
                    else
                    {
                        // Even when not triggered, zoom into a 30ms window around the highest peak so the chart is ALWAYS high-resolution!
                        burstStartIdx = Math.Clamp(maxSampleIdx - preTriggerSamples, 0, Math.Max(0, n - zoomSamples));
                        burstEndIdx = Math.Min(n - 1, burstStartIdx + zoomSamples);
                    }

                    // 7. Build High-Resolution ChartData for Full Capture and Zoomed Burst Window
                    var fullChart = BuildPeakPreservingChart(
                        smoothedDb.AsSpan(0, n),
                        0,
                        n - 1,
                        effectiveSampleRateHz,
                        FullCaptureChartPoints);

                    var burstChart = BuildPeakPreservingChart(
                        smoothedDb.AsSpan(0, n),
                        burstStartIdx,
                        burstEndIdx,
                        effectiveSampleRateHz,
                        chartPoints);

                    // Map Digital Slicer Trace from NoiseFloorDb (LOW = 0) to PeakPowerDb (HIGH = 1)
                    // so it aligns visually from the bottom to the top of the analog pulses!
                    var digitalTrace = BuildDigitalTraceChart(
                        digitalState.AsSpan(0, n),
                        burstStartIdx,
                        burstEndIdx,
                        effectiveSampleRateHz,
                        lowLevelDb: noiseFloorDb,
                        highLevelDb: Math.Max(highThresholdDb + 2.0, peakPowerDb),
                        maxPoints: chartPoints);

                    var fullDigitalTrace = BuildDigitalTraceChart(
                        digitalState.AsSpan(0, n),
                        0,
                        n - 1,
                        effectiveSampleRateHz,
                        lowLevelDb: noiseFloorDb,
                        highLevelDb: Math.Max(highThresholdDb + 2.0, peakPowerDb),
                        maxPoints: FullCaptureChartPoints);

                    return new SlicerResult
                    {
                        Triggered = triggered,
                        NoiseFloorDb = Math.Round(noiseFloorDb, 1),
                        PeakPowerDb = Math.Round(peakPowerDb, 1),
                        HighThresholdDb = Math.Round(highThresholdDb, 1),
                        LowThresholdDb = Math.Round(lowThresholdDb, 1),
                        BurstStartMs = Math.Round(burstStartIdx * 1000.0 / effectiveSampleRateHz, 2),
                        BurstEndMs = Math.Round(burstEndIdx * 1000.0 / effectiveSampleRateHz, 2),
                        EffectiveSampleRateHz = effectiveSampleRateHz,
                        FullCaptureEnvelope = fullChart,
                        FullDigitalSlicerTrace = fullDigitalTrace,
                        BurstWindowEnvelope = burstChart,
                        DigitalSlicerTrace = digitalTrace,
                        AnalogTrace = SlicerResult.CopyAnalogTrace(smoothedDb.AsSpan(0, n)),
                        Pulses = pulses
                    };
                }
                finally
                {
                    ArrayPool<bool>.Shared.Return(digitalState);
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(smoothedDb);
            }
        }

        public SlicerResult Process(
            ReadOnlySpan<ComplexF> decimatedSamples,
            double effectiveSampleRateHz,
            double? manualTriggerDb = null,
            double hysteresisDb = 2.5,
            double minPulseUs = 80.0,
            double preTriggerMs = 1.5,
            double maxBurstGapMs = 25.0,
            int chartPoints = 1200)
        {
            int n = decimatedSamples.Length;
            if (n == 0) return new SlicerResult { EffectiveSampleRateHz = effectiveSampleRateHz };

            var powerDb = ArrayPool<float>.Shared.Rent(n);
            try
            {
                for (int i = 0; i < n; i++)
                {
                    float magSq = decimatedSamples[i].MagnitudeSquared;
                    powerDb[i] = 10f * MathF.Log10(magSq + 1e-6f) + 20f;
                }

                return ProcessEnvelopeDb(
                    powerDb.AsSpan(0, n),
                    effectiveSampleRateHz,
                    manualTriggerDb,
                    hysteresisDb,
                    minPulseUs,
                    preTriggerMs,
                    zoomWindowMs: 30.0,
                    chartPoints: chartPoints);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(powerDb);
            }
        }

        /// <summary>
        /// Analyzes the envelope distribution using CFAR (Constant False Alarm Rate) lower-tail statistics:
        /// - NoiseFloorDb: Quiet background baseline (immune to bursts filling 95%+ of the capture buffer)
        /// - NoiseCeilingDb: Top of background noise grass
        /// - PeakPowerDb: Sustained flat-top height of the loudest pulses
        /// </summary>
        internal static (double NoiseFloorDb, double NoiseCeilingDb, double PeakDb, int MaxSampleIdx) AnalyzeEnvelopeStatistics(
            ReadOnlySpan<float> dbValues)
        {
            int len = dbValues.Length;
            if (len < 32)
                return (15.0, 17.0, 15.0, 0);

            int maxIdx = 0;
            float absMax = float.MinValue;
            for (int i = 0; i < len; i++)
            {
                if (dbValues[i] > absMax)
                {
                    absMax = dbValues[i];
                    maxIdx = i;
                }
            }

            int numBlocks = Math.Clamp(len / 128, 16, 64);
            int blockLen = len / numBlocks;
            int sortLen = Math.Min(blockLen, 256);

            var blockLow = ArrayPool<float>.Shared.Rent(numBlocks);
            var blockMedians = ArrayPool<float>.Shared.Rent(numBlocks);
            var blockP92 = ArrayPool<float>.Shared.Rent(numBlocks);
            var scratch = ArrayPool<float>.Shared.Rent(sortLen);

            try
            {
                for (int b = 0; b < numBlocks; b++)
                {
                    int start = b * blockLen;
                    if (sortLen == blockLen)
                    {
                        dbValues.Slice(start, blockLen).CopyTo(scratch.AsSpan(0, blockLen));
                    }
                    else
                    {
                        double step = (double)blockLen / sortLen;
                        for (int k = 0; k < sortLen; k++)
                        {
                            scratch[k] = dbValues[start + (int)(k * step)];
                        }
                    }
                    Array.Sort(scratch, 0, sortLen);

                    blockLow[b] = scratch[(int)(sortLen * 0.15)];
                    blockMedians[b] = scratch[sortLen / 2];
                    blockP92[b] = scratch[(int)(sortLen * 0.92)];
                }

                Array.Sort(blockLow, 0, numBlocks);
                Array.Sort(blockMedians, 0, numBlocks);
                Array.Sort(blockP92, 0, numBlocks);

                // Even when a continuous pulse train fills 95% of the buffer, every OOK block is OFF for >=25% of each bit,
                // so the 25th percentile of block 15th-percentiles (or 15th percentile of block medians) is always true background noise.
                double p05NoiseDb = blockLow[(int)(numBlocks * 0.05)];
                double noiseFloorDb = Math.Min(
                    blockMedians[(int)(numBlocks * 0.15)],
                    blockLow[(int)(numBlocks * 0.35)]);

                // Estimate noise grass ceiling from the uncontaminated lower noise tail plus quietest blocks
                double lowerTailSpread = Math.Max(0.4, noiseFloorDb - p05NoiseDb);
                double quietBlockP92 = blockP92[(int)(numBlocks * 0.08)];
                double noiseCeilingDb = Math.Min(
                    noiseFloorDb + Math.Clamp(lowerTailSpread * 2.8, 1.2, 3.8),
                    Math.Max(noiseFloorDb + 1.2, quietBlockP92));

                // Sustained pulse top is the highest block's 92nd percentile (or near absMax if short burst)
                double pulsePeakDb = Math.Max(blockP92[numBlocks - 1], absMax - 0.8);

                // Check local trough in the active window surrounding the burst peak (maxIdx)
                // to prevent global silence (0 dB / -40 dB quiet periods) in long captures from dragging
                // the Schmitt trigger threshold below the receiver's local thermal noise floor during the burst.
                int peakWindowLen = Math.Min(len, Math.Max(sortLen, blockLen));
                int peakStart = Math.Clamp(maxIdx - peakWindowLen / 2, 0, Math.Max(0, len - peakWindowLen));
                int peakSortLen = Math.Min(peakWindowLen, sortLen);
                double pStep = (double)peakWindowLen / peakSortLen;
                for (int k = 0; k < peakSortLen; k++)
                {
                    scratch[k] = dbValues[peakStart + (int)(k * pStep)];
                }
                Array.Sort(scratch, 0, peakSortLen);
                double localBurstTroughDb = scratch[(int)(peakSortLen * 0.15)];

                if (localBurstTroughDb > noiseFloorDb + 2.5 && localBurstTroughDb < pulsePeakDb - 4.5)
                {
                    noiseFloorDb = localBurstTroughDb;
                    noiseCeilingDb = Math.Max(noiseCeilingDb, noiseFloorDb + 1.2);
                }

                return (noiseFloorDb, Math.Max(noiseFloorDb + 0.8, noiseCeilingDb), Math.Max(noiseFloorDb, pulsePeakDb), maxIdx);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(blockLow);
                ArrayPool<float>.Shared.Return(blockMedians);
                ArrayPool<float>.Shared.Return(blockP92);
                ArrayPool<float>.Shared.Return(scratch);
            }
        }

        internal static void SuppressGlitches(Span<bool> states, int minRunSamples, int minLowNotchSamples = 0)
        {
            if (minRunSamples <= 1 || states.Length == 0) return;

            int effectiveLowMin = Math.Max(minRunSamples, minLowNotchSamples);

            var runs = new List<(bool High, int Len)>(256);
            int runStart = 0;
            for (int i = 1; i <= states.Length; i++)
            {
                if (i == states.Length || states[i] != states[runStart])
                {
                    runs.Add((states[runStart], i - runStart));
                    runStart = i;
                }
            }

            // Heal the shortest glitches first, so a 1-sample dropout inside a mark merges back into that mark
            // before the (now longer) neighbouring runs are judged. A single greedy left-to-right pass is
            // order-dependent and can leave 1-sample spikes or swallow a real pulse.
            // The first and last runs are never flipped, since they may be truncated by the buffer edges.
            int limit = 1;
            while (true)
            {
                var merged = new List<(bool High, int Len)>(runs.Count);
                bool changed = false;
                int nextLimit = int.MaxValue;

                for (int i = 0; i < runs.Count; i++)
                {
                    var run = runs[i];
                    bool interior = merged.Count > 0 && i < runs.Count - 1;
                    int minRequired = run.High ? minRunSamples : effectiveLowMin;

                    if (interior && run.Len < minRequired)
                    {
                        if (run.Len <= limit)
                        {
                            var prev = merged[^1];
                            merged[^1] = (prev.High, prev.Len + run.Len + runs[i + 1].Len);
                            i++;
                            changed = true;
                            continue;
                        }
                        nextLimit = Math.Min(nextLimit, run.Len);
                    }
                    merged.Add(run);
                }

                runs = merged;
                if (!changed)
                {
                    if (nextLimit == int.MaxValue) break;
                    limit = nextLimit;
                }
            }

            int idx = 0;
            foreach (var run in runs)
            {
                states.Slice(idx, run.Len).Fill(run.High);
                idx += run.Len;
            }
        }

        internal static PulseSymbol[] ExtractPulses(
            ReadOnlySpan<bool> states,
            int startIdx,
            int endIdx,
            double sampleRateHz)
        {
            if (startIdx >= endIdx || states.IsEmpty)
                return Array.Empty<PulseSymbol>();

            var list = new List<PulseSymbol>(128);
            bool current = states[startIdx];
            int runStart = startIdx;
            double usPerSample = 1_000_000.0 / sampleRateHz;
            double msPerSample = 1_000.0 / sampleRateHz;

            for (int i = startIdx + 1; i <= endIdx; i++)
            {
                if (states[i] != current)
                {
                    int count = i - runStart;
                    list.Add(new PulseSymbol(
                        IsHigh: current,
                        DurationUs: count * usPerSample,
                        StartTimeMs: runStart * msPerSample,
                        EndTimeMs: i * msPerSample,
                        SampleCount: count));

                    current = states[i];
                    runStart = i;
                }
            }

            int finalCount = (endIdx + 1) - runStart;
            if (finalCount > 0)
            {
                list.Add(new PulseSymbol(
                    IsHigh: current,
                    DurationUs: finalCount * usPerSample,
                    StartTimeMs: runStart * msPerSample,
                    EndTimeMs: (endIdx + 1) * msPerSample,
                    SampleCount: finalCount));
            }

            return list.ToArray();
        }

        private static ChartData[] BuildPeakPreservingChart(
            ReadOnlySpan<float> dbValues,
            int startIdx,
            int endIdx,
            double sampleRateHz,
            int maxPoints)
        {
            int spanLen = endIdx - startIdx + 1;
            if (spanLen <= 0) return Array.Empty<ChartData>();

            int bucketSize = Math.Max(1, spanLen / maxPoints);
            int outCount = spanLen / bucketSize;
            if (outCount == 0) outCount = 1;

            var chart = new ChartData[outCount];
            double msPerSample = 1000.0 / sampleRateHz;

            for (int i = 0; i < outCount; i++)
            {
                int bStart = startIdx + i * bucketSize;
                int bEnd = Math.Min(endIdx, bStart + bucketSize - 1);

                float maxVal = float.MinValue;
                for (int j = bStart; j <= bEnd; j++)
                {
                    if (dbValues[j] > maxVal)
                        maxVal = dbValues[j];
                }

                chart[i] = new ChartData
                {
                    x = Math.Round(bStart * msPerSample, 3),
                    y = Math.Round(maxVal, 2)
                };
            }

            return chart;
        }

        internal static ChartData[] BuildDigitalTraceChart(
            ReadOnlySpan<bool> states,
            int startIdx,
            int endIdx,
            double sampleRateHz,
            double lowLevelDb,
            double highLevelDb,
            int maxPoints,
            ReadOnlySpan<bool> carrierGate = default,
            double idleLevelDb = 0.0)
        {
            int spanLen = endIdx - startIdx + 1;
            if (spanLen <= 0) return Array.Empty<ChartData>();

            double msPerSample = 1000.0 / sampleRateHz;
            bool hasGate = !carrierGate.IsEmpty;

            // Edge-exact trace: emit a vertical step at every true transition so long windows (e.g. 200 ms Full view)
            // never merge short gaps into neighbouring pulses the way fixed-width OR buckets do.
            var edgeChart = TryBuildEdgeExactTrace(states, startIdx, endIdx, msPerSample, lowLevelDb, highLevelDb, carrierGate, idleLevelDb);
            if (edgeChart != null)
                return edgeChart;

            int bucketSize = Math.Max(1, spanLen / maxPoints);
            int outCount = spanLen / bucketSize;
            if (outCount == 0) outCount = 1;

            var chart = new ChartData[outCount];

            for (int i = 0; i < outCount; i++)
            {
                int bStart = startIdx + i * bucketSize;
                int bEnd = Math.Min(endIdx, bStart + bucketSize - 1);

                if (hasGate)
                {
                    bool anyCarrier = false;
                    for (int j = bStart; j <= bEnd; j++)
                    {
                        if (carrierGate[j])
                        {
                            anyCarrier = true;
                            break;
                        }
                    }

                    if (!anyCarrier)
                    {
                        chart[i] = new ChartData
                        {
                            x = Math.Round(bStart * msPerSample, 3),
                            y = Math.Round(idleLevelDb, 2)
                        };
                        continue;
                    }
                }

                // Use peak-preserving OR logic for small buckets so narrow sliced pulses are never hidden by bucket averaging
                bool isHigh = false;
                for (int j = bStart; j <= bEnd; j++)
                {
                    if (states[j])
                    {
                        isHigh = true;
                        break;
                    }
                }

                chart[i] = new ChartData
                {
                    x = Math.Round(bStart * msPerSample, 3),
                    y = Math.Round(isHigh ? highLevelDb : lowLevelDb, 2)
                };
            }

            return chart;
        }

        // Upper bound on chart points for the edge-exact trace; denser (noise-chatter) traces fall back to bucketing.
        internal const int MaxEdgeTracePoints = 40_000;

        private static ChartData[]? TryBuildEdgeExactTrace(
            ReadOnlySpan<bool> states,
            int startIdx,
            int endIdx,
            double msPerSample,
            double lowLevelDb,
            double highLevelDb,
            ReadOnlySpan<bool> carrierGate,
            double idleLevelDb)
        {
            bool hasGate = !carrierGate.IsEmpty;
            double low = Math.Round(lowLevelDb, 2);
            double high = Math.Round(highLevelDb, 2);
            double idle = Math.Round(idleLevelDb, 2);

            double LevelAt(int i, ReadOnlySpan<bool> s, ReadOnlySpan<bool> g) =>
                hasGate && !g[i] ? idle : (s[i] ? high : low);

            var points = new List<ChartData>(256);
            double level = LevelAt(startIdx, states, carrierGate);
            points.Add(new ChartData { x = Math.Round(startIdx * msPerSample, 3), y = level });

            for (int i = startIdx + 1; i <= endIdx; i++)
            {
                double next = LevelAt(i, states, carrierGate);
                if (next == level) continue;

                double x = Math.Round(i * msPerSample, 3);
                points.Add(new ChartData { x = x, y = level });
                points.Add(new ChartData { x = x, y = next });
                level = next;

                if (points.Count > MaxEdgeTracePoints)
                    return null;
            }

            points.Add(new ChartData { x = Math.Round((endIdx + 1) * msPerSample, 3), y = level });
            return points.ToArray();
        }
    }
}
