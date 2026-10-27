using System;
using System.IO;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class CapturedPacketSaveStatusTests
{
    [Fact]
    public void DecodedPacket_SaveFlags_DefaultToFalse()
    {
        var pkt = new DecodedPacket
        {
            ProtocolName = "CAME",
            Hex = "0xABC",
            Binary = "101010111100"
        };

        Assert.False(pkt.IsCs8Saved);
        Assert.False(pkt.IsSubSaved);
    }

    [Fact]
    public void PacketHistoryManager_PreservesSaveFlags_WhenPacketsUpdated()
    {
        var manager = new PacketHistoryManager();
        var pkt1 = new DecodedPacket
        {
            ProtocolName = "Princeton",
            Binary = "10101100",
            Hex = "0xAC",
            RawIqWindowBytes = new byte[] { 1, 2, 3, 4 },
            CaptureSnrDb = 10.0,
            IsCs8Saved = true,
            IsSubSaved = true
        };

        manager.AddOrUpdatePackets(new[] { pkt1 });

        Assert.Single(manager.Packets);
        Assert.True(manager.Packets[0].IsCs8Saved);
        Assert.True(manager.Packets[0].IsSubSaved);

        // Update with incoming burst
        var pkt2 = new DecodedPacket
        {
            ProtocolName = "Princeton",
            Binary = "10101100",
            Hex = "0xAC",
            RepeatCount = 1
        };

        manager.AddOrUpdatePackets(new[] { pkt2 });

        Assert.Single(manager.Packets);
        Assert.True(manager.Packets[0].IsCs8Saved);
        Assert.True(manager.Packets[0].IsSubSaved);
        Assert.Equal(2, manager.Packets[0].RepeatCount);
    }

    [Fact]
    public void CaptureExportHelper_SaveDecodedPacketCs8_SetsIsCs8Saved()
    {
        var pkt = new DecodedPacket
        {
            ProtocolName = "CAME",
            Hex = "0x123",
            RawIqWindowBytes = new byte[] { 10, 20, 30, 40 },
            CaptureCenterFrequencyMHz = 433.92,
            CaptureSampleRateMHz = 2.0
        };

        Assert.False(pkt.IsCs8Saved);

        string savedPath = string.Empty;
        try
        {
            savedPath = CaptureExportHelper.SaveDecodedPacketCs8(pkt, "test_pkt_save_" + Guid.NewGuid().ToString("N"));

            Assert.NotEmpty(savedPath);
            Assert.True(File.Exists(savedPath));
            Assert.True(pkt.IsCs8Saved);
        }
        finally
        {
            if (!string.IsNullOrEmpty(savedPath) && File.Exists(savedPath))
            {
                try { File.Delete(savedPath); } catch { }
            }
        }
    }

    [Fact]
    public void CaptureExportHelper_ExportDecodedPacketSub_SetsIsSubSaved()
    {
        var pkt = new DecodedPacket
        {
            ProtocolName = "Princeton",
            Hex = "0x555",
            ReplayTimingsUs = new[] { 350, -1050, 1050, -350 }
        };

        Assert.False(pkt.IsSubSaved);

        string subPath = string.Empty;
        try
        {
            subPath = CaptureExportHelper.ExportDecodedPacketSub(pkt, 433.92, "test_pkt_sub_" + Guid.NewGuid().ToString("N"));

            Assert.NotEmpty(subPath);
            Assert.True(File.Exists(subPath));
            Assert.True(pkt.IsSubSaved);
        }
        finally
        {
            if (!string.IsNullOrEmpty(subPath) && File.Exists(subPath))
            {
                try { File.Delete(subPath); } catch { }
            }
        }
    }
}
