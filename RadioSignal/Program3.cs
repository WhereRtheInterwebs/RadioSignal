using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using nethackrf;

namespace RadioSignal
{
    public static class Program3
    {
        // The Inter-Packet Gap is a long silence between transmissions to allow the receiver to reset.
        const int INTER_PACKET_GAP_US = 10000;


        public static void Main(string[] args)
        {
            // --- Configuration ---
            // CAME remotes (like the TOP-432NA) operate at 433.92 MHz.
            const ulong centerFrequencyMHz = 315; // Using 433 for simplicity, can be 433.92
            const double sampleRateMHz = 8;
            const double filterBandwidthMHz = 1.75;

            // --- 1. Find and Open the HackRF Device ---
            var devices = NetHackrf.HackrfDeviceList();
            using var device = devices[0].OpenDevice();

            // --- 2. Configure Device Parameters ---
            Console.WriteLine("\nConfiguring device...");
            device.SampleFrequencyMHz = sampleRateMHz;
            device.CarrierFrequencyMHz = centerFrequencyMHz;
            device.FilterBandwidthMHz = filterBandwidthMHz;

            device.LNAGainDb = 0;
            device.VGAGainDb = 0;
            device.TXVGAGainDb = 47;
            device.AMPEnable = true;

            // --- 3. Transmit Data ---

            // Transmit an example 12-bit CAME code.
            // The first 10 bits are the DIP switch settings, the last 2 are the button code.
            // Example: 1010101010 (DIPs) + 01 (Button 1) = 101010101001 binary = 2729 decimal
            TransmitCameCode(device, 0x35, 12, sampleRateMHz);
        }

        /// <summary>
        /// Converts an integer into a CAME 12-bit compliant pulse sequence.
        /// </summary>
        /// <param name="data">The integer to transmit.</param>
        /// <param name="bitLength">The number of bits (should be 12 for CAME).</param>
        /// <returns>An array of pulse durations in microseconds.</returns>
        private static IEnumerable<int> GenerateCameTimings(int data, int bitLength)
        {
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


        /// <summary>
        /// Generates and transmits a CAME 12-bit compliant signal from an integer.
        /// </summary>
        private static async Task TransmitCameCode(NetHackrf device, int doorCode, int bitLength, double sampleRateMHz)
        {
            // --- Generate the Door Code Pattern from the integer ---
            var pulsePatternUs = GenerateCameTimings(doorCode, bitLength).ToArray();

            double sampleRate = sampleRateMHz * 1_000_000;

            // Calculate total duration of the pattern to generate the buffer
            long totalDurationUs = 0;
            foreach (var p in pulsePatternUs) totalDurationUs += p;

            // Calculate buffer size. Each sample is 2 bytes (I and Q).
            int bufferSize = (int)(totalDurationUs / 1_000_000.0 * sampleRate) * 2;
            // Ensure buffer size is a multiple of 2
            if (bufferSize % 2 != 0) bufferSize++;

            byte[] txBuffer = new byte[bufferSize];
            Console.WriteLine($"Generating {totalDurationUs / 1000.0:F2} ms signal buffer ({txBuffer.Length} bytes)...");

            long currentSampleIndex = 0;
            bool isTransmitting = false;

            for (int i = 0; i < pulsePatternUs.Length; i++)
            {
                int pulseDurationUs = pulsePatternUs[i];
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