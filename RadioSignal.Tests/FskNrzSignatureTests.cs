using System;
using System.IO;
using System.Linq;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Protocol Studio "FSK NRZ" signatures: fixed bit cell, alternating preamble, optional sync word, fixed-length payload.
/// </summary>
public class FskNrzSignatureTests
{
    /// <summary>Real Flipper capture of a 315 MHz 2-FSK device: ~80 kbit/s NRZ, 63-bit preamble, one burst.</summary>
    private static readonly string[] TargetSignalSub =
    {
        "Filetype: Flipper SubGhz RAW File",
        "Version: 1",
        "Frequency: 315000000",
        "Preset: FuriHalSubGhzPreset2FSKDev476Async",
        "Protocol: RAW",
        "RAW_Data: -46 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 12 -14 12 -12 14 -12 12 -12 14 -12 12 -26 10 -14 12 -14 36 -14 12 -12 12 -14 12 -26 24 -62 100 -38 12 -26 12 -26 12 -12 12 -64 74 -12 12 -38 76 -38 12 -24 12 -14 12 -14 10 -52 12 -12 74 -14 12 -12 12 -50 26 -38 12 -14 10 -14 12 -14 10 -52 24 -38 12 -38 12 -14 10 -52 12 -12 74 -14 12 -12 12 -50 26 -12 38 -38 24 -14 12 -24 12 -38 12 -26 12 -88 24 -50 38 -112 26 -38 36 -38 26 -24 12 -86"
    };

    // First 64 bits after the 16 bits that follow the capture's preamble (sliced independently at 12.4 µs/bit)
    private const string TargetSignalFirst64 = "0110000011111111000100100101000001111110100011111100010010101000";

    private static ProtocolSignature Nrz(string name, double bitUs = 12.4, string sync = "0x2DD4", params int[] lengths) => new()
    {
        Name = name,
        FramingStyle = PhysicalFramingStyle.FskNrz,
        TeShortUs = bitUs,
        TeLongUs = bitUs,
        NrzSyncWord = sync,
        NrzMinPreambleBits = 16,
        ValidBitLengths = lengths.Length > 0 ? lengths : new[] { 64 },
        ToleranceRatio = 0.30
    };

    private static DecodedPacket[] Decode(ProtocolSignature sig, PulseSymbol[] pulses, bool isFsk = true) =>
        new ProtocolDecoderEngine { DraftSignatureOverride = sig }
            .Analyze(pulses, isFsk, isFsk ? 47.6 : 0.0)
            .DecodedPackets
            .Where(p => p.ProtocolName.StartsWith(sig.Name, StringComparison.Ordinal))
            .ToArray();

    private static DecodedPacket[] DecodeTimings(ProtocolSignature sig, int[] timings, bool isFsk = true) =>
        Decode(sig, ProtocolRepository.ConvertTimingsToPulseSymbols(timings), isFsk);

    /// <summary>Deterministic payload with long runs (16 zeros, 20 ones) that NRZ has to carry intact.</summary>
    private static string Payload(int bits, int seed)
    {
        var rng = new Random(seed);
        var chars = Enumerable.Range(0, bits).Select(_ => rng.Next(2) == 1 ? '1' : '0').ToArray();
        for (int i = 40; i < 56 && i < bits; i++) chars[i] = '0';
        for (int i = 90; i < 110 && i < bits; i++) chars[i] = '1';
        return new string(chars);
    }

    [Theory]
    [InlineData("0x2DD4", "0010110111010100")]
    [InlineData("2dd4", "0010110111010100")]
    [InlineData("0b0110", "0110")]
    [InlineData("0110", "0110")]
    [InlineData("{12}2DD4", "001011011101")]
    [InlineData("2D D4", "0010110111010100")]
    [InlineData("", "")]
    [InlineData("0xZZ", "")]
    [InlineData("{40}2DD4", "")]
    public void ParseBitPattern_AcceptsHexBinaryAndRtl433Forms(string spec, string expected)
    {
        Assert.Equal(expected, ProtocolSignature.ParseBitPattern(spec));
    }

