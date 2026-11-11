using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Protocols;

namespace RadioSignalUI.Services;

public class PacketHistoryManager
{
    public const long DefaultMaxRawCaptureHistoryBytes = 100L * 1024 * 1024;

    private readonly object _sync = new();

    public List<DecodedPacket> Packets { get; } = new();
    public long MaxRawCaptureHistoryBytes { get; set; } = DefaultMaxRawCaptureHistoryBytes;

    public event Action? OnHistoryChanged;

    public DecodedPacket? GetPacketById(Guid id)
    {
        lock (_sync)
        {
            return Packets.FirstOrDefault(p => p.Id == id);
        }
    }

    public IReadOnlyList<DecodedPacket> GetSnapshot()
    {
        lock (_sync)
        {
            return Packets.ToList();
        }
    }

    public void AddOrUpdatePackets(IEnumerable<DecodedPacket> incoming, bool forceUpdateRawCapture = false)
    {
        if (incoming == null) return;

        bool changed = false;
        lock (_sync)
        {
            foreach (var pkt in incoming)
            {
                changed = true;
                var existing = Packets.FirstOrDefault(p =>
                    p.ProtocolName == pkt.ProtocolName &&
                    p.Binary == pkt.Binary);

                if (existing != null)
                {
                    existing.RepeatCount += pkt.RepeatCount;
                    existing.Timestamp = DateTime.Now;
                    if (pkt.HopperState != null)
                        existing.HopperState = pkt.HopperState;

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
                            existing.CaptureTuning = pkt.CaptureTuning;
                        }
                    }

                    Packets.Remove(existing);
                    Packets.Insert(0, existing);
                }
                else
                {
                    Packets.Insert(0, new DecodedPacket
                    {
                        Id = pkt.Id != Guid.Empty ? pkt.Id : Guid.NewGuid(),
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
                        HopperState = pkt.HopperState,
                        Confidence = pkt.Confidence,
                        ModulationSummary = pkt.ModulationSummary,
                        IsFrequencyModulated = pkt.IsFrequencyModulated,
                        MeasuredFskDeviationKHz = pkt.MeasuredFskDeviationKHz,
                        ReplayTimingsUs = pkt.ReplayTimingsUs,
                        Symbols = pkt.Symbols,
                        RawIqWindowBytes = pkt.RawIqWindowBytes,
                        CaptureCenterFrequencyMHz = pkt.CaptureCenterFrequencyMHz,
                        CaptureSampleRateMHz = pkt.CaptureSampleRateMHz,
                        CaptureSnrDb = pkt.CaptureSnrDb,
                        CaptureTuning = pkt.CaptureTuning,
                        BurstStartTimeMs = pkt.BurstStartTimeMs,
                        BurstEndTimeMs = pkt.BurstEndTimeMs,
                        IsCs8Saved = pkt.IsCs8Saved,
                        IsSubSaved = pkt.IsSubSaved,
                        SourceIdentifier = pkt.SourceIdentifier,
                        SourceFilePath = pkt.SourceFilePath
                    });
                }
            }

            EnforceRawCaptureMemoryBudget();
        }

        if (changed)
        {
            OnHistoryChanged?.Invoke();
        }
    }

    public void EnforceRawCaptureMemoryBudget()
    {
        lock (_sync)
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
    }

    public void Remove(DecodedPacket pkt)
    {
        lock (_sync)
        {
            Packets.Remove(pkt);
        }
        // Always notify: the Packet Decoder component removes from this same list before calling here,
        // so Remove can find nothing left to remove even though the list just changed.
        OnHistoryChanged?.Invoke();
    }

    public void Clear()
    {
        lock (_sync)
        {
            Packets.Clear();
        }
        OnHistoryChanged?.Invoke();
    }
}
