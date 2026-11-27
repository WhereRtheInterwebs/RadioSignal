using System;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// A Reed–Solomon code over GF(2^8), in Phil Karn's conventions, which UAT (DO-282B) is specified and decoded
    /// with:
    /// <list type="bullet">
    /// <item>The field polynomial is given, and the generator's roots are α^(fcr·prim) … α^((fcr + nroots − 1)·prim).</item>
    /// <item>The parity follows the data, and the first byte is the highest-degree coefficient.</item>
    /// <item>A shortened code (fewer than 255 bytes) is just the full code with leading zeros left off, so any length
    /// up to 255 works.</item>
    /// </list>
    /// Decoding corrects up to nroots/2 byte errors: Berlekamp–Massey for the error locator, a Chien search for where
    /// the errors are, and Forney's formula for their values.
    /// </summary>
    public sealed class ReedSolomon
    {
        private readonly byte[] _exp = new byte[512];
        private readonly byte[] _log = new byte[256];
        private readonly byte[] _gen;     // generator polynomial, index = degree, monic
        private readonly int _fcr, _prim;

        /// <param name="nroots">Parity bytes (twice the correctable errors).</param>
        /// <param name="fcr">First consecutive root (as a power of the primitive element).</param>
        /// <param name="prim">Step between roots.</param>
        /// <param name="poly">Field generator polynomial, with the x^8 term.</param>
        public ReedSolomon(int nroots, int fcr = 120, int prim = 1, int poly = 0x187)
        {
            NRoots = nroots;
            _fcr = fcr;
            _prim = prim;
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                _exp[i] = (byte)x;
                _log[x] = (byte)i;
                x <<= 1;
                if ((x & 0x100) != 0) x ^= poly;
            }
            for (int i = 255; i < 512; i++) _exp[i] = _exp[i - 255];

            _gen = new byte[nroots + 1];
            _gen[0] = 1;
            for (int i = 0; i < nroots; i++)
            {
                byte root = Pow((fcr + i) * prim);
                // gen *= (x + root)
                for (int k = i + 1; k > 0; k--)
                    _gen[k] = (byte)(_gen[k - 1] ^ Mul(_gen[k], root));
                _gen[0] = Mul(_gen[0], root);
            }
        }

        /// <summary>Parity bytes per codeword.</summary>
        public int NRoots { get; }

        private byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : _exp[_log[a] + _log[b]];

        private byte Div(byte a, byte b) => a == 0 ? (byte)0 : _exp[_log[a] + 255 - _log[b]];

        private byte Pow(int e)
        {
            e %= 255;
            if (e < 0) e += 255;
            return _exp[e];
        }

        /// <summary>Computes the parity of <paramref name="data"/> into <paramref name="parity"/> (<see cref="NRoots"/> bytes).</summary>
        public void Encode(ReadOnlySpan<byte> data, Span<byte> parity)
        {
            int n = NRoots;
            Span<byte> rem = stackalloc byte[n];
            rem.Clear();
            foreach (byte d in data)
            {
                byte fb = (byte)(d ^ rem[n - 1]);
                for (int i = n - 1; i > 0; i--) rem[i] = (byte)(rem[i - 1] ^ Mul(fb, _gen[i]));
                rem[0] = Mul(fb, _gen[0]);
            }
            for (int k = 0; k < n; k++) parity[k] = rem[n - 1 - k];
        }

        /// <summary>
        /// Corrects <paramref name="codeword"/> (data then parity) in place. Returns the bytes corrected (0 when it was
        /// clean), or -1 when there are more errors than the code can correct (the codeword is left as it was).
        /// </summary>
        public int Decode(Span<byte> codeword)
        {
            int n = NRoots, len = codeword.Length;
            Span<byte> s = stackalloc byte[n];
            bool clean = true;
            for (int i = 0; i < n; i++)
            {
                byte root = Pow((_fcr + i) * _prim), acc = 0;
                foreach (byte c in codeword) acc = (byte)(Mul(acc, root) ^ c);
                s[i] = acc;
                if (acc != 0) clean = false;
            }
            if (clean) return 0;

            // Berlekamp–Massey: the error locator Λ
            Span<byte> lambda = stackalloc byte[n + 1], b = stackalloc byte[n + 1], t = stackalloc byte[n + 1];
            lambda.Clear(); b.Clear();
            lambda[0] = b[0] = 1;
            int l = 0, m = 1;
            byte bd = 1;
            for (int r = 0; r < n; r++)
            {
                byte d = s[r];
                for (int i = 1; i <= l; i++) d ^= Mul(lambda[i], s[r - i]);
                if (d == 0) { m++; continue; }
                byte coef = Div(d, bd);
                if (2 * l <= r)
                {
                    lambda.CopyTo(t);
                    for (int i = 0; i + m <= n; i++) lambda[i + m] ^= Mul(coef, b[i]);
                    l = r + 1 - l;
                    t.CopyTo(b);
                    bd = d;
                    m = 1;
                }
                else
                {
                    for (int i = 0; i + m <= n; i++) lambda[i + m] ^= Mul(coef, b[i]);
                    m++;
                }
            }
            if (l == 0 || l > n / 2) return -1;

            // Chien search over the positions this (shortened) codeword has: degree p is byte len − 1 − p
            Span<int> where = stackalloc int[l];
            int found = 0;
            for (int p = 0; p < len; p++)
            {
                byte xinv = Pow(-p * _prim), acc = 0, pw = 1;
                for (int i = 0; i <= l; i++)
                {
                    acc ^= Mul(lambda[i], pw);
                    pw = Mul(pw, xinv);
                }
                if (acc == 0)
                {
                    if (found == l) return -1;
                    where[found++] = p;
                }
            }
            if (found != l) return -1;

            // Forney: Ω = S·Λ mod x^n; e = X^(1 − fcr) · Ω(X⁻¹) / Λ'(X⁻¹)
            Span<byte> omega = stackalloc byte[n];
            omega.Clear();
            for (int i = 0; i < n; i++)
                for (int j = 0; j <= l && i + j < n; j++)
                    omega[i + j] ^= Mul(s[i], lambda[j]);

            Span<byte> values = stackalloc byte[l];
            for (int k = 0; k < l; k++)
            {
                int p = where[k];
                byte xinv = Pow(-p * _prim);
                byte num = 0, pw = 1;
                for (int i = 0; i < n; i++) { num ^= Mul(omega[i], pw); pw = Mul(pw, xinv); }
                byte den = 0;
                pw = 1; // xinv^(i−1) for odd i
                for (int i = 1; i <= l; i += 2)
                {
                    den ^= Mul(lambda[i], pw);
                    pw = Mul(pw, Mul(xinv, xinv));
                }
                if (den == 0) return -1;
                values[k] = Mul(Div(num, den), Pow(p * _prim * (1 - _fcr)));
            }
            for (int k = 0; k < l; k++) codeword[len - 1 - where[k]] ^= values[k];

            // A miscorrection would leave syndromes behind: check, and undo if so
            for (int i = 0; i < n; i++)
            {
                byte root = Pow((_fcr + i) * _prim), acc = 0;
                foreach (byte c in codeword) acc = (byte)(Mul(acc, root) ^ c);
                if (acc != 0)
                {
                    for (int k = 0; k < l; k++) codeword[len - 1 - where[k]] ^= values[k];
                    return -1;
                }
            }
            return l;
        }
    }
}
