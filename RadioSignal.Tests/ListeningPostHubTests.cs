using System;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.ListeningPost;
using RadioSignal.Radios;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// <see cref="ListeningPostHub"/>: several bands at once, each its own session. Overlapping bands are refused, since
/// one browser connection plays them all by frequency.
/// </summary>
public class ListeningPostHubTests
{
    private static (ListeningPostHub Hub, RadioPipelines Pipelines, RadioRegistry Registry, RadioScheduler Scheduler) Make()
    {
        var registry = new RadioRegistry();
        var scheduler = new RadioScheduler(registry);
        var pipelines = new RadioPipelines(new RadioPipeline(98.0, registry, scheduler, () => null));
        var primary = new ListeningPostService(pipelines, recoverRecordings: false);
        return (new ListeningPostHub(primary, pipelines), pipelines, registry, scheduler);
    }

    [Fact]
    public void BandsThatOverlapAnOpenOne_OrAreOpen_AreRefused()
    {
        var (hub, pipelines, registry, scheduler) = Make();
        using (registry)
        using (scheduler)
        using (pipelines)
        using (hub)
        {
            Assert.Equal("fm", hub.Primary.Band.Id);
            Assert.Contains("already open", hub.WhyNot(ListeningPostBand.FmBroadcast));
            Assert.Null(hub.WhyNot(ListeningPostBand.Airband));
            Assert.Null(hub.WhyNot(ListeningPostBand.FrsGmrs));
            Assert.True(ListeningPostHub.SpanOf(ListeningPostBand.FrsGmrs).Overlaps(ListeningPostHub.SpanOf(ListeningPostBand.UhfBusiness)));
        }
    }

    [Fact]
    public async Task AnAddedBand_RunsInASessionOfItsOwn_AndGoesWhenRemoved()
    {
        var (hub, pipelines, registry, scheduler) = Make();
        using (registry)
        using (scheduler)
        using (pipelines)
        using (hub)
        {
            int changes = 0;
            hub.Changed += () => changes++;
            var air = await hub.AddAsync(ListeningPostBand.Airband, simulate: true);

            Assert.Same(air, Assert.Single(hub.Extra));
            Assert.Equal("air", air.Band.Id);
            Assert.Null(hub.WhyNot(ListeningPostBand.MilitaryAirband)); // 233–253 MHz: clear of 118–137
            Assert.Contains("already open", hub.WhyNot(ListeningPostBand.Airband));
            await Assert.ThrowsAsync<InvalidOperationException>(() => hub.AddAsync(ListeningPostBand.Airband));

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (air.Stations.Count == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(100);
            Assert.NotEmpty(air.Stations);
            Assert.True(air.IsSimulated);
            Assert.Empty(hub.Primary.Stations); // the main band wasn't started

            await hub.RemoveAsync(air);
            Assert.Empty(hub.Extra);
            Assert.False(air.IsRunning);
            Assert.Equal(2, changes);
        }
    }
}
