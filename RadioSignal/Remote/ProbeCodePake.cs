using System;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace RadioSignal.Remote
{
    /// <summary>
    /// SPAKE2 (RFC 9382's construction) over the 2048-bit MODP group of RFC 3526, keyed by the 6-digit pairing code
    /// typed into a probe. A code that short could be guessed offline from any exchange that reveals something
    /// derived from it, so the probe and the desktop never exchange anything like that. Each blinds an ephemeral
    /// Diffie-Hellman share with the code: X = g^x·M^w from the desktop, Y = g^y·N^w from the probe. Only a side that
    /// used the same code ends up with the same secret K = g^(xy).
    /// <para>
    /// An eavesdropper learns nothing about the code. Someone who stands in for one side gets one guess per exchange,
    /// and a wrong guess shows up as a failed key confirmation. The probe drops a typed code after one attempt, and
    /// the desktop's code dies after <see cref="ProbeDeviceRegistry.MaxCodeAttempts"/> wrong ones. M and N are hashed
    /// into the group from fixed labels, so nobody knows their discrete logarithms.
    /// </para>
    /// </summary>
    internal sealed class ProbeCodePake
    {
        /// <summary>Bytes in an encoded group element (2048 bits).</summary>
        public const int ElementBytes = 256;

        // RFC 3526 §3, the 2048-bit MODP group: p = 2^2048 - 2^1984 - 1 + 2^64 * (floor(2^1918 * pi) + 124476), a safe
        // prime (q = (p-1)/2 is prime too). g = 2 generates the subgroup of order q.
        private const string PrimeHex =
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD1" +
            "29024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
            "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245" +
            "E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3D" +
            "C2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
            "83655D23DCA3AD961C62F356208552BB9ED529077096966D" +
            "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
            "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9" +
            "DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
            "15728E5A8AACAA68FFFFFFFFFFFFFFFF";

        internal static readonly BigInteger P = new(Convert.FromHexString(PrimeHex), isUnsigned: true, isBigEndian: true);
        internal static readonly BigInteger Q = (P - 1) / 2;
        internal static readonly BigInteger G = 2;
        internal static readonly BigInteger M = HashToGroup("RadioSignal probe code pairing M");
        internal static readonly BigInteger N = HashToGroup("RadioSignal probe code pairing N");

        private readonly bool _desktop;
        private readonly BigInteger _w;
        private readonly BigInteger _secretExponent;

        private ProbeCodePake(bool desktop, BigInteger w)
        {
            _desktop = desktop;
            _w = w;
            _secretExponent = RandomExponent();
            var blind = BigInteger.ModPow(desktop ? M : N, _w, P);
            Share = Encode(BigInteger.ModPow(G, _secretExponent, P) * blind % P);
        }

        /// <summary>The desktop's side (sends X).</summary>
        public static ProbeCodePake ForDesktop(string code) => new(desktop: true, CodeScalar(code));

        /// <summary>The probe's side (sends Y).</summary>
        public static ProbeCodePake ForProbe(string code) => new(desktop: false, CodeScalar(code));

        /// <summary>The desktop's side, keyed by a password scalar from <see cref="PasswordScalar"/>.</summary>
        public static ProbeCodePake ForDesktop(BigInteger w) => new(desktop: true, w);

        /// <summary>The probe's side, keyed by a password scalar from <see cref="PasswordScalar"/>.</summary>
        public static ProbeCodePake ForProbe(BigInteger w) => new(desktop: false, w);

        /// <summary>
        /// A password as a scalar for another use of this exchange (the Bluetooth setup code, a LAN key): SHA-256 of
        /// <paramref name="label"/> and the password, reduced mod q. Each use has its own label, so a share made for
        /// one is no use in another.
        /// </summary>
        internal static BigInteger PasswordScalar(string label, string password)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(label + "\0" + password));
            var w = new BigInteger(hash, isUnsigned: true, isBigEndian: true) % Q;
            return w.IsZero ? BigInteger.One : w;
        }

        /// <summary>This side's blinded share, to send.</summary>
        public byte[] Share { get; }

        /// <summary>
        /// The shared secret K from the other side's share, encoded. Both sides get the same K only if they used the
        /// same code; key confirmation shows whether they did. Throws <see cref="IOException"/> for a share outside
        /// the group.
        /// </summary>
        public byte[] SecretFrom(ReadOnlySpan<byte> theirShare)
        {
            if (theirShare.Length != ElementBytes)
                throw new IOException("a pairing share of the wrong size");
            var theirs = new BigInteger(theirShare, isUnsigned: true, isBigEndian: true);
            if (!InGroup(theirs))
                throw new IOException("a pairing share outside the group");
            // Unblind with the other side's constant: X·M^-w = g^x, or Y·N^-w = g^y (the inverse of an element of order q is its (q-1)th power)
            var unblind = BigInteger.ModPow(_desktop ? N : M, Q - _w, P);
            var k = BigInteger.ModPow(theirs * unblind % P, _secretExponent, P);
            if (k <= BigInteger.One)
                throw new IOException("a degenerate pairing share");
            return Encode(k);
        }

        /// <summary>The code as a scalar: SHA-256 of a label and the digits, reduced mod q.</summary>
        internal static BigInteger CodeScalar(string code)
        {
            string digits = Normalize(code);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("RadioSignal probe code v1\0" + digits));
            var w = new BigInteger(hash, isUnsigned: true, isBigEndian: true) % Q;
            return w.IsZero ? BigInteger.One : w;
        }

        /// <summary>The code's digits alone ("525 823" and "525-823" are "525823").</summary>
        public static string Normalize(string code)
        {
            var digits = new StringBuilder(code.Length);
            foreach (char c in code)
            {
                if (char.IsAsciiDigit(c))
                    digits.Append(c);
            }
            return digits.ToString();
        }

        /// <summary>True for an element of the order-q subgroup other than 1 (rejects 0, 1, p-1 and the other coset).</summary>
        internal static bool InGroup(BigInteger v) =>
            v > BigInteger.One && v < P - 1 && BigInteger.ModPow(v, Q, P).IsOne;

        /// <summary>A uniform exponent in [1, q): 64 bits more than q, reduced, so the bias is negligible.</summary>
        private static BigInteger RandomExponent()
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(ElementBytes + 8);
            var e = new BigInteger(bytes, isUnsigned: true, isBigEndian: true) % (Q - 1);
            return e + 1;
        }

        /// <summary>
        /// A group element nobody knows the discrete logarithm of: SHA-256 in counter mode, expanded 64 bits past p, reduced
        /// mod p, then squared, which lands in the order-q subgroup of quadratic residues.
        /// </summary>
        private static BigInteger HashToGroup(string label)
        {
            byte[] expanded = new byte[ElementBytes + 8];
            byte[] seed = Encoding.UTF8.GetBytes(label);
            for (int block = 0, offset = 0; offset < expanded.Length; block++, offset += 32)
            {
                byte[] input = new byte[seed.Length + 1];
                seed.CopyTo(input, 0);
                input[^1] = (byte)block;
                byte[] digest = SHA256.HashData(input);
                Array.Copy(digest, 0, expanded, offset, Math.Min(32, expanded.Length - offset));
            }
            var u = new BigInteger(expanded, isUnsigned: true, isBigEndian: true) % P;
            var element = BigInteger.ModPow(u, 2, P);
            if (!InGroup(element))
                throw new InvalidOperationException($"{label} doesn't hash into the group");
            return element;
        }

        internal static byte[] Encode(BigInteger v)
        {
            byte[] raw = v.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (raw.Length == ElementBytes)
                return raw;
            byte[] padded = new byte[ElementBytes];
            raw.CopyTo(padded, ElementBytes - raw.Length);
            return padded;
        }
    }
}
