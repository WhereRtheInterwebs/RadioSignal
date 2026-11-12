using System;
using System.Diagnostics;
using RadioSignal.Dsp;
using RadioSignal.ListeningPost;

namespace RadioSignal
{
    /// <summary>
    /// How much of a second of CPU one second of a 20 MSPS stream costs in <see cref="FftChannelBank"/>, by channel
    /// count, next to <see cref="StreamingChannelizer"/> filtering a single channel. The DSP does the same work
    /// whatever the samples are, so random bytes stand in for the FM band. Run a Release build.
    /// </summary>
    internal static class ChannelBankBenchmark
    {
        private const double Rate = 20e6;
        private const int ChunkSamples = 1_000_000;   // 50 ms, the block size the live reader would use
        private const int Chunks = 10;                // half a second of signal per pass
        private const int Passes = 4;

        public static void Run()
        {
            Console.WriteLine($"Channel bank benchmark: {Rate / 1e6:F0} MSPS, {ChunkSamples:N0}-sample chunks, {Environment.ProcessorCount} logical cores");
#if DEBUG
            Console.WriteLine("WARNING: Debug build of the CLI (the DSP library is optimized either way).");
#endif
            var bytes = new byte[ChunkSamples * 2];
            new Random(1).NextBytes(bytes);
            var samples = new ComplexF[ChunkSamples];

            Report("bytes -> float (with DC removal)", () => ComplexF.ConvertFromHackRfBytes(bytes, samples));

            foreach (int overlap in new[] { 2, 4 })
            {
                foreach (int channels in new[] { 0, 1, 20, 50, 100 })
                {
                    var bank = new FftChannelBank(Rate, 4096, overlap);
                    for (int c = 0; c < channels; c++)
                        bank.AddChannel(-9.9e6 + c * 200e3, 200e3); // the US FM raster with the radio on 98.0 MHz
                    Report($"bank, overlap {overlap}, {channels,3} FM channels", () => bank.Process(samples));
                }
            }

            {
                var bank = new FftChannelBank(Rate, 4096);
                var power = new float[bank.FftSize];
                bank.SpectrumReady = (spectrum, block) =>
                {
                    if ((block & 7) == 0)
                        bank.AccumulatePower(spectrum, power);
                };
                Report("bank, overlap 2, spectrum of every 8th block", () => bank.Process(samples));
            }

            {
                var single = new StreamingChannelizer(Rate, 200e3, 64, -9.9e6);
                var output = new ComplexF[single.MaxOutputCount(ChunkSamples)];
                Report($"StreamingChannelizer, 1 channel ({single.TapCount} taps, all cores)", () => single.Process(samples, 0, ChunkSamples, output));
            }

            // The whole Listening Post engine: bytes in, every station's audio out
            foreach (int stationCount in new[] { 10, 40, 100 })
            {
                var stations = new FmBandSynthesizer.Station[stationCount];
                int step = 100 / stationCount; // spread over the 100 raster channels
                for (int s = 0; s < stationCount; s++)
                    stations[s] = new FmBandSynthesizer.Station(-9.9e6 + s * step * 200e3, 60.0 / Math.Sqrt(stationCount), 400 + 50 * s);
                var air = new byte[ChunkSamples * 2];
                new FmBandSynthesizer(Rate, stations).Fill(air);

                var engine = new ListeningPostEngine(new ListeningPostOptions { DetectIntervalSeconds = 0.05 });
                for (int warm = 0; warm < 6; warm++)
                    engine.ProcessBlock(air); // long enough to find the stations
                var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
                var clock = Stopwatch.StartNew();
                double wall = Report($"engine, {engine.Stations.Count,3} stations found and demodulated (wall)", () => engine.ProcessBlock(air));
                double cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalMilliseconds / clock.Elapsed.TotalMilliseconds;
                Console.WriteLine($"  {"",-58} {wall * cpu,8:F1} ms of CPU per second of signal, over all cores");
            }
        }

        /// <summary>Best of <see cref="Passes"/> passes, as milliseconds of wall time per second of signal.</summary>
        private static double Report(string label, Action processChunk)
        {
            processChunk(); // JIT and first-touch
            double best = double.MaxValue;
            for (int pass = 0; pass < Passes; pass++)
            {
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < Chunks; i++)
                    processChunk();
                best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
            }
            double signalSeconds = Chunks * ChunkSamples / Rate;
            double msPerSecond = best / signalSeconds;
            Console.WriteLine($"  {label,-58} {msPerSecond,8:F1} ms per second of signal ({msPerSecond / 10:F1}% of real time)");
            return msPerSecond;
        }
    }
}
