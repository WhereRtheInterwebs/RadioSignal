using QRCoder;
using RadioSignal.Remote;
using RadioSignalProbe;

namespace RadioSignal.Tests;

/// <summary>The phone's QR reader against codes made the way the Probes page makes them.</summary>
public class QrFrameDecoderTests
{
    private static readonly string Link = new ProbeInvite("radio.example.com:7028", "123456", "0123456789abcdef0123456789abcdef",
        "Desk PC", Convert.ToBase64String(new byte[32])).ToUri();

    [Theory]
    [InlineData(0)]
    [InlineData(90)]  // a phone held upright: the sensor sees the code sideways
    [InlineData(180)]
    [InlineData(270)]
    [InlineData(20)]
    public void ReadsTheDesktopsCode_AtAnyAngle(double degrees)
    {
        var text = new QrFrameDecoder().Decode(Frame(Link, 1280, 720, 1280, 5, degrees), 1280, 1280, 720);

        Assert.Equal(Link, text);
        Assert.True(ProbeInvite.TryParse(text, out var invite));
        Assert.Equal("123456", invite.Code);
    }

    [Fact]
    public void RowPadding_IsSkipped() =>
        Assert.Equal(Link, new QrFrameDecoder().Decode(Frame(Link, 1280, 720, 1344, 5, 90), 1344, 1280, 720));

    [Fact]
    public void ADimNoisyFrame_StillReads()
    {
        var frame = Frame(Link, 1280, 720, 1280, 5, 90);
        var random = new Random(1);
        for (int i = 0; i < frame.Length; i++)
            frame[i] = (byte)Math.Clamp(60 + frame[i] * 0.3 + random.Next(-12, 13), 0, 255);
        Assert.Equal(Link, new QrFrameDecoder().Decode(frame, 1280, 1280, 720));
    }

    [Fact]
    public void NoCode_OrAShortBuffer_IsNull_AndTheReaderCarriesOn()
    {
        var decoder = new QrFrameDecoder();
        var noise = new byte[1280 * 720];
        new Random(1).NextBytes(noise);
        Assert.Null(decoder.Decode(noise, 1280, 1280, 720));
        Assert.Null(decoder.Decode(new byte[1280 * 720], 1280, 1280, 720));
        Assert.Null(decoder.Decode(new byte[100], 1280, 1280, 720));
        Assert.Equal(Link, decoder.Decode(Frame(Link, 1280, 720, 1280, 5, 0), 1280, 1280, 720));
    }

    /// <summary>A frame with the code in its middle on a light screen, turned by <paramref name="degrees"/>.</summary>
    private static byte[] Frame(string text, int width, int height, int stride, double pixelsPerModule, double degrees)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var modules = data.ModuleMatrix; // with its quiet zone
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        var frame = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double dx = x + 0.5 - width / 2.0, dy = y + 0.5 - height / 2.0;
                int column = (int)Math.Floor((dx * cos + dy * sin) / pixelsPerModule + modules.Count / 2.0);
                int row = (int)Math.Floor((dy * cos - dx * sin) / pixelsPerModule + modules.Count / 2.0);
                bool dark = row >= 0 && row < modules.Count && column >= 0 && column < modules.Count && modules[row][column];
                frame[y * stride + x] = dark ? (byte)20 : (byte)230;
            }
        }
        return frame;
    }
}
