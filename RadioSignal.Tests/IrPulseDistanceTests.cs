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
            Assert.True(preset!.HasNoRfDefaults);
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

    // Samsung32 IR-over-RF repeater as measured: 37.95 kHz IR carrier, ~29% duty, ~85 kHz FM dip while the IR LED is on
    private static ProtocolSignature WithCarrier(ProtocolSignature sig) => sig with
    {
        IrCarrierKHz = 37.95,
        IrCarrierDutyPercent = 29,
        IrCarrierDipKHz = 85
    };

    [Fact]
    public void Carrier_ChopsMarksIntoCarrierCycles()
    {
        var plain = PacketDissectorEngine.SynthesizeTimingsForSignature(Samsung32Repeater("IrTest-Plain"), Payload, repeats: 1);
        var chopped = PacketDissectorEngine.SynthesizeTimingsForSignature(WithCarrier(Samsung32Repeater("IrTest-Chop")), Payload, repeats: 1);

        // Same overall frame length, every segment positive
        Assert.Equal(plain.Sum(), chopped.Sum());
        Assert.All(chopped, t => Assert.True(t > 0));

        // The 4.5 ms header mark becomes ~171 carrier cycles of ~7.6 µs on / ~18.7 µs off
        Assert.InRange(chopped[0], 6, 9);
        Assert.InRange(chopped[1], 17, 21);
        int headerCycles = 0, k = 0;
        for (double t = 0; t < 4500; k += 2) { t += chopped[k] + chopped[k + 1]; headerCycles++; }
        Assert.InRange(headerCycles, 168, 173);
    }

    [Fact]
    public void Carrier_DecodesThroughBridgedMarks_WithRepeats()
    {
        var sig = WithCarrier(Samsung32Repeater("IrTest-CarrierDecode"));
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload, repeats: 3);

        var pkt = DecodeWith(sig, timings);

        Assert.NotNull(pkt);
        Assert.Equal(Payload, pkt!.Binary);
        Assert.Equal(3, pkt.RepeatCount);
    }

    [Fact]
    public void Carrier_GoldenValidationPasses()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PA_IrCarrier_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var repo = new ProtocolRepository(dir);
            var sig = WithCarrier(Samsung32Repeater("IrTest-CarrierGolden"));
            var vector = new GoldenTestVector { Name = "carrier", ExpectedHex = "0x8181609F", ExpectedBinary = RepeaterBinary };

            Assert.True(repo.ValidateCandidate(sig, new[] { vector }).Single().Passed);
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature("IrTest-CarrierGolden");
            if (System.IO.Directory.Exists(dir))
                System.IO.Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Carrier_RadioRoundTrip_LooksLikeTheRealRepeater()
    {
        // Transmit model: space (rest) tone at +151.1 kHz, ±dip/2 swing, as Packet Dissector TX builds it
        var sig = WithCarrier(Samsung32Repeater("IrTest-CarrierRadio"));
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, RepeaterBinary, repeats: 1);
        double dev = sig.IrCarrierDipKHz / 2.0;
        byte[] iq = RadioPipeline.GenerateTxBuffer(timings, 8_000_000.0, isFsk: true, fskDeviationKHz: dev, interBurstGapMs: 0, out _);
        // shift so the rest tone sits at +151.1 kHz like the real remote (rest - dip/2 = centre)
        double shiftKHz = 151.1 - dev;
        double w = 2 * Math.PI * shiftKHz * 1000 / 8_000_000.0;
        for (int i = 0; i < iq.Length / 2; i++)
        {
            double re = (sbyte)iq[2 * i], im = (sbyte)iq[2 * i + 1], c = Math.Cos(w * i), s = Math.Sin(w * i);
            iq[2 * i] = (byte)(sbyte)Math.Clamp(Math.Round((re * c - im * s) * 0.6), -127, 127);
            iq[2 * i + 1] = (byte)(sbyte)Math.Clamp(Math.Round((re * s + im * c) * 0.6), -127, 127);
        }

        // The carrier-averaged "tones" match what the estimator reads from the real capture (+140.4 kHz, ±10.7 kHz)
        var tones = RadioSignal.Dsp.FskCarrierEstimator.Estimate(iq, 8_000_000.0);
        Assert.NotNull(tones);
        Assert.InRange(tones!.Value.CenterOffsetKHz + tones.Value.DeviationKHz, 148.0, 154.0); // rest tone

        // And the app's own FSK receive chain decodes it
        try
        {
            ProtocolDecoderEngine.RegisterSignature(sig);
            var p = new RadioPipeline(915.0, () => null);
            p.DsoSettings.SampleRateMHz = 8;
            p.DsoSettings.CenterFrequencyMHz = 915;
            p.DsoSettings.DemodulationMode = RadioSignal.Dsp.DemodulationMode.FmFsk;
            p.DsoSettings.DecimationFactor = 8;
            var frame = p.LoadAndProcessRawBuffer(iq, "carrier round trip");
            Assert.Contains(frame.Analysis.DecodedPackets, d => d.ProtocolName.StartsWith(sig.Name) && d.Hex == "0x8181609F");
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature(sig.Name);
        }
    }

    // The repeater's key-up preamble, as measured on every real press
    private const string RepeaterPreamble = "15x10/10, 30/23, 177/13";

    [Fact]
    public void Preamble_Parses_CountsAndSkipsJunk()
    {
        var pairs = ProtocolSignature.ParseIrPreamble(RepeaterPreamble + ", bogus, 5/");
        Assert.Equal(17, pairs.Count);
        Assert.All(pairs.Take(15), p => Assert.Equal((10, 10), p));
        Assert.Equal((30, 23), pairs[15]);
        Assert.Equal((177, 13), pairs[16]);
        Assert.Empty(ProtocolSignature.ParseIrPreamble(""));
    }

    [Fact]
    public void Preamble_SentOnceAsSolidMarks_BeforeTheCarrierHeader()
    {
        var sig = WithCarrier(Samsung32Repeater("IrTest-Preamble")) with { IrPreamble = RepeaterPreamble };
        var without = PacketDissectorEngine.SynthesizeTimingsForSignature(WithCarrier(Samsung32Repeater("IrTest-NoPreamble")), Payload, repeats: 3);
        var with = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload, repeats: 3);

        // MarkIsLow: timings start with the first (LOW) mark. Preamble marks are solid, not carrier-chopped
        Assert.Equal(new[] { 10, 10, 10, 10 }, with.Take(4));
        Assert.Equal(new[] { 30, 23, 177, 13 }, with.Skip(30).Take(4));
        Assert.InRange(with[34], 6, 9); // then the header's first carrier cycle

        // It replaces the start of the header mark: header length, frame period and repeat bursts are all unchanged
        Assert.Equal(without.Sum(), with.Sum());
        Assert.Equal(without.Skip(without.Length - 20), with.Skip(with.Length - 20));
        int hdrUs = 0, idx = 0;
        while (hdrUs < 4500) hdrUs += with[idx++];
        Assert.Equal(4500, hdrUs);
    }

    [Fact]
    public void RepeatBurstBits_SendSamsungStyleRepeats()
    {
        var sig = Samsung32Repeater("IrTest-SamsungRepeat") with { RepeatHeaderSpaceUs = 4500, RepeatBurstBits = "0", RepeatFramePeriodUs = 107_490 };
        var t = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload, repeats: 3);

        // MarkIsLow, no carrier: the tail is [hdr 4500, space 4500, mark 560, '0' space 560, stop 560, idle to the period]
        int idle = 107_490 - (4500 + 4500 + 560 + 560 + 560);
        Assert.Equal(new[] { 4500, 4500, 560, 560, 560, idle }, t.Skip(t.Length - 6));

        var pkt = DecodeWith(sig, t);
        Assert.NotNull(pkt);
        Assert.Equal(Payload, pkt!.Binary);
        Assert.Equal(3, pkt.RepeatCount);
    }

    [Fact]
    public void Preamble_StillDecodesAndPassesGoldenValidation()
    {
        var sig = WithCarrier(Samsung32Repeater("IrTest-PreambleDecode")) with { IrPreamble = RepeaterPreamble };
        var pkt = DecodeWith(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload, repeats: 3));
        Assert.NotNull(pkt);
        Assert.Equal(Payload, pkt!.Binary);
        Assert.Equal(3, pkt.RepeatCount);

        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PA_IrPreamble_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var golden = sig with { Name = "IrTest-PreambleGolden" };
            var vector = new GoldenTestVector { Name = "preamble", ExpectedHex = "0x8181609F", ExpectedBinary = RepeaterBinary };
            Assert.True(new ProtocolRepository(dir).ValidateCandidate(golden, new[] { vector }).Single().Passed);
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature("IrTest-PreambleGolden");
            if (System.IO.Directory.Exists(dir))
                System.IO.Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DraftSignatureOverride_DecodesWithDraftTimingsInPlaceOfSavedVersion()
    {
        const string necPayload = "00100000110111110001000011101111"; // NEC LG power 0x20DF10EF
        var saved = Samsung32Repeater("IrTest-NecDraft"); // 4.5 ms header copied from Samsung32
        var draft = saved with { HeaderMarkUs = 9000 };
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(draft, necPayload, repeats: 2);
        var pulses = ProtocolRepository.ConvertTimingsToPulseSymbols(timings);

        try
        {
            ProtocolDecoderEngine.RegisterSignature(saved);

            var savedDecode = new ProtocolDecoderEngine().Analyze(pulses);
            Assert.DoesNotContain(savedDecode.DecodedPackets, p => p.ProtocolName == "IrTest-NecDraft");

            var engine = new ProtocolDecoderEngine { DraftSignatureOverride = draft };
            var pkt = engine.Analyze(pulses).DecodedPackets.FirstOrDefault(p => p.ProtocolName == "IrTest-NecDraft");
            Assert.NotNull(pkt);
            Assert.Equal("0x20DF10EF", pkt!.Hex);
            Assert.Equal(2, pkt.RepeatCount);

            // The draft only applies to the engine it was set on; the registered signature is unchanged
            Assert.Equal(4500, ProtocolDecoderEngine.FindSignature("IrTest-NecDraft")!.HeaderMarkUs);
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature("IrTest-NecDraft");
        }
    }
}
