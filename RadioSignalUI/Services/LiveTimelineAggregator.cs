using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Models;

namespace RadioSignalUI.Services;

/// <summary>
/// Aggregates real-time DSO frames into timeline buckets and markers for Audacity-style overview scrubbing.
/// </summary>
public class LiveTimelineAggregator
{
    private readonly List<CaptureTimelineBucket> _liveRecordBuckets = new();
    private readonly List<CaptureTimelineMarker> _liveRecordMarkers = new();
    private double _liveRecordDurationMs = 0.0;

    public IReadOnlyList<CaptureTimelineBucket> Buckets => _liveRecordBuckets;
    public IReadOnlyList<CaptureTimelineMarker> Markers => _liveRecordMarkers;
    public double LiveRecordDurationMs => _liveRecordDurationMs;

    public void Reset()
    {
        _liveRecordBuckets.Clear();
        _liveRecordMarkers.Clear();
        _liveRecordDurationMs = 0.0;
    }

    public CaptureTimelineOverview InitializeRecordingOverview(
        string filePath,
        string fileName,
        double centerFreqMHz,
        double sampleRateMHz,
        double manualTriggerDb)
    {
        Reset();
        return new CaptureTimelineOverview
        {
            FilePath = filePath,
            FileName = fileName,
            CenterFrequencyMHz = centerFreqMHz,
            SampleRateMHz = sampleRateMHz,
            BaselineNoiseFloorDb = 15.0,
            MaxPeakDb = 55.0,
            SuggestedTriggerDb = manualTriggerDb
        };
    }

