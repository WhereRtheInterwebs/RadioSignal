using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RadioSignal.Dsp;
using RadioSignal.Hardware;

namespace RadioSignal.Diagnostics;

/// <summary>
/// Throughput tests and DSP benchmarks for a probe. The Android app's Developer card and the Windows / Linux probe's
/// <c>bench</c> command run these same tests, so a phone's numbers and a board's compare directly. Each line of the
/// report goes to the log callback. Measure Release builds only.
/// </summary>
public sealed class ProbeBenchmarks(Action<string> log)
{
    private void Log(string line) => log(line);

    /// <summary>
    /// Streams for 10 s at <paramref name="rateMHz"/> and reports throughput and losses: host-side drops (the reader
    /// fell behind and a whole 256 KB transfer did not fit the ring) and firmware shortfalls (USB did not drain the
    /// HackRF fast enough). With <paramref name="channelize"/>, every buffer also goes through the same
    /// shift + FIR + decimate-by-16 the probe would stream (200 kHz channel, 150 kHz offset).
    /// </summary>
    public void RxTest(IRadioDevice device, double rateMHz, bool channelize)
    {
        var hackrf = device as HackRfDevice;
        const double seconds = 10.0;
        // An RTL-SDR's few MSPS decimate by 8, so the 200 kHz channel still fits the output rate
        int decimation = rateMHz < 5 ? 8 : 16;
        // Channelizing reads ~50 ms at a time (whole USB transfers): each StreamingChannelizer call is a
        // fork/join, and per-transfer calls spend more time waking threads than filtering
        int transferBytes = TransferBytes(device);
        int readBytes = channelize
            ? Math.Max(1, (int)Math.Round(rateMHz * 1e6 * 2 * 0.05 / transferBytes)) * transferBytes
            : transferBytes;
        Log($"{device.Name}: RX {rateMHz} MSPS at 915 MHz for {seconds:0} s{(channelize ? $", streaming channelizer (M={decimation}, {readBytes / 1024} KB reads)" : "")}...");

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
            uint? shortfallsBefore = hackrf?.TryGetM0State()?.NumShortfalls;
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
            uint? shortfallsAfter = hackrf?.TryGetM0State()?.NumShortfalls;
            double expectedMBps = rateMHz * 2.0;
            double mbps = bytes / elapsed / 1e6;
            Log($"Result: {mbps:0.00} MB/s of {expectedMBps:0.00} expected ({mbps / expectedMBps * 100:0.0}%)");
            long droppedBytes = rx switch { HackRfRxStream h => h.DroppedBytes, RtlSdrRxStream r => r.DroppedBytes, _ => 0 };
            Log($"  host drops: {rx.DroppedTransfers} transfers ({droppedBytes / 1e6:0.0} MB)");
            Log(hackrf == null ? "  firmware shortfalls: n/a (not a HackRF)"
                : shortfallsBefore.HasValue && shortfallsAfter.HasValue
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

    /// <summary>One USB transfer of the radio (256 KB on a HackRF, 64 KB on an RTL-SDR): reads are whole ones.</summary>
    public static int TransferBytes(IRadioDevice device) =>
        device is RtlSdrDevice ? (int)RtlSdrRxStream.BufferLength : 256 * 1024;

    /// <summary>
    /// The Listening Post's packed band on live RX: streams 10 s at <paramref name="rateMHz"/> and packs every ~50 ms
    /// block as the probe does (<see cref="BandPacker"/>, bank of ~5 kHz bins, power spectrum every 100 ms, encoded for
    /// the wire), with <paramref name="channels"/> FM-broadcast-sized channels (200 kHz) spread across the band.
    /// Reports the share of real time it took and what the link would carry.
    /// </summary>
    public void PackedRxTest(IRadioDevice device, double rateMHz, int channels)
    {
        const double seconds = 10.0;
        int transferBytes = TransferBytes(device);
        double rateHz = rateMHz * 1e6;
        int fftSize = PackedFftSize(rateHz);
        int readBytes = Math.Max(1, (int)Math.Round(rateHz * 2 * 0.05 / transferBytes)) * transferBytes;
        Log($"{device.Name}: RX {rateMHz} MSPS at 98 MHz for {seconds:0} s, packed band: {channels} channels of 200 kHz, {fftSize}-point bank, {readBytes / 1024} KB reads...");

        device.SampleFrequencyMHz = rateMHz;
        device.FilterBandwidthMHz = rateMHz * 0.75;
        device.CarrierFrequencyMHz = 98.0;
        device.LNAGainDb = 16;
        device.VGAGainDb = 20;

        var packer = new BandPacker(rateHz, fftSize);
        packer.PickParallelism(SplitPieces); // as the probe does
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
            Log($"  split: {packer.ParallelismReport}");
            Log($"  link: {wireBytes * 8 / elapsed / 1e6:0.0} Mbit/s (raw band {rateMHz * 16:0} Mbit/s)");
        }
        Log("");
    }

    /// <summary>
    /// The band split's large transform at 4096 points (FM) and 16384 (airband), on one core and on every core at
    /// once (as the probe's split runs), then the real split at both sizes. Reported as the share
    /// of a core 20 MSPS at overlap 2 would take, summed over cores. Interleaved passes, best of 3. Needs no HackRF.
    /// </summary>
    public void FftBenchmark()
    {
        const double perSecond = 2 * 20e6; // samples transformed a second: 20 MSPS at overlap 2
        var variants = new (string Name, int Size, Func<Action<ComplexF[], ComplexF[]>> Make)[]
        {
            ("radix-2 4096", 4096, () => { var f = new FloatFft(4096); return (x, y) => f.Forward(x, y); }),
            ("radix-2 16384", 16384, () => { var f = new FloatFft(16384); return (x, y) => f.Forward(x, y); }),
        };
        Log($"FFT benchmark: share of a core for 20 MSPS at overlap 2, one core and {Environment.ProcessorCount} at once, best of 3");
        var oneCore = new double[variants.Length];
        var allCores = new double[variants.Length];
        Array.Fill(oneCore, double.MaxValue);
        Array.Fill(allCores, double.MaxValue);
        for (int pass = 0; pass < 3; pass++)
        {
            for (int v = 0; v < variants.Length; v++)
            {
                var (_, size, make) = variants[v];
                int reps = 8_000_000 / size; // ~0.2 s of 20 MSPS at overlap 2
                double Run()
                {
                    var transform = make();
                    var x = new ComplexF[size];
                    var y = new ComplexF[size];
                    var random = new Random(size);
                    for (int i = 0; i < size; i++)
                        x[i] = new ComplexF((float)random.NextDouble(), (float)random.NextDouble());
                    for (int i = 0; i < reps / 8; i++)
                        transform(x, y);
                    var sw = Stopwatch.StartNew();
                    for (int i = 0; i < reps; i++)
                        transform(x, y);
                    return sw.Elapsed.TotalSeconds / ((double)reps * size) * perSecond;
                }
                oneCore[v] = Math.Min(oneCore[v], Run());
                // Every core at once, each on its own buffers: the caches and memory are shared, as in the split
                var shares = new double[Environment.ProcessorCount];
                Parallel.For(0, shares.Length, new ParallelOptions { MaxDegreeOfParallelism = shares.Length }, t => shares[t] = Run());
                allCores[v] = Math.Min(allCores[v], shares.Average());
            }
        }
        for (int v = 0; v < variants.Length; v++)
            Log($"  {variants[v].Name,-16} one core {oneCore[v]:P0}, all cores {allCores[v]:P0} per core");
        // The real band split as the probe runs it: FM-like (4096, 15 channels of 64 bins) and airband-like (16384,
        // 50 channels of 16 bins), on one core and spread (2 pieces per core), on 1 s of 20 MSPS noise in 50 ms blocks
        var noise = new ComplexF[1_048_576];
        var rng = new Random(2);
        for (int i = 0; i < noise.Length; i++)
            noise[i] = new ComplexF((float)(rng.NextDouble() - 0.5) * 40, (float)(rng.NextDouble() - 0.5) * 40);
        foreach (var (name, size, channels, bins) in new[] { ("FM 4096", 4096, 15, 64), ("air 16384", 16384, 50, 16) })
        {
            foreach (int parallelism in new[] { 1, Environment.ProcessorCount * 2 })
            {
                double best = double.MaxValue, forward = 0, extract = 0;
                for (int pass = 0; pass < 3; pass++)
                {
                    var packer = new BandPacker(20e6, size) { Parallelism = parallelism };
                    packer.SetChannels(Enumerable.Range(0, channels)
                        .Select(i => new PackedChannelRequest(i, -9.5e6 + 19e6 * (i + 0.5) / channels, bins * 20e6 / size / 2, bins)).ToList());
                    packer.Process(noise); // warm up
                    var (f0, e0) = packer.Ticks;
                    var sw = Stopwatch.StartNew();
                    for (int b = 0; b < 19; b++)
                        packer.Process(noise);
                    double wall = sw.Elapsed.TotalSeconds / (19 * noise.Length / 20e6);
                    if (wall < best)
                    {
                        best = wall;
                        var (f1, e1) = packer.Ticks;
                        double air = 19 * noise.Length / 20e6 * Stopwatch.Frequency;
                        forward = (f1 - f0) / air;
                        extract = (e1 - e0) / air;
                    }
                }
                Log($"  split {name,-10} {(parallelism == 1 ? "one core" : $"{parallelism} pieces"),-10} {best:P0} of real time (summed over cores: transforms {forward:P0}, extraction {extract:P0})");
            }
        }
    }

    /// <summary>
    /// Where the packed band's time goes, on 1 s of noise at <paramref name="rateMHz"/> in ~50 ms blocks (as the
    /// probe reads): byte conversion, the bank with no channels (forward FFTs and the power spectrum), with 5 and 25
    /// channels, and the wire encoding. The bank is sized as <see cref="PackedRxTest"/> sizes it. Best of 3. Needs no
    /// radio.
    /// </summary>
    public void PackedBenchmark(double rateMHz = 20.0)
    {
        double rateHz = rateMHz * 1e6;
        int fftSize = PackedFftSize(rateHz);
        int blockSamples = rateHz >= 10e6 ? 1_048_576 : 131_072;
        int blocks = Math.Max(1, (int)Math.Round(rateHz / blockSamples));
        double toOneSecond = rateHz / ((double)blocks * blockSamples);
        var raw = new byte[blockSamples * 2];
        new Random(1).NextBytes(raw);
        var iq = new ComplexF[blockSamples];
        Log($"Packed band benchmark: {blocks} blocks of {blockSamples / 1024}K samples (~1 s of {rateMHz} MSPS), {fftSize}-point bank, best of 3");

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
            return best * toOneSecond;
        }

        Log($"  convert (DC removed): {Time(_ => ComplexF.ConvertFromHackRfBytes(raw, iq, removeDc: true)):0} ms");
        foreach (int channels in new[] { 0, 5, 25 })
        {
            int bins = FftChannelBank.DefaultBins(rateHz, fftSize, 2, 200e3);
            double span = rateHz - 400e3;
            BandPacker Make(int fixedPieces)
            {
                var made = new BandPacker(rateHz, fftSize);
                if (fixedPieces > 0)
                    made.Parallelism = fixedPieces;
                else
                    made.PickParallelism(SplitPieces);
                made.SetChannels(Enumerable.Range(0, channels)
                    .Select(i => new PackedChannelRequest(i, -span / 2 + span * (i + 0.5) / channels, 200e3, bins)).ToList());
                return made;
            }
            // One core, spread as far as the probe may, and as the probe picks (it times both in its first ~10 blocks)
            var serial = Make(1);
            double oneCore = Time(_ => serial.Process(iq));
            var spreadPacker = Make(SplitPieces);
            double spread = Time(_ => spreadPacker.Process(iq));
            var packer = Make(0);
            double picked = Time(_ => packer.Process(iq));
            byte[] body = Array.Empty<byte>();
            double encode = channels > 0
                ? Time(_ => RadioSignal.Remote.PackedBlockCodec.Encode(packer, true, 0, 0, 98.0, blockSamples, ref body))
                : 0;
            Log($"  {channels,2} channels: bank {picked,5:0} ms ({packer.Parallelism} piece(s); one core {oneCore:0}, {SplitPieces} pieces {spread:0}){(channels > 0 ? $", encode {encode:0} ms" : "")}");
        }
        Log("  (each figure is the time for 1 s of signal; under 1000 ms keeps up)");
        Log("");
    }

