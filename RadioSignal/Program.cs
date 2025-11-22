using nethackrf;
using static RadioSignal.Timings;

namespace RadioSignal
{
    public static class Program
    {
        public static async Task Main(string[] args)
        {
            using var pipeline = new SignalPipeline(315);
            await pipeline.TransmitCode(GenerateCameTimings(0xbb8));
            await pipeline.TransmitCode(GeneratePrincetonTimings(0xCC24C1));

            //await ReceiveCode(devices[0], centerFrequencyMHz);
        }

        /// <summary>
        /// Receives and decodes a CAME 12-bit signal.
        /// </summary>
        private static async Task ReceiveCode(NetHackrf.hackrf_device_info deviceInfo, double centerFrequencyMHz)
        {
            const double sampleRateMHz = 8;
            const double filterBandwidthMHz = 1.75;

            using var device = deviceInfo.OpenDevice();
            device.SampleFrequencyMHz = sampleRateMHz;
            device.CarrierFrequencyMHz = centerFrequencyMHz; 
            device.FilterBandwidthMHz = filterBandwidthMHz;
            device.LNAGainDb = 40;
            device.VGAGainDb = 40;
            device.AMPEnable = false;

            double sampleRate = sampleRateMHz * 1_000_000;
            // The number of samples that correspond to our pulse timings
            int shortPulseSamples = (int)(334 / 1_000_000.0 * sampleRate);
            int longPulseSamples = (int)(667 / 1_000_000.0 * sampleRate);
            // A tolerance for matching pulses, e.g., 50% of the short pulse duration
            int toleranceSamples = (int)(shortPulseSamples * 0.5);

            // A threshold to decide if a signal is ON or OFF. This will need tuning.
            const int powerThreshold = 1500;

            Console.WriteLine("Listening for CAME signals... Press Enter to stop.");
            Console.WriteLine($"Using Power Threshold: {powerThreshold}. Adjust if needed.");

            using var rxStream = device.StartRX();
            byte[] buffer = new byte[1024 * 16];
            bool currentlyHigh = false;
            long pulseStartSample = 0;
            long totalSamplesRead = 0;
            List<Tuple<bool, long>> pulses = new List<Tuple<bool, long>>();

            while (!Console.KeyAvailable)
            {
                int bytesRead = rxStream.Read(buffer, 0, buffer.Length);
                if (bytesRead == 0) { Thread.Sleep(100); continue; }

                for (int i = 0; i < bytesRead; i += 2)
                {
                    // Calculate the power of the current IQ sample (I^2 + Q^2)
                    sbyte iVal = (sbyte)buffer[i];
                    sbyte qVal = (sbyte)buffer[i + 1];
                    int power = iVal * iVal + qVal * qVal;

                    Console.WriteLine(power);

                    bool isHigh = power > powerThreshold;

                    if (isHigh)
                        Console.WriteLine("POWER!");

                    if (isHigh != currentlyHigh)
                    {
                        // State has changed (e.g., from OFF to ON)
                        long pulseEndSample = totalSamplesRead + (i / 2);
                        long pulseDurationSamples = pulseEndSample - pulseStartSample;

                        // Add the completed pulse (the one that just ended) to our list
                        if (pulseDurationSamples > 0)
                            pulses.Add(new Tuple<bool, long>(currentlyHigh, pulseDurationSamples));

                        // Try to decode the sequence of pulses we've collected
                        DecodePulseStream(pulses, shortPulseSamples, longPulseSamples, toleranceSamples);

                        // Reset for the new pulse
                        pulseStartSample = pulseEndSample;
                        currentlyHigh = isHigh;
                    }
                }
                totalSamplesRead += bytesRead / 2;
            }
        }

        /// <summary>
        /// Attempts to decode a list of captured pulses into a CAME 12-bit code.
        /// </summary>
        private static void DecodePulseStream(List<Tuple<bool, long>> pulses, int shortPulse, int longPulse, int tolerance)
        {
            // We need at least 24 pulses (12 ON, 12 OFF) to form a 12-bit code
            if (pulses.Count < 24) return;

            int decodedData = 0;
            int bitCount = 0;

            // Iterate through the pulses in pairs (ON, OFF)
            for (int i = 0; i < pulses.Count - 1; i += 2)
            {
                bool onState = pulses[i].Item1;
                long onDuration = pulses[i].Item2;
                long offDuration = pulses[i + 1].Item2;

                // We only care about ON pulses followed by OFF pulses
                if (!onState) continue;

                // Check for a '0' bit (short ON, long OFF)
                if (Math.Abs(onDuration - shortPulse) < tolerance && Math.Abs(offDuration - longPulse) < tolerance)
                {
                    decodedData <<= 1; // Shift left and add 0
                    bitCount++;
                }
                // Check for a '1' bit (long ON, short OFF)
                else if (Math.Abs(onDuration - longPulse) < tolerance && Math.Abs(offDuration - shortPulse) < tolerance)
                {
                    decodedData = (decodedData << 1) | 1; // Shift left and add 1
                    bitCount++;
                }
                else
                {
                    // Mismatched pulse, reset decoding
                    bitCount = 0;
                    decodedData = 0;
                }

                // If we have successfully decoded 12 bits, we have a valid code
                if (bitCount == 12)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"\n--- CAME Code Received! ---");
                    Console.WriteLine($"  Decimal: {decodedData}");
                    Console.WriteLine($"  Binary:  {Convert.ToString(decodedData, 2).PadLeft(12, '0')}");
                    Console.ResetColor();

                    // Clear the pulse buffer and reset to avoid re-decoding the same signal
                    pulses.Clear();
                    bitCount = 0;
                    decodedData = 0;
                    return; // Exit after finding a code
                }
            }

            // If we have a lot of pulses but no match, clear the buffer to start fresh
            if (pulses.Count > 50)
            {
                pulses.Clear();
            }
        }
    }
}