using System;
using System.Linq;
using RadioSignal.Dsp;
using RadioSignal.Models;
using Xunit;

namespace RadioSignal.Tests;

public class DigitalSlicerTraceTests
{
    private const double SampleRateHz = 500_000.0; // 8 MSPS / 16

    // 200 ms envelope: 20 ms silence, then 400 µs marks separated by 200 µs gaps, then silence.
    private static float[] BuildPulseTrain(out int pulseCount)
    {
        int n = (int)(SampleRateHz * 0.200);
        var env = new float[n];
        var rng = new Random(42);
        for (int i = 0; i < n; i++)
            env[i] = 10f + (float)rng.NextDouble();

        int highSamples = 200; // 400 µs
        int lowSamples = 100;  // 200 µs
        int idx = (int)(SampleRateHz * 0.020);
        pulseCount = 0;
        while (idx + highSamples < n - (int)(SampleRateHz * 0.020))
        {
            for (int j = 0; j < highSamples; j++)
                env[idx + j] = 50f + (float)rng.NextDouble();
            idx += highSamples + lowSamples;
            pulseCount++;
        }
        return env;
    }

    private static int CountHighRuns(ChartData[] trace, double highLevel)
    {
        int runs = 0;
        bool prevHigh = false;
        foreach (var pt in trace)
        {
            bool isHigh = Math.Abs(pt.y - highLevel) < 0.01;
            if (isHigh && !prevHigh) runs++;
            prevHigh = isHigh;
        }
        return runs;
    }

    [Fact]
    public void FullDigitalTrace_LongWindow_KeepsShortGapsBetweenPulses()
    {
        var env = BuildPulseTrain(out int expectedPulses);
        var result = new EnvelopeSlicer().ProcessEnvelopeDb(env, SampleRateHz, chartPoints: 600);

        int slicedHighPulses = result.Pulses.Count(p => p.IsHigh);
        Assert.Equal(expectedPulses, slicedHighPulses);

        double highLevel = result.FullDigitalSlicerTrace.Max(p => p.y);
        Assert.Equal(expectedPulses, CountHighRuns(result.FullDigitalSlicerTrace, highLevel));
    }

    [Fact]
    public void BurstDigitalTrace_LongZoomWindow_KeepsShortGapsBetweenPulses()
    {
        var env = BuildPulseTrain(out _);
        var result = new EnvelopeSlicer().ProcessEnvelopeDb(env, SampleRateHz, zoomWindowMs: 200.0, chartPoints: 600);

        double highLevel = result.DigitalSlicerTrace.Max(p => p.y);
        int pulsesInWindow = result.Pulses.Count(p => p.IsHigh &&
            p.StartTimeMs >= result.BurstStartMs && p.EndTimeMs <= result.BurstEndMs);
        Assert.Equal(pulsesInWindow, CountHighRuns(result.DigitalSlicerTrace, highLevel));
    }

    private static bool[] Runs(params (bool High, int Len)[] runs) =>
        runs.SelectMany(r => Enumerable.Repeat(r.High, r.Len)).ToArray();

    private static string Describe(bool[] states)
    {
        var parts = new System.Collections.Generic.List<string>();
        int start = 0;
        for (int i = 1; i <= states.Length; i++)
        {
            if (i == states.Length || states[i] != states[start])
            {
                parts.Add((states[start] ? "H" : "L") + (i - start));
                start = i;
            }
        }
        return string.Join(" ", parts);
    }

    [Theory]
    // 1-sample dropout inside a mark heals back into that mark instead of eating it
    [InlineData("L300 H24 L1 H275 L300", "L300 H300 L300")]
    // Chattering burst shorter than a pulse is removed completely, with no 1-sample spike left behind
    [InlineData("L300 H3 L2 H3 L2 H3 L300", "L613")]
    // 1-sample spike inside a gap is removed without stretching the preceding mark
    [InlineData("L300 H40 L65 H40 L28 H1 L301", "L300 H40 L65 H40 L330")]
    // Valid pulses and gaps at exactly the thresholds are preserved
    [InlineData("L300 H40 L65 H40 L300", "L300 H40 L65 H40 L300")]
    // Short carrier dropout (< notch minimum) is bridged
    [InlineData("L300 H40 L20 H300", "L300 H360")]
    public void SuppressGlitches_HealsShortestRunsFirst(string input, string expected)
    {
        var runs = input.Split(' ').Select(t => (t[0] == 'H', int.Parse(t[1..]))).ToArray();
        var states = Runs(runs);

        EnvelopeSlicer.SuppressGlitches(states, minRunSamples: 40, minLowNotchSamples: 65);

        Assert.Equal(expected, Describe(states));
    }

    [Fact]
    public void DigitalTrace_EdgesAreVerticalSteps()
    {
        var env = BuildPulseTrain(out _);
        var trace = new EnvelopeSlicer().ProcessEnvelopeDb(env, SampleRateHz).FullDigitalSlicerTrace;

        for (int i = 1; i < trace.Length; i++)
        {
            if (trace[i].y != trace[i - 1].y)
                Assert.Equal(trace[i - 1].x, trace[i].x);
        }
    }
}
