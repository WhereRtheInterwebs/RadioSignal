using System;
using System.Linq;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class IrPulseDistanceTests
{
    private const string Payload = "11100000111000000100000010111111"; // Samsung32 0xE0E040BF (power)

    private static ProtocolSignature Samsung32Repeater(string name) => new()
    {
        Name = name,
        FramingStyle = PhysicalFramingStyle.IrPulseDistance,
        HeaderMarkUs = 4500,
        HeaderSpaceUs = 4500,
        RepeatHeaderSpaceUs = 2250,
        RepeatFramePeriodUs = 108_000,
        MarkIsLow = true,
        PpmMarkUs = 560,
        TeShortUs = 560,
        TeLongUs = 1690,
        ValidBitLengths = new[] { 32 },
        LongHighIsOne = true,
        RequireTrailerStopPulse = true,
        ToleranceRatio = 0.30
    };

    private static DecodedPacket? DecodeWith(ProtocolSignature sig, int[] timings, bool isFsk = false)
    {
        var pulses = ProtocolRepository.ConvertTimingsToPulseSymbols(timings);
        try
        {
            ProtocolDecoderEngine.RegisterSignature(sig);
            var analysis = new ProtocolDecoderEngine().Analyze(pulses, isFsk, isFsk ? 8.7 : 0.0);
            return analysis.DecodedPackets.FirstOrDefault(p => p.ProtocolName.StartsWith(sig.Name, StringComparison.Ordinal));
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature(sig.Name);
        }
    }

    [Fact]
    public void InvertedRepeaterFrame_WithHeldButtonRepeats_DecodesOnePacket()
    {
        var sig = Samsung32Repeater("IrTest-Inverted");
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload, repeats: 3);

        // LOW header mark starts the burst directly, then the HIGH header space
        Assert.Equal(4500, timings[0]);
        Assert.Equal(4500, timings[1]);

        var pkt = DecodeWith(sig, timings);

        Assert.NotNull(pkt);
        Assert.Equal(Payload, pkt!.Binary);
        Assert.Equal("0xE0E040BF", pkt.Hex);
        Assert.Equal(3, pkt.RepeatCount);
        Assert.Contains(pkt.Symbols, s => s.Kind == DecodedSymbolKind.Sync && s.Label == "HDR");
        Assert.Contains(pkt.Symbols, s => s.Kind == DecodedSymbolKind.Stop);
        Assert.Equal(2, pkt.Symbols.Count(s => s.Kind == DecodedSymbolKind.Repeat));
        Assert.Equal(32, pkt.Symbols.Count(s => s.Kind is DecodedSymbolKind.BitZero or DecodedSymbolKind.BitOne));
    }

    [Fact]
    public void InvertedRepeaterFrame_DecodesOnFskPath()
    {
        var sig = Samsung32Repeater("IrTest-Fsk");
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload, repeats: 1);

        var pkt = DecodeWith(sig, timings, isFsk: true);

        Assert.NotNull(pkt);
        Assert.Equal(Payload, pkt!.Binary);
        Assert.True(pkt.IsFrequencyModulated);
    }

    [Fact]
    public void NecStyleHighMarks_Decode()
    {
        var sig = Samsung32Repeater("IrTest-Nec") with { HeaderMarkUs = 9000, MarkIsLow = false };
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload, repeats: 2);

        var pkt = DecodeWith(sig, timings);

        Assert.NotNull(pkt);
        Assert.Equal(Payload, pkt!.Binary);
        Assert.Equal(2, pkt.RepeatCount);
    }

    [Fact]
    public void WrongBitLength_IsRejected()
    {
        var sig = Samsung32Repeater("IrTest-Len") with { ValidBitLengths = new[] { 24 } };
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload, repeats: 1);

        Assert.Null(DecodeWith(sig, timings));
    }

    // Real capture IR.sub decodes to 0x8181609F: address 0x81 0x81, command byte, then its bitwise NOT, each byte LSB-first.
    private const string RepeaterBinary = "10000001100000010110000010011111";

    private static ProtocolSignature WithNecStyleSchema(ProtocolSignature sig) => sig with
    {
        Fields = new PacketFieldDefinition[]
        {
            new() { Name = "Address", BitOffset = 0, BitLength = 8, FieldType = PacketFieldType.Hex, LsbFirst = true },
            new() { Name = "Command", BitOffset = 16, BitLength = 8, FieldType = PacketFieldType.Hex, LsbFirst = true },
            new() { Name = "Check", BitOffset = 24, BitLength = 8, FieldType = PacketFieldType.Checksum }
        },
        Checksum = new PacketChecksumDefinition
        {
            Algorithm = PacketChecksumAlgorithm.InvertedCopy,
            DataStartBit = 16,
            DataBitLength = 8,
            ChecksumBitOffset = 24,
            ChecksumBitLength = 8
        }
    };

    [Fact]
    public void LsbFirstFields_AndInvertedCopyChecksum_Dissect()
    {
        var sig = WithNecStyleSchema(Samsung32Repeater("IrTest-Schema"));
        var pkt = new DecodedPacket { ProtocolName = sig.Name, Binary = RepeaterBinary, BitCount = 32 };

        var result = PacketDissectorEngine.Dissect(pkt, sig);

        Assert.Equal("0x81", result.Fields.Single(f => f.Name == "Address").RawHex);
        Assert.Equal("0x06", result.Fields.Single(f => f.Name == "Command").RawHex); // 01100000 read LSB-first
        Assert.True(result.HasChecksum);
        Assert.True(result.ChecksumValid);
        Assert.True(ProtocolDecoderEngine.VerifySignatureChecksum(RepeaterBinary, sig.Checksum));
    }

    [Fact]
    public void InvertedCopyChecksum_RejectsFlippedBit()
    {
        var sig = WithNecStyleSchema(Samsung32Repeater("IrTest-BadCheck"));
        string corrupted = RepeaterBinary[..^1] + "0";

        Assert.False(ProtocolDecoderEngine.VerifySignatureChecksum(corrupted, sig.Checksum));

        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, corrupted, repeats: 1);
        Assert.Null(DecodeWith(sig, timings));
    }

    [Fact]
    public void EditingLsbFirstCommand_RepacksReversedBitsAndChecksum()
    {
        var sig = WithNecStyleSchema(Samsung32Repeater("IrTest-Pack"));
        var edits = new System.Collections.Generic.Dictionary<string, string> { ["Command"] = "0x07" };

        var (bin, hex, _, _) = PacketDissectorEngine.PackAndSynthesize(sig, edits, RepeaterBinary);

        Assert.Equal("11100000", bin.Substring(16, 8)); // 0x07 sent LSB-first
        Assert.Equal("00011111", bin.Substring(24, 8)); // its NOT
        Assert.Equal("0x8181E01F", hex);
    }

    [Fact]
    public void SignalGenerator_SynthesizesSavedIrProtocolFromSignature()
    {
        var sig = Samsung32Repeater("IrTest-Generator");
        try
        {
            ProtocolDecoderEngine.RegisterSignature(sig);

            var preset = SignalGeneratorHelper.FindPreset(sig.Name);
            Assert.NotNull(preset);
            Assert.True(preset!.UsesSignatureSynthesis);
            Assert.Contains("[IR]", preset.DisplayName);

            var prep = SignalGeneratorHelper.PrepareSignal(sig.Name, "0x8181609F");
            Assert.Equal(PacketDissectorEngine.SynthesizeTimingsForSignature(sig, RepeaterBinary, repeats: 1), prep.Timings);
            Assert.Equal(0x8181609FUL, prep.Code);
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature(sig.Name);
        }
    }

    [Fact]
    public void GoldenValidation_ExplainsVectorRecordedWithOppositePolarity()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PA_IrGolden_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var repo = new ProtocolRepository(dir);
            var oldSig = Samsung32Repeater("IrTest-Golden") with { MarkIsLow = false };
            var vector = new GoldenTestVector
            {
                Name = "Recorded with marks HIGH",
                ExpectedHex = "0x8181609F",
                ExpectedBinary = RepeaterBinary,
                AlternatingTimingsUs = PacketDissectorEngine.SynthesizeTimingsForSignature(oldSig, RepeaterBinary, repeats: 1)
            };

            var result = repo.ValidateCandidate(oldSig with { MarkIsLow = true }, new[] { vector }).Single();

            Assert.False(result.Passed);
            Assert.Contains("opposite polarity", result.Message);
            Assert.True(repo.ValidateCandidate(oldSig, new[] { vector }).Single().Passed);
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature("IrTest-Golden");
            if (System.IO.Directory.Exists(dir))
                System.IO.Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void StudioState_RoundTripsIrFields()
    {
        var state = new ProtocolStudioState
        {
            Name = "IrTest-Studio",
            FramingStyle = PhysicalFramingStyle.IrPulseDistance,
            HeaderMarkUs = 4400,
            HeaderSpaceUs = 4600,
            RepeatHeaderSpaceUs = 2200,
            RepeatFramePeriodUs = 110_000,
            MarkIsLow = true,
            ValidBitLengthsText = "32"
        };

        var sig = state.BuildCandidateSignature();

        Assert.Equal(PhysicalFramingStyle.IrPulseDistance, sig.FramingStyle);
        Assert.Equal(4400, sig.HeaderMarkUs);
        Assert.Equal(4600, sig.HeaderSpaceUs);
        Assert.Equal(2200, sig.RepeatHeaderSpaceUs);
        Assert.Equal(110_000, sig.RepeatFramePeriodUs);
        Assert.True(sig.MarkIsLow);
    }
}