    /// <summary>The most pieces the probe spreads its band split over (<see cref="BandPacker.PickParallelism"/>): two per core.</summary>
    private static int SplitPieces => Math.Max(1, Environment.ProcessorCount * 2);

    /// <summary>Bins about 5 kHz wide, as the Listening Post sizes an FM band (CaptureBand): 4096 at 20 MSPS, 1024 at 2.4.</summary>
    private static int PackedFftSize(double rateHz)
    {
        int fftSize = 1024;
        while (fftSize < 65536 && fftSize * 1.5 < rateHz / 5000)
            fftSize <<= 1;
        return fftSize;
    }

    /// <summary>
    /// The same CPU benchmark as on the desktop (1 s of 20 MSPS: byte conversion, real-tap FIR, shifted FIR, 511
    /// taps, M=16, all cores), plus a single-core comparison of the scalar and Vector128 complex-tap kernels.
    /// Needs no HackRF.
    /// </summary>
    public void DspBenchmark()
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
        double scalar = double.MaxValue, vector = double.MaxValue;
        for (int pass = 0; pass < 3; pass++)
        {
            scalar = Math.Min(scalar, TimeComplexTaps(false, outputs, window, flat, swapped));
            if (Vector128.IsHardwareAccelerated)
                vector = Math.Min(vector, TimeComplexTaps(true, outputs, window, flat, swapped));
        }
        string v128 = Vector128.IsHardwareAccelerated ? $"{vector:0} ms" : "not accelerated";
        Log($"  one core, shifted-FIR kernel: scalar {scalar:0} ms, Vector128 {v128}");
        Log("  (each figure is the time to process 1 s of signal; under 1000 ms keeps up)");
        Log("");
    }

    /// <summary>
    /// Milliseconds for <paramref name="outputs"/> complex-tap dot products on one kernel, inlined into this loop
    /// and compiled fully optimized at once, as they are inside the FIR. Not through a delegate on tiered code:
    /// there profile-guided optimization specialized the lone scalar loop ~3x beyond what it does inside the FIR (on a
    /// Pi 3: scalar 5930 ms against Vector128's 6330, while forcing scalar made the real shifted FIR 78% slower).
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining
        | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static double TimeComplexTaps(bool vector128, int outputs, ComplexF[] window, float[] flat, float[] swapped)
    {
        var sw = Stopwatch.StartNew();
        float sink = 0;
        if (vector128)
        {
            for (int i = 0; i < outputs; i++)
                sink += SimdKernels.DotComplexTaps128(window, flat, swapped).Real;
        }
        else
        {
            for (int i = 0; i < outputs; i++)
                sink += SimdKernels.DotComplexTapsScalar(window, flat, swapped).Real;
        }
        double ms = sw.Elapsed.TotalMilliseconds;
        GC.KeepAlive(sink);
        return ms;
    }

    /// <summary>
    /// Runs one channelizer variant on 256 KB chunks (shifted, 20 MSPS, M=16) for ~8 s, so a profiler can sample
    /// it alone (simpleperf on a phone, perf on Linux).
    /// </summary>
    public void ChannelizerSoak(int mode)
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
    public void CopyBenchmark()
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
