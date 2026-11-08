using System;
using System.Linq;
using RadioSignal.Dsp;
using RadioSignal.Models;
using Xunit;

namespace RadioSignal.Tests;

public class ChartDetailTests
{
    private const double RateHz = 500_000.0; // 2 µs per sample

    // Alternates +30 / -30 every 5 samples (10 µs), like a fast FSK burst
    private static float[] Square(int n) =>
        Enumerable.Range(0, n).Select(i => (i / 5) % 2 == 0 ? 30f : -30f).ToArray();

    [Fact]
    public void MinMaxChart_KeepsEverySample_WhenTheyFit()
    {
        var trace = Square(100);
        var chart = ChartDetail.BuildMinMaxChart(trace, 10, 59, RateHz, 1000);

        Assert.Equal(50, chart.Length);
        Assert.Equal(10 * 0.002, chart[0].x, 6);
        Assert.Equal(trace[10], chart[0].y);
        Assert.Equal(trace[59], chart[^1].y);
    }

    [Fact]
    public void MinMaxChart_KeepsBothExtremesOfEachBucket()
    {
        var chart = ChartDetail.BuildMinMaxChart(Square(10_000), 0, 9_999, RateHz, 200);

        Assert.True(chart.Length <= 200);
        // Every bucket spans several half-periods, so each must show both +30 and -30 (no one-sided zigzag)
        Assert.Equal(chart.Length / 2, chart.Count(p => p.y > 0));
        Assert.Equal(chart.Length / 2, chart.Count(p => p.y < 0));
        Assert.True(chart.Zip(chart.Skip(1)).All(p => p.Second.x >= p.First.x));
    }

    [Fact]
    public void Splice_ReplacesVisibleRangeWithSamples_AndKeepsOverviewOutside()
    {
        var trace = Square(100_000); // 200 ms
        var overview = ChartDetail.BuildMinMaxChart(trace, 0, trace.Length - 1, RateHz, 4000);

        // Zoom to 3.5 ms around 100 ms
        var spliced = ChartDetail.SpliceVisibleDetail(overview, trace, RateHz, 100.0, 103.5);

        Assert.NotSame(overview, spliced);
        Assert.Equal(overview[0].x, spliced[0].x);
        Assert.Equal(overview[^1].x, spliced[^1].x);
        Assert.True(spliced.Zip(spliced.Skip(1)).All(p => p.Second.x >= p.First.x));

        // Inside the visible range there is one point per 2 µs sample
        var inside = spliced.Where(p => p.x >= 100.0 && p.x <= 103.5).ToArray();
        Assert.InRange(inside.Length, 1700, 1800);
    }

    [Fact]
    public void Splice_FollowsShiftedOverview()
    {
        // Like Packet Analyzer Slicer B: the overview is drawn 7.25 ms later than the trace's own time base
        const double shiftMs = 7.25;
        var trace = Square(100_000);
        var overview = ChartDetail.BuildMinMaxChart(trace, 0, trace.Length - 1, RateHz, 4000, xOffsetMs: shiftMs);
        Assert.Equal(shiftMs, overview[0].x, 6);

        var spliced = ChartDetail.SpliceVisibleDetail(overview, trace, RateHz, 100.0, 103.5, xOffsetMs: shiftMs);

        Assert.Equal(overview[0].x, spliced[0].x);
        Assert.Equal(overview[^1].x, spliced[^1].x);
        Assert.True(spliced.Zip(spliced.Skip(1)).All(p => p.Second.x >= p.First.x));
        var inside = spliced.Where(p => p.x >= 100.0 && p.x <= 103.5).ToArray();
        Assert.InRange(inside.Length, 1700, 1800);

        // Each detail point sits at its sample's shifted time
        foreach (var p in inside)
        {
            int idx = (int)Math.Round((p.x - shiftMs) / 0.002);
            Assert.Equal(trace[idx], p.y);
        }
    }

    [Fact]
    public void Splice_ReturnsOverview_WhenAlreadyFullResolution()
    {
        var trace = Square(2_000); // 4 ms: the overview already holds every sample
        var overview = ChartDetail.BuildMinMaxChart(trace, 0, trace.Length - 1, RateHz, 4000);

        Assert.Same(overview, ChartDetail.SpliceVisibleDetail(overview, trace, RateHz, 1.0, 2.0));
        Assert.Same(overview, ChartDetail.SpliceVisibleDetail(overview, null, RateHz, 1.0, 2.0));
    }
}
