using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Dsp;

namespace RadioSignalUI.Services;

public class CaptureLoadResult
{
    public DsoFrameResult? DisplayFrame { get; set; }
    public List<DsoFrameResult> DecodedFrames { get; set; } = new();
    public double FrequencyMHz { get; set; }
    public double SampleRateMHz { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
}

public class CaptureFileLoader
{
    private readonly RadioPipeline _radio;

    public CaptureFileLoader(RadioPipeline radio)
    {
        _radio = radio;
    }

    public async Task<CaptureLoadResult> LoadFileAsync(string path, double simOffsetKHz = 20.0, double simNoiseStd = 2.5)
    {
        var result = new CaptureLoadResult();
        string ext = Path.GetExtension(path).ToLowerInvariant();

        if (ext == ".sub")
        {
            var sub = await Task.Run(() => CaptureManager.ImportFlipperSubFile(path));
            result.FrequencyMHz = sub.FrequencyMHz;
            result.SampleRateMHz = 8.0;

            _radio.CenterFrequencyMHz = sub.FrequencyMHz;
            _radio.DsoSettings.CenterFrequencyMHz = sub.FrequencyMHz;
            _radio.DsoSettings.SampleRateMHz = 8.0;
            _radio.DsoSettings.DecimationFactor = 16;

            var frame = await Task.Run(() => _radio.InjectSyntheticBurst(
                sub.AlternatingTimingsUs,
                label: $"Flipper .sub ({Path.GetFileName(path)})",
                carrierOffsetKHz: simOffsetKHz,
                noiseStdDev: simNoiseStd,
                repeats: 2));

            result.DisplayFrame = frame;
            if (frame.Analysis.DecodedPackets.Count > 0)
            {
                result.DecodedFrames.Add(frame);
            }

            int decodedCount = frame.Analysis.DecodedPackets.Count;
            result.StatusMessage = decodedCount > 0
                ? $"Imported Flipper Zero file {Path.GetFileName(path)} ({sub.FrequencyMHz:F2} MHz) — decoded {decodedCount} packet(s)."
                : $"Imported Flipper Zero file {Path.GetFileName(path)} ({sub.FrequencyMHz:F2} MHz, {sub.AlternatingTimingsUs.Length} pulses).";
            return result;
        }

        var meta = CaptureManager.TryLoadMetadata(path);
        double fileSampleRate = meta?.SampleRateMHz ?? _radio.SampleRateMHz;
        double fileCenterFreq = meta?.CenterFrequencyMHz ?? _radio.CenterFrequencyMHz;

        result.FrequencyMHz = fileCenterFreq;
        result.SampleRateMHz = fileSampleRate;

        _radio.DsoSettings.CenterFrequencyMHz = fileCenterFreq;
        _radio.DsoSettings.SampleRateMHz = fileSampleRate;
        _radio.DsoSettings.DecimationFactor = fileSampleRate <= 1.0 ? 1 : 16;

        var fileInfo = new FileInfo(path);
        long totalSamples = fileInfo.Length / 2;
        double durationMs = (totalSamples / (fileSampleRate * 1_000_000.0)) * 1000.0;

        if (durationMs > 150.0)
        {
            // Multi-second capture file: fast-scan frame by frame
            DsoFrameResult? firstDecodedFrame = null;
            DsoFrameResult? firstTriggeredFrame = null;
            int totalDecoded = 0;

            await foreach (var frame in _radio.StreamFileReplayAsync(path, CancellationToken.None, playbackSpeed: 0, samplesPerFrame: 0))
            {
                if (frame.Analysis.DecodedPackets.Count > 0)
                {
                    totalDecoded += frame.Analysis.DecodedPackets.Count;
                    firstDecodedFrame ??= frame;
                    result.DecodedFrames.Add(frame);
                }
                else if (frame.Slicer.Triggered && firstTriggeredFrame == null)
                {
                    firstTriggeredFrame = frame;
                }
            }

            var displayFrame = firstDecodedFrame ?? firstTriggeredFrame;
            if (displayFrame != null)
            {
                result.DisplayFrame = displayFrame;
            }
            else
            {
                var (rawBytes, _) = await Task.Run(() => CaptureManager.LoadRawIqCapture(path));
                var fallbackFrame = await Task.Run(() => _radio.LoadAndProcessRawBuffer(rawBytes, $"File: {Path.GetFileName(path)}"));
                result.DisplayFrame = fallbackFrame;
                if (fallbackFrame.Analysis.DecodedPackets.Count > 0)
                {
                    result.DecodedFrames.Add(fallbackFrame);
                }
            }

            result.StatusMessage = totalDecoded > 0
                ? $"Loaded {Path.GetFileName(path)} ({durationMs:F0} ms @ {fileSampleRate:F2} MSPS) — decoded {totalDecoded} packet(s)."
                : $"Loaded {Path.GetFileName(path)} ({durationMs:F0} ms @ {fileSampleRate:F2} MSPS).";
        }
        else
        {
            // Short burst capture (<= 150 ms): process in one shot
            var (rawBytes, _) = await Task.Run(() => CaptureManager.LoadRawIqCapture(path));
            var fileSettings = new DsoSettings
            {
                CenterFrequencyMHz = fileCenterFreq,
                SampleRateMHz = fileSampleRate,
                DecimationFactor = _radio.DsoSettings.DecimationFactor,
                EnableNarrowbandFirFilter = _radio.DsoSettings.EnableNarrowbandFirFilter,
                ChannelBandwidthKHz = _radio.DsoSettings.ChannelBandwidthKHz,
                FrequencyOffsetKHz = _radio.DsoSettings.FrequencyOffsetKHz,
                TriggerMode = _radio.DsoSettings.TriggerMode,
                UseManualTrigger = _radio.DsoSettings.UseManualTrigger,
                ManualTriggerDb = _radio.DsoSettings.ManualTriggerDb,
                HysteresisDb = _radio.DsoSettings.HysteresisDb,
                MinPulseWidthUs = _radio.DsoSettings.MinPulseWidthUs,
                ZoomWindowMs = _radio.DsoSettings.ZoomWindowMs,
                FftPeakHold = _radio.DsoSettings.FftPeakHold,
                ChartPointCount = _radio.DsoSettings.ChartPointCount,
                CaptureDecodedPacketRawWindow = _radio.DsoSettings.CaptureDecodedPacketRawWindow
            };

            var frame = await Task.Run(() => _radio.LoadAndProcessRawBuffer(rawBytes, $"File: {Path.GetFileName(path)}", fileSettings));
            result.DisplayFrame = frame;
            if (frame.Analysis.DecodedPackets.Count > 0)
            {
                result.DecodedFrames.Add(frame);
            }

            int decodedCount = frame.Analysis.DecodedPackets.Count;
            result.StatusMessage = decodedCount > 0
                ? $"Loaded {Path.GetFileName(path)} ({rawBytes.Length / 2:N0} samples @ {fileSampleRate:F2} MSPS) — decoded {decodedCount} packet(s)."
                : $"Loaded raw I/Q capture {Path.GetFileName(path)} ({rawBytes.Length / 2:N0} samples @ {fileSampleRate:F2} MSPS).";
        }

        return result;
    }
}
