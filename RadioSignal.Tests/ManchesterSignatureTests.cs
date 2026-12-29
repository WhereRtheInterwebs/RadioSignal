using System;
using System.IO;
using System.Linq;
using RadioSignal;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Protocol Studio "Manchester" signatures (half-bit timing, G.E. Thomas / IEEE 802.3, optional preamble + sync word),
/// and PPM signatures on 2-FSK captures.
/// </summary>
public class ManchesterSignatureTests
{
    private static ProtocolSignature Mc(string name, double halfBitUs = 250, string sync = "0x2DD4", int preambleBits = 16, params int[] lengths) => new()
    {
        Name = name,
        FramingStyle = PhysicalFramingStyle.Manchester,
        TeShortUs = halfBitUs,
        TeLongUs = halfBitUs * 2,
        NrzSyncWord = sync,
        NrzMinPreambleBits = preambleBits,
        ValidBitLengths = lengths.Length > 0 ? lengths : new[] { 32 },
        ToleranceRatio = 0.30
    };

    private static DecodedPacket[] Decode(ProtocolSignature sig, PulseSymbol[] pulses, bool isFsk = false) =>
        new ProtocolDecoderEngine { DraftSignatureOverride = sig }
            .Analyze(pulses, isFsk, isFsk ? 30.0 : 0.0)
            .DecodedPackets
            .Where(p => p.ProtocolName.StartsWith(sig.Name, StringComparison.Ordinal))
            .ToArray();

    private static DecodedPacket[] DecodeTimings(ProtocolSignature sig, int[] timings, bool isFsk = false) =>
        Decode(sig, ProtocolRepository.ConvertTimingsToPulseSymbols(timings), isFsk);

    private static string Payload(int bits, int seed)
    {
        var rng = new Random(seed);
        return new string(Enumerable.Range(0, bits).Select(_ => rng.Next(2) == 1 ? '1' : '0').ToArray());
    }

