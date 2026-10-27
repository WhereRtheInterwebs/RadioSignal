using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Protocols;

namespace RadioSignalUI.Services;

public class PacketHistoryManager
{
    public const long DefaultMaxRawCaptureHistoryBytes = 100L * 1024 * 1024;

    public List<DecodedPacket> Packets { get; } = new();
    public long MaxRawCaptureHistoryBytes { get; set; } = DefaultMaxRawCaptureHistoryBytes;

    public void AddOrUpdatePackets(IEnumerable<DecodedPacket> incoming, bool forceUpdateRawCapture = false)
    {
        if (incoming == null) return;

        foreach (var pkt in incoming)
        {
            var existing = Packets.FirstOrDefault(p =>
                p.ProtocolName == pkt.ProtocolName &&
                p.Binary == pkt.Binary);

            if (existing != null)
            {
                existing.RepeatCount += pkt.RepeatCount;
                existing.Timestamp = DateTime.Now;

                if (pkt.HasRawCapture)
                {
                    bool isBetterSignal = forceUpdateRawCapture ||
                                          !existing.HasRawCapture ||
                                          pkt.CaptureSnrDb > existing.CaptureSnrDb ||
                                          (Math.Abs(pkt.CaptureSnrDb - existing.CaptureSnrDb) < 0.01 && pkt.Confidence >= existing.Confidence);
                    if (isBetterSignal)
                    {
                        existing.RawIqWindowBytes = pkt.RawIqWindowBytes;
                        existing.CaptureCenterFrequencyMHz = pkt.CaptureCenterFrequencyMHz;
                        existing.CaptureSampleRateMHz = pkt.CaptureSampleRateMHz;
                        existing.CaptureSnrDb = pkt.CaptureSnrDb;
                    }
                }

                Packets.Remove(existing);
                Packets.Insert(0, existing);
            }
            else
            {
                Packets.Insert(0, new DecodedPacket
                {
                    Timestamp = DateTime.Now,
                    ProtocolName = pkt.ProtocolName,
                    IsKnownSignature = pkt.IsKnownSignature,
                    Binary = pkt.Binary,
                    Hex = pkt.Hex,
                    RawValue = pkt.RawValue,
                    BitCount = pkt.BitCount,
                    MeasuredTeShortUs = pkt.MeasuredTeShortUs,
                    MeasuredTeLongUs = pkt.MeasuredTeLongUs,
                    MeasuredSyncUs = pkt.MeasuredSyncUs,
                    RepeatCount = pkt.RepeatCount,
                    Confidence = pkt.Confidence,
                    ModulationSummary = pkt.ModulationSummary,
                    ReplayTimingsUs = pkt.ReplayTimingsUs,
                    Symbols = pkt.Symbols,
                    RawIqWindowBytes = pkt.RawIqWindowBytes,
                    CaptureCenterFrequencyMHz = pkt.CaptureCenterFrequencyMHz,
                    CaptureSampleRateMHz = pkt.CaptureSampleRateMHz,
                    CaptureSnrDb = pkt.CaptureSnrDb,
                    IsFrequencyModulated = pkt.IsFrequencyModulated,
                    MeasuredFskDeviationKHz = pkt.MeasuredFskDeviationKHz,
                    BurstStartTimeMs = pkt.BurstStartTimeMs,
                    BurstEndTimeMs = pkt.BurstEndTimeMs,
                    IsCs8Saved = pkt.IsCs8Saved,
                    IsSubSaved = pkt.IsSubSaved
                });
            }
        }

        EnforceRawCaptureMemoryBudget();
    }

    public void EnforceRawCaptureMemoryBudget()
    {
        long accumulatedBytes = 0;
        for (int i = 0; i < Packets.Count; i++)
        {
            var item = Packets[i];
            if (!item.HasRawCapture) continue;

            if (accumulatedBytes + item.RawIqWindowBytes.Length <= MaxRawCaptureHistoryBytes)
            {
                accumulatedBytes += item.RawIqWindowBytes.Length;
            }
            else
            {
                item.RawIqWindowBytes = Array.Empty<byte>();
            }
        }
    }

    public void Remove(DecodedPacket pkt)
    {
        Packets.Remove(pkt);
    }

    public void Clear()
    {
        Packets.Clear();
    }
}
