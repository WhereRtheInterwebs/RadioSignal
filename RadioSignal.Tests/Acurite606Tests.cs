using System;
using System.IO;
using System.Linq;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

public class Acurite606Tests
{
    private readonly ITestOutputHelper _output;

    public Acurite606Tests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void TestComputeLfsr8_MatchesExpectedDigest()
    {
        // AcuRite 606TX LFSR-8 test vector:
        // Byte 0: 0x3E (Sensor ID 62)
        // Byte 1: 0x80 (Battery OK, Ch A, Temp MSB 0)
        // Byte 2: 0x77 (Temp LSB 119 -> raw 119 -> 11.9°C)
        // Expected Byte 3 Checksum: 0x1D
        byte[] payload = new byte[] { 0x3E, 0x80, 0x77 };
        byte crc = ProtocolDecoderEngine.ComputeLfsr8(payload, 0x98, 0xF1);

        _output.WriteLine($"Computed LFSR-8: 0x{crc:X2} (Expected 0x1D)");
        Assert.Equal(0x1D, crc);
    }

    [Fact]
    public void TestGenerateAcurite606Timings_EncodesCorrectPayload()
    {
        // 1. Single frame without wakeup pulse
        int[] singleTimings = Timings.GenerateAcurite606Timings(0x3E, 0, 11.9, batteryOk: true, repeats: 1, includeWakeup: false).ToArray();
        // 1 merged lead-in/sync space + 32 bits (64 pulses) + 1 trailer mark + 1 trailing sync = 67 timings
        // (the timings alternate OFF/ON from index 0, so every mark must sit at an odd index)
        Assert.Equal(67, singleTimings.Length);
        Assert.Equal(9850, singleTimings[0]); // Lead-in + sync space
        Assert.Equal(800, singleTimings[1]);  // Bit 0 HIGH mark
        Assert.Equal(1770, singleTimings[2]); // Bit 0 LOW space ('0')
        Assert.Equal(800, singleTimings[3]);  // Bit 1 HIGH mark
        Assert.Equal(1770, singleTimings[4]); // Bit 1 LOW space ('0')
        Assert.Equal(800, singleTimings[5]);  // Bit 2 HIGH mark
        Assert.Equal(3850, singleTimings[6]); // Bit 2 LOW space ('1')

        // 2. Full transmission with AGC wakeup pulse and 5 repeats (default)
        int[] burstTimings = Timings.GenerateAcurite606Timings(0x3E, 0, 11.9, batteryOk: true).ToArray();
        _output.WriteLine($"Generated burst timings count: {burstTimings.Length}");

        // 1 lead-in (1000) + 3 wakeup (800, 200, 800) + 1 sync (8850) + 5 * (64 + 1 + 1) = 335 timings
        Assert.Equal(335, burstTimings.Length);
        Assert.Equal(1000, burstTimings[0]); // Lead-in OFF
        Assert.Equal(800, burstTimings[1]);  // Wakeup ON
        Assert.Equal(200, burstTimings[2]);  // Wakeup notch OFF
        Assert.Equal(800, burstTimings[3]);  // Wakeup ON
        Assert.Equal(8850, burstTimings[4]); // Pre-packet sync gap OFF
    }