    public bool AppendLiveRecordingFrame(
        DsoFrameResult frame,
        CaptureTimelineOverview? overview,
        bool isRecording,
        long samplesRecorded,
        bool useManualTrigger,
        double manualTriggerDb,
        out double frameStartMs)
    {
        frameStartMs = _liveRecordDurationMs;
        if (overview == null || !isRecording)
            return false;

        try
        {
            double frameDurMs = Math.Max(1.0, frame.CaptureDurationMs);
            _liveRecordDurationMs += frameDurMs;

            float peakDb = (float)Math.Round(frame.Slicer.PeakPowerDb, 1);
            float noiseDb = (float)Math.Round(frame.Slicer.NoiseFloorDb, 1);
            bool isFsk = frame.Slicer.ActiveDemodulation == DemodulationMode.FmFsk
                || string.Equals(frame.Slicer.YUnit, "kHz", StringComparison.OrdinalIgnoreCase);

            // In FM/FSK mode, HighThresholdDb is frequency deviation in kHz, not RF power in dB.
            // For RF power activity triggering, compute an RF power threshold in dB.
            double rfTriggerDb = isFsk
                ? (useManualTrigger ? manualTriggerDb : Math.Round(noiseDb + Math.Max(7.0, (peakDb - noiseDb) * 0.4), 1))
                : (useManualTrigger ? manualTriggerDb : frame.Slicer.HighThresholdDb);

            var fullEnv = frame.Slicer.FullCaptureEnvelope;
            if (isFsk)
            {
                // In FM/FSK, fullEnv is a bipolar frequency chart (kHz), NOT power (dB).
                // Subdivide the frame into 32 fine buckets using the RF burst bounds so the activity
                // block stands out accurately on the timeline waveform track.
                int subBucketCount = 32;
                double subDurMs = frameDurMs / subBucketCount;
                double burstStartMs = frame.Slicer.BurstStartMs;
                double burstEndMs = frame.Slicer.BurstEndMs;
                bool hasBurst = frame.Slicer.Triggered && (burstEndMs > burstStartMs);

                for (int s = 0; s < subBucketCount; s++)
                {
                    double relMs = s * subDurMs;
                    double bucketTimeMs = Math.Round(frameStartMs + relMs, 2);
                    bool inBurst = hasBurst && (relMs >= burstStartMs - 0.5 && relMs <= burstEndMs + 0.5);

                    float estPeakDb = inBurst ? peakDb : MathF.Max(noiseDb, noiseDb + 1.0f);
                    float estNoiseDb = noiseDb;
                    float devKHz = inBurst ? (float)Math.Max(0.0, frame.Slicer.FskDeviationKHz) : 0f;
                    bool trig = inBurst || (estPeakDb >= rfTriggerDb) || ((estPeakDb - noiseDb) >= 6.5f);

                    _liveRecordBuckets.Add(new CaptureTimelineBucket(bucketTimeMs, estPeakDb, estNoiseDb, trig, devKHz));
                }
            }
            else if (fullEnv != null && fullEnv.Length >= 8)
            {
                // Subdivide the frame's 600-point envelope into 32 fine buckets (~2ms each)
                // so individual bursts, pulse trains, and noise valleys stand out crisply in real time!
                int subBucketCount = Math.Min(32, fullEnv.Length);
                double subDurMs = frameDurMs / subBucketCount;

                for (int s = 0; s < subBucketCount; s++)
                {
                    int startIdx = (s * fullEnv.Length) / subBucketCount;
                    int endIdx = Math.Max(startIdx + 1, ((s + 1) * fullEnv.Length) / subBucketCount);

                    float subMaxDb = -20f;
                    float subMinDb = 120f;
                    float subSumDb = 0f;
                    int count = 0;

                    for (int i = startIdx; i < endIdx && i < fullEnv.Length; i++)
                    {
                        float val = (float)fullEnv[i].y;
                        if (count == 0 || val > subMaxDb) subMaxDb = val;
                        if (count == 0 || val < subMinDb) subMinDb = val;
                        subSumDb += val;
                        count++;
                    }

                    float avgDb = count > 0 ? subSumDb / count : noiseDb;
                    float estPeakDb = count > 0 ? MathF.Round(Math.Clamp(subMaxDb, 0f, 95f), 1) : peakDb;
                    float rawNoise = count > 0 ? ((subMinDb * 0.45f) + (avgDb * 0.55f)) : noiseDb;
                    float estNoiseDb = MathF.Round(Math.Clamp(rawNoise, 0f, estPeakDb), 1);
                    double bucketTimeMs = Math.Round(frameStartMs + (s * subDurMs), 2);
                    bool trig = estPeakDb >= rfTriggerDb && (estPeakDb - noiseDb) >= 6.5f;

                    _liveRecordBuckets.Add(new CaptureTimelineBucket(bucketTimeMs, estPeakDb, estNoiseDb, trig));
                }
            }
            else
            {
                _liveRecordBuckets.Add(new CaptureTimelineBucket(
                    Math.Round(frameStartMs, 1),
                    peakDb,
                    noiseDb,
                    frame.Slicer.Triggered));
            }

            // Keep live bucket count bounded (<= 1200) via peak-preserving pairwise compaction for long recordings
            if (_liveRecordBuckets.Count > 1200)
            {
                int pairCount = _liveRecordBuckets.Count / 2;
                var compacted = new List<CaptureTimelineBucket>(pairCount + 1);
                for (int i = 0; i < pairCount; i++)
                {
                    var a = _liveRecordBuckets[2 * i];
                    var b = _liveRecordBuckets[2 * i + 1];
                    compacted.Add(new CaptureTimelineBucket(
                        a.TimeMs,
                        Math.Max(a.PeakDb, b.PeakDb),
                        MathF.Round((a.NoiseFloorDb + b.NoiseFloorDb) * 0.5f, 1),
                        a.Triggered || b.Triggered,
                        Math.Max(a.FreqDevKHz, b.FreqDevKHz)));
                }
                if ((_liveRecordBuckets.Count & 1) != 0)
                {
                    compacted.Add(_liveRecordBuckets[^1]);
                }
                _liveRecordBuckets.Clear();
                _liveRecordBuckets.AddRange(compacted);
            }

            if (frame.Analysis?.DecodedPackets != null && frame.Analysis.DecodedPackets.Count > 0)
            {
                foreach (var pkt in frame.Analysis.DecodedPackets)
                {
                    double absMs = Math.Round(frameStartMs + pkt.BurstStartTimeMs, 1);
                    _liveRecordMarkers.Add(new CaptureTimelineMarker
                    {
                        TimeMs = absMs,
                        DurationMs = Math.Max(4.0, Math.Round(pkt.BurstEndTimeMs - pkt.BurstStartTimeMs, 1)),
                        Label = $"{pkt.ProtocolName} {pkt.Hex}",
                        ProtocolHex = pkt.Hex,
                        IsDecoded = true,
                        PeakDb = peakDb
                    });
                }
            }
            else if (frame.Slicer.Triggered)
            {
                double absMs = Math.Round(frameStartMs + frame.Slicer.BurstStartMs, 1);
                if (_liveRecordMarkers.Count == 0 || (absMs - _liveRecordMarkers[^1].TimeMs) > 40.0)
                {
                    string markerLabel = isFsk
                        ? $"FSK Burst ({peakDb:F0} dB, ±{frame.Slicer.FskDeviationKHz:F0} kHz)"
                        : $"RF Burst ({peakDb:F0} dB)";

                    _liveRecordMarkers.Add(new CaptureTimelineMarker
                    {
                        TimeMs = absMs,
                        DurationMs = Math.Max(5.0, Math.Round(frame.Slicer.BurstEndMs - frame.Slicer.BurstStartMs, 1)),
                        Label = markerLabel,
                        IsDecoded = false,
                        PeakDb = peakDb
                    });
                }
            }

            overview.TotalSamples = samplesRecorded;
            overview.TotalDurationMs = Math.Round(_liveRecordDurationMs, 1);
            overview.BaselineNoiseFloorDb = noiseDb;
            overview.SuggestedTriggerDb = Math.Round(rfTriggerDb, 1);
            if (peakDb > overview.MaxPeakDb)
            {
                overview.MaxPeakDb = peakDb;
            }
            overview.Buckets = _liveRecordBuckets.ToArray();
            overview.Markers = new List<CaptureTimelineMarker>(_liveRecordMarkers);

            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Timeline] Error in AppendLiveRecordingFrame: {ex.Message}");
            return false;
        }
    }

    public void PreserveLiveMarkersInBuiltOverview(CaptureTimelineOverview builtOverview)
    {
        foreach (var decMarker in _liveRecordMarkers.Where(m => m.IsDecoded))
        {
            builtOverview.Markers.RemoveAll(m => !m.IsDecoded && Math.Abs(m.TimeMs - decMarker.TimeMs) <= 35.0);
            if (!builtOverview.Markers.Any(m => m.IsDecoded && Math.Abs(m.TimeMs - decMarker.TimeMs) <= 10.0))
            {
                builtOverview.Markers.Add(decMarker);
            }
        }
        builtOverview.Markers.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
    }

    public static bool MergeDecodedPacketMarkers(CaptureTimelineOverview? overview, DsoFrameResult frame)
    {
        if (overview == null || frame.Analysis?.DecodedPackets == null || frame.Analysis.DecodedPackets.Count == 0)
            return false;

        bool added = false;
        foreach (var pkt in frame.Analysis.DecodedPackets)
        {
            double absMs = Math.Round(frame.CaptureOffsetMs + pkt.BurstStartTimeMs, 1);
            overview.Markers.RemoveAll(m => !m.IsDecoded && Math.Abs(m.TimeMs - absMs) <= 35.0);
            if (!overview.Markers.Any(m => m.IsDecoded && Math.Abs(m.TimeMs - absMs) <= 10.0 && m.ProtocolHex == pkt.Hex))
            {
                overview.Markers.Add(new CaptureTimelineMarker
                {
                    TimeMs = absMs,
                    DurationMs = Math.Max(4.0, Math.Round(pkt.BurstEndTimeMs - pkt.BurstStartTimeMs, 1)),
                    Label = $"{pkt.ProtocolName} {pkt.Hex}",
                    ProtocolHex = pkt.Hex,
                    IsDecoded = true,
                    PeakDb = Math.Round(frame.Slicer.PeakPowerDb, 1)
                });
                added = true;
            }
        }
        if (added)
        {
            overview.Markers.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        }
        return added;
    }
}
