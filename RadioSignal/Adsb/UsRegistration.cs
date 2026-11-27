using System;
using System.Text;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// The FAA assigns US transponder addresses from N-numbers by a fixed rule: A00001 is N1, ADF7C7 is N99999, and
    /// everything between them is the N-numbers in order. N-numbers are "N", a first digit 1–9, then up to four more
    /// digits, then at most two letters (no I or O), five characters at most after the N. So the registration of a
    /// US aircraft follows from its address with no database. This class converts both ways.
    /// </summary>
    public static class UsRegistration
    {
        public const uint First = 0xA00001;
        public const uint Last = 0xADF7C7;

        private const string Letters = "ABCDEFGHJKLMNPQRSTUVWXYZ"; // 24, no I or O
        private const string Digits = "0123456789";

        // How many N-numbers each position holds below it. A letter suffix is none, one letter, or two letters.
        private const int SuffixSize = 1 + 24 * (1 + 24);            // 601
        private const int Bucket4 = 1 + 24 + 10;                     // after four digits: nothing, a letter or a digit
        private const int Bucket3 = 10 * Bucket4 + SuffixSize;       // 951
        private const int Bucket2 = 10 * Bucket3 + SuffixSize;       // 10111
        private const int Bucket1 = 10 * Bucket2 + SuffixSize;       // 101711

        /// <summary>Whether the address is in the US civil N-number block.</summary>
        public static bool IsUsCivil(uint address) => address >= First && address <= Last;

        /// <summary>The N-number for a US address ("N12345"), or null outside the block.</summary>
        public static string? FromAddress(uint address)
        {
            address &= 0xFFFFFF;
            if (!IsUsCivil(address)) return null;
            int rem = (int)(address - First);
            var sb = new StringBuilder("N", 6);
            sb.Append((char)('1' + rem / Bucket1));
            rem %= Bucket1;
            foreach (int bucket in new[] { Bucket2, Bucket3 })
            {
                if (rem < SuffixSize) return sb.Append(Suffix(rem)).ToString();
                rem -= SuffixSize;
                sb.Append((char)('0' + rem / bucket));
                rem %= bucket;
            }
            if (rem < SuffixSize) return sb.Append(Suffix(rem)).ToString();
            rem -= SuffixSize;
            sb.Append((char)('0' + rem / Bucket4));
            rem %= Bucket4;
            if (rem > 0) sb.Append((Letters + Digits)[rem - 1]);
            return sb.ToString();
        }

        /// <summary>The address for an N-number ("N12345" or "12345", any case), or null if it isn't a valid one.</summary>
        public static uint? ToAddress(string registration)
        {
            string n = registration.Trim().ToUpperInvariant();
            if (n.StartsWith('N')) n = n[1..];
            if (n.Length is < 1 or > 5 || n[0] is < '1' or > '9') return null;
            int offset = (n[0] - '1') * Bucket1;
            int pos = 1;
            int[] buckets = { Bucket2, Bucket3, Bucket4 };
            foreach (int bucket in buckets)
            {
                if (pos == n.Length) return First + (uint)offset;
                if (!char.IsDigit(n[pos])) return WithLetters(offset, n[pos..]);
                offset += SuffixSize + (n[pos] - '0') * bucket;
                pos++;
            }
            // Four digits so far: at most one more character, a letter or a digit
            if (pos == n.Length) return First + (uint)offset;
            int last = (Letters + Digits).IndexOf(n[pos]);
            return last < 0 || pos + 1 != n.Length ? null : First + (uint)(offset + last + 1);
        }

        private static uint? WithLetters(int offset, string letters)
        {
            if (letters.Length > 2) return null;
            int s = SuffixOffset(letters);
            return s < 0 ? null : First + (uint)(offset + s);
        }

        private static string Suffix(int offset)
        {
            if (offset == 0) return "";
            char first = Letters[(offset - 1) / 25];
            int rem = (offset - 1) % 25;
            return rem == 0 ? first.ToString() : first.ToString() + Letters[rem - 1];
        }

        private static int SuffixOffset(string letters)
        {
            if (letters.Length == 0) return 0;
            int a = Letters.IndexOf(letters[0]);
            if (a < 0) return -1;
            if (letters.Length == 1) return 1 + a * 25;
            int b = Letters.IndexOf(letters[1]);
            return b < 0 ? -1 : 1 + a * 25 + 1 + b;
        }
    }
}
