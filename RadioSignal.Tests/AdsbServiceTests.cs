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
    public void Gain_finder_resumes_a_remembered_setting_without_sweeping()
    {
        var ladder = AdsbGainFinder.LadderFor(RadioKind.HackRf);
        var f = new AdsbGainFinder(ladder);
        var remembered = ladder[7];
        Assert.True(f.Resume(remembered));
        Assert.Equal(GainFinderPhase.Holding, f.Phase);
        Assert.Equal(remembered, f.Current);
        Assert.True(f.Resumed);

        // Still the best: it is kept through the early check of its neighbours
        var rng = new Random(5);
        Run(f, g => Model(g, remembered.TotalDb), 90, rng);
        Assert.Equal(remembered, f.Current);
        Assert.False(f.Resumed);
        Assert.Empty(f.Trials);  // never swept

        // Not on this radio's ladder (an RTL-SDR setting on a HackRF): sweeps as before
        var g2 = new AdsbGainFinder(ladder);
        Assert.False(g2.Resume(new GainSetting(42.1, 0, false)));
        Assert.Equal(GainFinderPhase.Sweeping, g2.Phase);
    }

    [Fact]
    public void Gain_finder_leaves_a_remembered_setting_that_no_longer_suits()
    {
        var ladder = AdsbGainFinder.LadderFor(RadioKind.HackRf);
        var f = new AdsbGainFinder(ladder);
        f.Resume(ladder[2]);
        // The best is now well above: the first check, a minute in rather than five, moves up
        Run(f, g => Model(g, 70), 80, new Random(6));
        Assert.True(f.Current.TotalDb > ladder[2].TotalDb, $"still at {f.Current}");
    }

    [Fact]
    public void Gain_memory_round_trips_through_its_file()
    {
        string path = Path.Combine(Path.GetTempPath(), $"sky-watch-gains-{Guid.NewGuid():N}.json");
        try
        {
            var a = new AdsbGainMemory(path);
            a.Set("hackrf:123", AdsbLinks.Es1090, new GainSetting(40, 30, true), manual: true);
            a.Set("hackrf:123", AdsbLinks.Uat978, new GainSetting(32, 20, true), manual: false);

            var b = new AdsbGainMemory(path);
            var es = b.Get("hackrf:123", AdsbLinks.Es1090)!;
            Assert.Equal(new GainSetting(40, 30, true), es.Setting);
            Assert.True(es.Manual);
            Assert.False(b.Get("hackrf:123", AdsbLinks.Uat978)!.Manual);
            Assert.Null(b.Get("rtlsdr:1", AdsbLinks.Es1090));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static AircraftView View(uint key, long version, params TrackPoint[] trail) => new(key, key.ToString("X6"),
        AdsbAddressType.Icao, "TEST1", "A3", 7700, 12000, null, 250, 90, null, -640, false, null, false, 38.5, -90.2, 0.5, 0.2,
        10, -12, true, version, trail);

    [Fact]
    public void Packer_sends_only_what_changed()
    {
        var packer = new SkyWatchFramePacker();
        var p1 = new TrackPoint(38.5, -90.2, 12000, 1);
        var p2 = new TrackPoint(38.51, -90.19, 12100, 3);

        var first = packer.Pack(new AdsbSnapshot(new[] { View(1, 5, p1), View(2, 7) }, 7, 38.2, -90.4, false, Simulated: true))!;
        Assert.Equal(1, first[0]);
        Assert.Equal(2 | 4, first[1]);                       // full state, simulated
        Assert.Equal(38.2, BitConverter.ToDouble(first, 2));
        int o = 18;
        Assert.Equal(0, BitConverter.ToUInt16(first, o)); o += 2;    // nothing removed
        Assert.Equal(2, BitConverter.ToUInt16(first, o)); o += 2;    // two aircraft
        Assert.Equal(1u, BitConverter.ToUInt32(first, o));
        var flags = (SkyWatchFramePacker.Flags)BitConverter.ToUInt16(first, o + 4);
        Assert.True(flags.HasFlag(SkyWatchFramePacker.Flags.HasPosition));
        Assert.True(flags.HasFlag(SkyWatchFramePacker.Flags.Emergency));
        Assert.Equal(12000, BitConverter.ToInt32(first, o + 22));
        Assert.Equal(2500, BitConverter.ToUInt16(first, o + 28));   // 250.0 kt × 10
        Assert.Equal(7700, BitConverter.ToUInt16(first, o + 32));
        Assert.Equal("TEST1", System.Text.Encoding.ASCII.GetString(first, o + 37, 8).Trim());
        Assert.True(float.IsNaN(BitConverter.ToSingle(first, o + 49))); // it has a position: no estimated range
        Assert.Equal(1, BitConverter.ToUInt16(first, o + 53));      // one trail point

        // Nothing changed: nothing to send
        Assert.Null(packer.Pack(new AdsbSnapshot(new[] { View(1, 5, p1), View(2, 7) }, 7, 38.2, -90.4, false)));

        // Aircraft 1 moved (one new trail point), aircraft 2 went away
        var next = packer.Pack(new AdsbSnapshot(new[] { View(1, 9, p1, p2) }, 9, 38.2, -90.4, false))!;
        Assert.Equal(0, next[1]);
        o = 18;
        Assert.Equal(1, BitConverter.ToUInt16(next, o)); o += 2;
        Assert.Equal(2u, BitConverter.ToUInt32(next, o)); o += 4;
        Assert.Equal(1, BitConverter.ToUInt16(next, o)); o += 2;
        Assert.Equal(1u, BitConverter.ToUInt32(next, o));
        Assert.Equal(1, BitConverter.ToUInt16(next, o + 53));       // only the new point
        Assert.Equal(38.51f, BitConverter.ToSingle(next, o + 55), 4);
        Assert.Equal(121, BitConverter.ToInt16(next, o + 63));      // hundreds of feet
    }

    [Fact]
    public void Military_blocks_and_range_from_signal()
    {
        Assert.Equal("US military", AdsbAddressInfo.MilitaryBlock(0xAE1234));
        Assert.Null(AdsbAddressInfo.MilitaryBlock(0xA1B2C3)); // a US civil registration

        // Aircraft at known distances, transponders spread ±3 dB around one power: the estimate lands within ±40%
        var rng = new Random(2);
        var cal = new AdsbAddressInfo.RangeCalibration();
        Assert.Null(cal.DistanceNm(-20));
        const double k = 15; // signal at 1 NM
        for (int i = 0; i < 25; i++)
        {
            double d = 5 + rng.NextDouble() * 120;
            cal.Add(k - 20 * Math.Log10(d) + (rng.NextDouble() * 6 - 3), d);
        }
        foreach (double truth in new[] { 8.0, 30, 90 })
        {
            double est = cal.DistanceNm(k - 20 * Math.Log10(truth))!.Value;
            _log.WriteLine($"{truth} NM -> ~{est:F1} NM");
            Assert.InRange(est, truth * 0.7, truth * 1.4);
        }
    }

    [Fact]
    public async Task Service_estimates_range_for_mode_s_only_aircraft()
    {
        var pipeline = new RadioPipeline(315, () => null);
        var service = new AdsbService(pipeline, new RadioPipelines(pipeline)) { Plan = AdsbRadioPlan.One };
        service.SetReference(39.8617, -104.6731);
        await service.StartAsync(simulate: true);
        service.SetReference(39.8617, -104.6731); // the start makes a fresh tracker
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            AdsbSnapshot snap;
            do
            {
                await Task.Delay(500);
                snap = service.Snapshot();
            } while (!snap.Aircraft.Any(a => a.EstimatedRangeNm != null) && DateTime.UtcNow < deadline);
            var modeS = snap.Aircraft.Where(a => a.Lat == null && a.EstimatedRangeNm != null).ToList();
            foreach (var a in modeS) _log.WriteLine($"{a.Hex} {a.Callsign}: ~{a.EstimatedRangeNm:F0} NM");
            Assert.NotEmpty(modeS);
            Assert.All(snap.Aircraft.Where(a => a.Lat != null), a => Assert.Null(a.EstimatedRangeNm));
        }
        finally
        {
            await service.StopAsync();
        }
    }

    [Fact]
    public void Two_receivers_hearing_the_same_message_count_it_once()
    {
        // The same air decoded twice, as two radios with different antennas would: radio 1 misses some messages
        double rate = 4e6;
        var sim = new AdsbFlightSimulator(rate, 38.2, -90.4, aircraft: 12, seed: 3);
        var a = new ModeSDemodulator(rate);
        var b = new ModeSDemodulator(rate);
        var dedup = new MessageDeduplicator();
        var tracker = new AircraftTracker();
        var rng = new Random(1);
        var iq = new byte[(int)(rate * 0.05) * 2];
        int applied = 0, fromA = 0, fromB = 0;
        for (int k = 0; k < 100; k++)
        {
            sim.Fill(iq);
            var got = new List<ModeSMessage>();
            a.Process(iq, m => { m.Receiver = 0; got.Add(m); fromA++; });
            b.Process(iq, m =>
            {
                // Radio 1's antenna misses a third of what radio 0 hears, and hears 10% radio 0 doesn't (simulated
                // by dropping from each side)
                if (rng.NextDouble() < 0.33) return;
                // Radio 1's clock is 20 ms off
                m.TimeSeconds += 0.02;
                m.Receiver = 1;
                got.Add(m);
                fromB++;
            });
            foreach (var m in got)
                if (!dedup.IsDuplicate(m)) { tracker.Process(m); applied++; }
        }
        _log.WriteLine($"radio 0 {fromA}, radio 1 {fromB}, applied {applied}, unique 0: {dedup.UniqueFrom(0)}, unique 1: {dedup.UniqueFrom(1)}");
        Assert.Equal(fromA, applied);              // everything radio 1 heard, radio 0 heard too
        Assert.Equal(fromA, dedup.UniqueFrom(0) + fromB);
        Assert.Equal(0, dedup.UniqueFrom(1));
        Assert.Equal(sim.Aircraft.Count, tracker.Aircraft.Count);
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
        } while ((snap.Aircraft.Count(a => a.Lat != null && a.Callsign != null) < 10 || service.Reception.MessagesPerSecond == 0)
                 && DateTime.UtcNow < deadline);

        // UAT aircraft (one frame a second, the callsign every fourth) take a little longer to fill in
        while (snap.Aircraft.Count(a => (a.Links & AdsbLinks.Uat978) != 0 && a.Lat != null) < 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);
            snap = service.Snapshot();
        }

        _log.WriteLine($"{snap.Aircraft.Count} aircraft, {snap.Aircraft.Count(a => a.Lat != null)} with position, {snap.Aircraft.Count(a => (a.Links & AdsbLinks.Uat978) != 0)} on UAT, {service.Reception.MessagesPerSecond:F0} msg/s, updates {updates}");
        Assert.True(snap.Aircraft.Count(a => a.Lat != null && a.Callsign != null) >= 10);
        Assert.Equal(2, service.Receivers.Count);
        Assert.Contains(service.Receivers, r => r.Link == AdsbLinks.Uat978 && r.Simulated);
        // UAT-only aircraft, heard by the 978 receiver alone, are on the map with positions
        Assert.True(snap.Aircraft.Count(a => a.Links == AdsbLinks.Uat978 && a.Lat != null) >= 3);
        Assert.True(updates >= 3);
        Assert.True(service.Reception.MessagesPerSecond > 20);

        service.RemoveViewer();
        await Task.Delay(300);
        Assert.False(service.IsRunning);
    }
}
