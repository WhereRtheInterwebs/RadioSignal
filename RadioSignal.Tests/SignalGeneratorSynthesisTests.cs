using System.Collections.Generic;
using System.Linq;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The Telecommand Signal Generator must synthesize signature-backed protocols with the same engine as the Packet Dissector.
/// </summary>
public class SignalGeneratorSynthesisTests
{
    private const string AcuRiteHex = "0x3E80771D";

    [Theory]
    [InlineData("Acurite606", AcuRiteHex)]
    [InlineData("rc-switch 1 (SC2260)", "0x123456")]
    [InlineData("Nice FLO", "0xABC")]
    public void PrepareSignal_SignaturePresets_MatchDissectorSynthesizer(string presetId, string hex)
    {
        var preset = SignalGeneratorHelper.FindPreset(presetId);
        Assert.NotNull(preset);
        var sig = ProtocolDecoderEngine.FindSignature(preset!.SignatureName);
        Assert.NotNull(sig);

        string bits = SignalGeneratorHelper.ConvertToBitString(hex, "HEX", preset.DefaultBitLength);
        var prep = SignalGeneratorHelper.PrepareSignal(presetId, hex);

        Assert.Equal(PacketDissectorEngine.SynthesizeTimingsForSignature(sig!, bits, repeats: 1), prep.Timings);
    }

    [Fact]
    public void PrepareSignal_Came_KeepsLevel1TimingsOnlyAtNativeLength()
    {
        Assert.Equal(Timings.GenerateCameTimings(0xBB8).ToArray(), SignalGeneratorHelper.PrepareSignal("CAME", "0xBB8", 12).Timings);

        var sig = ProtocolDecoderEngine.FindSignature("CAME")!;
        string bits24 = SignalGeneratorHelper.ConvertToBitString("0xBB8", "HEX", 24);
        Assert.Equal(PacketDissectorEngine.SynthesizeTimingsForSignature(sig, bits24, repeats: 1),
            SignalGeneratorHelper.PrepareSignal("CAME", "0xBB8", 24).Timings);
    }

    [Fact]
    public void PackFields_EditedTemperature_RecomputesChecksum()
    {
        var sig = SignalGeneratorHelper.FindSignatureForPreset("Acurite606");
        Assert.True(SignalGeneratorHelper.HasFieldSchema(sig));

        string original = SignalGeneratorHelper.ConvertToBitString(AcuRiteHex, "HEX", 32);
        var before = SignalGeneratorHelper.DissectBits(sig!, original);
        Assert.True(before.ChecksumValid);

        var values = before.Fields.Where(f => !f.IsChecksumField).ToDictionary(f => f.Name, f => f.EditableValue);
        values["Temperature"] = "30.0";
        string packed = SignalGeneratorHelper.PackFields(sig!, values, original);

        var after = SignalGeneratorHelper.DissectBits(sig!, packed);
        Assert.True(after.ChecksumValid);
        Assert.Equal("30.0", after.Fields.Single(f => f.Name == "Temperature").EditableValue);
        Assert.Equal(original[..12], packed[..12]); // ID / battery / channel untouched
    }

    [Fact]
    public void PackFields_NoEdits_RepairsCorruptChecksum()
    {
        var sig = SignalGeneratorHelper.FindSignatureForPreset("Acurite606")!;
        string original = SignalGeneratorHelper.ConvertToBitString(AcuRiteHex, "HEX", 32);
        string corrupt = original[..24] + new string(original[24..].Select(c => c == '1' ? '0' : '1').ToArray());

        Assert.False(SignalGeneratorHelper.DissectBits(sig, corrupt).ChecksumValid);
        Assert.Equal(original, SignalGeneratorHelper.PackFields(sig, new Dictionary<string, string>(), corrupt));
    }

    [Fact]
    public void ConvertToBitString_HexWiderThan64Bits_RoundTrips()
    {
        const string hex = "0x123456789ABCDEF01"; // 66-bit KeeLoq default
        string bits = SignalGeneratorHelper.ConvertToBitString(hex, "HEX", 66);

        Assert.Equal(66, bits.Length);
        Assert.Equal(hex, SignalGeneratorHelper.BinaryToHex(bits));
    }
}
