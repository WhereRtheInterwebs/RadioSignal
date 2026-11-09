using System;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignal.Protocols;

namespace RadioSignalUI.Services;

/// <summary>
/// Helper for calculating zoom windows, FSK parameters, and DSO settings when inspecting or replaying decoded packets.
/// </summary>
public static class PacketInspectionHelper
{
    private static readonly double[] StandardWindows = { 15.0, 30.0, 60.0, 100.0, 150.0, 200.0, 300.0, 500.0 };

    public static double CalculateTargetZoomMs(DecodedPacket pkt, double currentZoom)
    {
        double burstSpanMs = (pkt.BurstEndTimeMs > pkt.BurstStartTimeMs)
            ? (pkt.BurstEndTimeMs - pkt.BurstStartTimeMs + 4.0)
            : 20.0;

        if (currentZoom >= burstSpanMs && Array.IndexOf(StandardWindows, currentZoom) >= 0)
        {
            return currentZoom;
        }

        foreach (double win in StandardWindows)
        {
            if (burstSpanMs <= win)
                return win;
        }

        return 500.0;
    }

    public static double GetFskDevOrDefault(DecodedPacket pkt, double fallback = 30.0) =>
        pkt.MeasuredFskDeviationKHz > 0 ? pkt.MeasuredFskDeviationKHz : fallback;

    public static DsoSettings CreatePacketViewSettings(DecodedPacket pkt, DsoSettings baseSettings, double targetZoomMs)
    {
        int decimation = pkt.CaptureSampleRateMHz <= 1.0 ? 1 : Math.Clamp(baseSettings.DecimationFactor, 1, 32);

        return new DsoSettings
        {
            CenterFrequencyMHz = pkt.CaptureCenterFrequencyMHz,
            SampleRateMHz = pkt.CaptureSampleRateMHz,
            DecimationFactor = decimation,
            EnableNarrowbandFirFilter = baseSettings.EnableNarrowbandFirFilter,
            ChannelBandwidthKHz = baseSettings.ChannelBandwidthKHz,
            FrequencyOffsetKHz = baseSettings.FrequencyOffsetKHz,
            RemoveDcOffset = baseSettings.RemoveDcOffset,
            PrefilteredBandwidthKHz = baseSettings.PrefilteredBandwidthKHz,
            TriggerMode = baseSettings.TriggerMode,
            UseManualTrigger = false,
            ManualTriggerDb = baseSettings.ManualTriggerDb,
            HysteresisDb = baseSettings.HysteresisDb,
            MinPulseWidthUs = baseSettings.MinPulseWidthUs,
            ZoomWindowMs = targetZoomMs,
            FftPeakHold = baseSettings.FftPeakHold,
            ChartPointCount = baseSettings.ChartPointCount,
            CaptureDecodedPacketRawWindow = false,
            DemodulationMode = pkt.IsFrequencyModulated ? DemodulationMode.FmFsk : baseSettings.DemodulationMode,
            InvertFskPolarity = baseSettings.InvertFskPolarity
        };
    }
}
