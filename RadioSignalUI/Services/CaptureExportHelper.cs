using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Forms;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignal.Protocols;

namespace RadioSignalUI.Services;

/// <summary>
/// Helper for exporting and saving capture files, Flipper Zero .sub files, and uploaded captures.
/// </summary>
public static class CaptureExportHelper
{
    /// <summary>
    /// The name to save under so an existing capture is never overwritten: the name as typed when it is free,
    /// otherwise the next free _v2, _v3... version of it. An empty name is returned as is (the writers then pick a timestamped one).
    /// </summary>
    public static string UniqueCaptureName(string? name, string extension, string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        string baseName = Path.GetFileNameWithoutExtension(name.Trim());
        string path = CaptureManager.GetNextVersionedFilePath(string.Empty, baseName + extension, directory ?? CaptureManager.DefaultCaptureDirectory);
        return Path.GetFileNameWithoutExtension(path);
    }

    public static string SaveRawCs8Capture(
        byte[] rawBuffer,
        double centerFrequencyMHz,
        double sampleRateMHz,
        string captureFileName,
        double? startMs = null,
        double? endMs = null,
        string? directory = null,
        DsoSettings? viewSettings = null)
    {
        if (rawBuffer == null || rawBuffer.Length == 0)
            return string.Empty;

        // The full-band samples, untouched, with the channel and trigger they were being viewed with
        var tuning = viewSettings != null ? CaptureDsoSettings.FromSettings(viewSettings) : null;

        ReadOnlySpan<byte> bytesToSave = rawBuffer;
        if (startMs.HasValue && endMs.HasValue && sampleRateMHz > 0)
        {
            double sMs = Math.Min(startMs.Value, endMs.Value);
            double eMs = Math.Max(startMs.Value, endMs.Value);
            double totalSamples = rawBuffer.Length / 2.0;
            double samplesPerMs = sampleRateMHz * 1000.0;
            int startSample = (int)Math.Clamp(Math.Round(sMs * samplesPerMs), 0, totalSamples);
            int endSample = (int)Math.Clamp(Math.Round(eMs * samplesPerMs), startSample, totalSamples);
            int startByte = (startSample * 2) & ~1;
            int byteCount = ((endSample - startSample) * 2) & ~1;

            if (byteCount > 0 && (startByte > 0 || byteCount < rawBuffer.Length))
            {
                bytesToSave = rawBuffer.AsSpan(startByte, byteCount);
            }
        }

        return CaptureManager.SaveRawIqCapture(
            bytesToSave,
            centerFrequencyMHz,
            sampleRateMHz,
            UniqueCaptureName(captureFileName, ".cs8", directory),
            directory: directory,
            tuning: tuning);
    }

    public static Task<string> CropCaptureAsync(
        string sourceFilePath,
        double startMs,
        double endMs,
        string? customName = null)
    {
        return Task.Run(() =>
        {
            string ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
            if (ext == ".sub")
            {
                return CaptureManager.CropFlipperSub(sourceFilePath, startMs, endMs, customName);
            }
            return CaptureManager.CropRawIqCapture(sourceFilePath, startMs, endMs, customName);
        });
    }

    public static Task<string> DeleteCaptureSectionAsync(
        string sourceFilePath,
        double deleteStartMs,
        double deleteEndMs,
        string? customName = null)
    {
        return Task.Run(() =>
        {
            string ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
            if (ext == ".sub")
            {
                return CaptureManager.DeleteFlipperSubSection(sourceFilePath, deleteStartMs, deleteEndMs, customName);
            }
            return CaptureManager.DeleteRawIqCaptureSection(sourceFilePath, deleteStartMs, deleteEndMs, customName);
        });
    }

    public static (string SubPath, bool IsFsk) ExportCurrentFlipperSub(
        DsoFrameResult? frame,
        double centerFrequencyMHz,
        string captureFileName,
        double? startMs = null,
        double? endMs = null,
        string? directory = null)
    {
        var result = ExportCurrentFlipperSubDetailed(frame, centerFrequencyMHz, captureFileName, startMs, endMs, directory);
        return (result.SubPath, result.IsFsk);
    }

