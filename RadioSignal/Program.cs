using nethackrf;

namespace RadioSignal
{
    public static class Program
    {
        public static async Task Main(string[] args)
        {
            const ulong centerFrequencyMHz = 315;

            var devices = NetHackrf.HackrfDeviceList();

            //var timings = GenerateCameTimings(0xbb8).ToArray();
            var timings = GeneratePrincetonTimings(0xCC24C1).ToArray();
            await TransmitCode(devices[0], timings, centerFrequencyMHz);

            timings = GenerateCameTimings(0xabc).ToArray();
            await TransmitCode(devices[0], timings, centerFrequencyMHz);
        }

        private static string GetBinaryStringFrom(int data, int bitLength)
        {
            string binaryString = Convert.ToString(data, 2).PadLeft(bitLength, '0');
            binaryString = binaryString.Substring(binaryString.Length - bitLength, bitLength);

            return binaryString;
        }

        /// <summary>
        /// Converts an integer into a CAME 12-bit compliant pulse sequence.
        /// </summary>
        /// <param name="data">The integer to transmit.</param>
        /// <returns>An array of pulse durations in microseconds.</returns>
        private static IEnumerable<int> GenerateCameTimings(int data)
        {
            const int bitLength = 12;
            string binaryString = GetBinaryStringFrom(data, bitLength);
            Console.WriteLine($"Transmitting integer {data} as CAME binary: {binaryString}");

            //Init
            yield return 15000;
            yield return 321;

            foreach (char bit in binaryString)
                if (bit == '1')
                {
                    yield return 664;
                    yield return 343;
                }
                else
                {
                    yield return 334;
                    yield return 667;
                }
        }

        private static IEnumerable<int> GeneratePrincetonTimings(int data)
        {
            const int bitLength = 24;
            string binaryString = GetBinaryStringFrom(data, bitLength);
            Console.WriteLine($"Transmitting integer {data} as PRINCETON binary: {binaryString}");

            //Init
            yield return 0;
            yield return 400;
            yield return 12400;

            //for (int i = 1; i <= 2; i++)
                foreach (char bit in binaryString)
                    if (bit == '1')
                    {
                        yield return 1170;
                        yield return 390;
                    }
                    else
                    {
                        yield return 390;
                        yield return 1170;
                    }
        }

        private static async Task TransmitCode(NetHackrf.hackrf_device_info deviceInfo, int[] timings, double centerFrequencyMHz)
        {
            const double sampleRateMHz = 8;
            const double filterBandwidthMHz = 1.75;

            double sampleRate = sampleRateMHz * 1_000_000;

            // Calculate total duration of the pattern to generate the buffer
            long totalDurationUs = 0;
            foreach (var p in timings) totalDurationUs += p;

            // Calculate buffer size. Each sample is 2 bytes (I and Q).
            int bufferSize = (int)(totalDurationUs / 1_000_000.0 * sampleRate) * 2;
            // Ensure buffer size is a multiple of 2
            if (bufferSize % 2 != 0) bufferSize++;

            byte[] txBuffer = new byte[bufferSize];
            Console.WriteLine($"Generating {totalDurationUs / 1000.0:F2} ms signal buffer ({txBuffer.Length} bytes)...");

            long currentSampleIndex = 0;
            bool isTransmitting = false;

            for (int i = 0; i < timings.Length; i++)
            {
                int pulseDurationUs = timings[i];
                long numSamplesForPulse = (long)(pulseDurationUs / 1_000_000.0 * sampleRate);

                for (int j = 0; j < numSamplesForPulse; j++)
                {
                    // Ensure we don't write past the buffer
                    if ((currentSampleIndex * 2) >= bufferSize - 1) break;

                    if (isTransmitting)
                    {
                        // Generate carrier signal (ON) - Simplest ASK method
                        sbyte iValue = 127;
                        sbyte qValue = 0;
                        txBuffer[currentSampleIndex * 2] = (byte)iValue;
                        txBuffer[currentSampleIndex * 2 + 1] = (byte)qValue;
                    }
                    else
                    {
                        // Generate silence (OFF)
                        txBuffer[currentSampleIndex * 2] = 0;
                        txBuffer[currentSampleIndex * 2 + 1] = 0;
                    }
                    currentSampleIndex++;
                }
                // Alternate between transmitting and not transmitting
                isTransmitting = !isTransmitting;
            }

            Console.WriteLine("Signal buffer generated. Starting transmission...");

            using var device = deviceInfo.OpenDevice();
            // --- 2. Configure Device Parameters ---
            Console.WriteLine("\nConfiguring device...");
            device.SampleFrequencyMHz = sampleRateMHz;
            device.CarrierFrequencyMHz = centerFrequencyMHz;
            device.FilterBandwidthMHz = filterBandwidthMHz;
            device.TXVGAGainDb = 10;
            device.AMPEnable = true;
            using var txStream = device.StartTX();
            
            Console.WriteLine("Transmitting... Press Enter to stop.");

            var cts = new CancellationTokenSource();
            var task = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    // Continuously write the same buffer to repeat the code
                    txStream.Write(txBuffer, 0, txBuffer.Length);
                }
            }, cts.Token);

            Console.ReadLine(); // Wait for user to press Enter
            cts.Cancel();
            await task;
            
            Console.WriteLine("Transmission stopped.");
        }
    }
}