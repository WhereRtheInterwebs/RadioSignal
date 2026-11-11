using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignal.Protocols;

namespace RadioSignal.Capture
{
    /// <summary>
    /// Accumulates contiguous raw I/Q frames upon trigger detection to capture long burst windows
    /// (e.g. 200 ms to 3000 ms) without requiring continuous long recordings or slowing down the live preview rate.
    /// </summary>
    public sealed class UnknownBurstAccumulator
    {
        private readonly List<byte[]> _accumulatedChunks = new();
        private double _accumulatedMs = 0.0;
        private double _targetWindowMs = 200.0;
        private byte[]? _preTriggerChunk;
        private bool _waitingForBurstSilence = false;
        private double _burstStartOffsetMs = 0.0;
        // The settings the collected chunks were received with (following a hopper, each hop has its own)
        private DsoSettings? _accumulatedSettings;

        public bool IsAccumulating { get; private set; }

        public void Reset()
        {
            IsAccumulating = false;
            _waitingForBurstSilence = false;
            _accumulatedChunks.Clear();
            _accumulatedMs = 0.0;
            _preTriggerChunk = null;
            _burstStartOffsetMs = 0.0;
            _accumulatedSettings = null;
        }

        /// <summary>
        /// Updates the pre-trigger buffer lead-in during normal idle streaming.
        /// </summary>
        public void UpdatePreTriggerBuffer(byte[] rawIqBytes)
        {
            if (!IsAccumulating && rawIqBytes is { Length: > 0 })
            {
                _preTriggerChunk = (byte[])rawIqBytes.Clone();
            }
        }

        /// <summary>
        /// Evaluates an incoming frame. If an RF burst triggers the slicer, starts or continues accumulation.
        /// When the target duration has been collected, produces the stitched DecodedPacket and DsoFrameResult.
        /// </summary>
        /// <param name="frame">Current live DsoFrameResult</param>
        /// <param name="rawIqBytes">Raw I/Q bytes for the current frame</param>
        /// <param name="frameProcessor">Processor to analyze the final stitched burst</param>
        /// <param name="settings">DSO settings</param>
        /// <param name="targetWindowMs">Target capture window in milliseconds (50 to 3000 ms)</param>
        /// <param name="allowKnownProtocols">If true, accumulates both known and unknown bursts for the full window duration</param>
        /// <returns>Result containing the stitched frame and DecodedPacket if window complete; otherwise null.</returns>
        public BurstAccumulationResult? ProcessFrame(
            DsoFrameResult frame,
            byte[] rawIqBytes,
            DsoFrameProcessor frameProcessor,
            DsoSettings settings,
            double targetWindowMs,
            bool allowKnownProtocols = false)
        {
            _targetWindowMs = Math.Clamp(targetWindowMs, 50.0, 3000.0);

            // Samples were lost before this frame (radio overrun / dropped frame): it does not follow on from what
            // was collected. Stitching across the gap would splice two moments together, so finish with the
            // contiguous part, and never use the stale pre-trigger chunk as a lead-in.
            if (frame.SamplesDroppedBefore)
            {
                _preTriggerChunk = null;
                if (IsAccumulating)
                {
                    return _accumulatedChunks.Count > 0
                        ? FinishAccumulation(frameProcessor, _accumulatedSettings ?? settings)
                        : AbandonAccumulation();
                }
            }
            else if (frame.TuningChangedBefore)
            {
                // Following a hopper, the channel moved on: the burst collected so far (the previous hop) is complete,
                // and this frame may start the next one, which no silence separates from it
                _preTriggerChunk = null;
                BurstAccumulationResult? done = null;
                if (IsAccumulating)
                {
                    if (_accumulatedChunks.Count > 0)
                        done = FinishAccumulation(frameProcessor, _accumulatedSettings ?? settings);
                    else
                        AbandonAccumulation();
                }
                _waitingForBurstSilence = false;
                var started = ProcessContiguousFrame(frame, rawIqBytes, frameProcessor, settings, allowKnownProtocols);
                return done ?? started;
            }

            return ProcessContiguousFrame(frame, rawIqBytes, frameProcessor, settings, allowKnownProtocols);
        }

