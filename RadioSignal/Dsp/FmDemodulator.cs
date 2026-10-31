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

                // 4. Matched post-discriminator low-pass filter (~18 µs) within active carrier regions
                int freqSmoothWin = Math.Clamp((int)Math.Round(effectiveSampleRateHz * 18e-6), 1, 16);
                if (freqSmoothWin <= 1)
                {
                    rawFreqKHz.AsSpan(0, n).CopyTo(smoothedFreqKHz);
                }
                else
                {
                    double runSum = 0;
                    int runCount = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (!carrierGate[i])
                        {
                            runSum = 0;
                            runCount = 0;
                            smoothedFreqKHz[i] = 0f;
                        }
                        else
                        {
                            runSum += rawFreqKHz[i];
                            runCount++;
                            if (runCount > freqSmoothWin)
                            {
                                runSum -= rawFreqKHz[i - freqSmoothWin];
                                runCount = freqSmoothWin;
                            }
                            smoothedFreqKHz[i] = (float)(runSum / runCount);
                        }
                    }
                }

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

                int minGlitchSamples = Math.Max(1, (int)Math.Round((minPulseUs * 1e-6) * effectiveSampleRateHz));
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
                double minValidPulseUs = Math.Max(20.0, minPulseUs * 0.5);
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

                var fullChart = BuildBipolarFrequencyChart(
                    smoothedFreqKHz.AsSpan(0, n),
                    0,
                    n - 1,
                    effectiveSampleRateHz,
                    EnvelopeSlicer.FullCaptureChartPoints);

                var burstChart = BuildBipolarFrequencyChart(
                    smoothedFreqKHz.AsSpan(0, n),
                    burstStartIdx,
                    burstEndIdx,
                    effectiveSampleRateHz,
                    chartPoints);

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
                    BurstStartMs = Math.Round(burstStartIdx * 1000.0 / effectiveSampleRateHz, 2),
                    BurstEndMs = Math.Round(burstEndIdx * 1000.0 / effectiveSampleRateHz, 2),
                    EffectiveSampleRateHz = effectiveSampleRateHz,
                    FullCaptureEnvelope = fullChart,
                    FullDigitalSlicerTrace = fullDigitalTrace,
                    BurstWindowEnvelope = burstChart,
                    DigitalSlicerTrace = digitalTrace,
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

        /// <summary>
        /// Builds a bipolar extremum-preserving chart trace for instantaneous frequency (kHz vs ms)
        /// so both positive (+Mark) and negative (-Space) frequency excursions are preserved without bucket averaging cancellation.
        /// </summary>
        private static ChartData[] BuildBipolarFrequencyChart(
            ReadOnlySpan<float> freqValues,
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

                float bestVal = freqValues[bStart];
                float maxAbs = MathF.Abs(bestVal);
                for (int j = bStart + 1; j <= bEnd; j++)
                {
                    float v = freqValues[j];
                    float absV = MathF.Abs(v);
                    if (absV > maxAbs)
                    {
                        maxAbs = absV;
                        bestVal = v;
                    }
                }

                chart[i] = new ChartData
                {
                    x = Math.Round(bStart * msPerSample, 3),
                    y = Math.Round(bestVal, 2)
                };
            }

            return chart;
        }
    }
}
