using System;
using System.Linq;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests
{
    public class UnknownBurstCaptureTests
    {
        private DsoFrameResult CreateTestFrame(bool triggered, int pulseCount, bool hasDecodedPacket, double durationMs = 62.5)
        {
            var pulses = new PulseSymbol[pulseCount];
            for (int i = 0; i < pulseCount; i++)
            {
                pulses[i] = new PulseSymbol(
                    IsHigh: i % 2 == 0,
                    DurationUs: 400.0,
                    StartTimeMs: i * 0.8,
                    EndTimeMs: (i + 1) * 0.8,
                    SampleCount: 3200);
            }

            var analysis = new BurstAnalysisSummary
            {
                TotalPulses = pulseCount,
                ShortPulseMeanUs = 350.0,
                LongPulseMeanUs = 700.0,
                EncodingGuess = "PWM ~1:2",
                DecodedPackets = hasDecodedPacket
                    ? new System.Collections.Generic.List<DecodedPacket>
                    {
                        new DecodedPacket { ProtocolName = "CAME", Hex = "0xBB8" }
                    }
                    : new System.Collections.Generic.List<DecodedPacket>()
            };

            var slicer = new SlicerResult
            {
                Triggered = triggered,
                ActiveDemodulation = DemodulationMode.AmOok,
                PeakPowerDb = 45.0,
                NoiseFloorDb = 15.0,
                Pulses = pulses,
                BurstStartMs = 5.0,
                BurstEndMs = 5.0 + (pulseCount * 0.8)
            };

            return new DsoFrameResult
            {
                CaptureDurationMs = durationMs,
                Slicer = slicer,
                Analysis = analysis
            };
        }

        [Fact]
        public void Accumulator_ProcessesFrame_WhenAutoTriggerEnabled()
        {
            var accumulator = new UnknownBurstAccumulator();
            var processor = new DsoFrameProcessor();
            var settings = new DsoSettings { UseManualTrigger = false };
            var frame = CreateTestFrame(triggered: true, pulseCount: 10, hasDecodedPacket: false, durationMs: 250.0);
            var rawBytes = new byte[1000];

            var result = accumulator.ProcessFrame(frame, rawBytes, processor, settings, targetWindowMs: 200.0);

            Assert.NotNull(result);
            Assert.False(accumulator.IsAccumulating);
        }

        [Fact]
        public void Accumulator_IgnoresFrame_WhenAlreadyDecodedByKnownProtocol()
        {
            var accumulator = new UnknownBurstAccumulator();
            var processor = new DsoFrameProcessor();
            var settings = new DsoSettings { UseManualTrigger = true };
            var frame = CreateTestFrame(triggered: true, pulseCount: 10, hasDecodedPacket: true);
            var rawBytes = new byte[1000];

            var result = accumulator.ProcessFrame(frame, rawBytes, processor, settings, targetWindowMs: 200.0, allowKnownProtocols: false);

            Assert.Null(result);
            Assert.False(accumulator.IsAccumulating);
        }

        [Fact]
        public void Accumulator_AccumulatesFrame_WhenKnownProtocolAllowed()
        {
            var accumulator = new UnknownBurstAccumulator();
            var processor = new DsoFrameProcessor();
            var settings = new DsoSettings { UseManualTrigger = true };
            var frame = CreateTestFrame(triggered: true, pulseCount: 10, hasDecodedPacket: true, durationMs: 250.0);
            var rawBytes = new byte[1000];

            var result = accumulator.ProcessFrame(frame, rawBytes, processor, settings, targetWindowMs: 200.0, allowKnownProtocols: true);

            Assert.NotNull(result);
            Assert.False(accumulator.IsAccumulating);
        }

        [Fact]
        public void Accumulator_FinishesImmediately_WhenSingleFrameMeetsTargetWindow()
        {
            var accumulator = new UnknownBurstAccumulator();
            var processor = new DsoFrameProcessor();
            var settings = new DsoSettings { UseManualTrigger = true, CenterFrequencyMHz = 433.92, SampleRateMHz = 2.0 };
            var frame = CreateTestFrame(triggered: true, pulseCount: 12, hasDecodedPacket: false, durationMs: 100.0);
            var rawBytes = new byte[4000];

            // Request 80 ms, frame provides 100 ms
            var result = accumulator.ProcessFrame(frame, rawBytes, processor, settings, targetWindowMs: 80.0);

            Assert.NotNull(result);
            Assert.False(accumulator.IsAccumulating);
            Assert.NotNull(result.Packet);
            Assert.StartsWith("Unknown", result.Packet.ProtocolName);
            Assert.Equal(433.92, result.Packet.CaptureCenterFrequencyMHz);
            Assert.Equal(2.0, result.Packet.CaptureSampleRateMHz);
            Assert.False(result.Packet.IsKnownSignature);
            Assert.Equal(rawBytes.Length, result.RawBytes.Length);
        }

        [Fact]
        public void Accumulator_CollectsMultipleFrames_UntilTargetWindowSatisfied()
        {
            var accumulator = new UnknownBurstAccumulator();
            var processor = new DsoFrameProcessor();
            var settings = new DsoSettings { UseManualTrigger = true, CenterFrequencyMHz = 315.0, SampleRateMHz = 8.0 };
            var frame = CreateTestFrame(triggered: true, pulseCount: 10, hasDecodedPacket: false, durationMs: 50.0);
            var rawBytes = new byte[2000];

            // Target window = 150 ms (requires 3 frames of 50 ms)
            var res1 = accumulator.ProcessFrame(frame, rawBytes, processor, settings, targetWindowMs: 150.0);
            Assert.Null(res1);
            Assert.True(accumulator.IsAccumulating);

            var res2 = accumulator.ProcessFrame(frame, rawBytes, processor, settings, targetWindowMs: 150.0);
            Assert.Null(res2);
            Assert.True(accumulator.IsAccumulating);

            var res3 = accumulator.ProcessFrame(frame, rawBytes, processor, settings, targetWindowMs: 150.0);
            Assert.NotNull(res3);
            Assert.False(accumulator.IsAccumulating);

            // Stitched raw bytes should be 3 x 2000 = 6000 bytes
            Assert.Equal(6000, res3.RawBytes.Length);
            Assert.NotNull(res3.Packet);
            Assert.NotNull(res3.Packet.RawIqWindowBytes);
            Assert.Equal(6000, res3.Packet.RawIqWindowBytes.Length);
        }

        [Fact]
        public void Accumulator_WaitsForSilence_BeforeRearmingAfterCapture()
        {
            var accumulator = new UnknownBurstAccumulator();
            var processor = new DsoFrameProcessor();
            var settings = new DsoSettings { UseManualTrigger = true, CenterFrequencyMHz = 433.92, SampleRateMHz = 2.0 };
            var triggeredFrame = CreateTestFrame(triggered: true, pulseCount: 12, hasDecodedPacket: false, durationMs: 100.0);
            var silentFrame = CreateTestFrame(triggered: false, pulseCount: 0, hasDecodedPacket: false, durationMs: 100.0);
            var rawBytes = new byte[4000];

            // First frame completes 80ms target window immediately
            var res1 = accumulator.ProcessFrame(triggeredFrame, rawBytes, processor, settings, targetWindowMs: 80.0);
            Assert.NotNull(res1);

            // Second immediately adjacent triggered frame (tail of same burst) must NOT re-trigger
            var res2 = accumulator.ProcessFrame(triggeredFrame, rawBytes, processor, settings, targetWindowMs: 80.0);
            Assert.Null(res2);
            Assert.False(accumulator.IsAccumulating);

            // Silent frame re-arms the accumulator
            var res3 = accumulator.ProcessFrame(silentFrame, rawBytes, processor, settings, targetWindowMs: 80.0);
            Assert.Null(res3);

            // Next triggered burst now triggers cleanly
            var res4 = accumulator.ProcessFrame(triggeredFrame, rawBytes, processor, settings, targetWindowMs: 80.0);
            Assert.NotNull(res4);
        }

        [Fact]
        public void BinaryAndHexFingerprints_FormatCorrectly()
        {
            var pulses = new[]
            {
                new PulseSymbol(IsHigh: true, DurationUs: 200.0, StartTimeMs: 0, EndTimeMs: 0.2, SampleCount: 100),
                new PulseSymbol(IsHigh: false, DurationUs: 200.0, StartTimeMs: 0.2, EndTimeMs: 0.4, SampleCount: 100),
                new PulseSymbol(IsHigh: true, DurationUs: 600.0, StartTimeMs: 0.4, EndTimeMs: 1.0, SampleCount: 300),
                new PulseSymbol(IsHigh: false, DurationUs: 200.0, StartTimeMs: 1.0, EndTimeMs: 1.2, SampleCount: 100),
                new PulseSymbol(IsHigh: true, DurationUs: 600.0, StartTimeMs: 1.2, EndTimeMs: 1.8, SampleCount: 300),
                new PulseSymbol(IsHigh: false, DurationUs: 200.0, StartTimeMs: 1.8, EndTimeMs: 2.0, SampleCount: 100),
                new PulseSymbol(IsHigh: true, DurationUs: 200.0, StartTimeMs: 2.0, EndTimeMs: 2.2, SampleCount: 100),
            };

            var analysis = new BurstAnalysisSummary
            {
                ShortPulseMeanUs = 200.0,
                LongPulseMeanUs = 600.0
            };

            string binary = UnknownBurstAccumulator.BuildBinaryFingerprint(pulses, analysis);
            // High pulses: 200us (0), 600us (1), 600us (1), 200us (0) -> "0110"
            Assert.Equal("0110", binary);

            string hex = UnknownBurstAccumulator.BuildHexFromBinary(binary);
            Assert.Equal("6", hex);
        }

        [Fact]
        public void BinaryFingerprint_ExtractsPpmLowGaps_WhenHighPulsesAreUniform()
        {
            // PPM: high mark pulses are all 500 us, low gaps are 2000 us (0) and 4000 us (1)
            var pulses = new List<PulseSymbol>();
            int[] gapDurations = { 2000, 4000, 4000, 2000, 2000, 4000, 2000, 4000 };
            double timeMs = 0;
            for (int i = 0; i < gapDurations.Length; i++)
            {
                pulses.Add(new PulseSymbol(IsHigh: true, DurationUs: 500.0, StartTimeMs: timeMs, EndTimeMs: timeMs + 0.5, SampleCount: 100));
                timeMs += 0.5;
                pulses.Add(new PulseSymbol(IsHigh: false, DurationUs: gapDurations[i], StartTimeMs: timeMs, EndTimeMs: timeMs + (gapDurations[i] / 1000.0), SampleCount: 200));
                timeMs += gapDurations[i] / 1000.0;
            }

            var analysis = new BurstAnalysisSummary
            {
                ShortPulseMeanUs = 500.0,
                LongPulseMeanUs = 500.0
            };

            string binary = UnknownBurstAccumulator.BuildBinaryFingerprint(pulses.ToArray(), analysis);
            Assert.Equal("01100101", binary);

            string hex = UnknownBurstAccumulator.BuildHexFromBinary(binary);
            Assert.Equal("65", hex);
        }

        [Fact]
        public void ReplayTimings_AreAllPositiveAlternatingDurations()
        {
            var pulses = new[]
            {
                new PulseSymbol(IsHigh: true, DurationUs: 250.0, StartTimeMs: 0, EndTimeMs: 0.25, SampleCount: 100),
                new PulseSymbol(IsHigh: false, DurationUs: 500.0, StartTimeMs: 0.25, EndTimeMs: 0.75, SampleCount: 200),
                new PulseSymbol(IsHigh: true, DurationUs: 750.0, StartTimeMs: 0.75, EndTimeMs: 1.5, SampleCount: 300),
            };

            var frame = new DsoFrameResult
            {
                CaptureDurationMs = 50.0,
                Slicer = new SlicerResult
                {
                    Triggered = true,
                    ActiveDemodulation = DemodulationMode.AmOok,
                    Pulses = pulses,
                    BurstStartMs = 0,
                    BurstEndMs = 1.5
                },
                Analysis = new BurstAnalysisSummary { TotalPulses = 3 }
            };

            var pkt = UnknownBurstAccumulator.CreateUnknownDecodedPacket(frame, new byte[1000], new DsoSettings());

            Assert.All(pkt.ReplayTimingsUs, t => Assert.True(t > 0, "All replay timings must be positive durations"));
            Assert.Equal(12000, pkt.ReplayTimingsUs[0]);
            Assert.Equal(250, pkt.ReplayTimingsUs[1]);
            Assert.Equal(500, pkt.ReplayTimingsUs[2]);
            Assert.Equal(750, pkt.ReplayTimingsUs[3]);
        }

        [Fact]
        public void Accumulator_TracksCaptureOffsetMs_InStitchedFrame()
        {
            var accumulator = new UnknownBurstAccumulator();
            var processor = new DsoFrameProcessor();
            var settings = new DsoSettings { UseManualTrigger = false, SampleRateMHz = 2.0 };

            var frame1 = new DsoFrameResult
            {
                CaptureOffsetMs = 1200.0,
                CaptureDurationMs = 100.0,
                Slicer = new SlicerResult
                {
                    Triggered = true,
                    ActiveDemodulation = DemodulationMode.AmOok,
                    PeakPowerDb = 40.0,
                    NoiseFloorDb = 10.0,
                    Pulses = new[]
                    {
                        new PulseSymbol(IsHigh: true, DurationUs: 400.0, StartTimeMs: 20.0, EndTimeMs: 20.4, SampleCount: 800),
                        new PulseSymbol(IsHigh: false, DurationUs: 400.0, StartTimeMs: 20.4, EndTimeMs: 20.8, SampleCount: 800),
                        new PulseSymbol(IsHigh: true, DurationUs: 400.0, StartTimeMs: 20.8, EndTimeMs: 21.2, SampleCount: 800),
                        new PulseSymbol(IsHigh: false, DurationUs: 400.0, StartTimeMs: 21.2, EndTimeMs: 21.6, SampleCount: 800),
                    }
                },
                Analysis = new BurstAnalysisSummary { TotalPulses = 4 }
            };

            var frame2 = new DsoFrameResult
            {
                CaptureOffsetMs = 1300.0,
                CaptureDurationMs = 150.0,
                Slicer = new SlicerResult
                {
                    Triggered = true,
                    ActiveDemodulation = DemodulationMode.AmOok,
                    PeakPowerDb = 40.0,
                    NoiseFloorDb = 10.0,
                    Pulses = new[]
                    {
                        new PulseSymbol(IsHigh: true, DurationUs: 400.0, StartTimeMs: 5.0, EndTimeMs: 5.4, SampleCount: 800),
                    }
                },
                Analysis = new BurstAnalysisSummary { TotalPulses = 1 }
            };

            byte[] rawBytes = new byte[4000];

            var r1 = accumulator.ProcessFrame(frame1, rawBytes, processor, settings, targetWindowMs: 200.0, allowKnownProtocols: true);
            Assert.Null(r1);
            Assert.True(accumulator.IsAccumulating);

            var r2 = accumulator.ProcessFrame(frame2, rawBytes, processor, settings, targetWindowMs: 200.0, allowKnownProtocols: true);
            Assert.NotNull(r2);
            Assert.False(accumulator.IsAccumulating);
            Assert.Equal(1200.0, r2.StitchedFrame.CaptureOffsetMs);
        }
    }
}