        private BurstAccumulationResult? ProcessContiguousFrame(
            DsoFrameResult frame,
            byte[] rawIqBytes,
            DsoFrameProcessor frameProcessor,
            DsoSettings settings,
            bool allowKnownProtocols)
        {
            if (!IsAccumulating)
            {
                if (!frame.Slicer.Triggered)
                {
                    _waitingForBurstSilence = false;
                    UpdatePreTriggerBuffer(rawIqBytes);
                    return null;
                }

                // If not accumulating known protocols, mark the burst as active when a known protocol decodes
                // so trailing tail pulses of the same burst in the next frame do not falsely trigger as "Unknown".
                if (!allowKnownProtocols && frame.Analysis?.DecodedPackets != null && frame.Analysis.DecodedPackets.Count > 0)
                {
                    _waitingForBurstSilence = true;
                    return null;
                }

                if (_waitingForBurstSilence)
                {
                    return null;
                }

                // Trigger condition: slicer triggered, pulses >= 4, and (if not allowing known) not recognized by decoder
                bool isQualifiedTrigger = frame.Slicer.Triggered &&
                                          frame.Slicer.Pulses.Length >= 4 &&
                                          (allowKnownProtocols || frame.Analysis?.DecodedPackets == null || frame.Analysis.DecodedPackets.Count == 0);

                if (!isQualifiedTrigger)
                {
                    UpdatePreTriggerBuffer(rawIqBytes);
                    return null;
                }

                // Start accumulation!
                IsAccumulating = true;
                _accumulatedSettings = settings;
                _accumulatedChunks.Clear();
                _accumulatedMs = 0.0;
                _burstStartOffsetMs = frame.CaptureOffsetMs;

                // If the burst started near the beginning of this frame (< 15 ms), prepend a 15 ms lead-in
                // from the previous frame (_preTriggerChunk) so any 1-3 initial pulses that landed at the end
                // of the preceding frame (before reaching the 4-pulse trigger threshold) are never clipped.
                double firstPulseMs = frame.Slicer.Pulses[0].StartTimeMs;
                int leadInBytes = (int)Math.Round(settings.SampleRateMHz * 15_000.0) * 2;
                if (firstPulseMs < 15.0 &&
                    _preTriggerChunk != null &&
                    leadInBytes > 0 &&
                    _preTriggerChunk.Length >= leadInBytes &&
                    rawIqBytes.Length >= leadInBytes)
                {
                    byte[] leadInChunk = new byte[leadInBytes];
                    Buffer.BlockCopy(_preTriggerChunk, _preTriggerChunk.Length - leadInBytes, leadInChunk, 0, leadInBytes);
                    _accumulatedChunks.Add(leadInChunk);
                    _burstStartOffsetMs = Math.Max(0.0, frame.CaptureOffsetMs - 15.0);
                }

                // Add current frame
                _accumulatedChunks.Add((byte[])rawIqBytes.Clone());
                _accumulatedMs += frame.CaptureDurationMs;

                // If target window already covered by the current frame, finish immediately
                if (_accumulatedMs >= _targetWindowMs)
                {
                    return FinishAccumulation(frameProcessor, _accumulatedSettings ?? settings);
                }

                return null;
            }
            else
            {
                // Continue accumulating contiguous frames
                _accumulatedChunks.Add((byte[])rawIqBytes.Clone());
                _accumulatedMs += frame.CaptureDurationMs;

                // Also guard against runaway accumulation (> targetWindowMs + 500 ms)
                if (_accumulatedMs >= _targetWindowMs || _accumulatedChunks.Count >= 60)
                {
                    return FinishAccumulation(frameProcessor, _accumulatedSettings ?? settings);
                }

                return null;
            }
        }

        private BurstAccumulationResult? AbandonAccumulation()
        {
            Reset();
            return null;
        }

