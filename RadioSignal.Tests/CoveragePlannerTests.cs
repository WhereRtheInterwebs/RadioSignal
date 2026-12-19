using System.Linq;
using RadioSignal.ListeningPost;
using RadioSignal.Radios;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// <see cref="CoveragePlanner"/>: a band goes whole to a radio wide enough for it, and is otherwise split into runs of
/// neighbouring channels, one per narrow radio, with what's left over shown as gaps.
/// </summary>
public class CoveragePlannerTests
{
    private static CoverageRadio HackRf(string id = "hackrf:1") => new(id, "HackRF", 20);
    private static CoverageRadio Rtl(string id) => new(id, id, 2.4, 0.85);

    [Fact]
    public void AWideEnoughRadio_TakesTheWholeBandAsDefined()
    {
        var fm = ListeningPostBand.FmBroadcast.Options;
        var plan = CoveragePlanner.Plan(fm, new[] { Rtl("rtlsdr:1"), HackRf() });

        var segment = Assert.Single(plan.Segments);
        Assert.Equal("hackrf:1", segment.RadioId);
        Assert.Same(fm, segment.Options);
        Assert.True(plan.IsComplete);
    }

    [Fact]
    public void FmOverThreeRtls_IsThreeRunsOfChannels_EachTunedBetweenChannels_AndTheRestAGap()
    {
        var fm = ListeningPostBand.FmBroadcast.Options;
        var plan = CoveragePlanner.Plan(fm, new[] { Rtl("rtlsdr:1"), Rtl("rtlsdr:2"), Rtl("rtlsdr:3") });

        Assert.Equal(3, plan.Segments.Count);
        double usable = 2.4 * 0.85;
        foreach (var s in plan.Segments)
        {
            Assert.True(s.Covers.WidthMHz <= usable + 1e-9, $"{s.Covers} wider than {usable}");
            Assert.Equal(2.4, s.Options.SampleRateMHz);
            var channels = s.Options.ChannelsMHz!;
            Assert.All(channels, c => Assert.True(s.Covers.Contains(c)));
            // Tuned halfway between two of its channels: the DC spike on none
            Assert.DoesNotContain(channels, c => System.Math.Abs(c - s.Options.CenterFrequencyMHz) < 0.05);
            Assert.True(s.Covers.HighMHz <= s.Options.CenterFrequencyMHz + 1.2 && s.Covers.LowMHz >= s.Options.CenterFrequencyMHz - 1.2);
        }
        // Neighbouring runs, no channel twice
        var all = plan.Segments.SelectMany(s => s.Options.ChannelsMHz!).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal(88.1, all.Min(), 6);
        // The rest of the band is a gap, up to 107.9
        var gap = Assert.Single(plan.Gaps);
        Assert.Equal(107.9 + 0.1, gap.HighMHz, 6);
        Assert.False(plan.IsComplete);
        // The bin width stays the band's
        Assert.True(plan.Segments[0].Options.FftSize * 1.0 / 2.4 >= fm.FftSize / fm.SampleRateMHz);
    }

    [Fact]
    public void EnoughNarrowRadios_CoverTheWholeBand()
    {
        var frs = ListeningPostBand.FrsGmrs.Options;
        var radios = Enumerable.Range(1, 6).Select(i => Rtl($"rtlsdr:{i}")).ToList();
        var plan = CoveragePlanner.Plan(frs, radios);

        Assert.True(plan.IsComplete, string.Join(", ", plan.Gaps));
        var covered = plan.Segments.SelectMany(s => s.Options.ChannelsMHz!).OrderBy(c => c).ToList();
        Assert.Equal(ListeningPostEngine.ChannelList(frs), covered);
    }

    [Fact]
    public void ABandNarrowerThanItsRate_FitsOneRtl_WhenItsChannelsDo()
    {
        // 10 m FM: 29.52-29.68 MHz, set to 2 MSPS. An RTL samples that fast: the band is taken whole.
        var tenMeters = ListeningPostBand.TenMetersFm.Options;
        var plan = CoveragePlanner.Plan(tenMeters, new[] { Rtl("rtlsdr:1") });
        Assert.Same(tenMeters, Assert.Single(plan.Segments).Options);
    }

    [Fact]
    public void NoRadio_LeavesTheWholeBandAGap()
    {
        var plan = CoveragePlanner.Plan(ListeningPostBand.FmBroadcast.Options, System.Array.Empty<CoverageRadio>());
        Assert.Empty(plan.Segments);
        Assert.Single(plan.Gaps);
    }

