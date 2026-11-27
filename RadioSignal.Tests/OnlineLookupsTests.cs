using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using RadioSignalUI.Services.Aircraft;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Sky Watch's online lookups: adsbdb and hexdb answers as those services send them (captured 2026-11-27), asked in
/// order, cached, and left alone when off or when they ask to slow down.
/// </summary>
public class OnlineLookupsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RadioSignalOnlineTests_" + Guid.NewGuid().ToString("N"));

    public OnlineLookupsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string AdsbdbRoute = """
        {"response":{"flightroute":{"callsign":"UAL622","callsign_icao":"UAL622","callsign_iata":"UA622","airline":{"name":"United Airlines","icao":"UAL","iata":"UA","country":"United States","country_iso":"US","callsign":"UNITED"},"origin":{"country_iso_name":"US","country_name":"United States","elevation":125,"iata_code":"LAX","icao_code":"KLAX","latitude":33.9425,"longitude":-118.408,"municipality":"Los Angeles","name":"Los Angeles International Airport"},"destination":{"country_iso_name":"US","country_name":"United States","elevation":672,"iata_code":"ORD","icao_code":"KORD","latitude":41.9786,"longitude":-87.9048,"municipality":"Chicago","name":"Chicago O'Hare International Airport"}}}}
        """;

    private const string AdsbdbAircraft = """
        {"response":{"aircraft":{"type":"737NG 800/W","icao_type":"B738","manufacturer":"Boeing","mode_s":"ABA9E7","registration":"N8501V","registered_owner_country_iso_name":"US","registered_owner_country_name":"United States","registered_owner_operator_flag_code":"SWA","registered_owner":"Southwest Airlines","url_photo":null,"url_photo_thumbnail":null}}}
        """;

    private const string HexdbRoute = """{"flight": "ENY3960", "route": "KCLT-KEVV", "updatetime": 1547555191}""";
    private const string HexdbClt = """{"country_code": "US", "region_name": "North Carolina", "iata": "CLT", "icao": "KCLT", "airport": "Charlotte Douglas International Airport", "latitude": 35.214, "longitude": -80.9431}""";
    private const string HexdbEvv = """{"country_code": "US", "region_name": "Indiana", "iata": "EVV", "icao": "KEVV", "airport": "Evansville Regional Airport", "latitude": 38.037, "longitude": -87.5324}""";

    /// <summary>Answers by URL path; anything not listed is a 404, as these services send for unknown keys.</summary>
    private sealed class FakeWeb : HttpMessageHandler
    {
        public readonly Dictionary<string, (HttpStatusCode Code, string Body)> Pages = new();
        public readonly List<string> Asked = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.Host + request.RequestUri.AbsolutePath;
            lock (Asked) Asked.Add(path);
            var (code, body) = Pages.TryGetValue(path, out var page) ? page : (HttpStatusCode.NotFound, """{"response":"unknown"}""");
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private (AircraftInfoService Service, FakeWeb Web) Make(params string[] enabled)
    {
        var web = new FakeWeb();
        var service = new AircraftInfoService(Path.Combine(_dir, "svc"), web);
        var settings = service.Settings;
        foreach (string id in enabled) settings = settings.WithProvider(id, true);
        service.UpdateSettings(settings);
        return (service, web);
    }

    [Theory]
    [InlineData("UAL622", true)]
    [InlineData("SWA1234", true)]
    [InlineData("BAW12A", true)]
    [InlineData("ual622 ", true)]
    [InlineData("N308LD", false)]
    [InlineData("N12345", false)]
    [InlineData("GEUPT", false)]
    [InlineData(null, false)]
    public void Only_airline_callsigns_have_routes(string? callsign, bool expected) => Assert.Equal(expected, OnlineLookups.HasRoute(callsign));

    [Fact]
    public async Task Everything_is_off_until_turned_on()
    {
        var (service, web) = Make();
        Assert.Null(await service.Online.RouteAsync("UAL622"));
        Assert.Null(await service.Online.AircraftAsync(0xABA9E7));
        Assert.Empty(web.Asked);

        // On, but internet access off: still nothing
        service.UpdateSettings(service.Settings.WithProvider("adsbdb", true) with { AllowOnline = false });
        Assert.Null(await service.Online.RouteAsync("UAL622"));
        Assert.Empty(web.Asked);
    }

    [Fact]
    public async Task An_adsbdb_route_has_airline_airports_and_positions_and_is_cached()
    {
        var (service, web) = Make("adsbdb");
        web.Pages["api.adsbdb.com/v0/callsign/UAL622"] = (HttpStatusCode.OK, AdsbdbRoute);

        var route = await service.Online.RouteAsync("ual622");
        Assert.NotNull(route);
        Assert.Equal("United Airlines", route.Airline);
        Assert.Equal("UA622", route.AirlineIata);
        Assert.Equal(new[] { "KLAX", "KORD" }, route.Stops.Select(s => s.Icao));
        Assert.Equal("LAX", route.Stops[0].Iata);
        Assert.Equal("Chicago", route.Stops[1].City);
        Assert.Equal(41.9786, route.Stops[1].Latitude);
        Assert.Equal("adsbdb", route.Source);

        // Asked again (even from a new instance): the cache answers
        var again = await new AircraftInfoService(Path.Combine(_dir, "svc"), web).Online.RouteAsync("UAL622");
        Assert.Equal("KORD", again!.Stops[1].Icao);
        Assert.Single(web.Asked);
    }

    [Fact]
    public async Task Hexdb_answers_when_adsbdb_does_not_with_its_date_and_airport_names()
    {
        var (service, web) = Make("adsbdb", "hexdb");
        web.Pages["hexdb.io/api/v1/route/icao/ENY3960"] = (HttpStatusCode.OK, HexdbRoute);
        web.Pages["hexdb.io/api/v1/airport/icao/KCLT"] = (HttpStatusCode.OK, HexdbClt);
        web.Pages["hexdb.io/api/v1/airport/icao/KEVV"] = (HttpStatusCode.OK, HexdbEvv);

        var route = await service.Online.RouteAsync("ENY3960");
        Assert.NotNull(route);
        Assert.Equal("hexdb", route.Source);
        Assert.Equal(new[] { "CLT", "EVV" }, route.Stops.Select(s => s.Iata));
        Assert.Equal("Evansville Regional Airport", route.Stops[1].Name);
        Assert.Equal(2019, route.AsOf!.Value.Year);
        Assert.Equal("api.adsbdb.com/v0/callsign/ENY3960", web.Asked[0]);
    }

    [Fact]
    public async Task Online_aircraft_details_are_parsed_and_unknown_ones_are_remembered()
    {
        var (service, web) = Make("adsbdb");
        web.Pages["api.adsbdb.com/v0/aircraft/ABA9E7"] = (HttpStatusCode.OK, AdsbdbAircraft);

        var a = await service.Online.AircraftAsync(0xABA9E7);
        Assert.Equal("N8501V", a!.Registration);
        Assert.Equal("B738", a.IcaoType);
        Assert.Equal("SWA", a.Operator);
        Assert.Equal("Southwest Airlines", a.Owner);

        Assert.Null(await service.Online.AircraftAsync(0x123456));
        Assert.Null(await service.Online.AircraftAsync(0x123456));
        Assert.Equal(2, web.Asked.Count);   // the second "unknown" came from the cache
        Assert.Equal(2, service.Online.CachedCount);

        service.Online.ClearCache();
        Assert.Equal(0, service.Online.CachedCount);
    }

    [Fact]
    public async Task A_failure_is_not_cached_and_shows_in_the_status()
    {
        var (service, web) = Make("adsbdb");
        web.Pages["api.adsbdb.com/v0/callsign/UAL622"] = (HttpStatusCode.InternalServerError, "oops");

        Assert.Null(await service.Online.RouteAsync("UAL622"));
        Assert.Contains("500", service.Online.Status("adsbdb").LastError);

        web.Pages["api.adsbdb.com/v0/callsign/UAL622"] = (HttpStatusCode.OK, AdsbdbRoute);
        Assert.NotNull(await service.Online.RouteAsync("UAL622"));
        Assert.Null(service.Online.Status("adsbdb").LastError);
        Assert.Equal(2, service.Online.Status("adsbdb").RequestsToday);
    }

    [Fact]
    public async Task A_provider_that_asks_to_slow_down_is_paused()
    {
        var (service, web) = Make("adsbdb");
        web.Pages["api.adsbdb.com/v0/callsign/UAL622"] = (HttpStatusCode.TooManyRequests, "slow down");

        Assert.Null(await service.Online.RouteAsync("UAL622"));
        Assert.True(service.Online.Status("adsbdb").PausedUntil > DateTimeOffset.UtcNow.AddMinutes(4));

        // Paused: the next question doesn't reach it
        Assert.Null(await service.Online.RouteAsync("SWA1234"));
        Assert.Single(web.Asked);
    }

    [Fact]
    public async Task The_test_button_reports_what_the_provider_said()
    {
        var (service, web) = Make();
        web.Pages["api.adsbdb.com/v0/callsign/UAL622"] = (HttpStatusCode.OK, AdsbdbRoute);
        web.Pages["api.adsbdb.com/v0/aircraft/A835AF"] = (HttpStatusCode.OK, AdsbdbAircraft.Replace("ABA9E7", "A835AF").Replace("N8501V", "N628TS"));

        string result = await service.Online.TestAsync("adsbdb");
        Assert.Equal("Working: UAL622 LAX→ORD · A835AF is N628TS", result);
        Assert.Equal(0, service.Online.CachedCount); // a test skips the cache
    }
}
