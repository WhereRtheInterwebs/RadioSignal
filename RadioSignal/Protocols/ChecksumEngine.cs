using System;
using System.Collections.Generic;

namespace RadioSignal.Protocols
{
    /// <summary>
    /// Bit-exact checksum algorithms of any width (1..32 bits) over a '0'/'1' data string: CRC (Rocksoft model), LFSR digest,
    /// word sums and a free linear map. Unlike the legacy byte routines, data that is not a whole number of bytes is never padded.
    /// </summary>
    public static class ChecksumEngine
    {
        public const int MaxWidth = 32;

        public static ulong Mask(int width) => width >= 64 ? ulong.MaxValue : (1UL << width) - 1UL;

        public static ulong Reflect(ulong value, int width)
        {
            ulong r = 0;
            for (int i = 0; i < width; i++)
            {
                r = (r << 1) | (value & 1UL);
                value >>= 1;
            }
            return r;
        }

        /// <summary>Reverses the byte order of a width-bit value (width a multiple of 8; otherwise unchanged).</summary>
        public static ulong SwapBytes(ulong value, int width)
        {
            if (width < 16 || width % 8 != 0) return value;
            ulong r = 0;
            for (int i = 0; i < width / 8; i++)
            {
                r = (r << 8) | (value & 0xFF);
                value >>= 8;
            }
            return r;
        }

        /// <summary>The data bits as 0/1 bytes, each byte's bits reversed when <paramref name="reflectBytes"/> (a short last byte is reversed within itself).</summary>
        public static byte[] ToBits(ReadOnlySpan<char> data, bool reflectBytes = false)
        {
            var bits = new byte[data.Length];
            for (int i = 0; i < data.Length; i++) bits[i] = data[i] == '1' ? (byte)1 : (byte)0;
            if (reflectBytes) ReflectBytesInPlace(bits);
            return bits;
        }

        public static void ReflectBytesInPlace(byte[] bits)
        {
            for (int start = 0; start < bits.Length; start += 8)
                Array.Reverse(bits, start, Math.Min(8, bits.Length - start));
        }

        /// <summary>CRC register after feeding <paramref name="bits"/> (already in feed order) MSB-first into a width-bit register.</summary>
        public static ulong CrcRegister(ReadOnlySpan<byte> bits, int width, ulong poly, ulong init)
        {
            ulong mask = Mask(width);
            int topShift = width - 1;
            ulong reg = init & mask;
            poly &= mask;
            for (int i = 0; i < bits.Length; i++)
            {
                ulong top = (reg >> topShift) & 1UL;
                reg = (reg << 1) & mask;
                if ((top ^ bits[i]) != 0) reg ^= poly;
            }
            return reg;
        }

        public static ulong Crc(ReadOnlySpan<char> data, int width, ulong poly, ulong init, bool refIn, bool refOut, ulong xorOut)
        {
            var bits = ToBits(data, refIn);
            ulong reg = CrcRegister(bits, width, poly, init);
            if (refOut) reg = Reflect(reg, width);
            return (reg ^ xorOut) & Mask(width);
        }

        /// <summary>
        /// LFSR digest: XOR of the rolling key at every set data bit. Normal: bits in order, key rolled right (Galois, generator applied
        /// when the dropped LSB was 1), as rtl_433 lfsr_digest8/16. Reflected: bits last to first, key rolled left.
        /// </summary>
        public static ulong Lfsr(ReadOnlySpan<byte> bits, int width, ulong gen, ulong key, bool reflect)
        {
            ulong mask = Mask(width);
            ulong topBit = 1UL << (width - 1);
            gen &= mask;
            key &= mask;
            ulong sum = 0;
            int n = bits.Length;
            for (int j = 0; j < n; j++)
            {
                byte b = reflect ? bits[n - 1 - j] : bits[j];
                if (b != 0) sum ^= key;
                if (!reflect)
                    key = (key & 1UL) != 0 ? (key >> 1) ^ gen : key >> 1;
                else
                    key = (key & topBit) != 0 ? ((key << 1) & mask) ^ gen : (key << 1) & mask;
            }
            return sum;
        }

        public static ulong Lfsr(ReadOnlySpan<char> data, int width, ulong gen, ulong key, bool reflect, ulong xorOut)
            => (Lfsr(ToBits(data), width, gen, key, reflect) ^ xorOut) & Mask(width);

        /// <summary>Raw sum of wordBits-wide words (a short last word is padded with zeros on the right), not reduced.</summary>
        public static ulong RawWordSum(ReadOnlySpan<char> data, int wordBits)
        {
            ulong sum = 0;
            for (int i = 0; i < data.Length; i += wordBits)
            {
                ulong w = 0;
                for (int k = 0; k < wordBits; k++)
                {
                    int idx = i + k;
                    w = (w << 1) | (idx < data.Length && data[idx] == '1' ? 1UL : 0UL);
                }
                sum += w;
            }
            return sum;
        }

        public static ulong Sum(ReadOnlySpan<char> data, int width, int wordBits, ulong init, bool negate, ulong xorOut)
        {
            ulong mask = Mask(width);
            ulong s = (init + RawWordSum(data, Math.Clamp(wordBits, 1, 32))) & mask;
            if (negate) s = (0UL - s) & mask;
            return (s ^ xorOut) & mask;
        }

        public static ulong LinearMap(ReadOnlySpan<char> data, IReadOnlyList<uint>? columns, ulong constant, int width)
        {
            ulong v = constant;
            if (columns != null)
            {
                int n = Math.Min(data.Length, columns.Count);
                for (int i = 0; i < n; i++)
                    if (data[i] == '1') v ^= columns[i];
            }
            return v & Mask(width);
        }

        /// <summary>
        /// Digest for the generic algorithms (Crc, Lfsr, Sum, LinearMap) as it appears in the packet's digest field
        /// (byte-swapped when DigestLittleEndian). Returns null for other algorithms.
        /// </summary>
        public static ulong? Compute(ReadOnlySpan<char> data, PacketChecksumDefinition def)
        {
            int width = Math.Clamp(def.ChecksumBitLength, 1, MaxWidth);
            ulong value;
            switch (def.Algorithm)
            {
                case PacketChecksumAlgorithm.Crc:
                    value = Crc(data, width, def.Polynomial, def.InitialValue, def.ReflectIn, def.ReflectOut, def.FinalXor);
                    break;
                case PacketChecksumAlgorithm.Lfsr:
                    value = Lfsr(data, width, def.Polynomial, def.InitialValue, def.ReflectIn, def.FinalXor);
                    break;
                case PacketChecksumAlgorithm.Sum:
                    value = Sum(data, width, def.WordBits, def.InitialValue, def.Negate, def.FinalXor);
                    break;
                case PacketChecksumAlgorithm.LinearMap:
                    value = LinearMap(data, def.LinearColumns, def.FinalXor, width);
                    break;
                default:
                    return null;
            }
            return def.DigestLittleEndian ? SwapBytes(value, width) : value;
        }
    }
}
