using System;
using System.IO;
using System.Linq;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class SaveAllPacketsTests
{
    private static DecodedPacket Pkt(string bin, bool raw, bool timings) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = DateTime.Now,
        ProtocolName = "My Sensor",
        Binary = bin,
        Hex = "AB",
        BitCount = bin.Length,
        ReplayTimingsUs = timings ? new[] { 500, 500, 1000, 500 } : Array.Empty<int>(),
        RawIqWindowBytes = raw ? new byte[2048] : Array.Empty<byte>(),
        CaptureCenterFrequencyMHz = 915.0,
        CaptureSampleRateMHz = 2.0
    };

    [Fact]
    public void SavesEveryPacketOnceAndWritesBitListing()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rs-saveall-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pk = new[] { Pkt("10101010", raw: true, timings: true), Pkt("11110000", raw: false, timings: true), Pkt("00001111", raw: true, timings: false) };
            var when = new DateTime(2026, 11, 15, 10, 30, 0);

            var cs8 = CaptureExportHelper.SaveAllDecodedPackets(pk, asSub: false, 915.0, dir, when);
            Assert.Equal(2, cs8.Saved);
            Assert.Equal(1, cs8.Skipped);
            Assert.True(File.Exists(Path.Combine(dir, "My_Sensor_20261115_103000_001.cs8")));
            Assert.True(File.Exists(Path.Combine(dir, "My_Sensor_20261115_103000_003.cs8")));
            var lines = File.ReadAllLines(cs8.CsvPath);
            Assert.Equal(4, lines.Length);
            Assert.Contains("11110000", lines[2]);

            var sub = CaptureExportHelper.SaveAllDecodedPackets(pk, asSub: true, 915.0, dir, when);
            Assert.Equal(2, sub.Saved);
            Assert.Equal(2, Directory.GetFiles(dir, "*.sub").Length);

            // Already saved: nothing new
            var again = CaptureExportHelper.SaveAllDecodedPackets(pk, asSub: false, 915.0, dir, when.AddMinutes(1));
            Assert.Equal(0, again.Saved);
            Assert.Equal(2, Directory.GetFiles(dir, "*.cs8").Length);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
