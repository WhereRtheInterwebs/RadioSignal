using System;
using System.Collections.Generic;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// The Mode S parity: a 24-bit CRC with generator 0x1FFF409 over every bit before the last 24. For DF17/18 the
    /// last 24 bits hold the CRC itself, so a clean message has syndrome 0. For DF11 the CRC is XORed with the
    /// interrogator code (so the syndrome is a small number). For DF0/4/5/16/20/21 it is XORed with the aircraft's
    /// address (so the syndrome <i>is</i> the address).
    /// <para>
    /// The code is linear, so the syndrome of a damaged message is the clean syndrome XOR the syndrome of the error
    /// pattern alone. Tables of the syndromes of every 1- and 2-bit error turn a nonzero DF17 syndrome straight into
    /// the bits to flip.
    /// </para>
    /// </summary>
    public static class ModeSCrc
    {
        /// <summary>Generator polynomial without its x^24 term.</summary>
        public const uint Polynomial = 0xFFF409;

        /// <summary>The DF field (the first 5 bits) is never corrected: it decides how the rest is read.</summary>
        private const int FirstCorrectableBit = 5;

        private static readonly uint[] Table = BuildTable();
        private static readonly Lazy<Dictionary<uint, int>> LongErrors = new(() => BuildErrorTable(112, 2));
        private static readonly Lazy<Dictionary<uint, int>> ShortErrors = new(() => BuildErrorTable(56, 1));

        private static uint[] BuildTable()
        {
            var t = new uint[256];
            for (int i = 0; i < 256; i++)
            {
                uint c = (uint)i << 16;
                for (int b = 0; b < 8; b++)
                    c = (c & 0x800000) != 0 ? (c << 1) ^ Polynomial : c << 1;
                t[i] = c & 0xFFFFFF;
            }
            return t;
        }

        /// <summary>The 24-bit CRC of <paramref name="data"/> (MSB first, initial value 0).</summary>
        public static uint Compute(ReadOnlySpan<byte> data)
        {
            uint crc = 0;
            foreach (byte b in data)
                crc = ((crc << 8) ^ Table[((crc >> 16) ^ b) & 0xFF]) & 0xFFFFFF;
            return crc;
        }

        /// <summary>The CRC of everything before the last 3 bytes, XOR the last 3 bytes.</summary>
        public static uint Syndrome(ReadOnlySpan<byte> message)
        {
            int n = message.Length;
            uint parity = (uint)(message[n - 3] << 16 | message[n - 2] << 8 | message[n - 1]);
            return Compute(message[..(n - 3)]) ^ parity;
        }

        /// <summary>
        /// Flips the bits whose error pattern has <paramref name="syndrome"/>, so the syndrome becomes 0. Returns how
        /// many bits were flipped, or -1 if no unambiguous pattern of up to <paramref name="maxBits"/> bits explains
        /// it. A 56-bit message is corrected by one bit at most: the short code has too little distance for two.
        /// </summary>
        public static int TryCorrect(Span<byte> message, uint syndrome, int maxBits)
        {
            if (syndrome == 0) return 0;
            if (maxBits <= 0) return -1;
            var map = message.Length == 14 ? LongErrors.Value : message.Length == 7 ? ShortErrors.Value : null;
            if (map is null || !map.TryGetValue(syndrome, out int code) || code < 0) return -1;
            int b1 = (code & 0xFF) - 1, b2 = ((code >> 8) & 0xFF) - 1;
            int count = b2 >= 0 ? 2 : 1;
            if (count > maxBits) return -1;
            message[b1 >> 3] ^= (byte)(0x80 >> (b1 & 7));
            if (b2 >= 0) message[b2 >> 3] ^= (byte)(0x80 >> (b2 & 7));
            return count;
        }

        /// <summary>
        /// The syndrome of every error pattern of up to <paramref name="maxErrors"/> bits, mapped to the bits
        /// (1-based, second in the high byte). A syndrome two patterns share is ambiguous and stored as -1.
        /// </summary>
        private static Dictionary<uint, int> BuildErrorTable(int bits, int maxErrors)
        {
            var single = new uint[bits];
            var buf = new byte[bits / 8];
            for (int i = 0; i < bits; i++)
            {
                Array.Clear(buf);
                buf[i >> 3] = (byte)(0x80 >> (i & 7));
                single[i] = Syndrome(buf);
            }

            var map = new Dictionary<uint, int>();
            void Add(uint s, int code)
            {
                if (s == 0) return;
                if (map.TryGetValue(s, out int existing)) { if (existing != code) map[s] = -1; }
                else map[s] = code;
            }

            for (int i = FirstCorrectableBit; i < bits; i++) Add(single[i], i + 1);
            if (maxErrors >= 2)
                for (int i = FirstCorrectableBit; i < bits; i++)
                    for (int j = i + 1; j < bits; j++)
                        Add(single[i] ^ single[j], (i + 1) | ((j + 1) << 8));
            return map;
        }
    }
}
