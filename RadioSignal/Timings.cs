using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RadioSignal
{
    public static class Timings
    {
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
        public static IEnumerable<int> GenerateCameTimings(int data)
        {
            const int bitLength = 12;
            string binaryString = GetBinaryStringFrom(data, bitLength);
            Console.WriteLine($"Generating integer {data} as CAME binary: {binaryString}");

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
        /// Converts an integer into a PRINCETON 24-bit compliant pulse sequence.
        /// </summary>
        /// <param name="data">The integer to transmit.</param>
        /// <returns>An array of pulse durations in microseconds.</returns>
        public static IEnumerable<int> GeneratePrincetonTimings(int data)
        {
            const int bitLength = 24;
            string binaryString = GetBinaryStringFrom(data, bitLength);
            Console.WriteLine($"Generating integer {data} as PRINCETON binary: {binaryString}");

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

        /// <summary>
        /// Converts an integer into a Nice FLO 12-bit compliant pulse sequence (Te = 700us).
        /// Alternating [OFF_us, ON_us, OFF_us, ON_us...].
        /// </summary>
        public static IEnumerable<int> GenerateNiceFloTimings(int data, int bitLength = 12)
        {
            string binaryString = GetBinaryStringFrom(data, bitLength);

            // Sync gap (25,200 us LOW) + Start pilot pulse (700 us HIGH)
            yield return 25200;
            yield return 700;

            foreach (char bit in binaryString)
            {
                if (bit == '1')
                {
                    yield return 1400; // LOW
                    yield return 700;  // HIGH
                }
                else
                {
                    yield return 700;  // LOW
                    yield return 1400; // HIGH
                }
            }
        }

        /// <summary>
        /// Converts an integer into an EV1527 24-bit compliant pulse sequence (Te = 320us, 1:3 PWM).
        /// Alternating [OFF_us, ON_us, OFF_us, ON_us...].
        /// </summary>
        public static IEnumerable<int> GenerateEv1527Timings(int data)
        {
            const int bitLength = 24;
            string binaryString = GetBinaryStringFrom(data, bitLength);

            // Preamble: 0 OFF, 320 ON, 9920 OFF (31x Te sync)
            yield return 0;
            yield return 320;
            yield return 9920;

            foreach (char bit in binaryString)
            {
                if (bit == '1')
                {
                    yield return 960; // HIGH (3x Te)
                    yield return 320; // LOW  (1x Te)
                }
                else
                {
                    yield return 320; // HIGH (1x Te)
                    yield return 960; // LOW  (3x Te)
                }
            }
        }

        private static string GetBinaryStringFromUInt64(ulong data, int bitLength)
        {
            var chars = new char[bitLength];
            for (int i = 0; i < bitLength; i++)
            {
                int shift = bitLength - 1 - i;
                chars[i] = ((data >> shift) & 1UL) != 0 ? '1' : '0';
            }
            return new string(chars);
        }

        /// <summary>
        /// Converts a payload into a Manchester (Bi-Phase) pulse sequence with a 1-bit Start Pilot ('1') and merged adjacent half-bits.
        /// Returns alternating [OFF_us, ON_us, OFF_us, ON_us...].
        /// </summary>
        public static IEnumerable<int> GenerateManchesterTimings(ulong data, int bitLength = 24, int teUs = 250)
        {
            bitLength = Math.Clamp(bitLength, 8, 64);
            string binary = GetBinaryStringFromUInt64(data, bitLength);

            var timings = new List<int>(bitLength * 2 + 4);
            bool lastIsOn = false;

            void AppendSegment(bool isOn, int durUs)
            {
                if (timings.Count == 0)
                {
                    if (isOn)
                    {
                        timings.Add(8000); // Ensure index 0 is OFF
                    }
                    timings.Add(durUs);
                    lastIsOn = isOn;
                }
                else if (lastIsOn == isOn)
                {
                    timings[^1] += durUs;
                }
                else
                {
                    timings.Add(durUs);
                    lastIsOn = isOn;
                }
            }

            // 8,000 us Sync gap (OFF/Space)
            AppendSegment(false, 8000);

            // 1-bit Start Pilot ('1' = HIGH Te, LOW Te)
            AppendSegment(true, teUs);
            AppendSegment(false, teUs);

            foreach (char bit in binary)
            {
                if (bit == '1')
                {
                    AppendSegment(true, teUs);
                    AppendSegment(false, teUs);
                }
                else
                {
                    AppendSegment(false, teUs);
                    AppendSegment(true, teUs);
                }
            }

            return timings;
        }

        /// <summary>
        /// Converts a payload into a fixed-baud NRZ packet preceded by an 8-bit 0xAA (10101010) preamble and 16-bit 0x2DD4 sync word.
        /// Returns alternating [OFF_us, ON_us, OFF_us, ON_us...].
        /// </summary>
        public static IEnumerable<int> GenerateFskNrzPacketTimings(
            ulong data,
            int bitLength = 32,
            int tbUs = 200,
            ushort syncWord = 0x2DD4)
        {
            bitLength = Math.Clamp(bitLength, 8, 64);
            string syncBin = GetBinaryStringFromUInt64(syncWord, 16);
            string payloadBin = GetBinaryStringFromUInt64(data, bitLength);
            string fullBits = "10101010" + syncBin + payloadBin + "1"; // 1-bit HIGH trailer bounds trailing 0s

            var timings = new List<int>(fullBits.Length + 4);
            bool lastIsOn = false;

            void AppendBit(bool isOn, int durUs)
            {
                if (timings.Count == 0)
                {
                    if (isOn) timings.Add(8000);
                    timings.Add(durUs);
                    lastIsOn = isOn;
                }
                else if (lastIsOn == isOn)
                {
                    timings[^1] += durUs;
                }
                else
                {
                    timings.Add(durUs);
                    lastIsOn = isOn;
                }
            }

            // 8,000 us inter-packet gap
            AppendBit(false, 8000);

            foreach (char c in fullBits)
            {
                AppendBit(c == '1', tbUs);
            }

            return timings;
        }

        /// <summary>
        /// Converts AcuRite 606TX / Technoline TX960 weather sensor telemetry into a 32-bit PPM pulse sequence.
        /// Alternating [OFF_us, ON_us, OFF_us, ON_us...].
        /// Default generates the initial AGC wakeup pulse (~800us ON, ~200us OFF, ~800us ON) followed by 5 packet repeats.
        /// </summary>
        public static IEnumerable<int> GenerateAcurite606Timings(byte sensorId, int channel, double tempC, bool batteryOk = true) =>
            GenerateAcurite606Timings(sensorId, channel, tempC, batteryOk, 5, true);

        /// <summary>
        /// Converts AcuRite 606TX / Technoline TX960 weather sensor telemetry into a 32-bit PPM pulse sequence with custom repeat count and wakeup pulse option.
        /// </summary>
        public static IEnumerable<int> GenerateAcurite606Timings(
            byte sensorId,
            int channel,
            double tempC,
            bool batteryOk,
            int repeats,
            bool includeWakeup = true)
        {
            channel = Math.Clamp(channel, 0, 3);
            int tempRaw = (int)Math.Round(tempC * 10.0 + 500.0);
            tempRaw = Math.Clamp(tempRaw, -2048, 2047) & 0x0FFF;

            byte b1 = (byte)(((batteryOk ? 1 : 0) << 7) | ((channel & 0x03) << 4) | ((tempRaw >> 8) & 0x0F));
            byte b2 = (byte)(tempRaw & 0xFF);
            byte b3 = Protocols.ProtocolDecoderEngine.ComputeLfsr8(new byte[] { sensorId, b1, b2 }, 0x98, 0xF1);

            ulong code = ((ulong)sensorId << 24) | ((ulong)b1 << 16) | ((ulong)b2 << 8) | b3;
            return GenerateAcurite606RawTimings(code, repeats, includeWakeup);
        }

        /// <summary>
        /// Converts a raw 32-bit code into an AcuRite 606TX PPM pulse sequence.
        /// Alternating [OFF_us, ON_us, OFF_us, ON_us...].
        /// Default generates the initial AGC wakeup pulse (~800us ON, ~200us OFF, ~800us ON) followed by 5 packet repeats.
        /// </summary>
        public static IEnumerable<int> GenerateAcurite606RawTimings(ulong code32) =>
            GenerateAcurite606RawTimings(code32, 5, true);

        /// <summary>
        /// Converts a raw 32-bit code into an AcuRite 606TX PPM pulse sequence with custom repeat count and wakeup pulse option.
        /// </summary>
        public static IEnumerable<int> GenerateAcurite606RawTimings(
            ulong code32,
            int repeats,
            bool includeWakeup = true) =>
            GenerateAcurite606RawTimings(code32, repeats, includeWakeup, 800, 1770, 3850);

        /// <summary>
        /// Converts a raw 32-bit code into an AcuRite 606TX PPM pulse sequence using explicit mark and gap widths
        /// (e.g. from a Protocol Studio draft signature).
        /// </summary>
        public static IEnumerable<int> GenerateAcurite606RawTimings(
            ulong code32,
            int repeats,
            bool includeWakeup,
            int markUs,
            int zeroGapUs,
            int oneGapUs)
        {
            string binary = GetBinaryStringFromUInt64(code32, 32);

            if (includeWakeup)
            {
                // Lead-in silence (OFF)
                yield return 1000;

                // Initial AGC Wakeup pulse: ~800us ON, ~200us OFF, ~800us ON
                yield return 800; // Wakeup High
                yield return 200; // Notch Low
                yield return 800; // Wakeup High

                // Sync gap before first frame (OFF)
                yield return 8850;
            }
            else
            {
                // Lead-in silence and sync gap merged into one OFF entry, so the
                // alternating OFF/ON sequence does not flip the polarity of every bit
                yield return 1000 + 8850;
            }

            for (int r = 0; r < Math.Max(1, repeats); r++)
            {
                // 32 bits (each: ON mark, OFF zeroGap for '0' or oneGap for '1')
                foreach (char bit in binary)
                {
                    yield return markUs; // HIGH mark
                    yield return (bit == '1') ? oneGapUs : zeroGapUs; // LOW space
                }

                // Stop trailer HIGH mark
                yield return markUs;

                // Sync gap after frame (OFF)
                yield return 8850;
            }
        }
    }
}
