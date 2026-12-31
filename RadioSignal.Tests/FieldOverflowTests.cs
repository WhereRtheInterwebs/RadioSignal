using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests;

public class FieldOverflowTests
{
    private static readonly PacketFieldDefinition Address = new()
    {
        Name = "Address",
        BitLength = 5,
        FieldType = PacketFieldType.Hex
    };

    [Theory]
    [InlineData("0x1F")]
    [InlineData("1F")]
    [InlineData("31")]
    [InlineData("0b11011")]
    public void ValueThatFits_IsAccepted(string value) =>
        Assert.Null(PacketDissectorEngine.FieldOverflowError(Address, value));

    // Each of these used to pack as a different, shorter value ("11011" as 0x03)
    [Theory]
    [InlineData("0x3B")]
    [InlineData("11011")]
    [InlineData("FF")]
    [InlineData("0b100000")]
    public void ValueTooWide_IsReported(string value) =>
        Assert.Contains("5 bits", PacketDissectorEngine.FieldOverflowError(Address, value));
}
