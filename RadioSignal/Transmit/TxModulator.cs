using System;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Converts alternating [OFF, ON, OFF, ...] microsecond timings into clean cs8 TX I/Q.
    /// </summary>
    public static class TxModulator
    {
        /// <summary>
        /// Timings to play back-to-back when a burst is repeated. A burst that ends in an OFF gap and starts with
        /// one would otherwise put both between frames (e.g. 2 × 11.7 ms sync, outside the protocol's sync window).
        /// The trailing gap is shortened by the smaller of the two, so exactly the larger one separates the frames.
        /// </summary>
        public static int[] TrimTrailingGapForRepeat(int[] timings)
        {
            // Alternating [OFF, ON, ...]: an odd count ends on an OFF gap
            if (timings.Length < 3 || timings.Length % 2 == 0) return timings;

            int leading = timings[0];
            int trailing = timings[^1];
            int overlap = Math.Min(leading, trailing);
            if (overlap <= 0) return timings;

            var trimmed = (int[])timings.Clone();
            trimmed[^1] = trailing - overlap;
            return trimmed;
        }

        public static byte[] GenerateTxBuffer(
            int[] timings,
            double sampleRate,
            bool isFsk,
            double fskDeviationKHz,
            int interBurstGapMs,
            out long totalDurationUs,
            bool invertFsk = false,
            double offsetHz = 0.0)
        {
            totalDurationUs = 0;
            foreach (var p in timings) totalDurationUs += p;

            long gapDurationUs = (long)Math.Max(0, interBurstGapMs) * 1000;
            totalDurationUs += gapDurationUs;

            int bufferSize = (int)(totalDurationUs / 1_000_000.0 * sampleRate) * 2;
            if (bufferSize % 2 != 0) bufferSize++;

            byte[] txBuffer = new byte[bufferSize];

            long currentSampleIndex = 0;
            bool isTransmitting = false;
            double phase = 0.0;
            double effectiveDevKHz = invertFsk ? -fskDeviationKHz : fskDeviationKHz;
            double devRadPerSample = 2.0 * Math.PI * (effectiveDevKHz * 1_000.0) / sampleRate;
            double offsetRadPerSample = 2.0 * Math.PI * offsetHz / sampleRate;
            bool hasOffset = offsetHz != 0.0;

            for (int i = 0; i < timings.Length; i++)
            {
                int pulseDurationUs = timings[i];
                long numSamplesForPulse = (long)(pulseDurationUs / 1_000_000.0 * sampleRate);

                for (int j = 0; j < numSamplesForPulse; j++)
                {
                    if ((currentSampleIndex * 2) >= bufferSize - 1) break;

                    if (isFsk)
                    {
                        double step = isTransmitting ? devRadPerSample : -devRadPerSample;
                        if (hasOffset) step += offsetRadPerSample;
                        sbyte iValue = (sbyte)Math.Clamp(Math.Round(125.0 * Math.Cos(phase)), -127, 127);
                        sbyte qValue = (sbyte)Math.Clamp(Math.Round(125.0 * Math.Sin(phase)), -127, 127);
                        txBuffer[currentSampleIndex * 2] = (byte)iValue;
                        txBuffer[currentSampleIndex * 2 + 1] = (byte)qValue;
                        phase += step;
                        if (phase > Math.PI) phase -= 2.0 * Math.PI;
                        else if (phase < -Math.PI) phase += 2.0 * Math.PI;
                    }
                    else if (isTransmitting)
                    {
                        if (hasOffset)
                        {
                            // Phase runs continuously through OFF gaps so each ON pulse stays coherent with the offset carrier
                            double carrierPhase = offsetRadPerSample * currentSampleIndex;
                            txBuffer[currentSampleIndex * 2] = (byte)(sbyte)Math.Clamp(Math.Round(127.0 * Math.Cos(carrierPhase)), -127, 127);
                            txBuffer[currentSampleIndex * 2 + 1] = (byte)(sbyte)Math.Clamp(Math.Round(127.0 * Math.Sin(carrierPhase)), -127, 127);
                        }
                        else
                        {
                            sbyte iValue = 127;
                            sbyte qValue = 0;
                            txBuffer[currentSampleIndex * 2] = (byte)iValue;
                            txBuffer[currentSampleIndex * 2 + 1] = (byte)qValue;
                        }
                    }
                    else
                    {
                        txBuffer[currentSampleIndex * 2] = 0;
                        txBuffer[currentSampleIndex * 2 + 1] = 0;
                    }
                    currentSampleIndex++;
                }
                isTransmitting = !isTransmitting;
            }

            return txBuffer;
        }
    }
}
