using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using nethackrf;

namespace RadioSignal
{
    public static class Program2
    {
        public static void Main(string[] args)
        {
            // --- Configuration ---
            // IMPORTANT: Set this to the frequency of your target device (e.g., 315 MHz, 433.92 MHz)
            const double centerFrequencyMHz = 315;
            const double sampleRateMHz = 8;
            // Set the hardware baseband filter bandwidth. This helps create a cleaner signal.
            // We choose a low value. The actual transmitted signal's bandwidth is defined by the
            // pulse timings in TransmitDoorCode, and it will be much narrower than this.
            const double filterBandwidthMHz = 1.75;

            // --- 1. Find and Open the HackRF Device ---
            Console.WriteLine("Searching for HackRF devices...");
            var deviceList = NetHackrf.HackrfDeviceList();
            using var device = deviceList[0].OpenDevice();

            device.SampleFrequencyMHz = sampleRateMHz;
            device.CarrierFrequencyMHz = centerFrequencyMHz;
            device.FilterBandwidthMHz = filterBandwidthMHz; // Set baseband filter

            // For OOK, you want a strong signal when transmitting.
            device.LNAGainDb = 0; // Not used for TX
            device.VGAGainDb = 0; // Not used for TX
            device.TXVGAGainDb = 10; // Set TX gain to maximum for a clear 'on' signal
            device.AMPEnable = true; // Enable the RF amplifier for more power

            // --- 3. Transmit Data ---
            Console.WriteLine("\n--- Starting Transmit Operation ---");
            TransmitDoorCode(device, sampleRateMHz);
            Console.WriteLine("\n--- Finish Transmit Operation ---");
        }

        /// <summary>
        /// Generates and transmits a pre-defined On-Off Keying (OOK) signal.
        /// </summary>
        private static void TransmitDoorCode(NetHackrf device, double sampleRateMHz)
        {
            // --- Define the Door Code Pattern ---
            // This pattern represents the duration of ON and OFF pulses in microseconds (us).
            // You MUST replace this with the pattern for your specific device.
            // This often requires analyzing the signal with an SDR receiver first.
            // Format: { ON_duration_us, OFF_duration_us, ON_duration_us, OFF_duration_us, ... }
            // This example is a hypothetical pattern.
            var pulsePatternUs = GeneratePulsePatternFromInt(0b10110, 12);
            //new int[]
            //{
            //// Preamble / Sync pulse
            //400, 800,
            //// Data bits (example: 10110)
            //400, 200, // 1
            //200, 400, // 0
            //400, 200, // 1
            //400, 200, // 1
            //200, 400, // 0
            //// Postamble / Stop pulse
            //400, 5000 // Long off period to signify end of transmission
            //};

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
            bool isTransmitting = true;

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
                        // Generate carrier signal (ON)
                        //double time = (currentSampleIndex) / sampleRate;
                        //double angle = 2 * Math.PI * 10000 * time; // A slow-ish tone within the bandwidth
                        //sbyte iValue = (sbyte)(Math.Cos(angle) * 127.0);
                        //sbyte qValue = (sbyte)(Math.Sin(angle) * 127.0);
                        sbyte iValue = 127; // Max positive value for I component
                        sbyte qValue = 0;   // Zero for Q component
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

            var cts = new CancellationTokenSource();
            using (var txStream = device.StartTX())
            {
                Console.WriteLine("Transmitting... Press Enter to stop.");

                _ = Task.Run(() =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        // Continuously write the same buffer to repeat the code
                        txStream.Write(txBuffer, 0, txBuffer.Length);
                    }
                }, cts.Token);

                Console.ReadLine(); // Wait for user to press Enter
                cts.Cancel();
            }
            Console.WriteLine("Transmission stopped.");
        }

        // --- Pulse Definition Constants ---
        // These constants define the timings for the On-Off Keying protocol in microseconds (us).
        // You can adjust these values to match the protocol of a specific device.

        // A '1' bit is represented by a long ON pulse followed by a short OFF pulse.
        const int ONE_BIT_ON_US = 500;
        const int ONE_BIT_OFF_US = 250;

        // A '0' bit is represented by a short ON pulse followed by a long OFF pulse.
        const int ZERO_BIT_ON_US = 250;
        const int ZERO_BIT_OFF_US = 500;

        // The Preamble is a unique pulse at the start of a transmission for receiver synchronization.
        const int PREAMBLE_ON_US = 600;
        const int PREAMBLE_OFF_US = 1200;

        // The Inter-Packet Gap is a long silence between transmissions.
        const int INTER_PACKET_GAP_US = 8000;

        /// <summary>
        /// Converts an integer into a sequence of ON/OFF pulse durations for transmission.
        /// </summary>
        /// <param name="data">The integer to transmit.</param>
        /// <param name="bitLength">The number of bits to represent the integer (e.g., 8, 12, 24).</param>
        /// <returns>An array of pulse durations in microseconds.</returns>
        private static int[] GeneratePulsePatternFromInt(int data, int bitLength)
        {
            var pulses = new List<int>();

            // 1. Add Preamble for synchronization.
            pulses.Add(PREAMBLE_ON_US);
            pulses.Add(PREAMBLE_OFF_US);

            // 2. Convert the integer to its binary string representation.
            // PadLeft ensures the binary string has the correct number of bits.
            string binaryString = Convert.ToString(data, 2).PadLeft(bitLength, '0');
            Console.WriteLine($"Transmitting integer {data} as binary: {binaryString}");

            // 3. Iterate through the binary string and add pulses for each bit.
            foreach (char bit in binaryString)
            {
                if (bit == '1')
                {
                    pulses.Add(ONE_BIT_ON_US);
                    pulses.Add(ONE_BIT_OFF_US);
                }
                else // bit == '0'
                {
                    pulses.Add(ZERO_BIT_ON_US);
                    pulses.Add(ZERO_BIT_OFF_US);
                }
            }

            // 4. Add a final short ON pulse and a long gap to signify the end of the packet.
            pulses.Add(ZERO_BIT_ON_US); // A final pulse to clearly terminate the data.
            pulses.Add(INTER_PACKET_GAP_US);

            return pulses.ToArray();
        }
    }
}