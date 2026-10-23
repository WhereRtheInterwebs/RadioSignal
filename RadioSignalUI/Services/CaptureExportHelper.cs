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
    public static string SaveRawCs8Capture(
        byte[] rawBuffer,
        double centerFrequencyMHz,
        double sampleRateMHz,
        string captureFileName)
    {
        if (rawBuffer == null || rawBuffer.Length == 0)
            return string.Empty;

        return CaptureManager.SaveRawIqCapture(
            rawBuffer,
            centerFrequencyMHz,
            sampleRateMHz,
            captureFileName);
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
        string captureFileName)
    {
        if (frame == null || frame.Slicer.Pulses.Length == 0)
            return (string.Empty, false);

        bool isFsk = frame.Slicer.ActiveDemodulation == DemodulationMode.FmFsk;
        string subPath = CaptureManager.ExportFlipperSubFile(
            frame.Slicer.Pulses,
            centerFrequencyMHz,
            captureFileName,
            isFsk: isFsk,
            fskDeviationKHz: isFsk ? frame.Slicer.FskDeviationKHz : 0.0);

        return (subPath, isFsk);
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

        IReadOnlyList<int> timingsToExport = pkt.ReplayTimingsUs;
        int repeats = 5;

        if (pkt.ProtocolName == "AcuRite 606TX")
        {
            // AcuRite 606TX weather sensor: embed the initial AGC wakeup pulse and 5 packet repeats
            timingsToExport = Timings.GenerateAcurite606RawTimings(pkt.RawValue, repeats: 5, includeWakeup: true).ToArray();
            repeats = 1; // repeats are already embedded
        }

        return CaptureManager.ExportFlipperSubFileFromAlternating(
            timingsToExport,
            centerFrequencyMHz,
            repeats: repeats,
            customName: name,
            isFsk: pkt.IsFrequencyModulated,
            fskDeviationKHz: pkt.MeasuredFskDeviationKHz);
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

        return CaptureManager.SaveRawIqCapture(
            pkt.RawIqWindowBytes,
            pkt.CaptureCenterFrequencyMHz,
            pkt.CaptureSampleRateMHz,
            name);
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
