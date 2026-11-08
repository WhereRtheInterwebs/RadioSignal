using System;
using System.Buffers;
using System.Collections.Generic;
using RadioSignal.Models;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// High-speed Quadrature Polar FM Discriminator, Automatic Frequency Control (AFC) Estimator,
    /// Power-Gated Squelch, and 2-FSK / GFSK Schmitt-Trigger Slicer.
    /// </summary>
    public sealed class FmDemodulator
    {
        public SlicerResult ProcessFsk(
            ReadOnlySpan<ComplexF> decimatedSamples,
            ReadOnlySpan<float> rawPowerDb,
            double effectiveSampleRateHz,
            bool invertPolarity = false,
            double? manualTriggerKHz = null,
            double hysteresisKHz = 3.0,
            double minPulseUs = 80.0,
            double preTriggerMs = 1.5,
            double zoomWindowMs = 30.0,
            int chartPoints = 1200)
        {
            int n = Math.Min(decimatedSamples.Length, rawPowerDb.Length);
            if (n < 8 || effectiveSampleRateHz <= 0 || double.IsNaN(effectiveSampleRateHz) || double.IsInfinity(effectiveSampleRateHz))
            {
                return new SlicerResult
                {
                    ActiveDemodulation = DemodulationMode.FmFsk,
                    YUnit = "kHz",
                    EffectiveSampleRateHz = Math.Max(1.0, effectiveSampleRateHz)
                };
            }

            var smoothedPowerDb = ArrayPool<float>.Shared.Rent(n);
            var carrierGate = ArrayPool<bool>.Shared.Rent(n);
            var rawFreqKHz = ArrayPool<float>.Shared.Rent(n);
            var smoothedFreqKHz = ArrayPool<float>.Shared.Rent(n);
            var digitalState = ArrayPool<bool>.Shared.Rent(n);

            try
            {
                // 1. Smooth RF power envelope (~24 µs window) to establish carrier squelch gate
                int powerSmoothWin = Math.Clamp((int)Math.Round(effectiveSampleRateHz * 24e-6), 1, 24);
                if (powerSmoothWin <= 1)
                {
                    rawPowerDb.Slice(0, n).CopyTo(smoothedPowerDb);
                }
                else
                {
                    double sumP = 0;
                    for (int i = 0; i < n; i++)
                    {
                        sumP += rawPowerDb[i];
                        if (i >= powerSmoothWin)
                            sumP -= rawPowerDb[i - powerSmoothWin];
                        smoothedPowerDb[i] = (float)(sumP / Math.Min(i + 1, powerSmoothWin));
                    }
                }

                // 2. Measure RF envelope noise floor & peak power
                var (noiseFloorDb, noiseCeilingDb, peakPowerDb, maxSampleIdx) =
                    EnvelopeSlicer.AnalyzeEnvelopeStatistics(smoothedPowerDb.AsSpan(0, n));

                // If an FSK burst fills >85% of the buffer (constant envelope), block medians can be elevated;
                // check the 3rd percentile of subsampled power to catch brief lead-in/lead-out silence.
                if (peakPowerDb - noiseFloorDb < 6.0 && n >= 64)
                {
                    int subCount = Math.Min(n, 512);
                    var subScratch = ArrayPool<float>.Shared.Rent(subCount);
                    try
                    {
                        double step = (double)n / subCount;
                        for (int k = 0; k < subCount; k++)
                            subScratch[k] = smoothedPowerDb[(int)(k * step)];
                        Array.Sort(subScratch, 0, subCount);
                        double p03 = subScratch[(int)(subCount * 0.03)];
                        if (peakPowerDb - p03 >= 6.0)
                        {
                            noiseFloorDb = p03;
                            noiseCeilingDb = Math.Min(peakPowerDb - 3.0, noiseFloorDb + 2.5);
                        }
                    }
                    finally
                    {
                        ArrayPool<float>.Shared.Return(subScratch);
                    }
                }

                double snrDb = Math.Max(0.0, peakPowerDb - noiseFloorDb);
                bool carrierPresent = snrDb >= 5.0 || peakPowerDb >= 32.0;
                double squelchThresholdDb = snrDb >= 5.0
                    ? Math.Max(noiseCeilingDb + 1.5, noiseFloorDb + snrDb * 0.35)
                    : peakPowerDb - 6.0;

                int activeCarrierSamples = 0;
                for (int i = 0; i < n; i++)
                {
                    bool active = carrierPresent && smoothedPowerDb[i] >= squelchThresholdDb;
                    carrierGate[i] = active;
                    if (active) activeCarrierSamples++;
                }

                // Bridge short amplitude dips (< 450 µs) inside an FSK burst caused by filter zero-crossings
                int bridgeSamples = Math.Max(2, (int)Math.Round(450e-6 * effectiveSampleRateHz));
                BridgeCarrierDips(carrierGate.AsSpan(0, n), bridgeSamples);

                // Suppress isolated < 80 µs noise spikes in carrierGate
                int minGateSamples = Math.Max(2, (int)Math.Round(Math.Max(60.0, minPulseUs) * 1e-6 * effectiveSampleRateHz));
                EnvelopeSlicer.SuppressGlitches(carrierGate.AsSpan(0, n), minGateSamples);

                // 3. Quadrature Polar Discriminator: f_inst(kHz) = atan2(Q_n*I_{n-1} - I_n*Q_{n-1}, I_n*I_{n-1} + Q_n*Q_{n-1}) * Fs / (2*pi*1000)
                float radToKHz = (float)(effectiveSampleRateHz / (2.0 * Math.PI * 1000.0));
                float polaritySign = invertPolarity ? -1f : 1f;

                rawFreqKHz[0] = 0f;
                for (int i = 1; i < n; i++)
                {
                    if (!carrierGate[i] || !carrierGate[i - 1])
                    {
                        rawFreqKHz[i] = 0f;
                        continue;
                    }

                    // The smoothed gate lags the real carrier edges, so its last few samples can be pure noise,
                    // whose phase step reads as a random +/- hundreds of kHz spike. Hold the last good frequency instead.
                    if (rawPowerDb[i] < squelchThresholdDb || rawPowerDb[i - 1] < squelchThresholdDb)
                    {
                        rawFreqKHz[i] = rawFreqKHz[i - 1];
                        continue;
                    }

                    ComplexF cur = decimatedSamples[i];
                    ComplexF prev = decimatedSamples[i - 1];
                    float re = (cur.Real * prev.Real) + (cur.Imag * prev.Imag);
                    float im = (cur.Imag * prev.Real) - (cur.Real * prev.Imag);
                    rawFreqKHz[i] = MathF.Atan2(im, re) * radToKHz * polaritySign;
                }
                rawFreqKHz[0] = rawFreqKHz[1];

                // 4. Matched post-discriminator low-pass filter (~18 µs) within active carrier regions.
                // Fast FSK (bits shorter than the glitch filter allows, e.g. 80 kbit/s = 12.5 µs) would be flattened by
                // 18 µs of smoothing and erased by the glitch filter, so when the bursts sit on a regular fast bit grid,
                // both are scaled to that bit length instead.
                int freqSmoothWin = Math.Clamp((int)Math.Round(effectiveSampleRateHz * 18e-6), 1, 16);
                double effectiveMinPulseUs = minPulseUs;
                double symbolUs = EstimateFastSymbolUs(
                    rawFreqKHz.AsSpan(0, n), carrierGate.AsSpan(0, n), smoothedFreqKHz.AsSpan(0, n), effectiveSampleRateHz, minPulseUs);
                if (symbolUs > 0)
                {
                    double symbolSamples = symbolUs * 1e-6 * effectiveSampleRateHz;
                    freqSmoothWin = Math.Clamp((int)Math.Round(symbolSamples / 3.0), 1, 16);
                    effectiveMinPulseUs = symbolUs * 0.5;
                }
                SmoothWithinGate(rawFreqKHz.AsSpan(0, n), carrierGate.AsSpan(0, n), smoothedFreqKHz.AsSpan(0, n), freqSmoothWin);

                // 5. Estimate FSK Space (f_low), Mark (f_high), Center Offset (AFC), and Deviation (+/- kHz)
                var (spaceFreqKHz, markFreqKHz, centerOffsetKHz, deviationKHz, clusterSpreadKHz) =
                    EstimateFskClusters(smoothedFreqKHz.AsSpan(0, n), carrierGate.AsSpan(0, n));

                // Center active frequency samples around 0 kHz (AFC offset removal) so +Dev is Mark and -Dev is Space
                for (int i = 0; i < n; i++)
                {
                    if (carrierGate[i])
                    {
                        smoothedFreqKHz[i] -= (float)centerOffsetKHz;
                    }
                    else
                    {
                        smoothedFreqKHz[i] = 0f;
                    }
                }

                // 6. Determine FSK Schmitt-Trigger Thresholds in kHz (centered around 0 kHz after AFC)
                double highThreshKHz;
                double lowThreshKHz;

                if (manualTriggerKHz.HasValue)
                {
                    highThreshKHz = manualTriggerKHz.Value;
                    lowThreshKHz = highThreshKHz - Math.Clamp(hysteresisKHz, 0.5, 50.0);
                }
                else if (deviationKHz >= 1.0)
                {
                    double halfHyst = Math.Clamp(deviationKHz * 0.22, 0.5, 8.0);
                    highThreshKHz = halfHyst;
                    lowThreshKHz = -halfHyst;
                }
                else
                {
                    highThreshKHz = 2.5;
                    lowThreshKHz = -2.5;
                }

                // 7. Slice FSK frequency trajectory into digital states (gated by carrierGate)
                bool state = false;
                for (int i = 0; i < n; i++)
                {
                    if (!carrierGate[i])
                    {
                        state = false;
                        digitalState[i] = false;
                        continue;
                    }

                    float f = smoothedFreqKHz[i];
                    if (!state && f >= highThreshKHz)
                        state = true;
                    else if (state && f <= lowThreshKHz)
                        state = false;

                    digitalState[i] = state;
                }

                int minGlitchSamples = Math.Max(1, (int)Math.Round((effectiveMinPulseUs * 1e-6) * effectiveSampleRateHz));
                EnvelopeSlicer.SuppressGlitches(digitalState.AsSpan(0, n), minGlitchSamples);

                // Re-enforce carrier gate after glitch suppression so silence is always LOW
                int firstHighIdx = -1;
                int lastHighIdx = -1;
                int firstCarrierIdx = -1;
                int lastCarrierIdx = -1;
                int highPulseCount = 0;
                bool prevHigh = false;

                for (int i = 0; i < n; i++)
                {
                    if (carrierGate[i])
                    {
                        if (firstCarrierIdx < 0) firstCarrierIdx = i;
                        lastCarrierIdx = i;
                    }
                    else
                    {
                        digitalState[i] = false;
                    }

                    bool isH = digitalState[i];
                    if (isH)
                    {
                        if (firstHighIdx < 0) firstHighIdx = i;
                        lastHighIdx = i;
                        if (!prevHigh) highPulseCount++;
                    }
                    prevHigh = isH;
                }

                bool fskModulationDetected = carrierPresent &&
                                             deviationKHz >= 1.2 &&
                                             deviationKHz >= clusterSpreadKHz * 1.35 &&
                                             highPulseCount >= 4 &&
                                             firstHighIdx >= 0 &&
                                             (lastHighIdx - firstHighIdx) >= minGlitchSamples * 3;

                int pulseStartIdx = (firstCarrierIdx >= 0) ? firstCarrierIdx : 0;
                int pulseEndIdx = (lastCarrierIdx >= 0) ? lastCarrierIdx : n - 1;

                var rawPulses = (firstHighIdx >= 0 && highPulseCount >= 4)
                    ? EnvelopeSlicer.ExtractPulses(digitalState.AsSpan(0, n), pulseStartIdx, pulseEndIdx, effectiveSampleRateHz)
                    : Array.Empty<PulseSymbol>();

                // Suppress leading/trailing edge squelch transients (< minPulseUs * 0.5)
                double minValidPulseUs = symbolUs > 0 ? effectiveMinPulseUs : Math.Max(20.0, minPulseUs * 0.5);
                var pulses = (rawPulses.Length > 0 && rawPulses[0].DurationUs < minValidPulseUs && !rawPulses[0].IsHigh)
                    ? rawPulses.Skip(1).ToArray()
                    : rawPulses;

                if (pulses.Length > 0 && pulses[^1].DurationUs < minValidPulseUs && !pulses[^1].IsHigh)
                {
                    pulses = pulses.Take(pulses.Length - 1).ToArray();
                }

                int triggerBurstIdx = (firstCarrierIdx >= 0)
                    ? firstCarrierIdx
                    : ((pulses.Length > 0) ? (int)Math.Round((pulses[0].StartTimeMs * 1e-3) * effectiveSampleRateHz) : firstHighIdx);

                if (pulses.Length >= 7)
                {
                    for (int pIdx = 0; pIdx < pulses.Length; pIdx++)
                    {
                        double windowLimitMs = pulses[pIdx].StartTimeMs + 50.0;
                        int nearbyCount = 1;
                        for (int k = pIdx + 1; k < pulses.Length && pulses[k].StartTimeMs <= windowLimitMs; k++)
                        {
                            nearbyCount++;
                        }
                        if (nearbyCount >= 4)
                        {
                            triggerBurstIdx = Math.Clamp((int)Math.Round((pulses[pIdx].StartTimeMs * 1e-3) * effectiveSampleRateHz), 0, n - 1);
                            break;
                        }
                    }
                }

                int preTriggerSamples = (int)Math.Round((preTriggerMs * 1e-3) * effectiveSampleRateHz);
                int zoomSamples = Math.Max(256, (int)Math.Round((zoomWindowMs * 1e-3) * effectiveSampleRateHz));

                int burstStartIdx;
                int burstEndIdx;
                if (triggerBurstIdx >= 0)
                {
                    burstStartIdx = Math.Max(0, triggerBurstIdx - preTriggerSamples);
                    burstEndIdx = Math.Min(n - 1, burstStartIdx + zoomSamples);
                }
                else
                {
                    burstStartIdx = Math.Clamp(maxSampleIdx - preTriggerSamples, 0, Math.Max(0, n - zoomSamples));
                    burstEndIdx = Math.Min(n - 1, burstStartIdx + zoomSamples);
                }

                // Min and max per bucket (twice the point budget, same bucket width): both the +Mark and -Space
                // excursions inside a bucket are drawn, where keeping only the larger one drew a zigzag
                var fullChart = ChartDetail.BuildMinMaxChart(
                    smoothedFreqKHz.AsSpan(0, n),
                    0,
                    n - 1,
                    effectiveSampleRateHz,
                    EnvelopeSlicer.FullCaptureChartPoints * 2);

                var burstChart = ChartDetail.BuildMinMaxChart(
                    smoothedFreqKHz.AsSpan(0, n),
                    burstStartIdx,
                    burstEndIdx,
                    effectiveSampleRateHz,
                    chartPoints * 2);

                double slicerLowKHz = deviationKHz >= 1.0 ? -Math.Round(deviationKHz, 1) : -15.0;
                double slicerHighKHz = deviationKHz >= 1.0 ? Math.Round(deviationKHz, 1) : 15.0;

                var digitalTrace = EnvelopeSlicer.BuildDigitalTraceChart(
                    digitalState.AsSpan(0, n),
                    burstStartIdx,
                    burstEndIdx,
                    effectiveSampleRateHz,
                    lowLevelDb: slicerLowKHz,
                    highLevelDb: slicerHighKHz,
                    maxPoints: chartPoints,
                    carrierGate: carrierGate.AsSpan(0, n),
                    idleLevelDb: 0.0);

                var fullDigitalTrace = EnvelopeSlicer.BuildDigitalTraceChart(
                    digitalState.AsSpan(0, n),
                    0,
                    n - 1,
                    effectiveSampleRateHz,
                    lowLevelDb: slicerLowKHz,
                    highLevelDb: slicerHighKHz,
                    maxPoints: EnvelopeSlicer.FullCaptureChartPoints,
                    carrierGate: carrierGate.AsSpan(0, n),
                    idleLevelDb: 0.0);

                return new SlicerResult
                {
                    ActiveDemodulation = DemodulationMode.FmFsk,
                    YUnit = "kHz",
                    Triggered = fskModulationDetected,
                    NoiseFloorDb = Math.Round(noiseFloorDb, 1),
                    PeakPowerDb = Math.Round(peakPowerDb, 1),
                    HighThresholdDb = Math.Round(highThreshKHz, 1),
                    LowThresholdDb = Math.Round(lowThreshKHz, 1),
                    FskDeviationKHz = Math.Round(deviationKHz, 2),
                    FskCenterOffsetKHz = Math.Round(centerOffsetKHz, 2),
                    FskMarkFreqKHz = Math.Round(markFreqKHz, 2),
                    FskSpaceFreqKHz = Math.Round(spaceFreqKHz, 2),
                    FskSymbolUs = Math.Round(symbolUs, 2),
                    BurstStartMs = Math.Round(burstStartIdx * 1000.0 / effectiveSampleRateHz, 2),
                    BurstEndMs = Math.Round(burstEndIdx * 1000.0 / effectiveSampleRateHz, 2),
                    EffectiveSampleRateHz = effectiveSampleRateHz,
                    FullCaptureEnvelope = fullChart,
                    FullDigitalSlicerTrace = fullDigitalTrace,
                    BurstWindowEnvelope = burstChart,
                    DigitalSlicerTrace = digitalTrace,
                    AnalogTrace = SlicerResult.CopyAnalogTrace(smoothedFreqKHz.AsSpan(0, n)),
                    Pulses = pulses
                };
            }
            finally
            {
                ArrayPool<float>.Shared.Return(smoothedPowerDb);
                ArrayPool<bool>.Shared.Return(carrierGate);
                ArrayPool<float>.Shared.Return(rawFreqKHz);
                ArrayPool<float>.Shared.Return(smoothedFreqKHz);
                ArrayPool<bool>.Shared.Return(digitalState);
            }
        }

        /// <summary>Moving average of <paramref name="input"/> restarted at every carrier gap; 0 outside the gate.</summary>
        private static void SmoothWithinGate(ReadOnlySpan<float> input, ReadOnlySpan<bool> gate, Span<float> output, int window)
        {
            int n = input.Length;
            if (window <= 1)
            {
                input.CopyTo(output);
                return;
            }

            double runSum = 0;
            int runCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (!gate[i])
                {
                    runSum = 0;
                    runCount = 0;
                    output[i] = 0f;
                    continue;
                }

                runSum += input[i];
                runCount++;
                if (runCount > window)
                {
                    runSum -= input[i - window];
                    runCount = window;
                }
                output[i] = (float)(runSum / runCount);
            }
        }

        // A burst needs this many complete mark/space runs before its bit grid is trusted
        private const int MinRunsForSymbolEstimate = 24;
        // Mean squared misfit (as a fraction of the bit) of run lengths to whole bits that still counts as a grid
        private const double MaxSymbolGridError = 0.03;

        /// <summary>
        /// Detects FSK data faster than the slicer's default smoothing and <paramref name="minPulseUs"/> glitch filter
        /// can follow: slices a lightly smoothed discriminator trace, and when its runs are mostly shorter than the glitch
        /// filter and are whole multiples of one bit length (as NRZ data is; noise chatter is not), returns that bit
        /// length in µs. Returns 0 when the signal is slow enough for the defaults or has no clear bit grid.
        /// </summary>
        /// <param name="scratch">Work buffer at least as long as <paramref name="rawFreqKHz"/>; overwritten.</param>
        private static double EstimateFastSymbolUs(
            ReadOnlySpan<float> rawFreqKHz,
            ReadOnlySpan<bool> carrierGate,
            Span<float> scratch,
            double sampleRateHz,
            double minPulseUs)
        {
            int n = rawFreqKHz.Length;
            double samplesPerUs = sampleRateHz * 1e-6;
            if (n < 64 || samplesPerUs <= 0) return 0;

            // ~2 µs of smoothing: keeps bits down to a few µs while taming discriminator noise
            int lightWin = Math.Clamp((int)Math.Round(sampleRateHz * 2e-6), 1, 4);
            SmoothWithinGate(rawFreqKHz, carrierGate, scratch, lightWin);
            var light = scratch.Slice(0, n);

            var (_, _, centerKHz, deviationKHz, _) = EstimateFskClusters(light, carrierGate);
            if (deviationKHz < 1.2) return 0;
            double hyst = deviationKHz * 0.25;

            // Complete runs only: a run cut by a carrier gap or the buffer edge is not a whole number of bits
            var runs = new List<int>(256);
            bool inCarrier = false, state = false, haveEdge = false;
            int runStart = 0;
            for (int i = 0; i < n; i++)
            {
                if (!carrierGate[i])
                {
                    inCarrier = false;
                    continue;
                }

                double f = light[i] - centerKHz;
                if (!inCarrier)
                {
                    inCarrier = true;
                    haveEdge = false;
                    state = f > 0;
                    runStart = i;
                    continue;
                }

                bool next = state ? f > -hyst : f > hyst;
                if (next == state) continue;
                if (haveEdge) runs.Add(i - runStart);
                haveEdge = true;
                state = next;
                runStart = i;
            }

            if (runs.Count < MinRunsForSymbolEstimate) return 0;

            var sorted = runs.ToArray();
            Array.Sort(sorted);
            double p25 = sorted[sorted.Length / 4];
            // Slow data: the default glitch filter already passes its shortest runs
            if (p25 / samplesPerUs >= minPulseUs * 0.6) return 0;

            // Grid search for the bit length (in samples) that makes every run a whole number of bits
            double GridError(double u, out double singleShare)
            {
                double err = 0;
                int singles = 0;
                foreach (int d in sorted)
                {
                    double k = Math.Max(1, Math.Round(d / u));
                    if (k == 1) singles++;
                    double r = (d - k * u) / u;
                    err += r * r;
                }
                singleShare = singles / (double)sorted.Length;
                return err / sorted.Length;
            }

            double lo = Math.Max(1.5, p25 * 0.5), hi = p25 * 1.5, step = Math.Max(0.01, p25 * 0.005);
            double bestU = 0, bestErr = double.MaxValue;
            for (double u = lo; u <= hi; u += step)
            {
                double e = GridError(u, out _);
                if (e < bestErr) { bestErr = e; bestU = u; }
            }
            if (bestErr > MaxSymbolGridError) return 0;

            // Half (or a third) of the true bit fits whole-number runs equally well: take the longest length that fits
            double tolerance = Math.Max(bestErr * 1.5, bestErr + 0.004);
            for (double u = hi; u >= bestU; u -= step)
            {
                if (GridError(u, out double share) <= tolerance && share >= 0.15)
                {
                    bestU = u;
                    break;
                }
            }

            // NRZ data has runs of 2-8 bits too. A carrier keyed on and off (an IR remote relayed as FSK) toggles in
            // 1-unit steps inside its marks with long gaps between, and must keep the default smoothing that merges
            // the toggling into marks.
            int multiBit = 0;
            foreach (int d in sorted)
            {
                double k = Math.Round(d / bestU);
                if (k >= 2 && k <= 8) multiBit++;
            }
            if (multiBit < sorted.Length * 0.10) return 0;

            // Least-squares refinement over all runs: each run is only a handful of samples long, so the grid step
            // alone is a few % off; Σd·k / Σk² averages the per-run quantisation out
            double sumDk = 0, sumKk = 0;
            foreach (int d in sorted)
            {
                double k = Math.Max(1, Math.Round(d / bestU));
                if (k > 16) continue; // long gaps carry little bit timing
                sumDk += d * k;
                sumKk += k * k;
            }
            if (sumKk > 0) bestU = sumDk / sumKk;

            return bestU / samplesPerUs;
        }

        private static void BridgeCarrierDips(Span<bool> gate, int maxDipSamples)
        {
            int n = gate.Length;
            int i = 0;
            while (i < n)
            {
                if (!gate[i])
                {
                    int dipStart = i;
                    while (i < n && !gate[i]) i++;
                    int dipLen = i - dipStart;
                    if (dipStart > 0 && i < n && dipLen <= maxDipSamples)
                    {
                        for (int j = dipStart; j < i; j++)
                            gate[j] = true;
                    }
                }
                else
                {
                    i++;
                }
            }
        }

        /// <summary>
        /// Uses 1D 2-Means clustering on active carrier frequency samples (excluding brief edge transition samples)
        /// to estimate FSK Space (f_low), Mark (f_high), Carrier Center Offset (AFC), Deviation, and within-cluster spread.
        /// </summary>
        private static (double SpaceKHz, double MarkKHz, double CenterKHz, double DeviationKHz, double ClusterSpreadKHz) EstimateFskClusters(
            ReadOnlySpan<float> freqKHz,
            ReadOnlySpan<bool> carrierGate)
        {
            int n = freqKHz.Length;
            const int maxSamples = 4096;
            var scratch = ArrayPool<float>.Shared.Rent(maxSamples);

            try
            {
                int count = 0;
                int step = Math.Max(1, n / maxSamples);

                // Skip 2 samples inside each carrier gate boundary to avoid ramp-up/down phase transients
                for (int i = 2; i < n - 2 && count < maxSamples; i += step)
                {
                    if (carrierGate[i] && carrierGate[i - 2] && carrierGate[i + 2])
                    {
                        scratch[count++] = freqKHz[i];
                    }
                }

                if (count < 16)
                {
                    return (0.0, 0.0, 0.0, 0.0, 99.0);
                }

                Array.Sort(scratch, 0, count);

                double cLow = scratch[(int)(count * 0.18)];
                double cHigh = scratch[(int)(count * 0.82)];

                int nLow = 0, nHigh = 0;
                for (int iter = 0; iter < 6; iter++)
                {
                    double mid = (cLow + cHigh) * 0.5;
                    double sumLow = 0, sumHigh = 0;
                    nLow = 0;
                    nHigh = 0;

                    // Trim top and bottom 4% outliers during centroid updates
                    int startIdx = (int)(count * 0.04);
                    int endIdx = Math.Max(startIdx + 1, (int)(count * 0.96));

                    for (int i = startIdx; i < endIdx; i++)
                    {
                        float v = scratch[i];
                        if (v <= mid)
                        {
                            sumLow += v;
                            nLow++;
                        }
                        else
                        {
                            sumHigh += v;
                            nHigh++;
                        }
                    }

                    if (nLow > 0) cLow = sumLow / nLow;
                    if (nHigh > 0) cHigh = sumHigh / nHigh;
                }

                double midFinal = (cLow + cHigh) * 0.5;
                double varLow = 0, varHigh = 0;
                int startTrim = (int)(count * 0.04);
                int endTrim = Math.Max(startTrim + 1, (int)(count * 0.96));

                for (int i = startTrim; i < endTrim; i++)
                {
                    float v = scratch[i];
                    if (v <= midFinal)
                        varLow += (v - cLow) * (v - cLow);
                    else
                        varHigh += (v - cHigh) * (v - cHigh);
                }

                double stdLow = nLow > 1 ? Math.Sqrt(varLow / nLow) : 10.0;
                double stdHigh = nHigh > 1 ? Math.Sqrt(varHigh / nHigh) : 10.0;
                double avgSpread = (stdLow + stdHigh) * 0.5;

                double centerKHz = (cHigh + cLow) * 0.5;
                double devKHz = Math.Max(0.0, (cHigh - cLow) * 0.5);

                return (cLow, cHigh, centerKHz, devKHz, avgSpread);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(scratch);
            }
        }
    }
}
