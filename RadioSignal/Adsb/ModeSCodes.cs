using System;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// Field codings shared by several downlink formats: bit extraction, the 6-bit callsign alphabet, the 13-bit
    /// identity (squawk) and altitude codes, and the Gillham (Mode C gray code) altitudes older transponders send.
    /// </summary>
    public static class ModeSCodes
    {
        /// <summary>The 6-bit character set; '#' marks a code that is not a character.</summary>
        public const string Charset = "#ABCDEFGHIJKLMNOPQRSTUVWXYZ##### ###############0123456789######";

        /// <summary>Bits <paramref name="first"/>..<paramref name="last"/>, 1-based and inclusive as in the standards (at most 64).</summary>
        public static long Bits(ReadOnlySpan<byte> m, int first, int last)
        {
            long v = 0;
            for (int i = first; i <= last; i++)
            {
                int bit = i - 1;
                v = (v << 1) | (uint)((m[bit >> 3] >> (7 - (bit & 7))) & 1);
            }
            return v;
        }

        /// <summary>Writes <paramref name="value"/> into bits <paramref name="first"/>..<paramref name="last"/> (1-based).</summary>
        public static void SetBits(Span<byte> m, int first, int last, long value)
        {
            for (int i = last; i >= first; i--, value >>= 1)
            {
                int bit = i - 1;
                byte mask = (byte)(0x80 >> (bit & 7));
                if ((value & 1) != 0) m[bit >> 3] |= mask; else m[bit >> 3] &= (byte)~mask;
            }
        }

        /// <summary>Eight 6-bit characters from <paramref name="firstBit"/>, trailing spaces trimmed; null if any is not a character.</summary>
        public static string? DecodeCallsign(ReadOnlySpan<byte> m, int firstBit)
        {
            Span<char> chars = stackalloc char[8];
            for (int k = 0; k < 8; k++)
            {
                char c = Charset[(int)Bits(m, firstBit + 6 * k, firstBit + 6 * k + 5)];
                if (c == '#') return null;
                chars[k] = c;
            }
            return new string(chars).TrimEnd();
        }

        /// <summary>The 6-bit code of <paramref name="c"/> (space for anything outside the alphabet).</summary>
        public static int EncodeChar(char c)
        {
            int i = Charset.IndexOf(char.ToUpperInvariant(c));
            return i <= 0 ? 32 : i;
        }

        /// <summary>
        /// The 13-bit identity / altitude field, in its transmitted order C1 A1 C2 A2 C4 A4 X B1 D1 B2 D2 B4 D4,
        /// regrouped as a Mode A word 0xABCD with one octal digit per nibble (bit 0 of a nibble is the "1" pulse).
        /// </summary>
        public static int Id13ToModeA(int id13)
        {
            int a = 0;
            if ((id13 & 0x1000) != 0) a |= 0x0010; // C1
            if ((id13 & 0x0800) != 0) a |= 0x1000; // A1
            if ((id13 & 0x0400) != 0) a |= 0x0020; // C2
            if ((id13 & 0x0200) != 0) a |= 0x2000; // A2
            if ((id13 & 0x0100) != 0) a |= 0x0040; // C4
            if ((id13 & 0x0080) != 0) a |= 0x4000; // A4
            // 0x0040 is X (or M in an altitude)
            if ((id13 & 0x0020) != 0) a |= 0x0100; // B1
            if ((id13 & 0x0010) != 0) a |= 0x0001; // D1 (or Q in an altitude)
            if ((id13 & 0x0008) != 0) a |= 0x0200; // B2
            if ((id13 & 0x0004) != 0) a |= 0x0002; // D2
            if ((id13 & 0x0002) != 0) a |= 0x0400; // B4
            if ((id13 & 0x0001) != 0) a |= 0x0004; // D4
            return a;
        }

        /// <summary>The inverse of <see cref="Id13ToModeA"/>.</summary>
        public static int ModeAToId13(int a)
        {
            int id = 0;
            if ((a & 0x0010) != 0) id |= 0x1000;
            if ((a & 0x1000) != 0) id |= 0x0800;
            if ((a & 0x0020) != 0) id |= 0x0400;
            if ((a & 0x2000) != 0) id |= 0x0200;
            if ((a & 0x0040) != 0) id |= 0x0100;
            if ((a & 0x4000) != 0) id |= 0x0080;
            if ((a & 0x0100) != 0) id |= 0x0020;
            if ((a & 0x0001) != 0) id |= 0x0010;
            if ((a & 0x0200) != 0) id |= 0x0008;
            if ((a & 0x0002) != 0) id |= 0x0004;
            if ((a & 0x0400) != 0) id |= 0x0002;
            if ((a & 0x0004) != 0) id |= 0x0001;
            return id;
        }

        /// <summary>The squawk the 13-bit identity field carries, as its four octal digits read in decimal (7700, 1200…).</summary>
        public static int DecodeSquawk(int id13)
        {
            int a = Id13ToModeA(id13);
            return ((a >> 12) & 7) * 1000 + ((a >> 8) & 7) * 100 + ((a >> 4) & 7) * 10 + (a & 7);
        }

        /// <summary>The 13-bit identity field for a squawk written as four octal digits (7700).</summary>
        public static int EncodeSquawk(int squawk)
        {
            int a = ((squawk / 1000) % 10 & 7) << 12 | ((squawk / 100) % 10 & 7) << 8 | ((squawk / 10) % 10 & 7) << 4 | (squawk % 10 & 7);
            return ModeAToId13(a);
        }

        /// <summary>
        /// The Gillham altitude of a Mode A-ordered word, in hundreds of feet, or null when the pattern is not a
        /// valid gray code (D1 set, no C pulse, or an impossible 100 ft digit).
        /// </summary>
        public static int? GillhamToHundreds(int modeA)
        {
            if ((modeA & unchecked((int)0xFFFF8889)) != 0 || (modeA & 0x00F0) == 0) return null;
            int oneHundreds = 0, fiveHundreds = 0;
            if ((modeA & 0x0010) != 0) oneHundreds ^= 0x007; // C1
            if ((modeA & 0x0020) != 0) oneHundreds ^= 0x003; // C2
            if ((modeA & 0x0040) != 0) oneHundreds ^= 0x001; // C4
            if ((oneHundreds & 5) == 5) oneHundreds ^= 2;     // 5 is coded as 7
            if (oneHundreds > 5) return null;

            if ((modeA & 0x0002) != 0) fiveHundreds ^= 0x0FF; // D2
            if ((modeA & 0x0004) != 0) fiveHundreds ^= 0x07F; // D4
            if ((modeA & 0x1000) != 0) fiveHundreds ^= 0x03F; // A1
            if ((modeA & 0x2000) != 0) fiveHundreds ^= 0x01F; // A2
            if ((modeA & 0x4000) != 0) fiveHundreds ^= 0x00F; // A4
            if ((modeA & 0x0100) != 0) fiveHundreds ^= 0x007; // B1
            if ((modeA & 0x0200) != 0) fiveHundreds ^= 0x003; // B2
            if ((modeA & 0x0400) != 0) fiveHundreds ^= 0x001; // B4

            if ((fiveHundreds & 1) != 0) oneHundreds = 6 - oneHundreds;
            return fiveHundreds * 5 + oneHundreds - 13;
        }

        /// <summary>
        /// The 13-bit altitude code of DF0/4/16/20 (M is 0x40, Q is 0x10), in feet. Q set: 25 ft steps. Q clear:
        /// Gillham, 100 ft steps. Null for "no altitude", metric, or an invalid gray code.
        /// </summary>
        public static int? DecodeAc13(int ac13)
        {
            if (ac13 == 0 || (ac13 & 0x0040) != 0) return null;
            if ((ac13 & 0x0010) != 0)
            {
                int n = ((ac13 & 0x1F80) >> 2) | ((ac13 & 0x0020) >> 1) | (ac13 & 0x000F);
                return n * 25 - 1000;
            }
            int? h = GillhamToHundreds(Id13ToModeA(ac13));
            return h * 100;
        }

        /// <summary>The 12-bit altitude of an airborne position (the 13-bit code without M; Q is 0x10), in feet.</summary>
        public static int? DecodeAc12(int ac12)
        {
            if (ac12 == 0) return null;
            if ((ac12 & 0x0010) != 0)
            {
                int n = ((ac12 & 0x0FE0) >> 1) | (ac12 & 0x000F);
                return n * 25 - 1000;
            }
            int ac13 = ((ac12 & 0x0FC0) << 1) | (ac12 & 0x003F);
            int? h = GillhamToHundreds(Id13ToModeA(ac13));
            return h * 100;
        }

        /// <summary>The 12-bit, 25 ft (Q = 1) altitude code for <paramref name="feet"/>.</summary>
        public static int EncodeAc12(int feet)
        {
            int n = Math.Clamp((int)Math.Round((feet + 1000) / 25.0), 0, 0x7FF);
            return ((n & 0x7F0) << 1) | 0x10 | (n & 0x0F);
        }

        /// <summary>The 13-bit, 25 ft (Q = 1, M = 0) altitude code for <paramref name="feet"/>.</summary>
        public static int EncodeAc13(int feet)
        {
            int n = Math.Clamp((int)Math.Round((feet + 1000) / 25.0), 0, 0x7FF);
            return ((n & 0x7E0) << 2) | ((n & 0x010) << 1) | 0x10 | (n & 0x0F);
        }
    }
}