    [Fact]
    public void ForSegment_CopiesEveryOptionButTheTuning()
    {
        var band = ListeningPostBand.Airband.Options;
        var copy = band.With(120.0, 2.4, 1024, 2.0, new[] { 119.9, 120.1 });
        Assert.Equal(120.0, copy.CenterFrequencyMHz);
        Assert.Equal(new[] { 119.9, 120.1 }, copy.ChannelsMHz);
        Assert.Equal(band.Modulation, copy.Modulation);
        Assert.Equal(band.ChannelBandwidthKHz, copy.ChannelBandwidthKHz);
        Assert.Equal(band.AudioBandwidthKHz, copy.AudioBandwidthKHz);
        Assert.Equal(band.OccupiedWidthKHz, copy.OccupiedWidthKHz);
        Assert.Equal(band.DetectIntervalSeconds, copy.DetectIntervalSeconds);
    }

    [Fact]
    public void ASegmentMoved_TakesTheChannelsFromWhereItWasDropped_TunedBetweenTwo()
    {
        var fm = ListeningPostBand.FmBroadcast.Options;
        var moved = CoveragePlanner.PlaceAt(fm, "rtlsdr:1", "RTL", 2.4, 0.85, 100.03, System.Array.Empty<double>());

        Assert.NotNull(moved);
        Assert.Equal(100.0, moved!.Covers.LowMHz, 6);
        Assert.Equal(10, moved.Options.ChannelsMHz!.Count);
        Assert.Equal(102.0, moved.Covers.HighMHz, 6);
        Assert.DoesNotContain(moved.Options.ChannelsMHz!, c => System.Math.Abs(c - moved.Options.CenterFrequencyMHz) < 0.05);
        Assert.Equal(2.4, moved.Options.SampleRateMHz);
    }

    [Fact]
    public void ASegmentDroppedAtTheTop_StaysInsideTheBand_AsWide()
    {
        var fm = ListeningPostBand.FmBroadcast.Options;
        var moved = CoveragePlanner.PlaceAt(fm, "rtlsdr:1", "RTL", 2.4, 0.85, 107.5, System.Array.Empty<double>())!;

        Assert.Equal(108.0, moved.Covers.HighMHz, 6);
        Assert.Equal(10, moved.Options.ChannelsMHz!.Count);
    }

    [Fact]
    public void ASegmentMovedOntoAnother_LeavesItItsChannels()
    {
        var fm = ListeningPostBand.FmBroadcast.Options;
        var plan = CoveragePlanner.Plan(fm, new[] { Rtl("rtlsdr:1"), Rtl("rtlsdr:2") });
        var first = plan.Segments[0];
        // The second radio dropped half over the first
        var moved = CoveragePlanner.PlaceAt(fm, "rtlsdr:2", "rtlsdr:2", 2.4, 0.85, first.Covers.LowMHz + 1, first.Options.ChannelsMHz!)!;

        Assert.DoesNotContain(moved.Options.ChannelsMHz!, c => first.Options.ChannelsMHz!.Contains(c));
        Assert.True(moved.Covers.LowMHz >= first.Covers.HighMHz - 1e-9);
        // Dropped wholly on it: nowhere to go
        Assert.Null(CoveragePlanner.PlaceAt(fm, "rtlsdr:2", "rtlsdr:2", 2.4, 0.85, first.Covers.LowMHz, first.Options.ChannelsMHz!));
    }

    [Fact]
    public void Gaps_AreTheChannelsNoSegmentHas_OnEitherSide()
    {
        var fm = ListeningPostBand.FmBroadcast.Options;
        var plan = CoveragePlanner.Plan(fm, new[] { Rtl("rtlsdr:1") });
        Assert.Equal(plan.Gaps, CoveragePlanner.Gaps(fm, plan.Segments.Select(s => s.Options)));

        var moved = CoveragePlanner.PlaceAt(fm, "rtlsdr:1", "RTL", 2.4, 0.85, 100.0, System.Array.Empty<double>())!;
        var gaps = CoveragePlanner.Gaps(fm, new[] { moved.Options });
        Assert.Equal(2, gaps.Count);
        Assert.Equal(88.0, gaps[0].LowMHz, 6);
        Assert.Equal(100.0, gaps[0].HighMHz, 6);
        Assert.Equal(102.0, gaps[1].LowMHz, 6);
        Assert.Equal(108.0, gaps[1].HighMHz, 6);
    }
}
