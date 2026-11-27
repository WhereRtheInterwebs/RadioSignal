using RadioSignal;
using RadioSignal.Adsb;
using RadioSignal.Radios;
using RadioSignalUI.Services;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>The gain finder against a model radio, and the ADS-B service end to end on simulated traffic.</summary>
public class AdsbServiceTests
{
    private readonly ITestOutputHelper _log;
    public AdsbServiceTests(ITestOutputHelper log) => _log = log;

    /// <summary>
    /// A model front end: more gain hears more aircraft until the strong ones clip. Messages per 50 ms block are
    /// Poisson around the model's rate, so the finder has to see past the noise of a real count.
    /// </summary>
    private static (double Rate, double Clip) Model(GainSetting g, double bestTotal)
    {
        double total = g.TotalDb;
        double rate = 200 * Math.Exp(-Math.Pow((total - bestTotal) / 18, 2));
        double clip = total > bestTotal + 8 ? 0.002 * Math.Pow(2, (total - bestTotal - 8) / 3) : 0.0001;
        return (rate, Math.Min(clip, 0.5));
    }

    private static int Poisson(Random rng, double mean)
    {
        double l = Math.Exp(-mean), p = 1;
        int k = 0;
        do { k++; p *= rng.NextDouble(); } while (p > l);
        return k - 1;
    }

    private static void Run(AdsbGainFinder f, Func<GainSetting, (double Rate, double Clip)> model, double seconds, Random rng)
    {
        const double dt = 0.05;
        const long samples = 120_000;
        for (double t = 0; t < seconds; t += dt)
        {
            var (rate, clip) = model(f.Current);
            f.Report(Poisson(rng, rate * dt), (long)(clip * samples), samples, dt);
        }
    }

    [Theory]
    [InlineData(60)]
    [InlineData(74)]
    [InlineData(90)]
    public void Gain_finder_settles_on_the_best_hackrf_setting(double bestTotal)
    {
        var ladder = AdsbGainFinder.LadderFor(RadioKind.HackRf);
        var f = new AdsbGainFinder(ladder);
        Run(f, g => Model(g, bestTotal), 120, new Random(1));
        Assert.Equal(GainFinderPhase.Holding, f.Phase);

        // The ideal pick: the best-scoring rung of the model itself
        var ideal = ladder.MaxBy(g => Model(g, bestTotal).Rate * (Model(g, bestTotal).Clip > f.ClipLimit ? 0.5 : 1));
        _log.WriteLine($"best total {bestTotal}: picked {f.Current} ({f.Current.TotalDb} dB), ideal {ideal} ({ideal.TotalDb} dB); trials {string.Join(", ", f.Trials.Select(t => $"{t.Setting.TotalDb}:{t.MessagesPerSecond:F0}"))}");
        Assert.True(Math.Abs(f.Current.TotalDb - ideal.TotalDb) <= 10, $"picked {f.Current}, ideal {ideal}");
        Assert.True(Model(f.Current, bestTotal).Rate >= Model(ideal, bestTotal).Rate * 0.8);
    }

    [Fact]
    public void Gain_finder_steps_down_when_a_strong_signal_arrives()
    {
        var ladder = AdsbGainFinder.LadderFor(RadioKind.HackRf);
        var f = new AdsbGainFinder(ladder);
        var rng = new Random(2);
        Run(f, g => Model(g, 84), 120, rng);
        var held = f.Current;

        // Something strong nearby: everything at or above the held gain now clips hard
        Run(f, g => (Model(g, 84).Rate, g.TotalDb >= held.TotalDb ? 0.2 : 0.0001), 10, rng);
        Assert.True(f.Current.TotalDb < held.TotalDb, $"still at {f.Current}");
    }

    [Fact]
    public void Gain_finder_in_a_silent_sky_keeps_the_most_gain_that_does_not_clip()
    {
        var ladder = AdsbGainFinder.LadderFor(RadioKind.RtlSdr);
        var f = new AdsbGainFinder(ladder);
        Run(f, g => (0, g.TotalDb > 44 ? 0.05 : 0), 120, new Random(3));
        Assert.Equal(GainFinderPhase.Holding, f.Phase);
        Assert.Equal(42.1, f.Current.LnaDb);
    }

    [Fact]
    public void Gain_finder_moves_when_conditions_change()
    {
        var ladder = AdsbGainFinder.LadderFor(RadioKind.HackRf);
        var f = new AdsbGainFinder(ladder) { RecheckSeconds = 30 };
        var rng = new Random(4);
        Run(f, g => Model(g, 60), 100, rng);
        var first = f.Current;
        // The best gain drifts up (interference gone, say): rechecks walk towards it
        Run(f, g => Model(g, 94), 400, rng);
        _log.WriteLine($"{first} -> {f.Current}");
        Assert.True(f.Current.TotalDb > first.TotalDb);
    }

    [Fact]
    public async Task Service_decodes_simulated_traffic_without_a_radio()
    {
        var pipeline = new RadioPipeline(315, () => null);
        var service = new AdsbService(pipeline, new RadioPipelines(pipeline));
        int updates = 0;
        service.TrafficUpdated += () => Interlocked.Increment(ref updates);

        service.AddViewer();
        await service.StartAsync();
        Assert.True(service.IsRunning);
        Assert.True(service.IsSimulated);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        AdsbSnapshot snap;
        do
        {
            await Task.Delay(500);
            snap = service.Snapshot();
        } while (snap.Aircraft.Count(a => a.Lat != null && a.Callsign != null) < 10 && DateTime.UtcNow < deadline);

        _log.WriteLine($"{snap.Aircraft.Count} aircraft, {snap.Aircraft.Count(a => a.Lat != null)} with position, {service.Reception.MessagesPerSecond:F0} msg/s, updates {updates}");
        Assert.True(snap.Aircraft.Count(a => a.Lat != null && a.Callsign != null) >= 10);
        Assert.True(updates > 4);
        Assert.True(service.Reception.MessagesPerSecond > 20);

        service.RemoveViewer();
        await Task.Delay(300);
        Assert.False(service.IsRunning);
    }
}
