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
    }
}
