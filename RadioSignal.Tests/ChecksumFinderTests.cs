using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using RadioSignal.Protocols;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

public class ChecksumFinderTests
{
    private readonly ITestOutputHelper _output;
    public ChecksumFinderTests(ITestOutputHelper output) => _output = output;

    private static string Bits(byte[] bytes) => string.Concat(bytes.Select(b => Convert.ToString(b, 2).PadLeft(8, '0')));
    private static string Bits(ulong v, int w) => Convert.ToString((long)v, 2).PadLeft(w, '0')[^w..];
    private static readonly string Check = Bits(Encoding.ASCII.GetBytes("123456789"));

    [Theory]
    [InlineData(8, 0x07u, 0x00u, false, false, 0x00u, 0xF4u)]           // CRC-8/SMBUS
    [InlineData(8, 0x31u, 0x00u, true, true, 0x00u, 0xA1u)]             // CRC-8/MAXIM-DOW
    [InlineData(16, 0x1021u, 0xFFFFu, false, false, 0x0000u, 0x29B1u)]  // CRC-16/IBM-3740
    [InlineData(16, 0x1021u, 0x0000u, false, false, 0x0000u, 0x31C3u)]  // CRC-16/XMODEM
    [InlineData(16, 0x1021u, 0x0000u, true, true, 0x0000u, 0x2189u)]    // CRC-16/KERMIT
    [InlineData(16, 0x8005u, 0xFFFFu, true, true, 0x0000u, 0x4B37u)]    // CRC-16/MODBUS
    [InlineData(16, 0x3D65u, 0x0000u, false, false, 0xFFFFu, 0xC2B7u)]  // CRC-16/EN-13757
    [InlineData(32, 0x04C11DB7u, 0xFFFFFFFFu, true, true, 0xFFFFFFFFu, 0xCBF43926u)] // CRC-32
    [InlineData(4, 0x3u, 0x0u, true, true, 0x0u, 0x7u)]                 // CRC-4/G-704
    [InlineData(7, 0x09u, 0x00u, false, false, 0x00u, 0x75u)]           // CRC-7/MMC
    public void GenericCrcMatchesCatalogueCheckValues(int w, uint poly, uint init, bool refIn, bool refOut, uint xorOut, uint check)
    {
        Assert.Equal(check, ChecksumEngine.Crc(Check, w, poly, init, refIn, refOut, xorOut));
    }

    [Fact]
    public void GenericLfsr8MatchesLegacyAcuRiteDigest()
    {
        var msg = new byte[] { 0x6E, 0x4D, 0xA3 };
        byte legacy = ProtocolDecoderEngine.ComputeLfsr8(msg, 0x98, 0xF1);
        Assert.Equal(legacy, ChecksumEngine.Lfsr(Bits(msg), 8, 0x98, 0xF1, reflect: false, xorOut: 0));
    }

    /// <summary>Packets like the user's: 192 bits = fixed ID + counter + sensor values + checksum at the end.</summary>
    private static List<string> MakePackets(int count, Func<string, string> digestOf, int digestBits, int seed = 1, bool noisyTail = true)
    {
        var rng = new Random(seed);
        string id = Bits(new byte[] { 0xA5, 0x3C, 0x19, 0x77, 0x02, 0xE1, 0x00, 0x48 });
        int bodyBits = 192 - digestBits;
        var list = new List<string>();
        for (int i = 0; i < count; i++)
        {
            var sb = new StringBuilder(id);
            sb.Append(Bits((ulong)(i * 3 + 17), 16));                 // counter
            sb.Append(Bits((ulong)rng.Next(0, 1 << 12), 12));         // temperature
            sb.Append(Bits((ulong)rng.Next(0, 100), 8));              // humidity
            sb.Append(Bits((ulong)rng.Next(0, 4), 4));                // flags
            while (sb.Length < bodyBits) sb.Append(noisyTail && rng.Next(0, 6) == 0 ? '1' : '0'); // mostly-static tail
            string body = sb.ToString(0, bodyBits);
            list.Add(body + digestOf(body));
        }
        return list;
    }

    [Theory]
    [InlineData(0x1021u, 0xFFFFu, false, false, 0x0000u, "CRC-16/IBM-3740")]
    [InlineData(0x8005u, 0xFFFFu, true, true, 0x0000u, "CRC-16/MODBUS")]
    [InlineData(0x3D65u, 0x0000u, false, false, 0xFFFFu, "CRC-16/EN-13757")]
    public void FindsCrc16(uint poly, uint init, bool refIn, bool refOut, uint xorOut, string expectedName)
    {
        var pk = MakePackets(12, body => Bits(ChecksumEngine.Crc(body, 16, poly, init, refIn, refOut, xorOut), 16), 16);
        var sw = Stopwatch.StartNew();
        var res = ChecksumFinder.Find(pk);
        _output.WriteLine($"{sw.ElapsedMilliseconds} ms");
        foreach (var c in res.Candidates) _output.WriteLine($"{c.Name}: {c.Details} ({c.Matched}/{c.Tested})");

        var best = res.Candidates.First();
        Assert.Equal(PacketChecksumAlgorithm.Crc, best.Definition.Algorithm);
        Assert.Equal(poly, best.Definition.Polynomial);
        Assert.StartsWith(expectedName, best.Name);
        Assert.Equal(176, best.Definition.ChecksumBitOffset);
        Assert.Equal(12, best.Matched);
    }

