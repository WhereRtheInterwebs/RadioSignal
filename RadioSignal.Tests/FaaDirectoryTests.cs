using System.IO.Compression;
using System.Net;
using System.Text;
using RadioSignalUI.Services.FrequencyInfo;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// FAA NASR aviation frequencies: the FRQ CSV is parsed into named positions (tower, approach, centre, weather,
/// navaid), queried by frequency and distance, and fetched once per 28-day cycle.
/// </summary>
public class FaaDirectoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RadioSignalFaaTests_" + Guid.NewGuid().ToString("N"));
    private static readonly GeoPoint Manhattan = new(40.7128, -74.0060);

    public FaaDirectoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // Rows as the FAA publishes them (2026-10-29 cycle), plus a TRACON row with no position and a JFK-area NDB
    private const string Header =
        "\"EFF_DATE\",\"FACILITY\",\"FAC_NAME\",\"FACILITY_TYPE\",\"ARTCC_OR_FSS_ID\",\"CPDLC\",\"TOWER_HRS\",\"SERVICED_FACILITY\",\"SERVICED_FAC_NAME\",\"SERVICED_SITE_TYPE\",\"LAT_DECIMAL\",\"LONG_DECIMAL\",\"SERVICED_CITY\",\"SERVICED_STATE\",\"SERVICED_COUNTRY\",\"TOWER_OR_COMM_CALL\",\"PRIMARY_APPROACH_RADIO_CALL\",\"FREQ\",\"SECTORIZATION\",\"FREQ_USE\",\"REMARK\"";

    private static readonly string Sample = string.Join("\r\n",
        Header,
        "\"2026/10/29\",\"JFK\",\"JOHN F KENNEDY INTL\",\"ATCT\",\"\",\"CPDLC (LOGON KUSA)\",\"24\",\"JFK\",\"JOHN F KENNEDY INTL\",\"AIRPORT\",40.63992805,-73.77869222,\"NEW YORK\",\"NY\",\"US\",\"KENNEDY\",\"NEW YORK\",\"119.1\",\"RWY 04R/22L, 13L/31R\",\"LCL/P\",\"\"",
        "\"2026/10/29\",\"JFK\",\"JOHN F KENNEDY INTL\",\"ATCT\",\"\",\"\",\"24\",\"JFK\",\"JOHN F KENNEDY INTL\",\"AIRPORT\",40.63992805,-73.77869222,\"NEW YORK\",\"NY\",\"US\",\"KENNEDY\",\"NEW YORK\",\"128.725\",\"\",\"D-ATIS\",\"\"",
        "\"2026/10/29\",\"N90\",\"NEW YORK APPROACH CONTROL\",\"TRACON\",\"\",\"\",\"\",\"JFK\",\"JOHN F KENNEDY INTL\",\"AIRPORT\",,,\"NEW YORK\",\"NY\",\"US\",\"\",\"NEW YORK\",\"132.4\",\"\",\"APCH/P DEP/P\",\"\"",
        "\"2026/10/29\",\"00A\",\"TOTAL RF\",\"NON-ATCT\",\"\",\"\",\"\",\"00A\",\"TOTAL RF\",\"HELIPORT\",40.07083333,-74.93361111,\"BENSALEM\",\"PA\",\"US\",\"\",\"\",\"122.9\",\"\",\"CTAF\",\"\"",
        "\"2026/10/29\",\"ABAJO PEAK\",\"ABAJO PEAK\",\"RCAG\",\"ZDV\",\"\",\"\",\"ABAJO PEAK\",\"ABAJO PEAK\",\"RCAG\",37.83916111,-109.46220277,\"\",\"UT\",\"\",\"\",\"\",\"125.675\",\"HIGH\",\"ABAJO PEAK RCAG\",\"\"",
        "\"2026/10/29\",\"01G\",\"\",\"ASOS_AWOS\",\"\",\"\",\"\",\"01G\",\"\",\"AWOS-2\",42.74262222,-78.04690555,\"PERRY\",\"NY\",\"US\",\"\",\"\",\"118.525\",\"\",\"01G AWOS-2\",\"\"",
        "\"2026/10/29\",\"JFK\",\"KENNEDY\",\"NAVAID\",\"\",\"\",\"\",\"JFK\",\"KENNEDY\",\"VOR/DME\",40.63,-73.77,\"NEW YORK\",\"NY\",\"US\",\"\",\"\",\"115.9/106X\",\"\",\"JFK VOR/DME\",\"\"",
        "\"2026/10/29\",\"AA\",\"KENIE\",\"NAVAID\",\"\",\"\",\"\",\"AA\",\"KENIE\",\"NDB\",47.00905216,-96.8151835,\"FARGO\",\"ND\",\"US\",\"\",\"\",\"365.0\",\"\",\"AA NDB\",\"a remark, with a comma\nand a line break\"",
        "\"2026/10/29\",\"XYZ\",\"NOWHERE\",\"TRACON\",\"\",\"\",\"\",\"XYZ\",\"NOWHERE\",\"TRACON\",,,\"\",\"\",\"\",\"\",\"\",\"121.5\",\"\",\"EMERG\",\"\"",
        "");

    [Fact]
    public void Parse_names_positions_and_reads_units()
    {
        var rows = FaaDirectory.Parse(new StringReader(Sample));
        // The TRACON with no position of its own, and nobody to borrow one from, is dropped
        Assert.Equal(8, rows.Count);

        var tower = rows.Single(r => r.FrequencyHz == 119_100_000);
        Assert.Equal("Kennedy Tower", tower.Title);
        Assert.Equal("John F Kennedy Intl (JFK)", tower.FacilityName);
        Assert.Contains("RWY 04R/22L, 13L/31R", tower.Detail); // a quoted comma stays in its field
        Assert.Equal("New York, NY", tower.Place);

        Assert.Equal("Kennedy D-ATIS", rows.Single(r => r.FrequencyHz == 128_725_000).Title);

        // Approach has no position: it borrows the airport's
        var approach = rows.Single(r => r.FrequencyHz == 132_400_000);
        Assert.Equal("New York Approach/Departure", approach.Title);
        Assert.Equal(tower.Site, approach.Site);

        Assert.Equal("Total RF CTAF", rows.Single(r => r.FrequencyHz == 122_900_000).Title);
        Assert.Equal("Denver Center", rows.Single(r => r.FrequencyHz == 125_675_000).Title);
        Assert.Equal("AWOS-2 01G", rows.Single(r => r.FrequencyHz == 118_525_000).Title);
        Assert.Equal("Kennedy VOR/DME (JFK)", rows.Single(r => r.FrequencyHz == 115_900_000).Title);

        // NDBs are listed in kHz; the remark's comma and line break don't split the record
        var ndb = rows.Single(r => r.Title.StartsWith("Kenie"));
        Assert.Equal(365_000, ndb.FrequencyHz);
    }

    [Fact]
    public void Frequency_text_drops_suffixes()
    {
        Assert.Equal(122_100_000, FaaDirectory.ParseFrequency("122.1R"));
        Assert.Equal(112_900_000, FaaDirectory.ParseFrequency("112.9/76X"));
        Assert.Equal(341_000, FaaDirectory.ParseFrequency("341.0", kHz: true));
        Assert.Null(FaaDirectory.ParseFrequency(""));
    }

    [Fact]
    public void Cycles_are_28_days_from_the_anchor()
    {
        Assert.Equal(new DateOnly(2026, 10, 29), FaaDirectory.CycleOn(new DateOnly(2026, 11, 14)));
        Assert.Equal(new DateOnly(2026, 11, 26), FaaDirectory.CycleOn(new DateOnly(2026, 11, 26)));
        Assert.Equal(new DateOnly(2026, 10, 1), FaaDirectory.CycleOn(new DateOnly(2026, 10, 28)));
        Assert.Equal("https://nfdc.faa.gov/webContent/28DaySub/extra/29_Oct_2026_FRQ_CSV.zip", FaaDirectory.Url(new DateOnly(2026, 10, 29)));
    }

    /// <summary>Serves the sample zip for one cycle's URL and 404 for every other, counting requests.</summary>
    private sealed class FakeFaa(string servedUrl, byte[] zip) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(request.RequestUri!.ToString() == servedUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static byte[] SampleZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(zip.CreateEntry("FRQ.csv").Open(), Encoding.Latin1))
            w.Write(Sample);
        return ms.ToArray();
    }

    [Fact]
    public async Task Update_fetches_once_per_cycle_falls_back_a_cycle_and_survives_restart()
    {
        // The current cycle isn't posted yet: the one before it is used
        var previous = FaaDirectory.CurrentCycle.AddDays(-28);
        var faa = new FakeFaa(FaaDirectory.Url(previous), SampleZip());
        var dir = new FaaDirectory(Path.Combine(_dir, "faa"), new HttpClient(faa));
        Assert.Null(dir.LoadedCycle);

        Assert.True(await dir.UpdateAsync());
        Assert.Equal(previous, dir.LoadedCycle);
        Assert.Equal(8, dir.Count);
        Assert.Equal(2, faa.Requests); // current (404), then previous

        // Asking again within the same cycle tries only the newer one, not the one already here, and isn't an error
        Assert.True(await dir.UpdateAsync());
        Assert.Null(dir.Error);
        Assert.Equal(3, faa.Requests);

        // A restart loads from disk with no network
        var restarted = new FaaDirectory(Path.Combine(_dir, "faa"), new HttpClient(faa));
        Assert.Equal(previous, restarted.LoadedCycle);
        Assert.Equal(8, restarted.Count);
        Assert.Equal(3, faa.Requests);

        var near = restarted.Query(119_100_000, 4_000, Manhattan, 150);
        var tower = Assert.Single(near);
        Assert.Equal(FrequencySource.Aviation, tower.Source);
        Assert.Equal("Kennedy Tower", tower.Title);
        Assert.InRange(tower.DistanceKm!.Value, 20, 22); // Manhattan to JFK
        Assert.InRange(tower.BearingDeg!.Value, 105, 120);

        // Out of range or off frequency: nothing
        Assert.Empty(restarted.Query(119_100_000, 4_000, Manhattan, 10));
        Assert.Empty(restarted.Query(119_110_000, 4_000, Manhattan, 150));

        restarted.Remove();
        Assert.Null(restarted.LoadedCycle);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "faa")));
    }

    [Fact]
    public async Task Service_offers_the_airport_on_airband()
    {
        var current = FaaDirectory.CurrentCycle;
        var faa = new FakeFaa(FaaDirectory.Url(current), SampleZip());
        var service = new FrequencyInfoService(Path.Combine(_dir, "svc"), faa);
        service.UpdateSettings(new FrequencyInfoSettings { Latitude = Manhattan.Latitude, Longitude = Manhattan.Longitude });
        await service.UpdateFaaAsync();
        Assert.True(service.Faa.IsCurrent);

        var answer = await service.LookupAsync(FrequencyQuery.FromMHz(119.1, 8.33));
        Assert.Equal("Kennedy Tower", answer.Best!.Title);
        Assert.StartsWith("Kennedy Tower · John F Kennedy Intl (JFK) · 21 km ESE", answer.Summary);

        // Current already: no further request
        int before = faa.Requests;
        await service.UpdateFaaAsync();
        Assert.Equal(before, faa.Requests);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Call_sign_search_finds_faa_facilities_by_identifier_icao_code_or_name()
    {
        var faa = new FakeFaa(FaaDirectory.Url(FaaDirectory.CurrentCycle), SampleZip());
        var service = new FrequencyInfoService(Path.Combine(_dir, "calls"), faa);
        service.UpdateSettings(new FrequencyInfoSettings { Latitude = Manhattan.Latitude, Longitude = Manhattan.Longitude, AllowOnline = false });
        await service.Faa.UpdateAsync();

        // "JFK" and the ICAO "KJFK" both find the airport (tower, D-ATIS, approach) and the JFK VOR, nearest first
        foreach (string q in new[] { "JFK", "kjfk" })
        {
            var results = await CallSignSearch.SearchAsync(service, q);
            Assert.Equal(["John F Kennedy Intl (JFK)", "Kennedy"], results.Select(r => r.Name));
            Assert.All(results, r => Assert.Equal(FrequencySource.Aviation, r.Source));
            Assert.Equal(["Kennedy Tower", "Kennedy D-ATIS", "New York Approach/Departure"], results[0].Frequencies.Select(f => f.Label));
            Assert.Equal(115_900_000, results[1].Frequencies.Single().FrequencyHz);
        }

        // By name: "denver" finds the centre's remote site by its title
        var denver = Assert.Single(await CallSignSearch.SearchAsync(service, "denver"));
        Assert.Equal("Denver Center", denver.Frequencies.Single().Label);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Map_groups_an_airport_into_one_site_and_says_what_is_missing()
    {
        var faa = new FakeFaa(FaaDirectory.Url(FaaDirectory.CurrentCycle), SampleZip());
        var service = new FrequencyInfoService(Path.Combine(_dir, "map"), faa);
        Assert.Null(await FrequencyMap.BuildAsync(service)); // no location yet

        service.UpdateSettings(new FrequencyInfoSettings { Latitude = Manhattan.Latitude, Longitude = Manhattan.Longitude });
        await service.UpdateFaaAsync();
        var map = (await FrequencyMap.BuildAsync(service))!;

        // Within 150 km of Manhattan: JFK (tower, D-ATIS and the approach that borrows its position), the JFK VOR
        // a little apart, and the heliport in Bensalem; Denver Center's site, Perry and Fargo are too far
        var jfk = map.Sites.Single(s => s.Name == "John F Kennedy Intl (JFK)");
        Assert.Equal("aviation", jfk.Kind);
        Assert.Equal(3, jfk.Count);
        Assert.Equal(new[] { 119.1, 128.725, 132.4 }, jfk.Freqs.Select(f => f.MHz));
        Assert.Equal("Kennedy Tower", jfk.Freqs[0].Label);
        Assert.Equal(3, map.Sites.Count);
        Assert.All(map.Sites, s => Assert.InRange(s.Km, 0, 150));

        // Nothing fetched for the map; what's missing is listed
        Assert.Contains("no FCC licence files", map.Notes);
        Assert.Contains("FM stations not fetched yet", map.Notes);
        Assert.Equal(1, faa.Requests);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
