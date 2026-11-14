using System.Runtime.InteropServices;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Runtime.Intrinsics;
using RadioSignal.Dsp;
using RadioSignal.Hardware;

namespace RadioSignalProbe;

/// <summary>
/// Developer tools: throughput tests and DSP benchmarks from the app's bring-up on the phone. Hidden from the normal
/// screen; tap the version in Settings seven times to show the Developer card.
/// </summary>
public partial class MainActivity
{
    /// <summary>
    /// Streams for 10 s at <paramref name="rateMHz"/> and reports throughput and losses: host-side drops (the reader
    /// fell behind and a whole 256 KB transfer did not fit the ring) and firmware shortfalls (USB did not drain the
    /// HackRF fast enough). With <paramref name="channelize"/>, every buffer also goes through the same
    /// shift + FIR + decimate-by-16 the probe would stream (200 kHz channel, 150 kHz offset).
    /// </summary>
    private void RxTest(double rateMHz, bool channelize)
    {
        var device = _hackrf ?? throw new InvalidOperationException("Connect the HackRF first.");
        const double seconds = 10.0;
        const int decimation = 16;
        // Channelizing reads ~50 ms at a time (whole 256 KB transfers): each StreamingChannelizer call is a
        // fork/join, and per-transfer calls spend more time waking threads than filtering
        const int transferBytes = 256 * 1024;
        int readBytes = channelize
            ? Math.Max(1, (int)Math.Round(rateMHz * 1e6 * 2 * 0.05 / transferBytes)) * transferBytes
            : transferBytes;
        Log($"RX {rateMHz} MSPS at 915 MHz for {seconds:0} s{(channelize ? $", streaming channelizer (M={decimation}, {readBytes / 1024} KB reads)" : "")}...");

        device.SampleFrequencyMHz = rateMHz;
        device.FilterBandwidthMHz = rateMHz * 0.75;
        device.CarrierFrequencyMHz = 915.0;
        device.LNAGainDb = 16;
        device.VGAGainDb = 20;

        var buffer = new byte[readBytes];
        var iq = new ComplexF[buffer.Length / 2];
        var channelizer = new StreamingChannelizer(rateMHz * 1e6, 200_000, decimation, 150_000);
        var channel = new ComplexF[channelizer.MaxOutputCount(iq.Length)];
        long bytes = 0;
        long dspTicks = 0;

        var sw = Stopwatch.StartNew();
        double nextReport = 1.0;
        using (var rx = device.StartRx(enableAmp: false))
        {
            // The firmware resets its shortfall counter when streaming starts, so take the baseline after that
            uint? shortfallsBefore = device.TryGetM0State()?.NumShortfalls;
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                rx.Read(buffer);
                bytes += buffer.Length;
                if (channelize)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    int n = ComplexF.ConvertFromHackRfBytes(buffer, iq);
                    channelizer.Process(iq, 0, n, channel);
                    dspTicks += Stopwatch.GetTimestamp() - t0;
                }
                double t = sw.Elapsed.TotalSeconds;
                if (t >= nextReport)
                {
                    Log($"  {t,4:0.0} s  {bytes / t / 1e6,6:0.0} MB/s  ring {rx.RingFill * 100,3:0}%  dropped {rx.DroppedTransfers}");
                    nextReport += 1.0;
                }
            }
            double elapsed = sw.Elapsed.TotalSeconds;
            uint? shortfallsAfter = device.TryGetM0State()?.NumShortfalls;
            double expectedMBps = rateMHz * 2.0;
            double mbps = bytes / elapsed / 1e6;
            Log($"Result: {mbps:0.00} MB/s of {expectedMBps:0.00} expected ({mbps / expectedMBps * 100:0.0}%)");
            Log($"  host drops: {rx.DroppedTransfers} transfers ({rx.DroppedBytes / 1e6:0.0} MB)");
            Log(shortfallsBefore.HasValue && shortfallsAfter.HasValue
                ? $"  firmware shortfalls: {(shortfallsAfter.Value >= shortfallsBefore.Value ? shortfallsAfter.Value - shortfallsBefore.Value : shortfallsAfter.Value)}"
                : "  firmware shortfalls: n/a (firmware too old for M0 state)");
            if (channelize)
            {
                double dspSeconds = (double)dspTicks / Stopwatch.Frequency;
                Log($"  channelizer: {dspSeconds * 1000:0} ms for {elapsed:0.0} s of air time = {dspSeconds / elapsed * 100:0.0}% of real time");
            }
        }
        Log("");
    }

    /// <summary>
    /// The Listening Post's packed band on live RX: streams 10 s at <paramref name="rateMHz"/> and packs every ~50 ms
    /// block as the probe does (<see cref="BandPacker"/>, 4096-point bank, power spectrum every 100 ms, encoded for
    /// the wire), with <paramref name="channels"/> FM-broadcast-sized channels (200 kHz) spread across the band.
    /// Reports the share of real time it took and what the link would carry.
    /// </summary>
    private void PackedRxTest(double rateMHz, int channels)
    {
        var device = _hackrf ?? throw new InvalidOperationException("Connect the HackRF first.");
        const double seconds = 10.0;
        const int transferBytes = 256 * 1024;
        const int fftSize = 4096;
        double rateHz = rateMHz * 1e6;
        int readBytes = Math.Max(1, (int)Math.Round(rateHz * 2 * 0.05 / transferBytes)) * transferBytes;
        Log($"RX {rateMHz} MSPS at 98 MHz for {seconds:0} s, packed band: {channels} channels of 200 kHz, {readBytes / 1024} KB reads...");

        device.SampleFrequencyMHz = rateMHz;
        device.FilterBandwidthMHz = rateMHz * 0.75;
        device.CarrierFrequencyMHz = 98.0;
        device.LNAGainDb = 16;
        device.VGAGainDb = 20;

        var packer = new BandPacker(rateHz, fftSize);
        int bins = FftChannelBank.DefaultBins(rateHz, fftSize, 2, 200e3);
        double span = rateHz - 400e3;
        packer.SetChannels(Enumerable.Range(0, channels)
            .Select(i => new PackedChannelRequest(i, -span / 2 + span * (i + 0.5) / channels, 200e3, bins)).ToList());

        var buffer = new byte[readBytes];
        var iq = new ComplexF[buffer.Length / 2];
        byte[] body = Array.Empty<byte>();
        long bytes = 0, wireBytes = 0, samplesSincePower = 0;
        long dspTicks = 0;
        var sw = Stopwatch.StartNew();
        double nextReport = 1.0;
        using (var rx = device.StartRx(enableAmp: false))
        {
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                rx.Read(buffer);
                bytes += buffer.Length;
                long t0 = Stopwatch.GetTimestamp();
                int n = ComplexF.ConvertFromHackRfBytes(buffer, iq, removeDc: true);
                packer.Process(iq.AsSpan(0, n));
                samplesSincePower += n;
                bool withPower = packer.Power.Count > 0 && samplesSincePower >= 0.1 * rateHz;
                int length = RadioSignal.Remote.PackedBlockCodec.Encode(packer, withPower, rx.DroppedTransfers, (float)rx.RingFill, 98.0, n, ref body);
                if (withPower)
                {
                    packer.Power.Clear();
                    samplesSincePower = 0;
                }
                dspTicks += Stopwatch.GetTimestamp() - t0;
                wireBytes += length + 5;
                double t = sw.Elapsed.TotalSeconds;
                if (t >= nextReport)
                {
                    Log($"  {t,4:0.0} s  {bytes / t / 1e6,6:0.0} MB/s  ring {rx.RingFill * 100,3:0}%  dropped {rx.DroppedTransfers}");
                    nextReport += 1.0;
                }
            }
            double elapsed = sw.Elapsed.TotalSeconds;
            double dspSeconds = (double)dspTicks / Stopwatch.Frequency;
            double mbps = bytes / elapsed / 1e6;
            Log($"Result: {mbps:0.00} MB/s of {rateMHz * 2:0.00} expected ({mbps / (rateMHz * 2) * 100:0.0}%), host drops {rx.DroppedTransfers}");
            Log($"  packer: {dspSeconds * 1000:0} ms for {elapsed:0.0} s of air time = {dspSeconds / elapsed * 100:0.0}% of real time");
            Log($"  link: {wireBytes * 8 / elapsed / 1e6:0.0} Mbit/s (raw band {rateMHz * 16:0} Mbit/s)");
        }
        Log("");
    }

    /// <summary>
    /// Where the packed band's time goes, on 1 s of 20 MSPS noise in 50 ms blocks (as the probe reads): byte
    /// conversion, the bank with no channels (forward FFTs and the power spectrum), with 5 and 25 channels, and the
    /// wire encoding. Best of 3. Needs no HackRF.
    /// </summary>
    private void PackedBenchmark()
    {
        const double rateHz = 20e6;
        const int fftSize = 4096, blockSamples = 1_048_576;
        int blocks = (int)(rateHz / blockSamples);
        var raw = new byte[blockSamples * 2];
        new Random(1).NextBytes(raw);
        var iq = new ComplexF[blockSamples];
        Log($"Packed band benchmark: {blocks} blocks of {blockSamples / 1024}K samples (~1 s of 20 MSPS), best of 3");

        double Time(Action<int> perBlock)
        {
            double best = double.MaxValue;
            for (int round = 0; round < 3; round++)
            {
                var sw = Stopwatch.StartNew();
                for (int b = 0; b < blocks; b++)
                    perBlock(b);
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            }
            return best;
        }

        Log($"  convert (DC removed): {Time(_ => ComplexF.ConvertFromHackRfBytes(raw, iq, removeDc: true)):0} ms");
        foreach (int channels in new[] { 0, 5, 25 })
        {
            var packer = new BandPacker(rateHz, fftSize);
            int bins = FftChannelBank.DefaultBins(rateHz, fftSize, 2, 200e3);
            double span = rateHz - 400e3;
            packer.SetChannels(Enumerable.Range(0, channels)
                .Select(i => new PackedChannelRequest(i, -span / 2 + span * (i + 0.5) / channels, 200e3, bins)).ToList());
            double ms = Time(_ => packer.Process(iq));
            byte[] body = Array.Empty<byte>();
            double encode = channels > 0
                ? Time(_ => RadioSignal.Remote.PackedBlockCodec.Encode(packer, true, 0, 0, 98.0, blockSamples, ref body))
                : 0;
            Log($"  {channels,2} channels: bank {ms,5:0} ms{(channels > 0 ? $", encode {encode:0} ms" : "")}");
        }
        Log("  (each figure is the time for 1 s of signal; under 1000 ms keeps up)");
        Log("");
    }

    /// <summary>
    /// The same CPU benchmark as on the desktop (1 s of 20 MSPS: byte conversion, real-tap FIR, shifted FIR, 511
    /// taps, M=16, all cores), plus a single-core comparison of the scalar and Vector128 complex-tap kernels.
    /// Needs no HackRF.
    /// </summary>
    private void DspBenchmark()
    {
        const int rate = 20_000_000, m = 16;
        Log("DSP benchmark: 1 s of 20 MSPS, 200 kHz channel, M=16, best of 6");
        var raw = new byte[rate * 2];
        new Random(1).NextBytes(raw);
        var iq = new ComplexF[rate];
        var output = new ComplexF[rate / m];
        var fir = new DecimatingFirFilter();
        double bestConvert = double.MaxValue, bestReal = double.MaxValue, bestShifted = double.MaxValue;
        for (int pass = 0; pass < 6; pass++)
        {
            var sw = Stopwatch.StartNew();
            ComplexF.ConvertFromHackRfBytes(raw, iq);
            bestConvert = Math.Min(bestConvert, sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            fir.Process(iq, rate, output, rate, 200_000, m, 0);
            bestReal = Math.Min(bestReal, sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            fir.Process(iq, rate, output, rate, 200_000, m, 150_000);
            bestShifted = Math.Min(bestShifted, sw.Elapsed.TotalMilliseconds);
        }
        Log($"  all cores: convert {bestConvert:0.0} ms, FIR real-tap {bestReal:0.0} ms, FIR shifted {bestShifted:0.0} ms");

        // Chunked, as the probe runs it (shifted channel): old one-shot filter per 256 KB transfer vs the streaming
        // channelizer per transfer and per ~50 ms block
        var chunk = new ComplexF[1 << 20];
        double Chunked(int samples, bool streaming, double offset)
        {
            var ch = new StreamingChannelizer(rate, 200_000, m, offset);
            var sw = Stopwatch.StartNew();
            for (int p = 0; p + samples <= rate; p += samples)
            {
                if (streaming)
                {
                    ch.Process(iq, p, samples, output);
                }
                else
                {
                    Array.Copy(iq, p, chunk, 0, samples);
                    fir.Process(chunk, samples, output, rate, 200_000, m, offset);
                }
            }
            return sw.Elapsed.TotalMilliseconds;
        }
        // Interleaved passes, so clock throttling under sustained load hits every variant alike
        var variants = new (string Name, int Samples, bool Streaming, double Offset)[]
        {
            ("shifted, old per 256 KB", 131_072, false, 150_000), ("shifted, streaming 256 KB", 131_072, true, 150_000),
            ("shifted, streaming 2 MB", 1 << 20, true, 150_000),
            ("real, old per 256 KB", 131_072, false, 0), ("real, streaming 256 KB", 131_072, true, 0),
        };
        var best = variants.Select(_ => double.MaxValue).ToArray();
        var sum = new double[variants.Length];
        const int passes = 4;
        for (int pass = 0; pass < passes; pass++)
        {
            for (int v = 0; v < variants.Length; v++)
            {
                int vi = (v + pass) % variants.Length; // rotate the order too
                double ms = Chunked(variants[vi].Samples, variants[vi].Streaming, variants[vi].Offset);
                best[vi] = Math.Min(best[vi], ms);
                sum[vi] += ms;
            }
        }
        for (int v = 0; v < variants.Length; v++)
            Log($"  chunked FIR, {variants[v].Name,-26}: best {best[v],5:0} ms, mean {sum[v] / passes,5:0} ms");

        // Single core, complex-tap kernel only: 511 taps per output, as many outputs as 1 s of 20 MSPS at M=16
        const int taps = 511, outputs = rate / m;
        var window = new ComplexF[taps];
        var flat = new float[2 * taps];
        var swapped = new float[2 * taps];
        var rng = new Random(2);
        for (int k = 0; k < taps; k++)
        {
            window[k] = new ComplexF((float)rng.NextDouble(), (float)rng.NextDouble());
            flat[2 * k] = swapped[2 * k + 1] = (float)rng.NextDouble();
            flat[2 * k + 1] = swapped[2 * k] = (float)rng.NextDouble();
        }
        double Time(Func<ComplexF> kernel)
        {
            double best = double.MaxValue;
            for (int pass = 0; pass < 3; pass++)
            {
                var sw = Stopwatch.StartNew();
                ComplexF sink = default;
                for (int i = 0; i < outputs; i++)
                    sink = kernel();
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
                GC.KeepAlive(sink);
            }
            return best;
        }
        double scalar = Time(() => SimdKernels.DotComplexTapsScalar(window, flat, swapped));
        string v128 = Vector128.IsHardwareAccelerated
            ? $"{Time(() => SimdKernels.DotComplexTaps128(window, flat, swapped)):0} ms"
            : "not accelerated";
        Log($"  one core, shifted-FIR kernel: scalar {scalar:0} ms, Vector128 {v128}");
        Log("  (each figure is the time to process 1 s of signal; under 1000 ms keeps up)");
        Log("");
    }

    /// <summary>
    /// Runs one channelizer variant on 256 KB chunks (shifted, 20 MSPS, M=16) for ~8 s, so a profiler can sample
    /// it alone (simpleperf record --app com.radiosignal.probe).
    /// </summary>
    private void ChannelizerSoak(int mode)
    {
        const int rate = 20_000_000, m = 16, chunkSamples = 131_072;
        var iq = new ComplexF[rate];
        var rng = new Random(1);
        for (int i = 0; i < iq.Length; i++)
            iq[i] = new ComplexF(rng.Next(-128, 128), rng.Next(-128, 128));
        var output = new ComplexF[rate / m + 16];
        var chunk = new ComplexF[chunkSamples];
        var fir = new DecimatingFirFilter();
        var ch = new StreamingChannelizer(rate, 200_000, m, 150_000);
        string[] names = { "old FIR (Array.Copy)", "streaming (array API)", "old FIR (Span.CopyTo)", "streaming (span API)" };
        Log($"Soak {names[mode]}: start");
        var sw = Stopwatch.StartNew();
        int seconds = 0;
        while (sw.Elapsed.TotalSeconds < 8)
        {
            var pass = Stopwatch.StartNew();
            for (int p = 0; p + chunkSamples <= rate; p += chunkSamples)
            {
                switch (mode)
                {
                    case 0: Array.Copy(iq, p, chunk, 0, chunkSamples); fir.Process(chunk, chunkSamples, output, rate, 200_000, m, 150_000); break;
                    case 1: ch.Process(iq, p, chunkSamples, output); break;
                    case 2: iq.AsSpan(p, chunkSamples).CopyTo(chunk); fir.Process(chunk, chunkSamples, output, rate, 200_000, m, 150_000); break;
                    default: ch.Process(iq.AsSpan(p, chunkSamples), output); break;
                }
            }
            seconds++;
            Log($"  1 s of signal in {pass.Elapsed.TotalMilliseconds:0} ms");
        }
        Log($"Soak {names[mode]}: done, {seconds} s of signal");
    }

    /// <summary>One thread copying 1 MB blocks of ComplexF (160 MB in all, 1 s of 20 MSPS) by each method.</summary>
    private void CopyBenchmark()
    {
        const int block = 131_072, blocks = 160;
        var src = new ComplexF[block * 8];
        var dst = new ComplexF[block];
        new Random(3).NextBytes(MemoryMarshal.AsBytes(src.AsSpan()));
        var methods = new (string Name, Action<int> Copy)[]
        {
            ("Array.Copy", o => Array.Copy(src, o, dst, 0, block)),
            ("Span<ComplexF>.CopyTo", o => src.AsSpan(o, block).CopyTo(dst)),
            ("bytes Span.CopyTo", o => MemoryMarshal.AsBytes(src.AsSpan(o, block)).CopyTo(MemoryMarshal.AsBytes(dst.AsSpan()))),
            ("Buffer.MemoryCopy", o => { unsafe { fixed (ComplexF* s = &src[o], d = dst) Buffer.MemoryCopy(s, d, block * 8L, block * 8L); } }),
        };
        Log("Copy speeds, 160 MB in 1 MB blocks, one thread:");
        foreach (var (name, copy) in methods)
        {
            double best = double.MaxValue;
            for (int pass = 0; pass < 3; pass++)
            {
                var sw = Stopwatch.StartNew();
                for (int b = 0; b < blocks; b++)
                    copy((b % 8) * block);
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            }
            Log($"  {name,-24} {best,6:0} ms  ({blocks * block * 8 / (best / 1000) / 1e9:0.0} GB/s)");
        }
        Log("");
    }
}