        private BurstAccumulationResult FinishAccumulation(DsoFrameProcessor frameProcessor, DsoSettings settings)
        {
            IsAccumulating = false;
            _accumulatedSettings = null;
            _waitingForBurstSilence = true;

            // Stitch all chunks into one contiguous buffer
            long totalBytes = _accumulatedChunks.Sum(c => (long)c.Length);
            byte[] stitchedBytes = new byte[totalBytes];
            int offset = 0;
            foreach (var chunk in _accumulatedChunks)
            {
                Buffer.BlockCopy(chunk, 0, stitchedBytes, offset, chunk.Length);
                offset += chunk.Length;
            }

            _accumulatedChunks.Clear();
            _preTriggerChunk = null;

            // Reprocess the entire stitched burst window through the DSP pipeline.
            // Use auto-adaptive Schmitt trigger (UseManualTrigger = false) on the already-qualified burst
            // so the slicer places its thresholds at optimal 38% SNR rather than near the carrier peak where
            // AM ripple can notch ~800us marks into split sub-pulses.
            var reprocessSettings = settings.Clone();
            reprocessSettings.UseManualTrigger = false;
            reprocessSettings.CaptureDecodedPacketRawWindow = false;

            var stitchedFrame = frameProcessor.ProcessFrame(
                stitchedBytes,
                reprocessSettings,
                sourceLabel: $"Burst Capture ({_accumulatedMs:F0} ms)",
                captureDecimatedIq: false,
                captureOffsetMs: _burstStartOffsetMs);
            stitchedFrame.RawIqBytes = stitchedBytes;

            DecodedPacket packet;
            if (stitchedFrame.Analysis?.DecodedPackets != null && stitchedFrame.Analysis.DecodedPackets.Count > 0)
            {
                // The stitched long window allowed the protocol decoder to successfully decode the complete packet!
                packet = stitchedFrame.Analysis.DecodedPackets[0];
                if (settings.CaptureDecodedPacketRawWindow)
                {
                    packet.RawIqWindowBytes = stitchedBytes;
                    packet.CaptureTuning = CaptureDsoSettings.FromSettings(settings);
                }
                packet.CaptureCenterFrequencyMHz = settings.CenterFrequencyMHz;
                packet.CaptureSampleRateMHz = settings.SampleRateMHz;
                packet.CaptureSnrDb = stitchedFrame.Slicer.SnrDb;
            }
            else
            {
                packet = CreateUnknownDecodedPacket(stitchedFrame, stitchedBytes, settings);
            }

            return new BurstAccumulationResult(stitchedFrame, packet, stitchedBytes);
        }

        public static DecodedPacket CreateUnknownDecodedPacket(
            DsoFrameResult stitchedFrame,
            byte[] stitchedRawBytes,
            DsoSettings settings)
        {
            var pulses = stitchedFrame.Slicer.Pulses;
            int highCount = pulses.Count(p => p.IsHigh);

            // Build alternating timings [OFF_us, ON_us, OFF_us...] compatible with RadioPipeline.TransmitCode and InjectSyntheticBurst
            var timings = new List<int>(pulses.Length + 1);
            if (pulses.Length > 0 && pulses[0].IsHigh)
            {
                timings.Add(12000); // Leading 12ms silence before first HIGH pulse
            }
            for (int i = 0; i < pulses.Length; i++)
            {
                int durUs = (int)Math.Round(pulses[i].DurationUs);
                if (!pulses[i].IsHigh && durUs > 25000)
                {
                    durUs = 12000;
                }
                timings.Add(Math.Max(1, durUs));
            }
            var replayTimings = timings.ToArray();

            // Generate binary fingerprint from pulses
            string binaryStr = BuildBinaryFingerprint(pulses, stitchedFrame.Analysis);
            string hexStr = BuildHexFromBinary(binaryStr);
            if (string.IsNullOrEmpty(hexStr))
            {
                hexStr = $"[{highCount}P]";
            }

            string demodTag = stitchedFrame.Slicer.ActiveDemodulation == DemodulationMode.FmFsk ? "FSK" : "OOK";
            string guess = stitchedFrame.Analysis?.EncodingGuess ?? "";
            string protoName = (!string.IsNullOrEmpty(guess) && guess != "Noise / No Valid Frame" && guess != "None")
                ? $"Unknown ({guess})"
                : $"Unknown ({demodTag})";

            double burstStartMs = pulses.Length > 0 ? pulses[0].StartTimeMs : stitchedFrame.Slicer.BurstStartMs;
            double burstEndMs = pulses.Length > 0 ? pulses[^1].EndTimeMs : stitchedFrame.Slicer.BurstEndMs;

            return new DecodedPacket
            {
                Timestamp = DateTime.Now,
                ProtocolName = protoName,
                IsKnownSignature = false,
                Binary = binaryStr,
                Hex = hexStr,
                BitCount = highCount,
                Confidence = 0.5,
                MeasuredTeShortUs = Math.Round(stitchedFrame.Analysis?.ShortPulseMeanUs ?? 0, 1),
                MeasuredTeLongUs = Math.Round(stitchedFrame.Analysis?.LongPulseMeanUs ?? 0, 1),
                MeasuredSyncUs = Math.Round(stitchedFrame.Analysis?.SyncGapMeanUs ?? 0, 1),
                ReplayTimingsUs = replayTimings,
                RawIqWindowBytes = settings.CaptureDecodedPacketRawWindow ? stitchedRawBytes : Array.Empty<byte>(),
                CaptureCenterFrequencyMHz = settings.CenterFrequencyMHz,
                CaptureSampleRateMHz = settings.SampleRateMHz,
                CaptureSnrDb = stitchedFrame.Slicer.SnrDb,
                CaptureTuning = settings.CaptureDecodedPacketRawWindow ? CaptureDsoSettings.FromSettings(settings) : null,
                IsFrequencyModulated = stitchedFrame.Slicer.ActiveDemodulation == DemodulationMode.FmFsk,
                MeasuredFskDeviationKHz = stitchedFrame.Slicer.FskDeviationKHz,
                BurstStartTimeMs = Math.Round(burstStartMs, 2),
                BurstEndTimeMs = Math.Round(burstEndMs, 2)
            };
        }

