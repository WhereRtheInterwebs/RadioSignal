using System;
using System.Diagnostics;
using System.Linq;
using RadioSignal.Dsp;
using RadioSignal.ListeningPost;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// The band split spread over the cores (<see cref="FftChannelBank.Parallelism"/>), as the probe runs it, must give
/// the same channels and spectrum as on one core, block for block.
/// </summary>
public class ParallelSplitTests
{
    private readonly ITestOutputHelper _log;

    public ParallelSplitTests(ITestOutputHelper log) => _log = log;

    [Fact]
    public void ParallelSplit_GivesTheSameChannelsAndSpectrum()
    {
        const double rate = 20e6;
        var offsets = Enumerable.Range(0, 15).Select(i => -9.1e6 + i * 1.2e6).ToArray();
        var air = new FmBandSynthesizer(rate, offsets.Select((o, i) => new FmBandSynthesizer.Station(o, 6, 500 + 100 * i)));
        int bins = FftChannelBank.DefaultBins(rate, 4096, 2, 200e3);
        var requests = offsets.Select((o, i) => new PackedChannelRequest(i, o, 200e3, bins)).ToList();
        var serial = new BandPacker(rate, 4096);
        var parallel = new BandPacker(rate, 4096) { Parallelism = 16 };
        serial.SetChannels(requests);
        parallel.SetChannels(requests);

        var iq = new byte[2_000_000];
        var samples = new ComplexF[iq.Length / 2];
        long serialTicks = 0, parallelTicks = 0;
        for (int block = 0; block < 12; block++)
        {
            // Odd sizes too, so blocks straddle calls differently from one call to the next
            int n = block % 3 == 2 ? samples.Length - 3_333 : samples.Length;
            air.Fill(iq.AsSpan(0, 2 * n).ToArray());
            ComplexF.ConvertFromHackRfBytes(iq.AsSpan(0, 2 * n), samples.AsSpan(0, n), removeDc: false);
            long t0 = Stopwatch.GetTimestamp();
            serial.Process(samples.AsSpan(0, n));
            long t1 = Stopwatch.GetTimestamp();
            parallel.Process(samples.AsSpan(0, n));
            long t2 = Stopwatch.GetTimestamp();
            if (block > 1)
            {
                serialTicks += t1 - t0;
                parallelTicks += t2 - t1;
            }
            for (int c = 0; c < serial.ChannelCount; c++)
                Assert.True(serial.OutputAt(c).SequenceEqual(parallel.OutputAt(c)), $"channel {c} differs in block {block}");
        }
        // The same blocks went into the spectrum, summed in another order: equal to float rounding
        Assert.Equal(serial.Power.Count, parallel.Power.Count);
        Assert.True(serial.Power.Count > 0);
        for (int i = 0; i < serial.Power.Power.Length; i++)
            Assert.Equal(serial.Power.Power[i], parallel.Power.Power[i], serial.Power.Power[i] * 1e-4f + 1e-12f);
        _log.WriteLine($"Split of 20 MSPS, 15 channels: {(double)serialTicks / parallelTicks:F1}x faster spread over {Environment.ProcessorCount} cores");
    }
}