    [Theory]
    [InlineData(12.4, 216)] // the target capture's rate and length
    [InlineData(52.08, 64)] // 19.2 kbit/s
    [InlineData(250.0, 40)]
    public void SynthesizedFrames_RoundTripBitExact(double bitUs, int bits)
    {
        var sig = Nrz("NrzTest-RoundTrip", bitUs, "0x2DD4", 40, 64, 216);
        string payload = Payload(bits, seed: bits);

        var packets = DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload, repeats: 2));

        var pkt = Assert.Single(packets);
        Assert.Equal(payload, pkt.Binary);
        Assert.Equal(bits, pkt.BitCount);
        Assert.Equal(2, pkt.RepeatCount);
        Assert.InRange(pkt.MeasuredTeShortUs, bitUs * 0.95, bitUs * 1.05);
        Assert.Contains(pkt.Symbols, s => s.Kind == DecodedSymbolKind.Sync && s.Label == "SYNC 0x2DD4");
        Assert.Equal(bits, pkt.Symbols.Count(s => s.BitIndex >= 0));
    }

    [Fact]
    public void WrongBitTimeOrSyncWord_DoesNotMatch()
    {
        var sig = Nrz("NrzTest-Mismatch");
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload(64, 7), repeats: 1);

        Assert.Empty(DecodeTimings(sig with { TeShortUs = 25, TeLongUs = 25 }, timings));
        Assert.Empty(DecodeTimings(sig with { NrzSyncWord = "0xD391" }, timings));
    }

    [Fact]
    public void InvertedBits_DecodeOnlyWithInvertSetting()
    {
        var inverted = Nrz("NrzTest-Invert") with { MarkIsLow = true };
        string payload = Payload(64, 11);
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(inverted, payload, repeats: 1);

        Assert.Equal(payload, Assert.Single(DecodeTimings(inverted, timings)).Binary);
        Assert.Empty(DecodeTimings(inverted with { MarkIsLow = false }, timings));
    }

    [Fact]
    public void Checksum_RejectsCorruptedPayload()
    {
        var sig = Nrz("NrzTest-Sum8", lengths: 32) with
        {
            Checksum = new PacketChecksumDefinition
            {
                Algorithm = PacketChecksumAlgorithm.Sum8,
                InitialValue = 0x00,
                DataStartBit = 0,
                DataBitLength = 24,
                ChecksumBitOffset = 24,
                ChecksumBitLength = 8
            }
        };
        const string data = "101100001111000010100101";
        string sum = Convert.ToString((0xB0 + 0xF0 + 0xA5) & 0xFF, 2).PadLeft(8, '0');
        string good = data + sum;
        string bad = "0" + good[1..];

        Assert.Equal(good, Assert.Single(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, good))).Binary);
        Assert.Empty(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, bad)));
    }

    [Fact]
    public void TrailingZeros_RunningIntoIdle_AreRecovered()
    {
        var sig = Nrz("NrzTest-IdleTail", bitUs: 50, sync: "0x2DD4", lengths: 32);
        const string payload = "11010010111001010110100110000000"; // ends in seven 0s, no stop cell

        // Hand-built frame: the last LOW run merges straight into a 5 ms idle, as a transmitter switching off does
        string cells = string.Concat(Enumerable.Repeat("10", 16)) + "0010110111010100" + payload;
        var timings = new System.Collections.Generic.List<int> { 5000 };
        for (int c = 0; c < cells.Length;)
        {
            int end = c;
            while (end < cells.Length && cells[end] == cells[c]) end++;
            int us = (end - c) * 50;
            if (cells[c] == '0' && timings.Count % 2 == 1) timings[^1] += us; else timings.Add(us);
            c = end;
        }
        timings[^1] += 5000;

        Assert.Equal(payload, Assert.Single(DecodeTimings(sig, timings.ToArray())).Binary);
    }

    [Fact]
    public void NoSyncWord_PayloadStartsAfterPreamble()
    {
        var sig = Nrz("NrzTest-NoSync", sync: "", lengths: 48);
        // Starts with a repeated bit so the payload cannot be mistaken for more preamble
        string payload = "00" + Payload(46, 3);

        Assert.Equal(payload, Assert.Single(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload))).Binary);
    }

    [Fact]
    public void OokPcm_DecodesWithoutFskFlag()
    {
        var sig = Nrz("NrzTest-Ook", bitUs: 100);
        string payload = Payload(64, 5);

        var pkt = Assert.Single(DecodeTimings(sig, PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload), isFsk: false));
        Assert.Equal(payload, pkt.Binary);
        Assert.False(pkt.IsFrequencyModulated);
    }

    [Fact]
    public void GoldenVectorWithoutTimings_ValidatesThroughSynthesis()
    {
        var sig = Nrz("NrzTest-Golden", lengths: 216);
        string payload = Payload(216, 99);
        string dir = Path.Combine(Path.GetTempPath(), "PA_Nrz_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var vector = new GoldenTestVector { Name = "long", ExpectedBinary = payload, ExpectedHex = ProtocolDecoderEngine.BinaryToHex(payload) };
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
    public void TargetSignalCapture_DecodesFromRawTimings()
    {
        var sub = CaptureManager.ParseFlipperSubContent(TargetSignalSub);
        var sig = Nrz("NrzTest-Target", 12.4, "0x2BAA", 64);

        var pkt = Assert.Single(Decode(sig, ProtocolRepository.ConvertTimingsToPulseSymbols(sub.AlternatingTimingsUs)));
        Assert.Equal(TargetSignalFirst64, pkt.Binary);
        Assert.InRange(1_000_000.0 / pkt.MeasuredTeShortUs, 76_000, 84_000);
    }

    [Fact]
    public void TargetSignalCapture_DecodesThroughFskSlicer()
    {
        var sub = CaptureManager.ParseFlipperSubContent(TargetSignalSub);
        var pipeline = new RadioPipeline(315.0, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        var frame = pipeline.InjectSyntheticBurst(sub.AlternatingTimingsUs, "Target Signal", 0.0, 0.8, 1,
            isFsk: true, fskDeviationKHz: sub.FskDeviationKHz, leadInMs: 1.0, leadOutMs: 2.0);

        var pkt = Assert.Single(Decode(Nrz("NrzTest-TargetSlicer", 12.4, "0x2BAA", 64), frame.Slicer.Pulses));
        Assert.Equal(TargetSignalFirst64, pkt.Binary);
        Assert.True(pkt.IsFrequencyModulated);
    }

    /// <summary>
    /// One frame of a Thermomaven probe packet saved to .sub from a decoded .cs8. Played back through the FSK slicer,
    /// the 12 ms low-tone lead-in biases the threshold so every HIGH comes out ~2 µs long and every LOW ~2 µs short.
    /// </summary>
    private static readonly string[] ThermomavenSub =
    {
        "Filetype: Flipper SubGhz RAW File",
        "Version: 1",
        "Frequency: 315000000",
        "Preset: FuriHalSubGhzPreset2FSKDev476Async",
        "Protocol: RAW",
        "RAW_Data: -12000 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -12 12 -12 14 -26 10 -14 10 -16 34 -16 10 -14 12 -14 10 -26 24 -64 100 -38 12 -26 10 -26 12 -14 12 -62 50 -14 10 -14 12 -38 74 -14 24 -26 24 -14 10 -14 12 -50 26 -24 38 -26 10 -14 12 -50 24 -14 24 -26 12 -14 10 -14 12 -50 24 -14 12 -26 24 -14 10 -14 12 -50 26 -24 24 -14 12 -14 10 -14 12 -50 38 -12 50 -14 24 -14 10 -14 12 -50 12 -26 12 -88 24 -76 12 -138 12 -12 50 -38 12 -14 12 -12 12 -86"
    };

    [Fact]
    public void SavedThermomavenSub_DecodesThroughFskSlicer()
    {
        // As saved in the Studio: bit time entered as 14 µs (true rate is ~12.5) and a 63-bit minimum preamble
        var sig = Nrz("NrzTest-Thermomaven", 14, "0x2BAA", 197) with { NrzMinPreambleBits = 63, ToleranceRatio = 0.25 };
        var sub = CaptureManager.ParseFlipperSubContent(ThermomavenSub);
        var pipeline = new RadioPipeline(315.0, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        var frame = pipeline.InjectSyntheticBurst(sub.AlternatingTimingsUs, "Thermomaven", 20.0, 2.5, repeats: 2,
            isFsk: true, fskDeviationKHz: sub.FskDeviationKHz);

        var pkt = Assert.Single(Decode(sig, frame.Slicer.Pulses));
        Assert.Equal("0x0C1FE24A0F51FB350CE50D950D350CD50EF6A120302002F150", pkt.Hex);
        Assert.Equal(2, pkt.RepeatCount);
    }

    [Fact]
    public void SavedThermomavenSub_FullPreambleAndTrueSyncGive24BytePayload()
    {
        // 64-cell preamble (10 x 32) whose last 0 merges with the sync word's leading 0, then 0x5754 and 24 bytes
        var sig = Nrz("NrzTest-Thermomaven64", 12.5, "0x5754", 192) with { NrzMinPreambleBits = 64, ToleranceRatio = 0.25 };
        var sub = CaptureManager.ParseFlipperSubContent(ThermomavenSub);
        var pipeline = new RadioPipeline(315.0, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        var frame = pipeline.InjectSyntheticBurst(sub.AlternatingTimingsUs, "Thermomaven", 20.0, 2.5, repeats: 2,
            isFsk: true, fskDeviationKHz: sub.FskDeviationKHz);

        var pkt = Assert.Single(Decode(sig, frame.Slicer.Pulses));
        Assert.Equal("0xC1FE24A0F51FB350CE50D950D350CD50EF6A120302002F15", pkt.Hex);
        Assert.Contains("Preamble=64b", pkt.ModulationSummary);

        // The old 63-bit setting with the shifted sync word still decodes the same frame
        var legacy = sig with { NrzSyncWord = "0x2BAA", NrzMinPreambleBits = 63, ValidBitLengths = new[] { 197 } };
        Assert.Single(Decode(legacy, frame.Slicer.Pulses));
    }

    /// <summary>Alternating [OFF, ON, ...] timings for a cell string ('1' = HIGH), led and closed by 5 ms of idle.</summary>
    private static int[] CellTimings(string cells, int bitUs)
    {
        var timings = new System.Collections.Generic.List<int> { 5000 };
        for (int c = 0; c < cells.Length;)
        {
            int end = c;
            while (end < cells.Length && cells[end] == cells[c]) end++;
            int us = (end - c) * bitUs;
            if (cells[c] == '0' && timings.Count % 2 == 1) timings[^1] += us; else timings.Add(us);
            c = end;
        }
        if (timings.Count % 2 == 0) timings.Add(5000); else timings[^1] += 5000;
        return timings.ToArray();
    }

    [Theory]
    [InlineData("0x5754", 32)] // starts with 0: merges with the preamble's last 0, which still counts
    [InlineData("0xD754", 33)] // starts with 1: that bit continues the 1010 pattern, so it counts as preamble too
    public void PreambleLength_CountsEveryAlternatingCell(string sync, int alternatingCells)
    {
        const string payload = "1100000111111110001001001010000011110101";
        string cells = string.Concat(Enumerable.Repeat("10", 16)) + ProtocolSignature.ParseBitPattern(sync) + payload + "1";
        var timings = CellTimings(cells, 50);
        var sig = Nrz("NrzTest-PreambleLen", 50, sync, payload.Length);

        Assert.Equal(payload, Assert.Single(DecodeTimings(sig with { NrzMinPreambleBits = alternatingCells }, timings)).Binary);
        Assert.Empty(DecodeTimings(sig with { NrzMinPreambleBits = alternatingCells + 1 }, timings));
    }

    [Fact]
    public void DutySkewedPulses_DecodeBitExact()
    {
        var sig = Nrz("NrzTest-Skew", 12.5, "0x2DD4", 216);
        string payload = Payload(216, 21);
        var clean = ProtocolRepository.ConvertTimingsToPulseSymbols(PacketDissectorEngine.SynthesizeTimingsForSignature(sig, payload));

        // Stretch every HIGH by 3 µs and shrink every LOW by 3 µs (a 12.5 µs cell reads as 15.5 / 9.5)
        var skewed = clean.Select(p => p.DurationUs > 1000 ? p : p with { DurationUs = p.DurationUs + (p.IsHigh ? 3 : -3) }).ToArray();

        Assert.Equal(payload, Assert.Single(Decode(sig, skewed)).Binary);
    }

    [Fact]
    public void Rtl433PcmSpec_ImportsAsFskNrz()
    {
        var sig = ProtocolSignature.FromRtl433Flex("n=Pcm,m=FSK_PCM,s=52,l=52,r=1000,preamble={16}2dd4,bits=64");

        Assert.Equal(PhysicalFramingStyle.FskNrz, sig.FramingStyle);
        Assert.Equal(52, sig.TeShortUs);
        Assert.Equal("0010110111010100", ProtocolSignature.ParseBitPattern(sig.NrzSyncWord));
        Assert.Equal(new[] { 64 }, sig.ValidBitLengths);
    }
}
