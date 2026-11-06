using System;
using System.Buffers.Binary;
using RadioSignal.Models;

namespace RadioSignalUI.Components.Oscilloscope
{
    /// <summary>
    /// Packs chart points into a compact binary block for <see cref="SignalChart"/>'s JS side. Blazor sends a
    /// <c>byte[]</c> interop argument as raw binary (it arrives as a <c>Uint8Array</c>), which is several times smaller
    /// than JSON <c>{"x":..,"y":..,"z":..}</c> objects and needs no parsing in the browser.
    /// </summary>
    /// <remarks>
    /// Layout (little-endian): every X as float64, then every Y as float32, so a block of N points is 12·N bytes.
    /// X stays double because frequency axes need sub-kHz precision at GHz; Y (dB / levels) is fine as float.
    /// <c>z</c> is not used by the chart and is not sent. Decoded by <c>decodeChartData</c> in signalChartZoom.js.
    /// </remarks>
    public static class ChartDataPacker
    {
        public const int BytesPerPoint = sizeof(double) + sizeof(float);

        public static byte[] Pack(ChartData[] points)
        {
            int n = points.Length;
            var bytes = new byte[n * BytesPerPoint];
            var xs = bytes.AsSpan(0, n * sizeof(double));
            var ys = bytes.AsSpan(n * sizeof(double));
            for (int i = 0; i < n; i++)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(xs.Slice(i * sizeof(double)), points[i].x);
                BinaryPrimitives.WriteSingleLittleEndian(ys.Slice(i * sizeof(float)), (float)points[i].y);
            }
            return bytes;
        }
    }
}
