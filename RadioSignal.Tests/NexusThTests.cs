using System.Linq;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>The Nexus-TH temperature / humidity sensor: 36 gap-coded bits, no checksum.</summary>
public class NexusThTests
{
    // The first two repeats of a real sensor's transmission
    private const string RealCapture = "RAW_Data: -45378 404 -3926 466 -998 470 -1970 472 -992 472 -994 470 -1972 468 -1974 470 -992 472 -992 472 -1972 468 -1972 468 -998 470 -994 470 -994 470 -994 472 -996 470 -996 464 -1974 470 -1972 468 -996 470 -996 470 -1972 472 -992 472 -992 472 -1970 468 -1974 468 -1972 472 -1972 468 -1974 468 -994 468 -996 470 -1974 468 -1970 470 -996 470 -1972 470 -994 470 -1984 458 -3926 468 -994 470 -1972 470 -994 470 -996 468 -1976 464 -1974 470 -998 468 -994 468 -1974 468 -1974 468 -996 470 -994 470 -994 470 -996 468 -998 468 -996 470 -1970 472 -1970 468 -996 474 -992 470 -1970 472 -994 470 -994 470 -1972 470 -1972 470 -1970 470 -1974 466 -1974 468 -998 470 -994 468 -1974 470 -1972 468 -994 470 -1972 470 -994 466 -1992 456 -3924";

    private static DecodedPacket[] Decode(int[] timings) =>
        new ProtocolDecoderEngine().Analyze(ProtocolRepository.ConvertTimingsToPulseSymbols(timings)).DecodedPackets.ToArray();

    private static int[] Synthesize(string bits, int repeats = 3) =>
        PacketDissectorEngine.SynthesizeTimingsForSignature(ProtocolDecoderEngine.FindSignature("Nexus-TH")!, bits, repeats);

    private static string Fields(DecodedPacket packet) =>
        string.Join(" | ", PacketDissectorEngine.Dissect(packet, ProtocolDecoderEngine.FindSignature(packet.ProtocolName))
            .Fields.Select(f => $"{f.Definition.Name}={f.FormattedValue}"));

    [Fact]
    public void RealCapture_Decodes()
    {
        var sub = CaptureManager.ParseFlipperSubContent(new[] { "Filetype: Flipper SubGhz RAW File", "Version: 1", "Frequency: 433920000", "Protocol: RAW", RealCapture });
        var pipeline = new RadioPipeline(433.92, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.AmOok;
        var frame = pipeline.InjectSyntheticBurst(sub.AlternatingTimingsUs, "Nexus-TH", carrierOffsetKHz: 0.0, noiseStdDev: 0.5, repeats: 1, isFsk: false);

        var packet = Assert.Single(frame.Analysis.DecodedPackets);
        Assert.Equal("Nexus-TH", packet.ProtocolName);
        Assert.Equal("0x4CC0C9F35", packet.Hex);
        Assert.Equal(2, packet.RepeatCount);
        string fields = Fields(packet);
        Assert.Contains("Sensor ID=0x4C", fields);
        Assert.Contains("Battery=OK", fields);
        Assert.Contains("Channel=1", fields);
        Assert.Contains("Temperature=20.1 °C", fields);
        Assert.Contains("Humidity=53", fields);
    }

    [Theory]
    [InlineData("010011001000000000011100111101000000", "Channel=1", "Temperature=2.8 °C", "Humidity=64")]
    [InlineData("010011001010111111001011111101000000", "Channel=3", "Temperature=-5.3 °C", "Humidity=64")]
    [InlineData("010011000000000000011100111101000000", "Battery=LOW", "Temperature=2.8 °C", "Humidity=64")]
    public void Fields_AreRead(string bits, params string[] expected)
    {
        var packet = Assert.Single(Decode(Synthesize(bits)));
        Assert.Equal(bits, packet.Binary);
        Assert.Equal(3, packet.RepeatCount);
        Assert.All(expected, e => Assert.Contains(e, Fields(packet)));
    }

    [Fact]
    public void PacketWithoutTheFixedBits_IsRejected() =>
        Assert.DoesNotContain(Decode(Synthesize("010011001000000000011100011101000000")), p => p.ProtocolName == "Nexus-TH");
}
