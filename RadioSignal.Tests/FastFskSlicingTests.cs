using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal;
using RadioSignal.Dsp;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Fast NRZ FSK (bits far shorter than the default 80 µs glitch filter and 18 µs post-discriminator smoothing) must be
/// sliced bit-exactly, not merged into a few long blocks.
/// </summary>
public class FastFskSlicingTests
{
    private const int BitUs = 12; // 83.3 kbit/s: 6 samples per bit at the default 500 kSPS decimated rate

    /// <summary>Run lengths in bits: a 1010 preamble, then pseudo-random data with runs of 1-6 bits.</summary>
    private static List<int> BuildRunsInBits()
    {
        var runs = Enumerable.Repeat(1, 48).ToList();
        var rng = new Random(1234);
        for (int i = 0; i < 120; i++)
        {
            int r = rng.NextDouble() switch { < 0.55 => 1, < 0.75 => 2, < 0.87 => 3, < 0.94 => 4, < 0.98 => 5, _ => 6 };
            runs.Add(r);
        }
        return runs;
    }

    [Fact]
    public void FastFsk_IsSlicedBitExact_WithDefaultGlitchFilter()
    {
        var runs = BuildRunsInBits();
        var pipeline = new RadioPipeline(915.0, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        Assert.Equal(80.0, pipeline.DsoSettings.MinPulseWidthUs);

        var frame = pipeline.InjectSyntheticBurst(
            runs.Select(r => r * BitUs),
            "80k FSK",
            carrierOffsetKHz: 15.0,
            noiseStdDev: 1.5,
            repeats: 1,
            isFsk: true,
            fskDeviationKHz: 40.0,
            leadInMs: 1.0,
            leadOutMs: 2.0);

        var slicer = frame.Slicer;
        Assert.InRange(slicer.FskSymbolUs, BitUs - 0.6, BitUs + 0.6);

        // Interior pulses (the first and last can be cut by the carrier edges) must each be a whole number of bits
        var pulses = slicer.Pulses;
        var interior = pulses.Skip(1).Take(pulses.Length - 2).ToArray();
        Assert.InRange(interior.Length, runs.Count - 6, runs.Count + 2);
        foreach (var p in interior)
        {
            double bits = p.DurationUs / BitUs;
            Assert.True(Math.Abs(bits - Math.Round(bits)) < 0.35, $"pulse {p.DurationUs:F1} µs is not a whole number of {BitUs} µs bits");
        }

        // The run pattern comes through: compare bit counts over the data section
        var slicedBits = interior.Select(p => (int)Math.Round(p.DurationUs / BitUs)).ToArray();
        // (best alignment: which run the first interior pulse is depends on the carrier edges)
        int matched = Enumerable.Range(0, 5)
            .Max(offset => slicedBits.Zip(runs.Skip(offset)).Count(z => z.First == z.Second));
        Assert.True(matched >= slicedBits.Length * 0.9, $"only {matched}/{slicedBits.Length} runs matched");
    }

    [Fact]
    public void SlowFsk_KeepsDefaultSlicing()
    {
        var prep = SignalGeneratorHelper.PrepareSignal("FSK_Manchester", "0xA5C30F");
        var pipeline = new RadioPipeline(433.92, () => null);
        pipeline.DsoSettings.DemodulationMode = DemodulationMode.FmFsk;
        var frame = pipeline.InjectSyntheticBurst(
            prep.Timings, "slow FSK", carrierOffsetKHz: 0.0, noiseStdDev: 0.8, repeats: 1,
            isFsk: true, fskDeviationKHz: 30.0, leadInMs: 1.0, leadOutMs: 5.0);

        Assert.Equal(0.0, frame.Slicer.FskSymbolUs);
    }
}