    public static (string SubPath, bool IsFsk, int PulseCount, double DurationMs) ExportCurrentFlipperSubDetailed(
        DsoFrameResult? frame,
        double centerFrequencyMHz,
        string captureFileName,
        double? startMs = null,
        double? endMs = null,
        string? directory = null)
    {
        if (frame == null || frame.Slicer.Pulses.Length == 0)
            return (string.Empty, false, 0, 0.0);

        ReadOnlySpan<PulseSymbol> pulsesToExport = frame.Slicer.Pulses;
        if (startMs.HasValue && endMs.HasValue)
        {
            double sMs = Math.Min(startMs.Value, endMs.Value);
            double eMs = Math.Max(startMs.Value, endMs.Value);

            var visibleList = new System.Collections.Generic.List<PulseSymbol>();
            foreach (var p in frame.Slicer.Pulses)
            {
                if (p.EndTimeMs <= sMs || p.StartTimeMs >= eMs)
                    continue;

                double overlapStartMs = Math.Max(p.StartTimeMs, sMs);
                double overlapEndMs = Math.Min(p.EndTimeMs, eMs);
                double overlapDurUs = (overlapEndMs - overlapStartMs) * 1000.0;
                if (overlapDurUs >= 1.0)
                {
                    visibleList.Add(new PulseSymbol(
                        IsHigh: p.IsHigh,
                        DurationUs: overlapDurUs,
                        StartTimeMs: overlapStartMs,
                        EndTimeMs: overlapEndMs,
                        SampleCount: Math.Max(1, (int)Math.Round(p.SampleCount * (overlapDurUs / Math.Max(1e-6, p.DurationUs))))));
                }
            }

            if (visibleList.Count == 0)
            {
                return (string.Empty, false, 0, 0.0);
            }

            pulsesToExport = visibleList.ToArray();
        }

        bool isFsk = frame.Slicer.ActiveDemodulation == DemodulationMode.FmFsk;
        string subPath = CaptureManager.ExportFlipperSubFile(
            pulsesToExport,
            centerFrequencyMHz,
            UniqueCaptureName(captureFileName, ".sub", directory),
            directory: directory,
            isFsk: isFsk,
            fskDeviationKHz: isFsk ? frame.Slicer.FskDeviationKHz : 0.0);

        double totalDurationMs = 0.0;
        for (int i = 0; i < pulsesToExport.Length; i++)
        {
            totalDurationMs += pulsesToExport[i].DurationUs * 0.001;
        }

        return (subPath, isFsk, pulsesToExport.Length, totalDurationMs);
    }

    /// <summary>The alternating timings and repeat count a packet's .sub export writes.</summary>
    public static (IReadOnlyList<int> Timings, int Repeats) GetSubExportTimings(DecodedPacket pkt)
    {
        if (pkt.ProtocolName == "AcuRite 606TX")
        {
            // AcuRite 606TX weather sensor: embed the initial AGC wakeup pulse and 5 packet repeats
            return (Timings.GenerateAcurite606RawTimings(pkt.RawValue, repeats: 5, includeWakeup: true).ToArray(), 1); // repeats are already embedded
        }
        return (pkt.ReplayTimingsUs, 5);
    }

    public static string ExportDecodedPacketSub(
        DecodedPacket pkt,
        double centerFrequencyMHz,
        string captureFileName)
    {
        if (pkt.ReplayTimingsUs.Length == 0 && pkt.ProtocolName != "AcuRite 606TX")
            return string.Empty;

        string name = string.IsNullOrWhiteSpace(captureFileName)
            ? $"{pkt.ProtocolName.Replace(' ', '_')}_{pkt.Hex}"
            : captureFileName;

        var (timingsToExport, repeats) = GetSubExportTimings(pkt);

        string result = CaptureManager.ExportFlipperSubFileFromAlternating(
            timingsToExport,
            centerFrequencyMHz,
            repeats: repeats,
            customName: UniqueCaptureName(name, ".sub"),
            isFsk: pkt.IsFrequencyModulated,
            fskDeviationKHz: pkt.MeasuredFskDeviationKHz);

        if (!string.IsNullOrEmpty(result))
        {
            pkt.IsSubSaved = true;
        }

        return result;
    }

    public static string SaveDecodedPacketCs8(
        DecodedPacket pkt,
        string captureFileName)
    {
        if (!pkt.HasRawCapture || pkt.RawIqWindowBytes.Length == 0)
            return string.Empty;

        string name = string.IsNullOrWhiteSpace(captureFileName)
            ? $"{pkt.ProtocolName.Replace(' ', '_')}_{pkt.Hex}_{pkt.Timestamp:HHmmss}"
            : captureFileName;

        string result = CaptureManager.SaveRawIqCapture(
            pkt.RawIqWindowBytes,
            pkt.CaptureCenterFrequencyMHz,
            pkt.CaptureSampleRateMHz,
            UniqueCaptureName(name, ".cs8"),
            tuning: pkt.CaptureTuning);

        if (!string.IsNullOrEmpty(result))
        {
            pkt.IsCs8Saved = true;
        }

        return result;
    }

    public static async Task<string> SaveUploadedFileAsync(IBrowserFile file, long maxAllowedSize = 64 * 1024 * 1024)
    {
        if (file == null)
            return string.Empty;

        string targetPath = Path.Combine(CaptureManager.DefaultCaptureDirectory, file.Name);
        await using var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write);
        await file.OpenReadStream(maxAllowedSize).CopyToAsync(fs);
        return targetPath;
    }
}
