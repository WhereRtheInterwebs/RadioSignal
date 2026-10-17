using System;
using System.Linq;
using System.Threading.Tasks;
using RadioSignal.Capture;
using static RadioSignal.Timings;

namespace RadioSignal
{
    public static class Program
    {
        public static async Task Main(string[] args)
        {
            using var pipeline = new RadioPipeline(315);

            if (args.Contains("--self-test"))
            {
                RunSelfTest(pipeline);
                return;
            }

            await pipeline.TransmitCode(GenerateCameTimings(0xbb8));
            await pipeline.TransmitCode(GeneratePrincetonTimings(0xCC24C1));

            //await pipeline.ReceiveCode();
        }

        private static void RunSelfTest(RadioPipeline pipeline)
        {
            Console.WriteLine("=== RadioSignal DSO & Protocol Decoder Self-Test ===");

            // 0. Test Pure Background Noise (0 amplitude signal) -> Must NOT trigger or false-decode!
            var pureNoiseBytes = CaptureManager.SynthesizeRawIqBurst(
                new[] { 50000, 1000, 50000 },
                sampleRateMHz: 8.0,
                carrierOffsetKHz: 0,
                signalAmplitude: 0.0,
                noiseStdDev: 4.5,
                repeats: 1);
            var noiseFrame = pipeline.LoadAndProcessRawBuffer(pureNoiseBytes, "Pure Noise Test");
            Console.WriteLine($"\n[Test 0: Pure Noise] Triggered={noiseFrame.Slicer.Triggered} | Noise={noiseFrame.Slicer.NoiseFloorDb} dB | Peak={noiseFrame.Slicer.PeakPowerDb} dB | SNR={noiseFrame.Slicer.SnrDb:F1} dB | Decoded={noiseFrame.Analysis.DecodedPackets.Count}");

            // 1. Test CAME 12-bit (0xBB8) with +25 kHz RF offset and AWGN noise
            var cameFrame = pipeline.InjectSyntheticBurst(
                GenerateCameTimings(0xBB8),
                label: "CAME 0xBB8",
                carrierOffsetKHz: 25.0,
                noiseStdDev: 3.0,
                repeats: 3);

            Console.WriteLine($"\n[Test 1: CAME 0xBB8] Processed {cameFrame.RawSampleCount:N0} samples in {cameFrame.ProcessingTimeMs:F2} ms | SNR: {cameFrame.Slicer.SnrDb:F1} dB");
            foreach (var p in cameFrame.Analysis.DecodedPackets)
                Console.WriteLine($"  -> Decoded: {p.ProtocolName} | Hex: {p.Hex} | Binary: {p.Binary} | T0={p.MeasuredTeShortUs}us, T1={p.MeasuredTeLongUs}us | Repeats={p.RepeatCount}");

            // 2. Test Princeton 24-bit (0xCC24C1) with -30 kHz RF offset and AWGN noise
            var princetonFrame = pipeline.InjectSyntheticBurst(
                GeneratePrincetonTimings(0xCC24C1),
                label: "Princeton 0xCC24C1",
                carrierOffsetKHz: -30.0,
                noiseStdDev: 3.0,
                repeats: 3);

            Console.WriteLine($"\n[Test 2: Princeton 0xCC24C1] Processed {princetonFrame.RawSampleCount:N0} samples in {princetonFrame.ProcessingTimeMs:F2} ms | SNR: {princetonFrame.Slicer.SnrDb:F1} dB");
            foreach (var p in princetonFrame.Analysis.DecodedPackets)
                Console.WriteLine($"  -> Decoded: {p.ProtocolName} | Hex: {p.Hex} | Binary: {p.Binary} | T0={p.MeasuredTeShortUs}us, T1={p.MeasuredTeLongUs}us | Repeats={p.RepeatCount}");

            // 3. Test Nice FLO 12-bit (0xABC)
            var niceFrame = pipeline.InjectSyntheticBurst(
                GenerateNiceFloTimings(0xABC),
                label: "Nice FLO 0xABC",
                carrierOffsetKHz: 15.0,
                noiseStdDev: 2.5,
                repeats: 2);

            Console.WriteLine($"\n[Test 3: Nice FLO 0xABC] Processed {niceFrame.RawSampleCount:N0} samples in {niceFrame.ProcessingTimeMs:F2} ms | SNR: {niceFrame.Slicer.SnrDb:F1} dB");
            foreach (var p in niceFrame.Analysis.DecodedPackets)
                Console.WriteLine($"  -> Decoded: {p.ProtocolName} | Hex: {p.Hex} | Binary: {p.Binary} | T0={p.MeasuredTeShortUs}us, T1={p.MeasuredTeLongUs}us | Repeats={p.RepeatCount}");

            // 4. Test EV1527 24-bit (0xA5F01D)
            var evFrame = pipeline.InjectSyntheticBurst(
                GenerateEv1527Timings(0xA5F01D),
                label: "EV1527 0xA5F01D",
                carrierOffsetKHz: 10.0,
                noiseStdDev: 2.5,
                repeats: 2);

            Console.WriteLine($"\n[Test 4: EV1527 0xA5F01D] Processed {evFrame.RawSampleCount:N0} samples in {evFrame.ProcessingTimeMs:F2} ms | SNR: {evFrame.Slicer.SnrDb:F1} dB");
            foreach (var p in evFrame.Analysis.DecodedPackets)
                Console.WriteLine($"  -> Decoded: {p.ProtocolName} | Hex: {p.Hex} | Binary: {p.Binary} | T0={p.MeasuredTeShortUs}us, T1={p.MeasuredTeLongUs}us | Repeats={p.RepeatCount}");

            // 5. Test Flipper Zero .sub Export & Import Roundtrip
            string subPath = CaptureManager.ExportFlipperSubFile(cameFrame.Slicer.Pulses, 315.0, "test_came_0xBB8");
            var importedSub = CaptureManager.ImportFlipperSubFile(subPath);
            var roundtripFrame = pipeline.InjectSyntheticBurst(importedSub.AlternatingTimingsUs, "Imported .sub", repeats: 1);
            Console.WriteLine($"\n[Test 5: Flipper .sub Export/Import Roundtrip ({subPath})]");
            foreach (var p in roundtripFrame.Analysis.DecodedPackets)
                Console.WriteLine($"  -> Roundtrip Decoded: {p.ProtocolName} | Hex: {p.Hex} | Binary: {p.Binary}");

            // 6. Test Real-World Flipper Zero Edge Cases:
            //    (a) 0 Hz On-Frequency Continuous Hold (leadInMs=0, leadOutMs=0, DC offset = +15 I / -12 Q)
            //    (b) +350 kHz Wideband Off-Center Carrier
            var zeroHzBytes = CaptureManager.SynthesizeRawIqBurst(
                GenerateCameTimings(0xBB8).ToList(),
                sampleRateMHz: 8.0,
                carrierOffsetKHz: 0.0,
                signalAmplitude: 85.0,
                noiseStdDev: 3.5,
                repeats: 4,
                leadInMs: 0.0,
                leadOutMs: 0.0);
            var zeroHzFrame = pipeline.LoadAndProcessRawBuffer(zeroHzBytes, "0Hz Continuous Hold CAME 0xBB8");
            Console.WriteLine($"\n[Test 6a: 0 Hz On-Frequency Continuous Hold] Triggered={zeroHzFrame.Slicer.Triggered} | SNR={zeroHzFrame.Slicer.SnrDb:F1} dB");
            foreach (var p in zeroHzFrame.Analysis.DecodedPackets)
                Console.WriteLine($"  -> Decoded: {p.ProtocolName} | Hex: {p.Hex} | Repeats={p.RepeatCount}");

            var offCenterFrame = pipeline.InjectSyntheticBurst(
                GeneratePrincetonTimings(0xCC24C1),
                label: "+350 kHz Off-Center Princeton",
                carrierOffsetKHz: 350.0,
                noiseStdDev: 3.5,
                repeats: 3);
            Console.WriteLine($"\n[Test 6b: +350 kHz Off-Center Carrier] Triggered={offCenterFrame.Slicer.Triggered} | SNR={offCenterFrame.Slicer.SnrDb:F1} dB");
            foreach (var p in offCenterFrame.Analysis.DecodedPackets)
                Console.WriteLine($"  -> Decoded: {p.ProtocolName} | Hex: {p.Hex} | Repeats={p.RepeatCount}");

            // 6c. Simulate Flipper Zero Princeton 24-bit (TE=350us) sliced mid-packet at BOTH buffer edges
            //     (12 truncated bits at left edge + 1 full 24-bit frame + 10 truncated bits at right edge)
            var fullP350 = GeneratePrincetonTimings(0xCC24C1).Select(t => t == 390 ? 350 : (t == 1170 ? 1050 : t)).ToList();
            var slicedStream = new System.Collections.Generic.List<int>();
            slicedStream.Add(0); // 0us leading silence (cut right at buffer start!)
            // Add last 12 bits of a cut-off repeat (24 entries) + stop pulse (350 ON, 11500 OFF)
            slicedStream.AddRange(fullP350.Skip(3 + 24));
            slicedStream.Add(350);
            slicedStream.Add(11500);
            // Add 1 complete 24-bit repeat (48 entries) + stop pulse (350 ON, 11500 OFF)
            slicedStream.AddRange(fullP350.Skip(3));
            slicedStream.Add(350);
            slicedStream.Add(11500);
            // Add first 10 bits of a cut-off repeat at the end of the buffer (20 entries) with 0 trailing silence!
            slicedStream.AddRange(fullP350.Skip(3).Take(20));

            var slicedBytes = CaptureManager.SynthesizeRawIqBurst(
                slicedStream,
                sampleRateMHz: 8.0,
                carrierOffsetKHz: 0.0,
                signalAmplitude: 80.0,
                noiseStdDev: 3.5,
                repeats: 1,
                leadInMs: 0.2,
                leadOutMs: 0.2);
            var slicedFrame = pipeline.LoadAndProcessRawBuffer(slicedBytes, "Edge-Sliced Flipper Princeton TE=350us");
            Console.WriteLine($"\n[Test 6c: Edge-Sliced Flipper Princeton TE=350us (12b + 24b + 10b)] DecodedCount={slicedFrame.Analysis.DecodedPackets.Count}");
            foreach (var p in slicedFrame.Analysis.DecodedPackets)
                Console.WriteLine($"  -> Decoded: {p.ProtocolName} | Hex: {p.Hex} | Binary: {p.Binary}");
        }
    }
}