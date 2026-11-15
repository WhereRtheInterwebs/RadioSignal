using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace RadioSignal.Protocols
{
    /// <summary>Limits for <see cref="ChecksumFinder.Find"/>. Leave the digest/data fields null to search every plausible location.</summary>
    public sealed class ChecksumSearchOptions
    {
        /// <summary>Only test a digest at these bits (e.g. the range selected in Bit Hunter).</summary>
        public int? DigestOffset { get; init; }
        public int? DigestLength { get; init; }
        /// <summary>Digest widths tried when no digest location is given.</summary>
        public int[] Widths { get; init; } = { 8, 16, 4, 12, 24, 32 };
        /// <summary>How many bits after the digest (padding / trailer) are allowed when searching.</summary>
        public int MaxTrailingBits { get; init; } = 16;
        public int MaxResults { get; init; } = 12;
        /// <summary>Cap on distinct packets used (the rest only add verification time).</summary>
        public int MaxPackets { get; init; } = 400;
    }

    public sealed record ChecksumCandidate
    {
        public PacketChecksumDefinition Definition { get; init; } = new();
        /// <summary>Short label, e.g. "CRC-16/XMODEM" or "CRC-16 poly 0x1021".</summary>
        public string Name { get; init; } = string.Empty;
        /// <summary>Parameter summary.</summary>
        public string Details { get; init; } = string.Empty;
        public int Matched { get; init; }
        public int Tested { get; init; }
        /// <summary>Indexes (into the packets passed in) that did not match: usually bit errors.</summary>
        public IReadOnlyList<int> Mismatched { get; init; } = Array.Empty<int>();
        /// <summary>False for a linear map whose varying bits were not all resolved (validates seen packets, cannot synthesize new values).</summary>
        public bool IsComplete { get; init; } = true;
        internal int Score { get; init; }
    }

    public sealed record ChecksumSearchResult
    {
        public List<ChecksumCandidate> Candidates { get; init; } = new();
        public int PacketLength { get; init; }
        public int DistinctPackets { get; init; }
        public int IgnoredPackets { get; init; }
        public int VaryingBits { get; init; }
        public List<string> Notes { get; init; } = new();
    }

    /// <summary>
    /// Works out the checksum of an unknown protocol from a set of captures. Three methods:
    /// <list type="bullet">
    /// <item>CRC: XOR of two same-length packets cancels init and final XOR, so every packet pair gives a polynomial
    /// M(x) = Ddiff(x)·x^W + digestdiff(x) that the generator must divide; the GCD of all of them reveals it from a handful of packets.
    /// Tried for every digest location and width, both input/output reflections and both digest byte orders.</item>
    /// <item>LFSR-8 digest (brute force over generators, key solved linearly) and word sums (bytes / nibbles / 16-bit, plain, negated or XOR'd).</item>
    /// <item>Linear map: Gaussian elimination over GF(2) recovers the digest contribution of every data bit for any linear checksum,
    /// even one with no known structure; needs more packets than there are varying data bits.</item>
    /// </list>
    /// </summary>
    public static class ChecksumFinder
    {
        private sealed class Pkt
        {
            public int Index;
            public string Bin = string.Empty;
            public byte[] Bits = Array.Empty<byte>();
        }

        private sealed record Location(int DigestOffset, int Width);

        public static ChecksumSearchResult Find(IReadOnlyList<string> packets, ChecksumSearchOptions? options = null, CancellationToken ct = default)
        {
            options ??= new ChecksumSearchOptions();
            var notes = new List<string>();

            var cleaned = packets
                .Select((b, i) => (Index: i, Bin: new string((b ?? string.Empty).Where(c => c is '0' or '1').ToArray())))
                .Where(p => p.Bin.Length >= 8)
                .ToList();
            if (cleaned.Count == 0)
                return new ChecksumSearchResult { Notes = { "No packets with bits to analyse." } };

            // Checksum math only lines up across packets of one length: use the most common one
            int length = cleaned.GroupBy(p => p.Bin.Length).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key;
            int ignored = cleaned.Count(p => p.Bin.Length != length);
            if (ignored > 0)
                notes.Add($"{ignored} packet(s) of a different length than {length} bits were ignored.");

            var distinct = cleaned.Where(p => p.Bin.Length == length)
                .GroupBy(p => p.Bin).Select(g => g.First())
                .Take(options.MaxPackets)
                .Select(p => new Pkt { Index = p.Index, Bin = p.Bin, Bits = ChecksumEngine.ToBits(p.Bin) })
                .ToList();

            int varying = 0, firstVarying = length;
            for (int b = 0; b < length; b++)
            {
                if (distinct.Any(p => p.Bits[b] != distinct[0].Bits[b]))
                {
                    varying++;
                    firstVarying = Math.Min(firstVarying, b);
                }
            }

            var result = new ChecksumSearchResult
            {
                PacketLength = length,
                DistinctPackets = distinct.Count,
                IgnoredPackets = ignored,
                VaryingBits = varying,
                Notes = notes
            };

            if (distinct.Count < 3)
            {
                notes.Add($"Only {distinct.Count} distinct packet(s): capture more packets with different contents (at least 6, ideally 20+).");
                return result;
            }

            var locations = BuildLocations(length, options);
            var found = new List<ChecksumCandidate>();
            var insufficient = new HashSet<int>();

            // Base packet for differentials: retried with the second packet when the first may hold a bit error
            for (int baseIdx = 0; baseIdx < 2 && found.Count == 0; baseIdx++)
            {
                var ordered = distinct.ToList();
                if (baseIdx == 1) (ordered[0], ordered[1]) = (ordered[1], ordered[0]);

                foreach (var loc in locations)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!DigestVaries(ordered, loc)) continue;

                    found.AddRange(SearchCrc(ordered, loc, firstVarying, insufficient, ct));
                    if (loc.Width == 8)
                        found.AddRange(SearchLfsr8(ordered, loc, insufficient, ct));
                    found.AddRange(SearchSums(ordered, loc, insufficient));
                }

                if (found.Count == 0)
                {
                    foreach (var loc in locations)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!DigestVaries(ordered, loc)) continue;
                        var lin = SearchLinear(ordered, loc, varying, insufficient);
                        if (lin != null) found.Add(lin);
                    }
                }
            }

            foreach (int w in insufficient.OrderBy(w => w))
                notes.Add($"Some {w}-bit checks were skipped for lack of evidence: {RequiredDistinct(w, 31)}+ distinct packets are needed to trust a {w}-bit-wide CRC, more for sums and linear maps.");

            var best = found
                .GroupBy(c => Key(c.Definition))
                .Select(g => g.OrderByDescending(c => c.Score).First())
                .OrderByDescending(c => c.IsComplete)
                .ThenByDescending(c => c.Matched)
                .ThenByDescending(c => c.Score)
                .Take(options.MaxResults)
                .ToList();
            result.Candidates.AddRange(best);

            if (best.Count == 0)
            {
                notes.Add("No checksum explains these packets. Check that the captures are clean (bit errors break every algorithm), that the bits " +
                          "exclude preamble/sync, and that the packets really differ in content. Encrypted or rolling-code payloads " +
                          "usually carry a MAC that cannot be found this way.");
            }

            return result;
        }

        private static string Key(PacketChecksumDefinition d) =>
            $"{d.Algorithm}|{d.DataStartBit}|{d.DataBitLength}|{d.ChecksumBitOffset}|{d.ChecksumBitLength}|{d.Polynomial}|{d.InitialValue}|{d.FinalXor}|{d.ReflectIn}|{d.ReflectOut}|{d.DigestLittleEndian}|{d.WordBits}|{d.Negate}";

        private static List<Location> BuildLocations(int length, ChecksumSearchOptions o)
        {
            var list = new List<Location>();
            if (o.DigestOffset.HasValue && o.DigestLength.HasValue)
            {
                int w = Math.Clamp(o.DigestLength.Value, 1, ChecksumEngine.MaxWidth);
                if (o.DigestOffset.Value >= 8 && o.DigestOffset.Value + w <= length)
                    list.Add(new Location(o.DigestOffset.Value, w));
                return list;
            }

            foreach (int w in o.Widths)
            {
                if (w < 1 || w > ChecksumEngine.MaxWidth || w * 2 > length) continue;
                for (int trail = 0; trail <= o.MaxTrailingBits; trail++)
                {
                    int off = length - trail - w;
                    if (off >= 8) list.Add(new Location(off, w));
                }
            }
            return list;
        }

        private static ulong Field(byte[] bits, int off, int w)
        {
            ulong v = 0;
            for (int i = 0; i < w; i++) v = (v << 1) | bits[off + i];
            return v;
        }

        private static bool DigestVaries(List<Pkt> pk, Location loc)
        {
            ulong f0 = Field(pk[0].Bits, loc.DigestOffset, loc.Width);
            return pk.Any(p => Field(p.Bits, loc.DigestOffset, loc.Width) != f0);
        }

        /// <summary>Distinct packets needed so a match among ~2^searchBits hypotheses is not luck (pairs·W ≥ searchBits + 20).</summary>
        private static int RequiredDistinct(int width, int searchBits) => (int)Math.Ceiling((searchBits + 20.0) / width) + 1;

        // ---------------------------------------------------------------- CRC

        private static int Degree(BigInteger x) => x.IsZero ? -1 : (int)x.GetBitLength() - 1;

        private static BigInteger PolyMod(BigInteger a, BigInteger b)
        {
            int db = Degree(b);
            int da = Degree(a);
            while (da >= db)
            {
                a ^= b << (da - db);
                da = Degree(a);
            }
            return a;
        }

        private static BigInteger PolyGcd(BigInteger a, BigInteger b)
        {
            while (!b.IsZero)
            {
                var r = PolyMod(a, b);
                a = b;
                b = r;
            }
            return a;
        }

        /// <summary>Data bits [start, end) in CRC feed order: first fed bit = highest power.</summary>
        private static byte[] Feed(byte[] bits, int start, int end, bool refIn)
        {
            var f = new byte[end - start];
            Array.Copy(bits, start, f, 0, f.Length);
            if (refIn) ChecksumEngine.ReflectBytesInPlace(f);
            return f;
        }

        private static BigInteger ToPoly(byte[] a, byte[] b)
        {
            int n = a.Length;
            var le = new byte[n / 8 + 2];
            bool any = false;
            for (int j = 0; j < n; j++)
            {
                if ((a[j] ^ b[j]) == 0) continue;
                int deg = n - 1 - j;
                le[deg >> 3] |= (byte)(1 << (deg & 7));
                any = true;
            }
            return any ? new BigInteger(le, isUnsigned: true) : BigInteger.Zero;
        }

        private static ulong ToRegDomain(ulong field, int w, bool refOut, bool swap)
        {
            ulong u = swap ? ChecksumEngine.SwapBytes(field, w) : field;
            return refOut ? ChecksumEngine.Reflect(u, w) : u;
        }

        private static IEnumerable<ChecksumCandidate> SearchCrc(List<Pkt> pk, Location loc, int firstVarying, HashSet<int> insufficient, CancellationToken ct)
        {
            int w = loc.Width;
            int need = RequiredDistinct(w, w + 11);
            if (pk.Count < need)
            {
                insufficient.Add(w);
                yield break;
            }

            ulong mask = ChecksumEngine.Mask(w);
            var digests = pk.Select(p => Field(p.Bits, loc.DigestOffset, w)).ToArray();
            int pairLimit = Math.Min(pk.Count - 1, 32);
            var seen = new HashSet<string>();

            foreach (bool refIn in new[] { false, true })
            {
                // Leading bits that are the same in every packet XOR to zero, and leading zeros do not move a CRC with a zero
                // register, so one start per byte alignment covers every data start before the first varying bit.
                int alignments = refIn ? 8 : 1;
                for (int s = 0; s < alignments; s++)
                {
                    if (s > firstVarying || loc.DigestOffset - s < 8) continue;
                    ct.ThrowIfCancellationRequested();

                    var feed0 = Feed(pk[0].Bits, s, loc.DigestOffset, refIn);
                    var dPolys = new BigInteger[pairLimit];
                    for (int i = 1; i <= pairLimit; i++)
                        dPolys[i - 1] = ToPoly(Feed(pk[i].Bits, s, loc.DigestOffset, refIn), feed0);

                    foreach (bool refOut in new[] { false, true })
                    {
                        foreach (bool swap in w >= 16 && w % 8 == 0 ? new[] { false, true } : new[] { false })
                        {
                            BigInteger g = BigInteger.Zero;
                            int used = 0, outliers = 0;
                            bool bad = false;
                            for (int i = 1; i <= pairLimit && !bad; i++)
                            {
                                ulong t = ToRegDomain(digests[i] ^ digests[0], w, refOut, swap);
                                var m = (dPolys[i - 1] << w) ^ new BigInteger(t);
                                if (m.IsZero) continue;
                                if (dPolys[i - 1].IsZero) { bad = true; break; }
                                var ng = g.IsZero ? m : PolyGcd(g, m);
                                if (used >= 1 && Degree(ng) < w)
                                {
                                    // A packet with a bit error would collapse the GCD: skip a few of those
                                    if (++outliers > Math.Max(1, pairLimit / 10)) bad = true;
                                    continue;
                                }
                                g = ng;
                                used++;
                            }
                            if (bad || used + 1 < need || Degree(g) < w) continue;

                            var polys = new List<ulong>();
                            if (Degree(g) == w)
                            {
                                polys.Add((ulong)(g & new BigInteger(mask)));
                            }
                            else if (w <= 16)
                            {
                                for (ulong p = 1; p <= mask && polys.Count <= 4; p += 2)
                                {
                                    var full = (BigInteger.One << w) | new BigInteger(p);
                                    if (PolyMod(g, full).IsZero) polys.Add(p);
                                }
                                if (polys.Count > 4) continue; // ambiguous: needs more packets
                            }

                            foreach (ulong poly in polys)
                            {
                                var cand = BuildCrcCandidate(pk, loc, poly, refIn, refOut, swap, s, firstVarying);
                                if (cand != null && seen.Add(Key(cand.Definition)))
                                    yield return cand;
                            }
                        }
                    }
                }
            }
        }

        private static ChecksumCandidate? BuildCrcCandidate(List<Pkt> pk, Location loc, ulong poly, bool refIn, bool refOut, bool swap, int alignStart, int firstVarying)
        {
            int w = loc.Width;
            ulong mask = ChecksumEngine.Mask(w);
            ulong u0 = swap ? ChecksumEngine.SwapBytes(Field(pk[0].Bits, loc.DigestOffset, w), w) : Field(pk[0].Bits, loc.DigestOffset, w);

            int bestStart = alignStart;
            ulong bestInit = 0, bestXor = 0;
            int bestScore = int.MinValue;
            string? bestName = null;

            for (int s = alignStart; s <= firstVarying && loc.DigestOffset - s >= 8; s += 8)
            {
                var feed = Feed(pk[0].Bits, s, loc.DigestOffset, refIn);
                ulong reg0 = ChecksumEngine.CrcRegister(feed, w, poly, 0);
                var zeros = new byte[feed.Length];
                var basis = new ulong[w];
                for (int b = 0; b < w; b++) basis[b] = ChecksumEngine.CrcRegister(zeros, w, poly, 1UL << b);

                void Consider(ulong init, ulong z)
                {
                    ulong reg = reg0 ^ z;
                    ulong v = refOut ? ChecksumEngine.Reflect(reg, w) : reg;
                    ulong xo = (v ^ u0) & mask;
                    string? name = CrcCatalog.Lookup(w, poly, init, refIn, refOut, xo);
                    int score = (name != null ? 8 : 0) + (xo == 0 || xo == mask ? 4 : 0) + (init == 0 || init == mask ? 2 : 0) - s / 8;
                    if (score > bestScore)
                    {
                        bestScore = score; bestStart = s; bestInit = init; bestXor = xo; bestName = name;
                    }
                }

                if (w <= 16)
                {
                    // Gray-code walk over every init value: Z(init) is linear in init
                    ulong init = 0, z = 0;
                    Consider(0, 0);
                    for (ulong k = 1; k <= mask; k++)
                    {
                        int bit = BitOperations.TrailingZeroCount(k);
                        init ^= 1UL << bit;
                        z ^= basis[bit];
                        Consider(init, z);
                    }
                }
                else
                {
                    ulong zAll = 0;
                    for (int b = 0; b < w; b++) zAll ^= basis[b];
                    Consider(0, 0);
                    Consider(mask, zAll);
                }
            }

            var def = new PacketChecksumDefinition
            {
                Algorithm = PacketChecksumAlgorithm.Crc,
                DataStartBit = bestStart,
                DataBitLength = loc.DigestOffset - bestStart,
                ChecksumBitOffset = loc.DigestOffset,
                ChecksumBitLength = w,
                Polynomial = (uint)poly,
                InitialValue = (uint)bestInit,
                FinalXor = (uint)bestXor,
                ReflectIn = refIn,
                ReflectOut = refOut,
                DigestLittleEndian = swap
            };

            int hex = (w + 3) / 4;
            string label = bestName ?? $"CRC-{w} poly 0x{poly.ToString("X" + hex)}{(CrcCatalog.PolyFamily(w, poly) is { } fam ? $" ({fam})" : "")}";
            string details = $"poly 0x{poly.ToString("X" + hex)}, init 0x{bestInit.ToString("X" + hex)}, xorout 0x{bestXor.ToString("X" + hex)}, " +
                             $"refin {(refIn ? "yes" : "no")}, refout {(refOut ? "yes" : "no")}{(swap ? ", digest low byte first" : "")}";
            return Verify(pk, def, label, details, 100 + bestScore);
        }

        // ---------------------------------------------------------------- LFSR-8

        private static IEnumerable<ChecksumCandidate> SearchLfsr8(List<Pkt> pk, Location loc, HashSet<int> insufficient, CancellationToken ct)
        {
            const int w = 8;
            int need = RequiredDistinct(w, 22);
            if (pk.Count < need)
            {
                insufficient.Add(w);
                yield break;
            }

            int n = loc.DigestOffset;
            int pairs = Math.Min(pk.Count - 1, 24);
            var diffs = new byte[pairs][];
            var tdiff = new ulong[pairs];
            ulong f0 = Field(pk[0].Bits, n, w);
            for (int i = 0; i < pairs; i++)
            {
                var d = new byte[n];
                for (int j = 0; j < n; j++) d[j] = (byte)(pk[i + 1].Bits[j] ^ pk[0].Bits[j]);
                diffs[i] = d;
                tdiff[i] = Field(pk[i + 1].Bits, n, w) ^ f0;
            }

            var data0 = pk[0].Bin.AsSpan(0, n).ToString();
            var cols = new ulong[w];
            foreach (bool reflect in new[] { false, true })
            {
                for (ulong gen = 1; gen < 256; gen++)
                {
                    ct.ThrowIfCancellationRequested();
                    // The digest is linear in the starting key: solve pair 0 for it, then check the other pairs
                    for (int b = 0; b < w; b++) cols[b] = ChecksumEngine.Lfsr(diffs[0], w, gen, 1UL << b, reflect);
                    ulong v = 0;
                    for (ulong key = 1; key < 256; key++)
                    {
                        v ^= cols[BitOperations.TrailingZeroCount(key)];
                        // Gray code: key index k maps to gray(k); recover the actual key
                        ulong actualKey = key ^ (key >> 1);
                        if (v != tdiff[0]) continue;

                        int ok = 1, miss = 0;
                        for (int i = 1; i < pairs && miss <= pairs / 10; i++)
                        {
                            if (ChecksumEngine.Lfsr(diffs[i], w, gen, actualKey, reflect) == tdiff[i]) ok++; else miss++;
                        }
                        if (ok + 1 < need || miss > pairs / 10) continue;

                        ulong xo = ChecksumEngine.Lfsr(data0, w, gen, actualKey, reflect, 0) ^ f0;
                        var def = new PacketChecksumDefinition
                        {
                            Algorithm = PacketChecksumAlgorithm.Lfsr,
                            DataStartBit = 0,
                            DataBitLength = n,
                            ChecksumBitOffset = n,
                            ChecksumBitLength = w,
                            Polynomial = (uint)gen,
                            InitialValue = (uint)actualKey,
                            FinalXor = (uint)xo,
                            ReflectIn = reflect
                        };
                        var cand = Verify(pk, def, $"LFSR-8 digest{(reflect ? " (reflected)" : "")} gen 0x{gen:X2} key 0x{actualKey:X2}",
                            $"generator 0x{gen:X2}, key 0x{actualKey:X2}, final XOR 0x{xo:X2}", 60 + (xo == 0 ? 4 : 0));
                        if (cand != null) yield return cand;
                    }
                }
            }
        }

        // ---------------------------------------------------------------- Sums

        private static IEnumerable<ChecksumCandidate> SearchSums(List<Pkt> pk, Location loc, HashSet<int> insufficient)
        {
            int w = loc.Width;
            int need = RequiredDistinct(w, 16);
            if (pk.Count < need)
            {
                insufficient.Add(w);
                yield break;
            }

            ulong mask = ChecksumEngine.Mask(w);
            int end = loc.DigestOffset;
            int probe = Math.Min(pk.Count, 24);
            var u = new ulong[probe];
            var swaps = w >= 16 && w % 8 == 0 ? new[] { false, true } : new[] { false };

            foreach (int wordBits in new[] { 8, 4, 16 })
            {
                if (wordBits > w * 2 || wordBits > end) continue;
                var starts = new SortedSet<int>();
                for (int s = end - wordBits; s >= 0; s -= wordBits) starts.Add(s);   // words end at the digest
                for (int s = 0; s <= end - wordBits; s += wordBits) starts.Add(s);   // words start at bit 0

                foreach (int s in starts)
                {
                    var sums = new ulong[probe];
                    for (int i = 0; i < probe; i++)
                        sums[i] = ChecksumEngine.RawWordSum(pk[i].Bin.AsSpan(s, end - s), wordBits) & mask;

                    foreach (bool swap in swaps)
                    {
                        for (int i = 0; i < probe; i++)
                        {
                            ulong f = Field(pk[i].Bits, loc.DigestOffset, w);
                            u[i] = swap ? ChecksumEngine.SwapBytes(f, w) : f;
                        }

                        // digest = sum + init | digest = -(sum + init) | digest = sum ^ xorout
                        for (int form = 0; form < 3; form++)
                        {
                            ulong C(int i) => form switch
                            {
                                0 => (u[i] - sums[i]) & mask,
                                1 => (0UL - u[i] - sums[i]) & mask,
                                _ => u[i] ^ sums[i]
                            };

                            // Quick reject on the first few packets, then a majority constant (tolerates the odd bit error)
                            ulong c0 = C(0), c1 = C(1), c2 = C(2);
                            if (!(c0 == c1 || c0 == c2 || c1 == c2)) continue;
                            ulong c = c0 == c1 || c0 == c2 ? c0 : c1;
                            int ok = 0;
                            for (int i = 0; i < probe; i++) if (C(i) == c) ok++;
                            if (ok < need || ok < probe - probe / 10) continue; // one bad packet tolerated per ten

                            var def = new PacketChecksumDefinition
                            {
                                Algorithm = PacketChecksumAlgorithm.Sum,
                                DataStartBit = s,
                                DataBitLength = end - s,
                                ChecksumBitOffset = loc.DigestOffset,
                                ChecksumBitLength = w,
                                WordBits = wordBits,
                                InitialValue = form == 2 ? 0u : (uint)c,
                                Negate = form == 1,
                                FinalXor = form == 2 ? (uint)c : 0u,
                                DigestLittleEndian = swap
                            };
                            string wordName = wordBits switch { 4 => "nibble", 8 => "byte", _ => $"{wordBits}-bit word" };
                            string formName = form switch { 0 => "sum", 1 => "negated (two's complement) sum", _ => "sum, XOR'd" };
                            int hex = (w + 3) / 4;
                            string constText = form == 2 ? $"final XOR 0x{c.ToString("X" + hex)}" : $"init 0x{c.ToString("X" + hex)}";
                            var cand = Verify(pk, def, $"{w}-bit {wordName} {formName}",
                                $"{wordName}s from bit {s}, {constText}{(swap ? ", digest low byte first" : "")}",
                                70 + (c == 0 ? 6 : 0) + (c == mask ? 3 : 0) - s / 8);
                            if (cand != null) yield return cand;
                        }
                    }
                }
            }
        }

        // ---------------------------------------------------------------- Linear map

        private static ChecksumCandidate? SearchLinear(List<Pkt> pk, Location loc, int totalVarying, HashSet<int> insufficient)
        {
            int w = loc.Width;
            int n = loc.DigestOffset;
            int words = (n + 63) / 64;
            ulong f0 = Field(pk[0].Bits, n, w);

            ulong[] Pack(byte[] bits)
            {
                var v = new ulong[words];
                for (int j = 0; j < n; j++)
                    if ((bits[j] ^ pk[0].Bits[j]) != 0) v[j >> 6] |= 1UL << (j & 63);
                return v;
            }

            static int Lowest(ulong[] v)
            {
                for (int k = 0; k < v.Length; k++) if (v[k] != 0) return k * 64 + BitOperations.TrailingZeroCount(v[k]);
                return -1;
            }

            // Basis rows keyed by pivot bit (eliminated so each pivot appears in exactly one row)
            var basis = new Dictionary<int, (ulong[] D, ulong T)>();
            int redundant = 0;
            for (int i = 1; i < pk.Count; i++)
            {
                var d = Pack(pk[i].Bits);
                ulong t = Field(pk[i].Bits, n, w) ^ f0;
                Reduce(d, ref t);
                int piv = Lowest(d);
                if (piv < 0)
                {
                    if (t != 0) return null; // not linear here
                    redundant++;
                    continue;
                }
                basis[piv] = (d, t);
            }

            void Reduce(ulong[] d, ref ulong t)
            {
                while (true)
                {
                    bool changed = false;
                    for (int k = 0; k < d.Length; k++)
                    {
                        ulong x = d[k];
                        while (x != 0)
                        {
                            int bit = k * 64 + BitOperations.TrailingZeroCount(x);
                            x &= x - 1;
                            if (basis.TryGetValue(bit, out var row))
                            {
                                for (int q = 0; q < d.Length; q++) d[q] ^= row.D[q];
                                t ^= row.T;
                                changed = true;
                                break;
                            }
                        }
                        if (changed) break;
                    }
                    if (!changed) return;
                }
            }

            int needRedundant = (int)Math.Ceiling(32.0 / w);
            if (redundant < needRedundant)
            {
                insufficient.Add(w);
                return null;
            }

            // Column of each varying bit j: the digest change of the unit vector e_j, when it lies in the span
            var cols = new List<uint>(new uint[n]);
            int varyingHere = 0, resolved = 0;
            for (int j = 0; j < n; j++)
            {
                if (!pk.Any(p => p.Bits[j] != pk[0].Bits[j])) continue;
                varyingHere++;
                var e = new ulong[words];
                e[j >> 6] |= 1UL << (j & 63);
                ulong t = 0;
                Reduce(e, ref t);
                if (Lowest(e) < 0)
                {
                    cols[j] = (uint)t;
                    resolved++;
                }
            }

            ulong constant = f0;
            for (int j = 0; j < n; j++) if (pk[0].Bits[j] == 1) constant ^= cols[j];

            bool complete = resolved == varyingHere;
            var def = new PacketChecksumDefinition
            {
                Algorithm = PacketChecksumAlgorithm.LinearMap,
                DataStartBit = 0,
                DataBitLength = n,
                ChecksumBitOffset = n,
                ChecksumBitLength = w,
                FinalXor = (uint)constant,
                LinearColumns = cols
            };

            string details = complete
                ? $"all {varyingHere} varying data bits resolved, {redundant} redundant packet(s) confirm it"
                : $"{resolved} of {varyingHere} varying data bits resolved ({redundant} redundant packets confirm linearity); capture more varied packets to resolve the rest";
            var cand = complete ? Verify(pk, def, $"{w}-bit linear checksum (unknown CRC/LFSR/XOR)", details, 40) : null;
            if (cand != null) return cand;
            if (complete) return null;

            return new ChecksumCandidate
            {
                Definition = def,
                Name = $"{w}-bit linear checksum (partial)",
                Details = details,
                Matched = redundant + resolved,
                Tested = pk.Count,
                IsComplete = false,
                Score = 10
            };
        }

        // ---------------------------------------------------------------- Verification

        private static ChecksumCandidate? Verify(List<Pkt> pk, PacketChecksumDefinition def, string name, string details, int score)
        {
            int ok = 0;
            var miss = new List<int>();
            foreach (var p in pk)
            {
                if (ProtocolDecoderEngine.VerifySignatureChecksum(p.Bin, def)) ok++;
                else miss.Add(p.Index);
            }
            if (ok < pk.Count - pk.Count / 10 || ok < 3) return null; // one bad packet (bit error) tolerated per ten
            // A window shifted onto constant bits next to the real digest can also fit a linear model: prefer windows whose bits all vary
            int varyingDigest = 0;
            for (int b = def.ChecksumBitOffset; b < def.ChecksumBitOffset + def.ChecksumBitLength; b++)
                if (pk.Any(p => p.Bits[b] != pk[0].Bits[b])) varyingDigest++;
            score += 4 * (varyingDigest - def.ChecksumBitLength);

            return new ChecksumCandidate
            {
                Definition = def,
                Name = name,
                Details = $"{details}; data bits {def.DataStartBit}..{def.DataStartBit + def.DataBitLength - 1}, digest bits {def.ChecksumBitOffset}..{def.ChecksumBitOffset + def.ChecksumBitLength - 1}",
                Matched = ok,
                Tested = pk.Count,
                Mismatched = miss,
                Score = score
            };
        }
    }

    /// <summary>Well-known CRC parameter sets (reveng catalogue subset), for naming finder results.</summary>
    public static class CrcCatalog
    {
        private static readonly (int W, ulong Poly, ulong Init, bool RefIn, bool RefOut, ulong XorOut, string Name)[] Entries =
        {
            (4, 0x3, 0x0, true, true, 0x0, "CRC-4/G-704"),
            (4, 0x3, 0xF, false, false, 0xF, "CRC-4/INTERLAKEN"),
            (5, 0x15, 0x00, false, false, 0x00, "CRC-5/EPC"),
            (5, 0x05, 0x1F, true, true, 0x1F, "CRC-5/USB"),
            (6, 0x27, 0x3F, false, false, 0x00, "CRC-6/CDMA2000-A"),
            (7, 0x09, 0x00, false, false, 0x00, "CRC-7/MMC"),
            (8, 0x07, 0x00, false, false, 0x00, "CRC-8/SMBUS"),
            (8, 0x07, 0x00, false, false, 0x55, "CRC-8/I-432-1"),
            (8, 0x07, 0xFF, true, true, 0x00, "CRC-8/ROHC"),
            (8, 0x31, 0x00, true, true, 0x00, "CRC-8/MAXIM-DOW (Dallas 1-Wire)"),
            (8, 0x31, 0xFF, false, false, 0x00, "CRC-8/NRSC-5"),
            (8, 0x1D, 0xFF, false, false, 0xFF, "CRC-8/SAE-J1850"),
            (8, 0x1D, 0xFD, false, false, 0x00, "CRC-8/I-CODE"),
            (8, 0x2F, 0xFF, false, false, 0xFF, "CRC-8/AUTOSAR"),
            (8, 0x9B, 0x00, false, false, 0x00, "CRC-8/LTE"),
            (8, 0x9B, 0xFF, false, false, 0x00, "CRC-8/CDMA2000"),
            (8, 0x39, 0x00, true, true, 0x00, "CRC-8/DARC"),
            (8, 0xD5, 0x00, false, false, 0x00, "CRC-8/DVB-S2"),
            (8, 0x1D, 0x00, false, false, 0x00, "CRC-8/GSM-A"),
            (8, 0x49, 0x00, false, false, 0xFF, "CRC-8/GSM-B"),
            (8, 0x9B, 0x00, true, true, 0x00, "CRC-8/WCDMA"),
            (8, 0x07, 0xFF, false, false, 0x00, "CRC-8 (poly 0x07, init 0xFF)"),
            (8, 0x31, 0x00, false, false, 0x00, "CRC-8 (poly 0x31, non-reflected)"),
            (16, 0x1021, 0xFFFF, false, false, 0x0000, "CRC-16/IBM-3740 (CCITT-FALSE)"),
            (16, 0x1021, 0x0000, false, false, 0x0000, "CRC-16/XMODEM"),
            (16, 0x1021, 0x0000, true, true, 0x0000, "CRC-16/KERMIT"),
            (16, 0x1021, 0xFFFF, true, true, 0xFFFF, "CRC-16/IBM-SDLC (X-25)"),
            (16, 0x1021, 0xFFFF, false, false, 0xFFFF, "CRC-16/GENIBUS"),
            (16, 0x1021, 0xFFFF, true, true, 0x0000, "CRC-16/MCRF4XX"),
            (16, 0x1021, 0x1D0F, false, false, 0x0000, "CRC-16/SPI-FUJITSU (AUG-CCITT)"),
            (16, 0x8005, 0x0000, true, true, 0x0000, "CRC-16/ARC"),
            (16, 0x8005, 0xFFFF, true, true, 0x0000, "CRC-16/MODBUS"),
            (16, 0x8005, 0xFFFF, true, true, 0xFFFF, "CRC-16/USB"),
            (16, 0x8005, 0x0000, true, true, 0xFFFF, "CRC-16/MAXIM-DOW"),
            (16, 0x8005, 0x0000, false, false, 0x0000, "CRC-16/UMTS (BUYPASS)"),
            (16, 0x8005, 0xFFFF, false, false, 0x0000, "CRC-16/CMS"),
            (16, 0x8005, 0x800D, false, false, 0x0000, "CRC-16/DDS-110"),
            (16, 0x3D65, 0x0000, true, true, 0xFFFF, "CRC-16/DNP"),
            (16, 0x3D65, 0x0000, false, false, 0xFFFF, "CRC-16/EN-13757 (wM-Bus)"),
            (16, 0x0589, 0x0000, false, false, 0x0001, "CRC-16/DECT-R"),
            (16, 0x0589, 0x0000, false, false, 0x0000, "CRC-16/DECT-X"),
            (16, 0x8BB7, 0x0000, false, false, 0x0000, "CRC-16/T10-DIF"),
            (16, 0xA097, 0x0000, false, false, 0x0000, "CRC-16/TELEDISK"),
            (16, 0xC867, 0xFFFF, false, false, 0x0000, "CRC-16/CDMA2000"),
            (16, 0x6F63, 0x0000, false, false, 0x0000, "CRC-16/LJ1200"),
            (16, 0x5935, 0xFFFF, false, false, 0x0000, "CRC-16/M17"),
            (16, 0x2F15, 0x0000, false, false, 0x0000, "CRC-16 (poly 0x2F15)"),
            (24, 0x864CFB, 0xB704CE, false, false, 0x000000, "CRC-24/OPENPGP"),
            (24, 0x00065B, 0x555555, true, true, 0x000000, "CRC-24/BLE"),
            (24, 0x5D6DCB, 0xFEDCBA, false, false, 0x000000, "CRC-24/FLEXRAY-A"),
            (32, 0x04C11DB7, 0xFFFFFFFF, true, true, 0xFFFFFFFF, "CRC-32/ISO-HDLC"),
            (32, 0x04C11DB7, 0xFFFFFFFF, false, false, 0xFFFFFFFF, "CRC-32/BZIP2"),
            (32, 0x04C11DB7, 0xFFFFFFFF, false, false, 0x00000000, "CRC-32/MPEG-2"),
            (32, 0x04C11DB7, 0x00000000, false, false, 0xFFFFFFFF, "CRC-32/CKSUM"),
            (32, 0x1EDC6F41, 0xFFFFFFFF, true, true, 0xFFFFFFFF, "CRC-32/ISCSI (C)"),
        };

        public static string? Lookup(int w, ulong poly, ulong init, bool refIn, bool refOut, ulong xorOut)
        {
            foreach (var e in Entries)
                if (e.W == w && e.Poly == poly && e.Init == init && e.RefIn == refIn && e.RefOut == refOut && e.XorOut == xorOut)
                    return e.Name;
            return null;
        }

        /// <summary>Family name for a known polynomial with non-standard init/xorout.</summary>
        public static string? PolyFamily(int w, ulong poly)
        {
            foreach (var e in Entries)
                if (e.W == w && e.Poly == poly)
                    return e.Name.Split(' ')[0].Split('/')[0] + $" 0x{poly:X} family, e.g. {e.Name}";
            return null;
        }
    }
}