    [Fact]
    public void FindsCrc8WithDataNotStartingAtZeroAndTrailingPad()
    {
        // CRC-8/MAXIM over bytes 2..22, digest at 176..183, then 8 constant trailer bits
        var rng = new Random(5);
        var pk = Enumerable.Range(0, 16).Select(i =>
        {
            string head = Bits(new byte[] { 0xAA, 0x2D });
            string data = string.Concat(Enumerable.Range(0, 20).Select(_ => Bits(new[] { (byte)rng.Next(256) })));
            string crc = Bits(ChecksumEngine.Crc(data, 8, 0x31, 0, true, true, 0), 8);
            return head + data + crc + "00001111";
        }).ToList();

        var res = ChecksumFinder.Find(pk);
        foreach (var c in res.Candidates) _output.WriteLine($"{c.Name}: {c.Details}");
        var best = res.Candidates.First();
        Assert.Equal(0x31u, best.Definition.Polynomial);
        Assert.True(best.Definition.ReflectIn);
        Assert.Equal(176, best.Definition.ChecksumBitOffset);
        Assert.All(pk, p => Assert.True(ProtocolDecoderEngine.VerifySignatureChecksum(p, best.Definition)));
    }

    [Fact]
    public void FindsByteSum()
    {
        var pk = MakePackets(12, body => Bits(ChecksumEngine.Sum(body, 8, 8, 0, false, 0), 8), 8);
        var res = ChecksumFinder.Find(pk);
        foreach (var c in res.Candidates) _output.WriteLine($"{c.Name}: {c.Details}");
        Assert.Contains(res.Candidates, c => c.Definition.Algorithm == PacketChecksumAlgorithm.Sum && c.Matched == 12);
    }

    [Fact]
    public void FindsLfsr8Digest()
    {
        var pk = MakePackets(12, body => Bits(ChecksumEngine.Lfsr(body, 8, 0x98, 0xF1, false, 0), 8), 8);
        var res = ChecksumFinder.Find(pk);
        foreach (var c in res.Candidates) _output.WriteLine($"{c.Name}: {c.Details}");
        Assert.All(pk, p => Assert.True(ProtocolDecoderEngine.VerifySignatureChecksum(p, res.Candidates.First().Definition)));
    }

    [Fact]
    public void ToleratesOneCorruptedCapture()
    {
        var pk = MakePackets(15, body => Bits(ChecksumEngine.Crc(body, 16, 0x1021, 0, false, false, 0), 16), 16);
        var chars = pk[4].ToCharArray();
        chars[100] = chars[100] == '1' ? '0' : '1';
        pk[4] = new string(chars);

        var res = ChecksumFinder.Find(pk);
        var best = res.Candidates.First();
        Assert.Equal(0x1021u, best.Definition.Polynomial);
        Assert.Equal(14, best.Matched);
        Assert.Equal(new[] { 4 }, best.Mismatched);
    }

    [Fact]
    public void LinearMapSolvesUnknownLinearChecksum()
    {
        // A made-up XOR-of-shifted-words check that is linear but no CRC/LFSR family
        static string Weird(string body)
        {
            ulong acc = 0x5A;
            for (int i = 0; i + 8 <= body.Length; i += 8)
            {
                ulong b = Convert.ToUInt64(body.Substring(i, 8), 2);
                acc ^= ((b << (i % 3)) | (b >> (8 - i % 3))) & 0xFF;
            }
            return Bits(acc, 8);
        }

        var pk = MakePackets(80, Weird, 8, noisyTail: false);
        var res = ChecksumFinder.Find(pk);
        foreach (var c in res.Candidates) _output.WriteLine($"{c.Name}: {c.Details}");
        var lin = res.Candidates.First(c => c.Definition.Algorithm == PacketChecksumAlgorithm.LinearMap);
        Assert.True(lin.IsComplete);
        Assert.Equal(184, lin.Definition.ChecksumBitOffset);

        // Synthesizes a correct digest for a new packet whose bits vary only where the captures did
        var fresh = MakePackets(80, Weird, 8, seed: 2, noisyTail: false)[50]; // same varying bits, new values
        Assert.True(ProtocolDecoderEngine.VerifySignatureChecksum(fresh, lin.Definition));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(8)]
    public void FewShortCodesWithoutChecksumGiveNoMatch(int count)
    {
        // Like a handful of 24-bit remote codes: no checksum, too few packets for any tolerance
        var rng = new Random(count);
        var pk = Enumerable.Range(0, count).Select(_ => Bits((ulong)rng.Next(1 << 24), 24)).ToList();
        var res = ChecksumFinder.Find(pk);
        foreach (var c in res.Candidates) _output.WriteLine($"{c.Name}: {c.Details} {c.Matched}/{c.Tested}");
        Assert.DoesNotContain(res.Candidates, c => c.IsComplete);
    }

    [Fact]
    public void ReportsNoMatchForRandomDigests()
    {
        var rng = new Random(9);
        var pk = MakePackets(30, _ => Bits((ulong)rng.Next(1 << 16), 16), 16);
        var res = ChecksumFinder.Find(pk);
        foreach (var c in res.Candidates) _output.WriteLine($"{c.Name}: {c.Details}");
        Assert.DoesNotContain(res.Candidates, c => c.IsComplete);
    }
}
