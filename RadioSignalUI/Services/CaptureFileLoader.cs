using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    public CaptureTimelineOverview? TimelineOverview { get; set; }
    public double InitialOffsetMs { get; set; }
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
                repeats: 2,
                isFsk: sub.IsFsk,
                fskDeviationKHz: sub.FskDeviationKHz > 0 ? sub.FskDeviationKHz : 30.0));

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

        var overview = await CaptureManager.BuildTimelineOverviewAsync(
            path,
            bucketCount: 600,
            fallbackCenterFreqMHz: fileCenterFreq,
            fallbackSampleRateMHz: fileSampleRate,
            triggerThresholdDb: _radio.DsoSettings.UseManualTrigger ? _radio.DsoSettings.ManualTriggerDb : null);

        result.TimelineOverview = overview;

        if (durationMs > 150.0)
        {
            // Multi-second capture file: fast-scan frame by frame
            DsoFrameResult? firstDecodedFrame = null;
            DsoFrameResult? firstTriggeredFrame = null;
            int totalDecoded = 0;
            var accumulator = new UnknownBurstAccumulator();

            await foreach (var frame in _radio.StreamFileReplayAsync(path, CancellationToken.None, playbackSpeed: 0, samplesPerFrame: 0))
            {
                BurstAccumulationResult? burstResult = null;
                if (_radio.DsoSettings.AccumulateBurst)
                {
                    burstResult = accumulator.ProcessFrame(
                        frame,
                        _radio.RawBuffer,
                        _radio.FrameProcessor,
                        _radio.DsoSettings,
                        _radio.DsoSettings.UnknownCaptureWindowMs,
                        allowKnownProtocols: true);

                    if (burstResult != null && (burstResult.Packet.IsKnownSignature || burstResult.StitchedFrame.Analysis.DecodedPackets.Count > 0))
                    {
                        totalDecoded++;
                        firstDecodedFrame ??= burstResult.StitchedFrame;
                        result.DecodedFrames.Add(burstResult.StitchedFrame);

                        foreach (var pkt in burstResult.StitchedFrame.Analysis.DecodedPackets)
                        {
                            double absStartMs = Math.Round(burstResult.StitchedFrame.CaptureOffsetMs + pkt.BurstStartTimeMs, 1);
                            double pktDurMs = Math.Max(4.0, Math.Round(pkt.BurstEndTimeMs - pkt.BurstStartTimeMs, 1));
                            // Replace or upgrade any overlapping generic activity marker within 35 ms
                            overview.Markers.RemoveAll(m => !m.IsDecoded && Math.Abs(m.TimeMs - absStartMs) <= 35.0);
                            if (!overview.Markers.Any(m => m.IsDecoded && Math.Abs(m.TimeMs - absStartMs) <= 10.0 && m.ProtocolHex == pkt.Hex))
                            {
                                overview.Markers.Add(new CaptureTimelineMarker
                                {
                                    TimeMs = absStartMs,
                                    DurationMs = pktDurMs,
                                    Label = $"{pkt.ProtocolName} {pkt.Hex}",
                                    ProtocolHex = pkt.Hex,
                                    IsDecoded = true,
                                    PeakDb = Math.Round(burstResult.StitchedFrame.Slicer.PeakPowerDb, 1)
                                });
                            }
                        }
                    }
                }

                if (frame.Analysis.DecodedPackets.Count > 0)
                {
                    bool alreadyAccumulated = burstResult != null &&
                        burstResult.StitchedFrame.Analysis.DecodedPackets.Any(sp => frame.Analysis.DecodedPackets.Any(fp => fp.Hex == sp.Hex));
                    if (!alreadyAccumulated)
                    {
                        totalDecoded += frame.Analysis.DecodedPackets.Count;
                        firstDecodedFrame ??= frame;
                        result.DecodedFrames.Add(frame);

                        foreach (var pkt in frame.Analysis.DecodedPackets)
                        {
                            double absStartMs = Math.Round(frame.CaptureOffsetMs + pkt.BurstStartTimeMs, 1);
                            double pktDurMs = Math.Max(4.0, Math.Round(pkt.BurstEndTimeMs - pkt.BurstStartTimeMs, 1));
                            // Replace or upgrade any overlapping generic activity marker within 30 ms
                            overview.Markers.RemoveAll(m => !m.IsDecoded && Math.Abs(m.TimeMs - absStartMs) <= 35.0);
                            if (!overview.Markers.Any(m => m.IsDecoded && Math.Abs(m.TimeMs - absStartMs) <= 10.0 && m.ProtocolHex == pkt.Hex))
                            {
                                overview.Markers.Add(new CaptureTimelineMarker
                                {
                                    TimeMs = absStartMs,
                                    DurationMs = pktDurMs,
                                    Label = $"{pkt.ProtocolName} {pkt.Hex}",
                                    ProtocolHex = pkt.Hex,
                                    IsDecoded = true,
                                    PeakDb = Math.Round(frame.Slicer.PeakPowerDb, 1)
                                });
                            }
                        }
                    }
                }
                else if (frame.Slicer.Triggered)
                {
                    firstTriggeredFrame ??= frame;
                    double absStartMs = Math.Round(frame.CaptureOffsetMs + frame.Slicer.BurstStartMs, 1);
                    double pktDurMs = Math.Max(4.0, Math.Round(frame.Slicer.BurstEndMs - frame.Slicer.BurstStartMs, 1));
                    if (!overview.Markers.Any(m => Math.Abs(m.TimeMs - absStartMs) <= 30.0))
                    {
                        bool isFsk = frame.Slicer.ActiveDemodulation == DemodulationMode.FmFsk;
                        overview.Markers.Add(new CaptureTimelineMarker
                        {
                            TimeMs = absStartMs,
                            DurationMs = pktDurMs,
                            Label = isFsk && frame.Slicer.FskDeviationKHz > 0
                                ? $"FSK Burst (±{frame.Slicer.FskDeviationKHz:F0} kHz)"
                                : $"RF Activity ({frame.Slicer.PeakPowerDb:F0} dB)",
                            IsDecoded = false,
                            PeakDb = Math.Round(frame.Slicer.PeakPowerDb, 1)
                        });
                    }
                }
            }

            overview.Markers.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));

            var displayFrame = firstDecodedFrame ?? firstTriggeredFrame;
            if (displayFrame != null)
            {
                result.InitialOffsetMs = displayFrame.CaptureOffsetMs;
                // Re-load the exact slice at InitialOffsetMs so _radio.RawBuffer matches DisplayFrame for immediate DSP tweaking
                double sliceDur = Math.Max(200.0, displayFrame.CaptureDurationMs);
                var exactFrame = await Task.Run(() => _radio.ReadAndProcessFileSlice(path, result.InitialOffsetMs, sliceDur));
                result.DisplayFrame = exactFrame ?? displayFrame;
            }
            else
            {
                double firstMarkerMs = overview.Markers.FirstOrDefault()?.TimeMs ?? 0.0;
                result.InitialOffsetMs = Math.Max(0.0, firstMarkerMs - 10.0);
                var fallbackFrame = await Task.Run(() => _radio.ReadAndProcessFileSlice(path, result.InitialOffsetMs, 200.0));
                if (fallbackFrame == null)
                {
                    var (rawBytes, _) = await Task.Run(() => CaptureManager.LoadRawIqCapture(path, maxSamples: 500_000));
                    fallbackFrame = await Task.Run(() => _radio.LoadAndProcessRawBuffer(rawBytes, $"File: {Path.GetFileName(path)}"));
                }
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
                CaptureDecodedPacketRawWindow = _radio.DsoSettings.CaptureDecodedPacketRawWindow,
                DemodulationMode = _radio.DsoSettings.DemodulationMode,
                InvertFskPolarity = _radio.DsoSettings.InvertFskPolarity
            };

            var frame = await Task.Run(() => _radio.LoadAndProcessRawBuffer(rawBytes, $"File: {Path.GetFileName(path)}", fileSettings));
            result.DisplayFrame = frame;
            result.InitialOffsetMs = 0.0;
            if (frame.Analysis.DecodedPackets.Count > 0)
            {
                result.DecodedFrames.Add(frame);
                foreach (var pkt in frame.Analysis.DecodedPackets)
                {
                    overview.Markers.RemoveAll(m => !m.IsDecoded && Math.Abs(m.TimeMs - pkt.BurstStartTimeMs) <= 25.0);
                    overview.Markers.Add(new CaptureTimelineMarker
                    {
                        TimeMs = Math.Round(pkt.BurstStartTimeMs, 1),
                        DurationMs = Math.Max(2.0, Math.Round(pkt.BurstEndTimeMs - pkt.BurstStartTimeMs, 1)),
                        Label = $"{pkt.ProtocolName} {pkt.Hex}",
                        ProtocolHex = pkt.Hex,
                        IsDecoded = true,
                        PeakDb = Math.Round(frame.Slicer.PeakPowerDb, 1)
                    });
                }
                overview.Markers.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
            }

            int decodedCount = frame.Analysis.DecodedPackets.Count;
            result.StatusMessage = decodedCount > 0
                ? $"Loaded {Path.GetFileName(path)} ({rawBytes.Length / 2:N0} samples @ {fileSampleRate:F2} MSPS) — decoded {decodedCount} packet(s)."
                : $"Loaded raw I/Q capture {Path.GetFileName(path)} ({rawBytes.Length / 2:N0} samples @ {fileSampleRate:F2} MSPS).";
        }

        return result;
    }
}
