using RadioSignal;
using RadioSignal.Adsb;
using RadioSignal.Radios;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Sky Watch's log and what is rebuilt from it.</summary>
public sealed class SkyWatchLogTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long Ms0 = SkyWatchLog.Ms(T0);
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sky-watch-{Guid.NewGuid():N}.db");
    private readonly SkyWatchLog _log;

    public SkyWatchLogTests() => _log = new SkyWatchLog(_path);

    public void Dispose()
    {
        _log.Dispose();
        foreach (string f in new[] { _path, _path + "-wal", _path + "-shm" }) File.Delete(f);
    }

    private static AircraftView Plane(uint key, long version, double lat = 38.5, double lon = -90.2, double? track = 90, int? squawk = 1200,
        int? altitude = 12000, string? callsign = "TEST1") => new(key, key.ToString("X6"), AdsbAddressType.Icao, callsign, "A3", squawk, altitude,
        null, 250.4, track, null, -640, false, null, false, lat, lon, 0, 0, 10, -12.3, true, version, Array.Empty<TrackPoint>(), AdsbLinks.Es1090);

    private void Record(double second, bool simulated, params AircraftView[] aircraft) =>
        _log.Record(new AdsbSnapshot(aircraft, 1, null, null, true, simulated), T0.AddSeconds(second));

    private SkyWatchReplay Replay(double nowSecond = 86_400) => new(_log, () => T0.AddSeconds(nowSecond));

    [Fact]
    public void Logs_steady_flight_sparsely_and_changes_at_once()
    {
        for (int s = 0; s <= 20; s++) Record(s, false, Plane(1, s + 1, lon: -90.2 + s * 0.001));
        Assert.Equal(3, _log.Read(0, long.MaxValue, false).Count);               // 0, 10 and 20 s
        Record(21, false, Plane(1, 30, squawk: 7700));
        Assert.Equal(7700, _log.Read(0, long.MaxValue, false)[^1].Squawk);
        Record(22, false, Plane(1, 31, squawk: 7700, track: 100));
        Assert.Equal(4, _log.Read(0, long.MaxValue, false).Count);               // a turn, but only 1 s on
        Record(23, false, Plane(1, 32, squawk: 7700, track: 100));
        Assert.Equal(5, _log.Read(0, long.MaxValue, false).Count);
        Record(60, false, Plane(1, 32, squawk: 7700, track: 100));               // nothing heard since
        Assert.Equal(5, _log.Read(0, long.MaxValue, false).Count);
    }

    [Fact]
    public void Everything_the_page_shows_survives_the_file()
    {
        var a = Plane(0x1ABCDEF, 5) with { OnGround = null, Emergency = 2, Alert = true, Links = AdsbLinks.Uat978, HasAdsb = false,
            AddressType = AdsbAddressType.TisB, Lat = null, Lon = null, PositionAgeSeconds = null, EstimatedRangeNm = 12.5, HeadingDeg = 359.9 };
        Record(0, false, a);
        var b = Replay().At(Ms0, false).Aircraft.Single();
        Assert.Equal(a with { Hex = "ABCDEF", GroundSpeedKt = 250.4, Version = b.Version, Trail = b.Trail }, b);
    }

    [Fact]
    public void Replay_moves_aircraft_between_logged_positions_and_drops_the_quiet()
    {
        Record(0, false, Plane(1, 1, lat: 38, lon: -90, track: 350, altitude: 10000), Plane(2, 1));
        Record(10, false, Plane(1, 2, lat: 38.1, lon: -90.2, track: 10, altitude: 11000), Plane(2, 1));
        var replay = Replay();

        var mid = replay.At(Ms0 + 5000, false).Aircraft.Single(a => a.Key == 1);
        Assert.Equal(38.05, mid.Lat!.Value, 4);
        Assert.Equal(-90.1, mid.Lon!.Value, 4);
        Assert.Equal(10500, mid.AltitudeFt);
        Assert.Equal(0, (mid.TrackDeg!.Value + 180) % 360 - 180, 3);             // through north, not the long way round
        Assert.Single(mid.Trail);

        Assert.Equal(2, replay.At(Ms0 + 59_000, false).Aircraft.Count);
        Assert.Equal(1u, Assert.Single(replay.At(Ms0 + 65_000, false).Aircraft).Key);
        Assert.Empty(replay.At(Ms0 + 80_000, false).Aircraft);
        Assert.Empty(replay.At(Ms0 - 1, false).Aircraft);                        // backwards too
        Assert.Equal(2, replay.At(Ms0 + 20_000, false).Aircraft.Single(a => a.Key == 1).Trail.Length);
    }

    [Fact]
    public void Replay_near_the_present_sees_what_is_logged_meanwhile()
    {
        double now = 1;
        var replay = new SkyWatchReplay(_log, () => T0.AddSeconds(now));
        Record(0, false, Plane(1, 1));
        Assert.Single(replay.At(Ms0 + 500, false, 600_000).Aircraft);
        Record(4, false, Plane(1, 2, squawk: 7700));
        now = 5;
        Assert.Equal(7700, replay.At(Ms0 + 4500, false, 600_000).Aircraft.Single().Squawk);
    }

    [Fact]
    public void Simulated_traffic_is_kept_apart()
    {
        Record(0, true, Plane(1, 1));
        Assert.False(_log.HasAny(false));
        Assert.True(_log.HasAny(true));
        Assert.Empty(Replay().At(Ms0, false).Aircraft);
        Assert.Single(Replay().At(Ms0, true).Aircraft);
    }

    [Fact]
    public void Timeline_tells_an_empty_sky_from_not_receiving()
    {
        Record(0, false, Plane(1, 1), Plane(2, 1, squawk: 7700));
        Record(60, false);
        Record(180, false, Plane(1, 2));
        var t = _log.Timeline(Ms0, Ms0 + 240_000, 4, false);
        Assert.Equal(new[] { 2, 0, -1, 1 }, t.Counts);
        Assert.Equal(new[] { 0 }, t.Emergencies);
        Assert.Equal(Ms0, t.FirstMs);
        Assert.Equal(Ms0 + 180_000, _log.NextAfter(Ms0 + 1, false));
        Assert.Null(_log.NextAfter(Ms0 + 180_000, false));
    }

    [Fact]
    public void Retention_deletes_the_old_and_is_remembered()
    {
        Record(0, false, Plane(1, 1));
        Record(5 * 86_400, false, Plane(1, 2));
        Assert.Equal(2, _log.Read(0, long.MaxValue, false).Count);
        _log.SetRetention(3, T0.AddDays(5));
        Assert.Single(_log.Read(0, long.MaxValue, false));
        using (var again = new SkyWatchLog(_path)) Assert.Equal(3, again.RetentionDays);

        _log.SetRetention(0, T0.AddDays(50));                                    // off: keeps what there is, adds nothing
        Record(50 * 86_400, false, Plane(1, 3));
        Assert.Single(_log.Read(0, long.MaxValue, false));
        _log.Clear();
        Assert.False(_log.HasAny(false));
    }

    [Fact]
    public void A_file_that_cannot_be_opened_leaves_sky_watch_working()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var log = new SkyWatchLog(folder);                              // a folder, not a file
            Assert.NotNull(log.Error);
            log.Record(new AdsbSnapshot(new[] { Plane(1, 1) }, 1, null, null, true), T0);
            log.SetRetention(3, T0);
            log.Clear();
            Assert.Empty(log.Read(0, long.MaxValue, false));
        }
        finally { Directory.Delete(folder); }
    }

    [Fact]
    public async Task The_service_logs_what_it_receives()
    {
        var pipeline = new RadioPipeline(315, () => null);
        var service = new AdsbService(pipeline, new RadioPipelines(pipeline), log: _log) { Plan = AdsbRadioPlan.One };
        await service.StartAsync(simulate: true);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (_log.Read(0, long.MaxValue, true).Count(r => r.Lat != null) < 5 && DateTime.UtcNow < deadline) await Task.Delay(300);
        await service.StopAsync();
        Assert.True(_log.Read(0, long.MaxValue, true).Count(r => r.Lat != null) >= 5);
        Assert.False(_log.HasAny(false));
    }
}