        public static string BuildBinaryFingerprint(ReadOnlySpan<PulseSymbol> pulses, BurstAnalysisSummary? analysis)
        {
            if (pulses.IsEmpty) return string.Empty;

            double tShort = analysis?.ShortPulseMeanUs ?? 0;
            double tLong = analysis?.LongPulseMeanUs ?? 0;

            // 1. PWM check: High pulses vary (short vs long mark duration)
            if (tShort > 0 && tLong > tShort * 1.3)
            {
                double threshold = (tShort + tLong) / 2.0;
                var sb = new StringBuilder();
                foreach (var p in pulses)
                {
                    if (!p.IsHigh) continue;
                    sb.Append(p.DurationUs >= threshold ? '1' : '0');
                    if (sb.Length >= 256) break;
                }
                if (sb.Length >= 8)
                    return sb.ToString();
            }

            // 2. PPM check: High pulses are uniform, but LOW space gaps vary (Pulse Position Modulation)
            var lowDurations = new List<double>();
            foreach (var p in pulses)
            {
                if (!p.IsHigh && p.DurationUs < 10000.0)
                    lowDurations.Add(p.DurationUs);
            }

            if (lowDurations.Count >= 8)
            {
                double minLow = lowDurations.Min();
                double maxLow = lowDurations.Max();
                if (maxLow > minLow * 1.5)
                {
                    double medianLow = lowDurations.OrderBy(d => d).ElementAt(lowDurations.Count / 2);
                    var sbPpm = new StringBuilder();
                    foreach (var p in pulses)
                    {
                        if (p.IsHigh) continue;
                        if (p.DurationUs >= 10000.0) continue;
                        sbPpm.Append(p.DurationUs >= medianLow ? '1' : '0');
                        if (sbPpm.Length >= 256) break;
                    }
                    if (sbPpm.Length >= 8)
                        return sbPpm.ToString();
                }
            }

            // 3. Fallback: alternate run-length quantization (0 for shorter, 1 for longer)
            var highDurations = new List<double>();
            foreach (var p in pulses)
            {
                if (p.IsHigh) highDurations.Add(p.DurationUs);
            }

            if (highDurations.Count == 0) return string.Empty;

            double median = highDurations.OrderBy(d => d).ElementAt(highDurations.Count / 2);
            var sbFallback = new StringBuilder();
            foreach (var dur in highDurations)
            {
                sbFallback.Append(dur >= median ? '1' : '0');
                if (sbFallback.Length >= 256) break;
            }
            return sbFallback.ToString();
        }

        public static string BuildHexFromBinary(string binary)
        {
            if (string.IsNullOrWhiteSpace(binary) || binary.Length < 4)
                return string.Empty;

            int pad = (4 - (binary.Length % 4)) % 4;
            string padded = binary.PadLeft(binary.Length + pad, '0');

            var sb = new StringBuilder();
            for (int i = 0; i < padded.Length; i += 4)
            {
                string nibble = padded.Substring(i, 4);
                sb.Append(Convert.ToByte(nibble, 2).ToString("X1"));
            }
            return sb.ToString();
        }
    }

    public sealed record BurstAccumulationResult(
        DsoFrameResult StitchedFrame,
        DecodedPacket Packet,
        byte[] RawBytes);
}