    [Fact]
    public void TestDecodeSyntheticAcurite606Burst()
    {
        // Full burst with AGC wakeup pulse and 5 repeats
        int[] timings = Timings.GenerateAcurite606Timings(0x3E, 0, 11.9, batteryOk: true).ToArray();

        var pipeline = new RadioPipeline(315.0, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.AmOok;

        var frame = pipeline.InjectSyntheticBurst(
            timings,
            "Synthetic AcuRite 606TX Burst (5x)",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.5,
            repeats: 1,
            isFsk: false);

        _output.WriteLine($"Decoded Packets: {frame.Analysis.DecodedPackets.Count}");
        foreach (var p in frame.Analysis.DecodedPackets)
        {
            _output.WriteLine($"  Proto: {p.ProtocolName}, Hex: {p.Hex}, Repeats: {p.RepeatCount}, Summary: {p.ModulationSummary}, Conf: {p.Confidence}");
        }

        Assert.NotEmpty(frame.Analysis.DecodedPackets);
        var pkt = frame.Analysis.DecodedPackets.First(p => p.ProtocolName == "AcuRite 606TX");

        Assert.Equal("AcuRite 606TX", pkt.ProtocolName);
        Assert.Equal("0x3E80771D", pkt.Hex);
        Assert.Equal(0x3E80771DUL, pkt.RawValue);
        Assert.Equal(32, pkt.BitCount);
        Assert.Equal(5, pkt.RepeatCount); // All 5 repeats cleanly decoded!
        Assert.True(pkt.Confidence >= 0.90);
        string fields = DissectedFields(pkt);
        Assert.Contains("Sensor ID=0x3E", fields);
        Assert.Contains("Channel=A", fields);
        Assert.Contains("Temperature=11.9 °C", fields);
        Assert.Contains("Battery=OK", fields);
        Assert.True(pkt.Symbols.Length >= 33);
    }

    [Fact]
    public void TestDecodeRealWeatherCroppedSubCapture()
    {
        const string rawSubContent =
            "Filetype: Flipper SubGhz RAW File\n" +
            "Version: 1\n" +
            "Frequency: 315000000\n" +
            "Preset: FuriHalSubGhzPresetOok650Async\n" +
            "Protocol: RAW\n" +
            "RAW_Data: -1000 812 -210 828 -8858 810 -1768 808 -1770 782 -3860 808 -3864 792 -3852 788 -3856 824 -3820 814 -1788 792 -3852 818 -1760 806 -1770 834 -1772 792 -1782 828 -1750 802 -1776 818 -1784 834 -1742 806 -3842 786 -3856 846 -3824 794 -1784 804 -3840 782 -3862 812 -3856 814 -1766 804 -1770 798 -1780 794 -3874 826 -3822 788 -3852 812 -1766 830 -3808 838 -8858\n";

        var subData = CaptureManager.ParseFlipperSubContent(rawSubContent.Split('\n'));
        Assert.NotEmpty(subData.AlternatingTimingsUs);

        var pipeline = new RadioPipeline(315.0, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.AmOok;

        var frame = pipeline.InjectSyntheticBurst(
            subData.AlternatingTimingsUs,
            "Real weather_cropped.sub",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.5,
            repeats: 1,
            isFsk: false);

        _output.WriteLine($"Decoded Packets: {frame.Analysis.DecodedPackets.Count}");
        foreach (var p in frame.Analysis.DecodedPackets)
        {
            _output.WriteLine($"  Proto: {p.ProtocolName}, Hex: {p.Hex}, Summary: {p.ModulationSummary}, Conf: {p.Confidence}");
        }

        Assert.NotEmpty(frame.Analysis.DecodedPackets);
        var pkt = frame.Analysis.DecodedPackets.First(p => p.ProtocolName == "AcuRite 606TX");

        Assert.Equal("AcuRite 606TX", pkt.ProtocolName);
        Assert.Equal("0x3E80771D", pkt.Hex);
        Assert.Equal(0x3E80771DUL, pkt.RawValue);
        Assert.Equal(32, pkt.BitCount);
        string fields = DissectedFields(pkt);
        Assert.Contains("Sensor ID=0x3E", fields);
        Assert.Contains("Channel=A", fields);
        Assert.Contains("Temperature=11.9 °C", fields);
        Assert.Contains("Battery=OK", fields);

        // Verify decoded symbol annotations (Sync, Bits, Stop)
        Assert.Contains(pkt.Symbols, s => s.Kind == DecodedSymbolKind.Sync && s.Label == "SYNC");
        Assert.Contains(pkt.Symbols, s => s.Kind == DecodedSymbolKind.BitZero);
        Assert.Contains(pkt.Symbols, s => s.Kind == DecodedSymbolKind.BitOne);
        Assert.Contains(pkt.Symbols, s => s.Kind == DecodedSymbolKind.Stop && s.Label == "STOP");
    }

    [Fact]
    public void TestRejectsCorruptedChecksum()
    {
        // 32-bit timing with corrupt 4th byte checksum
        // Valid checksum is 0x1D; corrupt it to 0xEE
        ulong corruptedCode = 0x3E8077EEUL;
        int[] corruptedTimings = Timings.GenerateAcurite606RawTimings(corruptedCode).ToArray();

        var pipeline = new RadioPipeline(315.0, () => null);
        var frame = pipeline.InjectSyntheticBurst(corruptedTimings, "Corrupted AcuRite", repeats: 1);

        // AcuRite decoder should reject packet with invalid LFSR-8 CRC
        Assert.DoesNotContain(frame.Analysis.DecodedPackets, p => p.ProtocolName == "AcuRite 606TX");
    }

    [Fact]
    public void TestDecodeSavedAcuriteSubCapturesWithNotchedMarks()
    {
        // Exact pulse pattern from Acurite 1.sub / Acurite 2.sub where each ~800us HIGH mark was split into ~190us HIGH, ~335us LOW, ~200us HIGH
        const string notchedSubContent =
            "Filetype: Flipper SubGhz RAW File\n" +
            "Version: 1\n" +
            "Frequency: 433920000\n" +
            "Preset: FuriHalSubGhzPresetOok650Async\n" +
            "Protocol: RAW\n" +
            "RAW_Data: -13752 200 -316 188 -336 166 -346 234 -9054 182 -342 196 -1888 198 -324 188 -1902 164 -354 222 -3962 156 -364 216 -3994 172 -346 210 -3974 156 -362 218 -3966 168 -352 214 -3968 190 -332 180 -1934 164 -356 212 -3970 164 -356 212 -1876 174 -348 194 -1894 184 -338 200 -1914 182 -340 186 -1902 206 -316 180 -1906 186 -336 206 -1882 200 -322 182 -1934 174 -344 208 -3974 176 -346 192 -3990 158 -362 220 -3960 194 -330 186 -1926 188 -334 194 -3988 168 -352 222 -1866 174 -346 204 -1886 196 -326 182 -1932 192 -330 178 -4002 188 -334 184 -3996 180 -340 208 -1882 188 -332 190 -1926 184 -338 178 -4002 196 -326 190 -1896 184 -338 198 -1892 180 -338 200 -3976 180 -332 204 -9094\n";

        var subData = CaptureManager.ParseFlipperSubContent(notchedSubContent.Split('\n'));
        Assert.NotEmpty(subData.AlternatingTimingsUs);

        var pipeline = new RadioPipeline(433.92, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.AmOok;

        var frame = pipeline.InjectSyntheticBurst(
            subData.AlternatingTimingsUs,
            "Acurite 1.sub Notched Capture",
            carrierOffsetKHz: 0.0,
            noiseStdDev: 0.5,
            repeats: 1,
            isFsk: false);

        _output.WriteLine($"Decoded Packets: {frame.Analysis.DecodedPackets.Count}");
        foreach (var p in frame.Analysis.DecodedPackets)
        {
            _output.WriteLine($"  Proto: {p.ProtocolName}, Hex: {p.Hex}, Summary: {p.ModulationSummary}, Conf: {p.Confidence}");
        }

        Assert.NotEmpty(frame.Analysis.DecodedPackets);
        var pkt = frame.Analysis.DecodedPackets.First(p => p.ProtocolName == "AcuRite 606TX");

        Assert.Equal("AcuRite 606TX", pkt.ProtocolName);
        Assert.Equal("0x3E80E8C9", pkt.Hex);
        Assert.Equal(32, pkt.BitCount);
        string fields = DissectedFields(pkt);
        Assert.Contains("Sensor ID=0x3E", fields);
        Assert.Contains("Temperature=23.2 °C", fields);
    }

    [Theory]
    [InlineData(23.2, 0x0E8)]
    [InlineData(0.0, 0x000)]
    [InlineData(-5.3, 0xFCB)] // below zero is two's complement
    public void Temperature_IsTenthsOfADegree_BothWays(double tempC, int raw)
    {
        var timings = Timings.GenerateAcurite606Timings(0x3E, 0, tempC, batteryOk: true, repeats: 2, includeWakeup: false).ToArray();
        var pkt = Assert.Single(new ProtocolDecoderEngine().Analyze(ProtocolRepository.ConvertTimingsToPulseSymbols(timings)).DecodedPackets,
            p => p.ProtocolName == "AcuRite 606TX");
        Assert.Equal((ulong)raw, (pkt.RawValue >> 8) & 0xFFF);
        Assert.Contains(FormattableString.Invariant($"Temperature={tempC:F1} °C"), DissectedFields(pkt));
    }

    [Fact]
    public void TestSynthesizeTimingsForSignature_HonorsDraftPpmTimings()
    {
        // Flipper Zero weather-station timings: 500us mark, 2000us '0' gap, 4000us '1' gap
        var sig = ProtocolDecoderEngine.FindSignature("AcuRite 606TX")! with
        {
            PpmMarkUs = 500,
            TeShortUs = 2000,
            TeLongUs = 4000
        };
        string binary = Convert.ToString(0x3E80771DL, 2).PadLeft(32, '0');

        int[] timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, binary, repeats: 1);

        // [lead-in OFF, wakeup ON/OFF/ON, sync OFF, then frame: mark/gap pairs]
        Assert.Equal(500, timings[5]);
        Assert.Equal(binary[0] == '1' ? 4000 : 2000, timings[6]);
        Assert.DoesNotContain(1770, timings);
        Assert.DoesNotContain(3850, timings);
    }

    [Fact]
    public void TestSynthesizeTimingsForSignature_RepeatsKeepPolarity()
    {
        var sig = ProtocolDecoderEngine.FindSignature("AcuRite 606TX")!;
        string binary = Convert.ToString(0x3E80771DL, 2).PadLeft(32, '0');

        int[] timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, binary, repeats: 2);

        // Every ON (odd-index) element must be a mark or wakeup pulse, never a long gap.
        for (int i = 1; i < timings.Length; i += 2)
            Assert.True(timings[i] <= 800, $"ON element {i} is {timings[i]}us");
    }

    /// <summary>Telemetry as the Protocol Studio field definitions read it: "Name=Value | ...".</summary>
    private static string DissectedFields(DecodedPacket pkt) =>
        string.Join(" | ", PacketDissectorEngine.Dissect(pkt, ProtocolDecoderEngine.FindSignature("AcuRite 606TX"))
            .Fields.Select(f => $"{f.Definition.Name}={f.FormattedValue}"));

    /// <summary>
    /// A real AcuRite capture whose every ~730 µs mark arrived split by a carrier dip (HIGH ~190, LOW ~340, HIGH ~190).
    /// AcuRite decodes through its protocol signature like any PPM protocol; the PPM decoder rejoins notched marks.
    /// </summary>
    private static readonly string[] NotchedAcuriteSub =
    {
        "Filetype: Flipper SubGhz RAW File",
        "Version: 1",
        "Frequency: 433920000",
        "Preset: FuriHalSubGhzPresetOok650Async",
        "Protocol: RAW",
        "RAW_Data: -13752 200 -316 188 -336 166 -346 234 -9054 182 -342 196 -1888 198 -324 188 -1902 164 -354 222 -3962 156 -364 216 -3994 172 -346 210 -3974 156 -362 218 -3966 168 -352 214 -3968 190 -332 180 -1934 164 -356 212 -3970 164 -356 212 -1876 174 -348 194 -1894 184 -338 200 -1914 182 -340 186 -1902 206 -316 180 -1906 186 -336 206 -1882 200 -322 182 -1934 174 -344 208 -3974 176 -346 192 -3990 158 -362 220 -3960 194 -330 186 -1926 188 -334 194 -3988 168 -352 222 -1866 174 -346 204 -1886 196 -326 182 -1932 192 -330 178 -4002 188 -334 184 -3996 180 -340 208 -1882 188 -332 190 -1926 184 -338 178 -4002 196 -326 190 -1896 184 -338 198 -1892 180 -338 200 -3976 180 -332 204 -9094"
    };

    [Fact]
    public void NotchedMarks_DecodeThroughProtocolSignature()
    {
        var sub = CaptureManager.ParseFlipperSubContent(NotchedAcuriteSub);
        var pipeline = new RadioPipeline(433.92, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.AmOok;
        var frame = pipeline.InjectSyntheticBurst(sub.AlternatingTimingsUs, "Notched AcuRite", 20.0, 2.5, repeats: 2, isFsk: false, fskDeviationKHz: 0);

        var pkt = Assert.Single(frame.Analysis.DecodedPackets, p => p.ProtocolName == "AcuRite 606TX");
        Assert.Equal("0x3E80E8C9", pkt.Hex);
        Assert.True(pkt.RepeatCount >= 2);
    }

    [Fact]
    public void EditedSignature_ChangesHowAcuriteDecodes()
    {
        // AcuRite is driven by its signature: a draft with the long and short gaps swapped reads the inverse bits,
        // which then fail the LFSR-8 check, so nothing decodes as AcuRite
        var timings = Timings.GenerateAcurite606Timings(0x3E, 0, 22.4, batteryOk: true, repeats: 2, includeWakeup: false).ToArray();
        var pulses = ProtocolRepository.ConvertTimingsToPulseSymbols(timings);
        var sig = ProtocolDecoderEngine.FindSignature("AcuRite 606TX")!;

        Assert.Contains(new ProtocolDecoderEngine().Analyze(pulses).DecodedPackets, p => p.ProtocolName == "AcuRite 606TX");
        var swapped = new ProtocolDecoderEngine { DraftSignatureOverride = sig with { LongHighIsOne = !sig.LongHighIsOne } };
        Assert.DoesNotContain(swapped.Analyze(pulses).DecodedPackets, p => p.ProtocolName == "AcuRite 606TX");
    }
}
