using System;
using System.Collections.Generic;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// The block layer of RDS (the Radio Data System on FM broadcast, RBDS in North America), shared by
    /// <see cref="RdsDecoder"/> and <see cref="RdsEncoder"/>: every 26-bit block is 16 information bits and a 10-bit
    /// checkword, the CRC of the information with an offset word added that says which of the four blocks of a
    /// group it is.
    /// </summary>
    internal static class RdsBlock
    {
        /// <summary>g(x) = x¹⁰ + x⁸ + x⁷ + x⁵ + x⁴ + x³ + 1.</summary>
        private const int Generator = 0x5B9;

        public const int OffsetA = 0x0FC, OffsetB = 0x198, OffsetC = 0x168, OffsetCPrime = 0x350, OffsetD = 0x1B4;

        /// <summary>The remainder of information(x)·x¹⁰ divided by g(x).</summary>
        public static int Crc(int information)
        {
            int register = 0;
            for (int bit = 15; bit >= 0; bit--)
            {
                int feedback = ((register >> 9) ^ (information >> bit)) & 1;
                register = (register << 1) & 0x3FF;
                if (feedback != 0)
                    register ^= Generator & 0x3FF;
            }
            return register;
        }

        /// <summary>The 26-bit block for <paramref name="information"/> with <paramref name="offset"/>.</summary>
        public static int Encode(int information, int offset) => ((information & 0xFFFF) << 10) | (Crc(information & 0xFFFF) ^ offset);

        /// <summary>
        /// Which block of a group a received 26-bit word is: 0 to 3 for A to D (2 for both C and C′), or −1 when its
        /// checkword fits none, which means bit errors or no block boundary here.
        /// </summary>
        public static int Position(int block, out bool cPrime)
        {
            int offset = (block & 0x3FF) ^ Crc((block >> 10) & 0xFFFF);
            cPrime = offset == OffsetCPrime;
            return offset switch
            {
                OffsetA => 0,
                OffsetB => 1,
                OffsetC => 2,
                OffsetCPrime => 2,
                OffsetD => 3,
                _ => -1,
            };
        }
    }

    /// <summary>
    /// Builds the RDS bit stream of a station (programme identification, name and radio text), for synthetic air and
    /// tests. The counterpart of <see cref="RdsDecoder"/>.
    /// </summary>
    public static class RdsEncoder
    {
        /// <summary>Chips per second: every bit is sent as two half-bit chips of opposite sign (1187.5 bits a second).</summary>
        public const double ChipRateHz = 2375.0;

        /// <summary>The RDS subcarrier: the third harmonic of the 19 kHz stereo pilot.</summary>
        public const double SubcarrierHz = 57_000.0;

        /// <summary>
        /// The groups that carry a station's name and radio text, as bits in transmission order: four 0A groups (the
        /// 8-character name, two characters each) spread among fifteen 2A groups (60 characters of text, four each).
        /// 19 groups are 1976 bits, 1.664 s.
        /// </summary>
        public static bool[] StationBits(ushort programId, int programType, string programService, string radioText)
        {
            string name = (programService ?? "").PadRight(8)[..8];
            string text = (radioText ?? "").PadRight(60)[..60];
            int common = (programType & 0x1F) << 5;

            var bits = new List<bool>(19 * 104);
            int textSegment = 0;
            for (int g = 0; g < 19; g++)
            {
                int blockB, blockC, blockD;
                if (g % 5 == 0 && g / 5 < 4)
                {
                    // Group 0A: music flag set, decoder-identification bit 0, name segment address
                    int segment = g / 5;
                    blockB = common | 0x08 | segment;
                    blockC = 0xE0CD; // alternative frequencies: none, then a filler
                    blockD = (name[2 * segment] << 8) | name[2 * segment + 1];
                }
                else
                {
                    // Group 2A: text A/B flag 0, text segment address
                    blockB = 0x2000 | common | textSegment;
                    blockC = (text[4 * textSegment] << 8) | text[4 * textSegment + 1];
                    blockD = (text[4 * textSegment + 2] << 8) | text[4 * textSegment + 3];
                    textSegment++;
                }
                AppendBlock(bits, programId, RdsBlock.OffsetA);
                AppendBlock(bits, blockB, RdsBlock.OffsetB);
                AppendBlock(bits, blockC, RdsBlock.OffsetC);
                AppendBlock(bits, blockD, RdsBlock.OffsetD);
            }
            return bits.ToArray();
        }

        /// <summary>
        /// One group of any type, as bits in transmission order: block A is the programme identification, B, C and D
        /// as given (C sent with the C′ offset for a version B group).
        /// </summary>
        public static bool[] GroupBits(ushort programId, int blockB, int blockC, int blockD)
        {
            var bits = new List<bool>(104);
            bool versionB = ((blockB >> 11) & 1) != 0;
            AppendBlock(bits, programId, RdsBlock.OffsetA);
            AppendBlock(bits, blockB, RdsBlock.OffsetB);
            AppendBlock(bits, blockC, versionB ? RdsBlock.OffsetCPrime : RdsBlock.OffsetC);
            AppendBlock(bits, blockD, RdsBlock.OffsetD);
            return bits.ToArray();
        }

        private static void AppendBlock(List<bool> bits, int information, int offset)
        {
            int block = RdsBlock.Encode(information, offset);
            for (int bit = 25; bit >= 0; bit--)
                bits.Add(((block >> bit) & 1) != 0);
        }

        /// <summary>
        /// The chips a transmitter sends for <paramref name="bits"/>: differentially encoded (so the receiver need
        /// not know the carrier's polarity), then each bit as a pair of half-bit chips, +1 −1 for a one and −1 +1 for
        /// a zero. The sequence is meant to loop: the encoding of the first bit continues from the last.
        /// </summary>
        public static sbyte[] Chips(ReadOnlySpan<bool> bits)
        {
            // Find the state the loop ends in, so the first bit follows on from the last
            bool state = false;
            foreach (bool bit in bits)
                state ^= bit;
            // With an odd number of ones the loop cannot close on itself; the seam then decodes as one wrong bit
            var chips = new sbyte[bits.Length * 2];
            for (int i = 0; i < bits.Length; i++)
            {
                state ^= bits[i];
                chips[2 * i] = state ? (sbyte)1 : (sbyte)-1;
                chips[2 * i + 1] = state ? (sbyte)-1 : (sbyte)1;
            }
            return chips;
        }
    }
}