    [Theory]
    [InlineData(250.0, 32, false)]
    [InlineData(250.0, 32, true)]
    [InlineData(500.0, 24, false)]
    [InlineData(52.08, 64, true)] // 9600 bit/s
    [InlineData(250.0, 120, false)] // longer than 64 bits
    public void SynthesizedFrames_RoundTripBitExact(double halfBitUs, int bits, bool ieee)
    {
        var sig = Mc("McTest-RoundTrip", halfBitUs, "0x2DD4", 16, 24, 32, 64, 120) with { MarkIsLow = ieee };
        string payload = Payload(bits, seed: bits + (ieee ? 1 : 0));

        var pkt = Assert.Single(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload, repeats: 2)));

        Assert.Equal(payload, pkt.Binary);
        Assert.Equal(2, pkt.RepeatCount);
        Assert.InRange(pkt.MeasuredTeShortUs, halfBitUs * 0.95, halfBitUs * 1.05);
        Assert.Contains(pkt.Symbols, s => s.Kind == DecodedSymbolKind.Sync && s.Label == "SYNC 0x2DD4");
        Assert.Contains(ieee ? "IEEE 802.3" : "G.E. Thomas", pkt.ModulationSummary);
    }

    [Theory]
    [InlineData("01101001110010110100101100111010")] // first half-bit LOW merges into the leading gap
    [InlineData("10010110001101001011010011000101")] // last half-bit LOW merges into the trailing gap
    [InlineData("00000000111111110000000011111111")]
    public void NoPreambleNoSync_HalfBitsMergedIntoGapsAreRestored(string payload)
    {
        var sig = Mc("McTest-Edges", sync: "", preambleBits: 0, lengths: 32);

        Assert.Equal(payload, Assert.Single(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload))).Binary);
    }

    [Fact]
    public void NoSync_SkipsExactlyThePreambleBits()
    {
        var sig = Mc("McTest-Skip", sync: "", preambleBits: 8, lengths: 24);
        string payload = Payload(24, 4);

        Assert.Equal(payload, Assert.Single(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload))).Binary);
    }

    [Fact]
    public void WrongConventionOrHalfBit_DoesNotMatch()
    {
        var sig = Mc("McTest-Mismatch");
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload(32, 9));

        Assert.Empty(DecodeTimings(sig with { MarkIsLow = true }, timings)); // the sync word comes out inverted
        Assert.Empty(DecodeTimings(sig with { TeShortUs = 500, TeLongUs = 1000 }, timings));
    }

    [Fact]
    public void DutySkewedPulses_DecodeBitExact()
    {
        var sig = Mc("McTest-Skew", 100, lengths: 64);
        string payload = Payload(64, 13);
        var clean = ProtocolRepository.ConvertTimingsToPulseSymbols(PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload));

        // Every HIGH 25 µs long and every LOW 25 µs short (a quarter of the half-bit)
        var skewed = clean.Select(p => p.DurationUs > 1000 ? p : p with { DurationUs = p.DurationUs + (p.IsHigh ? 25 : -25) }).ToArray();

        Assert.Equal(payload, Assert.Single(Decode(sig, skewed)).Binary);
    }

    [Fact]
    public void Checksum_RejectsCorruptedPayload()
    {
        var sig = Mc("McTest-Xor8") with
        {
            Checksum = new PacketChecksumDefinition
            {
                Algorithm = PacketChecksumAlgorithm.Xor8,
                InitialValue = 0x00,
                DataStartBit = 0,
                DataBitLength = 24,
                ChecksumBitOffset = 24,
                ChecksumBitLength = 8
            }
        };
        const string data = "110100101010111100000110";
        string xor = Convert.ToString(0xD2 ^ 0xAF ^ 0x06, 2).PadLeft(8, '0');
        string good = data + xor;
        string bad = good[..5] + (good[5] == '1' ? '0' : '1') + good[6..];

        Assert.Equal(good, Assert.Single(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, good))).Binary);
        Assert.Empty(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, bad)));
    }

    [Fact]
    public void FskBurst_DecodesThroughSlicer()
    {
        var sig = Mc("McTest-Fsk", 104.17, lengths: 48); // 4800 bit/s
        string payload = Payload(48, 17);
        var pipeline = new RadioPipeline(433.92, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        var frame = pipeline.InjectSyntheticBurst(PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload, repeats: 2),
            "Manchester FSK", 15.0, 1.0, 1, isFsk: true, fskDeviationKHz: 30.0, leadInMs: 1.0, leadOutMs: 2.0);

        var pkt = Assert.Single(Decode(sig, frame.Slicer.Pulses, isFsk: true));
        Assert.Equal(payload, pkt.Binary);
        Assert.True(pkt.IsFrequencyModulated);
    }

    [Fact]
    public void GoldenVectorWithoutTimings_ValidatesThroughSynthesis()
    {
        var sig = Mc("McTest-Golden", lengths: 40);
        string payload = Payload(40, 23);
        string dir = Path.Combine(Path.GetTempPath(), "PA_Mc_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var vector = new GoldenTestVector { Name = "mc", ExpectedBinary = payload, ExpectedHex = ProtocolDecoderEngine.BinaryToHex(payload) };
            var result = new ProtocolRepository(dir).ValidateCandidate(sig, new[] { vector }).Single();
            Assert.True(result.Passed, result.Message);
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature(sig.Name);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Rtl433McSpec_ImportsAsManchester()
    {
        var sig = ProtocolSignature.FromRtl433Flex("n=Mc,m=FSK_MC_ZEROBIT,s=120,l=120,r=2000,preamble={16}2dd4,bits=48");

        Assert.Equal(PhysicalFramingStyle.Manchester, sig.FramingStyle);
        Assert.Equal(120, sig.TeShortUs);
        Assert.Equal(0, sig.NrzMinPreambleBits);
        Assert.Equal("0010110111010100", ProtocolSignature.ParseBitPattern(sig.NrzSyncWord));
    }

    [Fact]
    public void PpmSignature_DecodesOnFskCapture()
    {
        var sig = new ProtocolSignature
        {
            Name = "PpmTest-Fsk",
            FramingStyle = PhysicalFramingStyle.Ppm,
            PpmMarkUs = 500,
            TeShortUs = 1000,
            TeLongUs = 2000,
            SyncMinUs = 8000,
            SyncMaxUs = 10000,
            ValidBitLengths = new[] { 24 },
            LongHighIsOne = true,
            RequireTrailerStopPulse = true,
            ToleranceRatio = 0.30
        };
        const string payload = "101100111000111101010010";
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload, repeats: 2);

        var pkt = Assert.Single(DecodeTimings(sig, timings, isFsk: true));
        Assert.Equal(payload, pkt.Binary);
        Assert.True(pkt.IsFrequencyModulated);
    }
}
