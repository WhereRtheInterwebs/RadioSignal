using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace RadioSignalProbe;

/// <summary>
/// Finds a QR code in a camera frame's brightness (Y) plane and returns its text. No Android types, so the desktop
/// test project compiles this file too. Not thread safe: use one per camera thread.
/// </summary>
internal sealed class QrFrameDecoder
{
    private static readonly Dictionary<DecodeHintType, object> Hints = new() { [DecodeHintType.TRY_HARDER] = true };

    private readonly QRCodeReader _reader = new();

    /// <param name="luminance">One byte per pixel, rows <paramref name="rowStride"/> bytes apart.</param>
    /// <returns>The code's text, or null when the frame has no readable QR code.</returns>
    public string? Decode(byte[] luminance, int rowStride, int width, int height)
    {
        if (width <= 0 || height <= 0 || rowStride < width || luminance.Length < (long)rowStride * height)
            return null;
        var source = new PlanarYUVLuminanceSource(luminance, rowStride, height, 0, 0, width, height, false);
        // Finds the code at any rotation, so the sensor's mounting angle doesn't matter
        return _reader.decode(new BinaryBitmap(new HybridBinarizer(source)), Hints)?.Text;
    }
}
