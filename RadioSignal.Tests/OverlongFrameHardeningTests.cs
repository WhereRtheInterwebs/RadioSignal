using System;
using System.Linq;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Frames longer than 64 bits used to throw OverflowException out of the PWM decoders (Convert.ToUInt64), which
/// faulted the live reader and disconnected the HackRF. Anyone transmitting a matching frame could do that.
/// </summary>
public class OverlongFrameHardeningTests
{
    // 72 bits: more than fits in a ulong
    private const string Payload72 = "110011000010010011000001101010101111000011001100000111110000101011110001";

    private static ProtocolSignature Pwm72(string name, bool pilot) => new()
    {
        Name = name,
        FramingStyle = PhysicalFramingStyle.Pwm,
        TeShortUs = 375,
        TeLongUs = 1125,
        SyncMinUs = 8000,
        SyncMaxUs = 20000,
        ValidBitLengths = new[] { 72 },
        HasPilotPulseAfterSync = pilot,
        LongHighIsOne = true,
        ToleranceRatio = 0.42
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PwmFrameLongerThan64Bits_DecodesWithoutThrowing(bool pilot)
    {
        var sig = Pwm72(pilot ? "Overlong-Pilot" : "Overlong-Pwm", pilot);
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(sig, Payload72, repeats: 2);
        var pulses = ProtocolRepository.ConvertTimingsToPulseSymbols(timings);
        try
        {
            ProtocolDecoderEngine.RegisterSignature(sig);
            var analysis = new ProtocolDecoderEngine().Analyze(pulses, isFsk: false);

            var pkt = analysis.DecodedPackets.FirstOrDefault(p => p.ProtocolName.StartsWith(sig.Name, StringComparison.Ordinal));
            Assert.NotNull(pkt);
            Assert.Equal(Payload72, pkt!.Binary);
            Assert.Equal(ProtocolDecoderEngine.BinaryToHex(Payload72), pkt.Hex);
            Assert.Equal(0UL, pkt.RawValue); // does not fit; the bits live in Binary/Hex
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature(sig.Name);
        }
    }

    [Theory]
    [InlineData("1", "0x1")]
    [InlineData("110011000010010011000001", "0xCC24C1")]
    [InlineData("10110", "0x16")]
    [InlineData("", "0x0")]
    public void BinaryToHex_MatchesUlongFormatting(string bin, string expected)
    {
        Assert.Equal(expected, ProtocolDecoderEngine.BinaryToHex(bin));
        if (bin.Length is > 0 and <= 64)
            Assert.Equal($"0x{Convert.ToUInt64(bin, 2).ToString($"X{(bin.Length + 3) / 4}")}", ProtocolDecoderEngine.BinaryToHex(bin));
    }

    [Fact]
    public void BinaryToHex_HandlesMoreThan64Bits()
    {
        Assert.Equal("0x1FFFFFFFFFFFFFFFF", ProtocolDecoderEngine.BinaryToHex(new string('1', 65)));
        Assert.Equal(0UL, ProtocolDecoderEngine.ParseBinaryValue(new string('1', 65)));
        Assert.Equal(ulong.MaxValue, ProtocolDecoderEngine.ParseBinaryValue(new string('1', 64)));
    }

    [Theory]
    [InlineData(24, 0)]   // zero-length checksum
    [InlineData(24, 65)]  // wider than a ulong
    [InlineData(-1, 8)]   // negative offset
    [InlineData(int.MaxValue, 8)] // offset + length overflows int
    public void MalformedChecksumDefinition_FailsMatchInsteadOfThrowing(int offset, int length)
    {
        var checksum = new PacketChecksumDefinition
        {
            Algorithm = PacketChecksumAlgorithm.Sum8,
            DataStartBit = 0,
            DataBitLength = 24,
            ChecksumBitOffset = offset,
            ChecksumBitLength = length
        };

        Assert.False(ProtocolDecoderEngine.VerifySignatureChecksum(new string('1', 200), checksum));
    }

    [Fact]
    public void SimdKernels_RejectShortTapSpans()
    {
        var samples = new ComplexF[16];
        Assert.Throws<ArgumentException>(() => SimdKernels.DotRealTaps(samples, new float[31]));
        Assert.Throws<ArgumentException>(() => SimdKernels.DotComplexTaps(samples, new float[32], new float[30]));
    }
}
