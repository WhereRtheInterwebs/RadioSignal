using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using nethackrf;

namespace RadioSignal
{
    public static class Program
    {
        public static async Task Main(string[] args)
        {
            const ulong centerFrequencyMHz = 315;

            var devices = NetHackrf.HackrfDeviceList();

            var timings = GenerateCameTimings(0xbb8).ToArray();

            await TransmitCode(devices[0], timings, centerFrequencyMHz);
        }

        /// <summary>
        /// Converts an integer into a CAME 12-bit compliant pulse sequence.
        /// </summary>
        /// <param name="data">The integer to transmit.</param>
        /// <returns>An array of pulse durations in microseconds.</returns>
        private static IEnumerable<int> GenerateCameTimings(int data)
        {
            const int bitLength = 12;
            string binaryString = Convert.ToString(data, 2).PadLeft(bitLength, '0');
            binaryString = binaryString.Substring(binaryString.Length - bitLength, bitLength);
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