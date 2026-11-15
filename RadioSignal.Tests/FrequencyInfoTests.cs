using System.IO.Compression;
using System.Net;
using System.Text;
using RadioSignalUI.Services.FrequencyInfo;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Frequency information: the offline band plan names channels and bands; ULS licence files are imported for a
/// region and queried by frequency and distance; the FCC broadcast lists are parsed and cached so the FCC sees one
/// request per service and place, none when offline, and no retry storm after a failure.
/// </summary>
public class FrequencyInfoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RadioSignalFreqInfoTests_" + Guid.NewGuid().ToString("N"));

    private static readonly GeoPoint Manhattan = new(40.7128, -74.0060);

    public FrequencyInfoTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- geometry -------------------------------------------------------------------------------------------

    [Fact]
    public void Distance_bearing_and_dms_match_known_values()
    {
        var losAngeles = new GeoPoint(34.0522, -118.2437);
        Assert.InRange(Manhattan.DistanceKm(losAngeles), 3925, 3950);
        Assert.InRange(Manhattan.BearingTo(losAngeles), 270, 280);
        Assert.Equal("SW", GeoPoint.Compass(225));
        Assert.Equal("N", GeoPoint.Compass(359));
        Assert.Equal(-73.98958, GeoPoint.FromDms("73", "59", "22.5", "W")!.Value, 4);
        Assert.Null(GeoPoint.FromDms("", "1", "2", "N"));
    }

    // ---- band plan ------------------------------------------------------------------------------------------

    [Fact]
    public void Band_plan_names_channels_and_flags_federal_and_unlicensed()
    {
        var ch16 = BandPlan.Lookup(156.800);
        Assert.Equal("Marine ch 16", ch16[0].Title);
        Assert.Contains("Distress", ch16[0].Detail);
        Assert.Contains(ch16, m => m.Title == "VHF marine");

        var wx = BandPlan.Lookup(162.550)[0];
        Assert.Equal("NOAA WX1", wx.Title);
        Assert.True(wx.Federal);

        var cb19 = BandPlan.Lookup(27.185, 8)[0];
        Assert.Equal("CB ch 19", cb19.Title);
        Assert.True(cb19.Unlicensed);

        var ism = BandPlan.Lookup(915.0, 500);
        Assert.Equal("902–928 MHz ISM", ism[0].Title);
        Assert.True(ism[0].Unlicensed);

        // 5 kHz off a 25 kHz marine channel still names it; 20 kHz off doesn't
        Assert.Equal("Marine ch 16", BandPlan.Lookup(156.805)[0].Title);
        Assert.NotEqual("Marine ch 16", BandPlan.Lookup(156.820)[0].Title);
    }

    [Fact]
    public void Tv_channels_map_both_ways_and_broadcast_services_are_found()
    {
        Assert.Equal(2, BandPlan.TvChannelAt(57));
        Assert.Equal(7, BandPlan.TvChannelAt(177));
        Assert.Equal(36, BandPlan.TvChannelAt(605));
        Assert.Equal(602, BandPlan.TvChannelLowMHz(36));
        Assert.Null(BandPlan.TvChannelLowMHz(37));
        Assert.Equal(BroadcastService.Fm, BandPlan.BroadcastServiceFor(101.1));
        Assert.Equal(BroadcastService.Am, BandPlan.BroadcastServiceFor(0.570));
        Assert.Equal(BroadcastService.Tv, BandPlan.BroadcastServiceFor(500));
        Assert.Null(BandPlan.BroadcastServiceFor(156.8));
    }

    // ---- ULS ------------------------------------------------------------------------------------------------

    /// <summary>A ULS zip in the FCC's layout: two active coast licences in NY/NJ, one in Seattle, one cancelled.</summary>
    private string WriteUlsZip()
    {
        string path = Path.Combine(_dir, "l_coast.zip");
        if (File.Exists(path))
            return path;
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, params string[] lines)
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.Latin1);
            foreach (string line in lines)
                w.Write(line + "\r\n");
        }
        Add("HD.dat",
            "HD|100|||KEJ238|A|MC|08/21/2023|09/14/2033||||||||||||||||||||N||||||||||||||10/12/2023|10/12/2023|||||||||||||||",
            "HD|101|||WQZ244|A|MC|08/21/2023|09/14/2033||||||||||||||||||||N||||||||||||||10/12/2023|10/12/2023|||||||||||||||",
            "HD|102|||KA2250|A|AF|08/21/2023|09/14/2033||||||||||||||||||||N||||||||||||||10/12/2023|10/12/2023|||||||||||||||",
            "HD|103|||WOLD01|C|MC|08/21/2003|09/14/2013||||||||||||||||||||N||||||||||||||10/12/2003|10/12/2003|||||||||||||||");
        Add("EN.dat",
            "EN|100|||KEJ238|L|L00001|CITY OF NEW YORK||||||||1 Centre St|New York|NY|10007||||0001|G||||||",
            "EN|101|||WQZ244|L|L00002|Donjon Marine Co., Inc.||||||||1 Pier|Newark|NJ|07105||||0002|G||||||",
            "EN|102|||KA2250|L|L00003|Port of Seattle||||||||1 Way|Seattle|WA|98101||||0003|G||||||",
            "EN|103|||WOLD01|L|L00004|Gone Away LLC||||||||1 Way|New York|NY|10001||||0004|G||||||");
        Add("LO.dat",
            "LO|100|||KEJ238||F|T|1||||NEW YORK|NEW YORK|NY|||Y||40|40|0.0|N|74|1|0.0|W|||||||||N||||||||||||||",
            "LO|101|||WQZ244||F|T|1||||NEWARK|ESSEX|NJ|||Y||40|42|0.0|N|74|9|0.0|W|||||||||N||||||||||||||",
            "LO|102|||KA2250||F|T|1||||Seattle|KING|WA|5.0|P|Y||47|26|36.0|N|122|18|11.0|W|||||||||N||||||KSEA|||75||||||",
            "LO|103|||WOLD01||F|T|1||||NEW YORK|NEW YORK|NY|||Y||40|45|0.0|N|73|59|0.0|W|||||||||N||||||||||||||");
        Add("FR.dat",
            "FR|100|||KEJ238||1|1|FCU1||156.80000000|||||50.000|||||||||||1|||09/14/1993",
            "FR|100|||KEJ238||1|2|FCU1||156.80000000|||||50.000|||||||||||1|||09/14/1993",
            "FR|100|||KEJ238||1|1|FCU1||156.45000000|||||50.000|||||||||||1|||09/14/1993",
            "FR|101|||WQZ244||1|1|FCU1||156.80000000|||||25.000|||||||||||1|||09/14/1993",
            "FR|102|||KA2250||1|1|FA1||156.80000000|||||10.000|||||||||||1|||09/14/1993",
            "FR|103|||WOLD01||1|1|FCU1||156.80000000|||||50.000|||||||||||1|||09/14/1993");
        Add("EM.dat",
            "EM|100|||KEJ238|1|1|156.80000000||16K0F3E|||1|||1",
            "EM|100|||KEJ238|1|1|156.80000000||16K0G2B|||1|||1");
        return path;
    }

    [Fact]
    public void Uls_import_keeps_active_licences_in_the_region_and_queries_nearest_first()
    {
        var store = new UlsStore(Path.Combine(_dir, "uls.db"));
        var status = store.Import("coast", WriteUlsZip(), Manhattan, radiusKm: 100, zipModified: null);

        // Seattle is outside the region and WOLD01 is cancelled: 3 rows (KEJ238 ×2 frequencies, WQZ244 ×1)
        Assert.Equal(3, status.Rows);
        Assert.Equal(2, status.Licences);

        var hits = store.Query(156_800_000, 6_250, Manhattan, radiusKm: 50);
        Assert.Equal(["KEJ238", "WQZ244"], hits.Select(h => h.CallSign!).ToArray());
        var kej = hits[0];
        Assert.Equal("CITY OF NEW YORK", kej.Licensee);
        Assert.Equal("New York, NY", kej.Place);
        Assert.Equal(50.0, kej.PowerWatts);
        Assert.Equal("16K0F3E 16K0G2B", kej.Emission);
        Assert.Contains("Marine coast", kej.Service);
        Assert.InRange(kej.DistanceKm!.Value, 3, 6);

        // Off-frequency and out-of-range queries find nothing
        Assert.Empty(store.Query(157_100_000, 6_250, Manhattan, 50));
        Assert.Empty(store.Query(156_800_000, 6_250, new GeoPoint(30, -90), 50));

        // A second import replaces, not adds; removing empties
        store.Import("coast", WriteUlsZip(), Manhattan, 100, null);
        Assert.Equal(2, store.Query(156_800_000, 6_250, Manhattan, 50).Count);
        Assert.Single(store.Files());
        store.Remove("coast");
        Assert.Empty(store.Query(156_800_000, 6_250, Manhattan, 50));
        Assert.Empty(store.Files());
    }

    // ---- broadcast ------------------------------------------------------------------------------------------

    private const string FmSample =
        "|WBGO        |88.3  MHz |FM |202 |DA  |H                   |B1 |-  |LIC    |NEWARK                   |NJ |US |BLED-20111213ABV    |2.5    kW |2.5    kW |269.2   |269.2   |48699      |N |40 |45 |22.4  |W |73  |59 |10.5  |NEWARK PUBLIC RADIO, INC.                                                   |   5.11 km |   3.17 mi | 19.10 deg |284.   m|284.0  m|-         |0.      |1238745 |       m|201112131 |e244b05bc31d4e27aab2c1b6063ebeb7   |3a0954348c804bc69082c1b6063ebeb7   |\n" +
        "|WSIA        |88.9  MHz |FM |205 |ND  |                    |D  |-  |LIC    |STATEN ISLAND            |NY |US |BLED-19810909AB     |0.011  kW |0.011  kW |192.0   |192.0   |65557      |N |40 |35 |51.3  |W |74  |6  |51.5  |THE COLLEGE OF STATEN ISLAND                                                |  15.73 km |   9.77 mi |215.51 deg |198.   m|198.0  m|-         |-       |-       |       m|198109091 |4bb01230470b417ca7a0c1b6063ebeb7   |b2bb4a99fcef4ddca42fc1b6063ebeb7   |\n" +
        "|W204XX      |88.3  MHz |FX |202 |ND  |                    |D  |-  |LIC    |NEWARK                   |NJ |US |BLFT-1               |0.010  kW |0.010  kW |50.0    |50.0    |999999     |N |40 |43 |0.0   |W |74  |0  |0.0   |TRANSLATOR CO                                                               |   2.00 km |   1.20 mi | 19.10 deg |284.   m|284.0  m|-         |0.      |1238745 |       m|201112131 |e244b05bc31d4e27aab2c1b6063ebeb7   |3a0954348c804bc69082c1b6063ebeb7   |\n" +
        "|WAPP        |88.5  MHz |FM |203 |ND  |                    |A  |-  |APP    |NEWARK                   |NJ |US |BNPED-1              |1.0    kW |1.0    kW |50.0    |50.0    |888888     |N |40 |43 |0.0   |W |74  |0  |0.0   |APPLICANT                                                                   |   2.00 km |   1.20 mi | 19.10 deg |284.   m|284.0  m|-         |0.      |1238745 |       m|201112131 |e244b05bc31d4e27aab2c1b6063ebeb7   |3a0954348c804bc69082c1b6063ebeb7   |\n";

    private const string AmSample =
        "|WMCA        |570   kHz |AM |    |UNL |Unlimited           |B  |-  |LIC    |NEW YORK                 |NY |US |BMML-20131018AIX       |5.0    kW |Directional|A       |-       |58626      |N |40 |45 |10.4  |W |74  |6  |13.5  |SALEM MEDIA OF MASSACHUSETTS, LLC                                           |   9.36 km |   5.81 mi |298.50 deg |1581209   |9566e6a843d943c6adcdc1b6063ebeb7   |678b527fd3fe4791a171c1b6063ebeb7   |\n" +
        "|WMCA        |570   kHz |AM |    |DAY |Daytime             |B  |-  |LIC    |NEW YORK                 |NY |US |BMML-20131018AIX       |5.0    kW |Directional|A       |-       |58626      |N |40 |45 |10.4  |W |74  |6  |13.5  |SALEM MEDIA OF MASSACHUSETTS, LLC                                           |   9.36 km |   5.81 mi |298.50 deg |1581209   |9566e6a843d943c6adcdc1b6063ebeb7   |cac7ed86f3a0437092fbc1b6063ebeb7   |\n";

    private const string TvSample =
        "|W02CY-D     |-         |LPD|2   |DA  |-                   |-  |-  |LIC    |NEW YORK                 |NY |US |             0000178220|.5     kW |-         |0.0     |-       |130477     |N |40 |45 |8.1   |W |73  |58 |2.1   |HC2 STATION GROUP, INC.                                                     |   5.48 km |   3.40 mi |    36.71 deg |274.9  m|          |-         |0.        |1268297   |265.5   |178220    |45 |25076ff37dda7617017de814c4431cd0   |25076ff37dda7617017de814c5531cd8   |\n";

    [Fact]
    public void Broadcast_lists_parse_licensed_stations_only()
    {
        var fm = BroadcastDirectory.Parse(BroadcastService.Fm, FmSample);
        Assert.Equal(["WBGO", "WSIA", "W204XX"], fm.Select(s => s.Call).ToArray());
        Assert.Equal(88_300_000, fm[0].FrequencyHz);
        Assert.Equal(2.5, fm[0].PowerKw);
        Assert.Equal("NEWARK PUBLIC RADIO, INC.", fm[0].Licensee);
        Assert.Equal(40.75622, fm[0].Site.Latitude, 4);
        Assert.Equal(-73.98625, fm[0].Site.Longitude, 4);

        var am = BroadcastDirectory.Parse(BroadcastService.Am, AmSample);
        Assert.Single(am); // day and night folded
        Assert.Equal(570_000, am[0].FrequencyHz);

        var tv = BroadcastDirectory.Parse(BroadcastService.Tv, TvSample);
        Assert.Equal(2, tv[0].TvChannel);
        Assert.Equal(57_000_000, tv[0].FrequencyHz);
        Assert.Equal("W02CY", tv[0].BaseCall);
    }

    [Fact]
    public void Query_url_uses_whole_seconds_and_hemispheres()
    {
        string url = BroadcastDirectory.QueryUrl(BroadcastService.Fm, new GeoPoint(40.1, -74.0), 150);
        Assert.Contains("/fmq?list=4", url);
        Assert.Contains("NS=N&dlat2=40&mlat2=6&slat2=0", url);
        Assert.Contains("EW=W&dlon2=74&mlon2=0&slon2=0", url);
        Assert.Contains("dist=150", url);
    }

    [Fact]
    public void Ranking_prefers_the_rds_call_then_the_strong_local_station()
    {
        var stations = BroadcastDirectory.Parse(BroadcastService.Fm, FmSample);
        var plain = FrequencyInfoService.RankBroadcast(stations, FrequencyQuery.FromMHz(88.3, 200), Manhattan).ToList();
        Assert.Equal(["WBGO", "W204XX"], plain.Select(m => m.CallSign!).ToArray()); // 2.5 kW beats a 10 W translator

        var hinted = FrequencyInfoService.RankBroadcast(stations, FrequencyQuery.FromMHz(88.3, 200, callSignHint: "W204XX"), Manhattan).ToList();
        Assert.Equal("W204XX", hinted[0].CallSign);
        Assert.True(hinted[0].CallSignMatched);
        Assert.Equal("FM translator · NEWARK, NJ", hinted[0].Detail);
    }

    /// <summary>Answers every request with the FM sample (or fails), counting them.</summary>
    private sealed class FakeFcc : HttpMessageHandler
    {
        public int Requests;
        public bool Fail;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(Fail
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(FmSample) });
        }
    }

    [Fact]
    public async Task Broadcast_cache_sends_one_request_per_place_and_none_offline()
    {
        var fcc = new FakeFcc();
        var dir = new BroadcastDirectory(Path.Combine(_dir, "bc"), new HttpClient(fcc));

        // Offline with nothing cached: nothing sent, nothing known
        Assert.Empty(await dir.StationsAsync(BroadcastService.Fm, Manhattan, 150, allowOnline: false));
        Assert.Equal(0, fcc.Requests);

        // First lookup fetches; later ones, and nearby places (same 0.1° cell), come from the cache
        Assert.Equal(3, (await dir.StationsAsync(BroadcastService.Fm, Manhattan, 150, allowOnline: true)).Count);
        await dir.StationsAsync(BroadcastService.Fm, Manhattan, 150, allowOnline: true);
        await dir.StationsAsync(BroadcastService.Fm, new GeoPoint(40.71, -74.01), 150, allowOnline: true);
        Assert.Equal(1, fcc.Requests);

        // A new instance (app restart) reads the disk cache, even offline
        var restarted = new BroadcastDirectory(Path.Combine(_dir, "bc"), new HttpClient(fcc));
        Assert.Equal(3, (await restarted.StationsAsync(BroadcastService.Fm, Manhattan, 150, allowOnline: false)).Count);
        Assert.Equal(1, fcc.Requests);
    }

    [Fact]
    public async Task Broadcast_failure_backs_off_instead_of_retrying()
    {
        var fcc = new FakeFcc { Fail = true };
        var dir = new BroadcastDirectory(Path.Combine(_dir, "bc"), new HttpClient(fcc));
        Assert.Empty(await dir.StationsAsync(BroadcastService.Fm, Manhattan, 150, allowOnline: true));
        Assert.Empty(await dir.StationsAsync(BroadcastService.Fm, Manhattan, 150, allowOnline: true));
        Assert.Equal(1, fcc.Requests);
    }

    // ---- the service ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Service_merges_band_plan_and_licences_and_answers_offline_without_a_location()
    {
        var fcc = new FakeFcc();
        var service = new FrequencyInfoService(Path.Combine(_dir, "svc"), fcc);

        // No location: band plan only, no network
        var bare = await service.LookupAsync(FrequencyQuery.FromMHz(156.8));
        Assert.Equal("Marine ch 16", bare.PlanEntry!.Title);
        Assert.Empty(bare.Candidates);
        Assert.Equal("Marine ch 16 · Distress, safety and calling", bare.Summary);

        service.UpdateSettings(new FrequencyInfoSettings { Latitude = Manhattan.Latitude, Longitude = Manhattan.Longitude });
        service.Uls.Import("coast", WriteUlsZip(), Manhattan, 100, null);
        var answer = await service.LookupAsync(FrequencyQuery.FromMHz(156.8));
        Assert.Equal("KEJ238", answer.Best!.CallSign);
        Assert.StartsWith("KEJ238 · CITY OF NEW YORK · ", answer.Summary);
        Assert.Equal(0, fcc.Requests); // marine isn't broadcast: no FCC query

        // Settings survive a restart
        var again = new FrequencyInfoService(Path.Combine(_dir, "svc"), fcc);
        Assert.Equal(Manhattan, again.Settings.Home);
    }

    [Fact]
    public async Task Call_sign_search_finds_licences_by_prefix_and_broadcast_stations_by_call_letters()
    {
        var fcc = new FakeFcc();
        var service = new FrequencyInfoService(Path.Combine(_dir, "calls"), fcc);
        service.UpdateSettings(new FrequencyInfoSettings { Latitude = Manhattan.Latitude, Longitude = Manhattan.Longitude, AllowOnline = false });
        service.Uls.Import("coast", WriteUlsZip(), Manhattan, 100, null);
        // The FM list is cached (as a lookup would have); AM and TV aren't, and offline they aren't fetched
        await service.Broadcast.StationsAsync(BroadcastService.Fm, Manhattan, service.Settings.BroadcastRadiusKm, allowOnline: true);

        // A whole call sign, any case: one result with every frequency on the licence
        var kej = Assert.Single(await CallSignSearch.SearchAsync(service, "kej238"));
        Assert.Equal(FrequencySource.Licence, kej.Source);
        Assert.Equal("KEJ238", kej.Call);
        Assert.Equal("CITY OF NEW YORK", kej.Name);
        Assert.Equal(2, kej.Frequencies.Count);
        Assert.NotNull(kej.Where);

        // A prefix finds every licence that starts with it, and nothing else
        Assert.Equal(["KEJ238"], (await CallSignSearch.SearchAsync(service, "KE")).Select(r => r.Call));

        // Broadcast call letters: WBGO is an FM station at 88.3 MHz, a 200 kHz channel
        var wbgo = Assert.Single(await CallSignSearch.SearchAsync(service, "wbgo"));
        Assert.Equal(FrequencySource.Broadcast, wbgo.Source);
        Assert.Equal(88_300_000, wbgo.Frequencies.Single().FrequencyHz);
        Assert.Equal(200, wbgo.Frequencies.Single().BandwidthKHz);

        // One letter is too short to search; two narrow it to a licence
        Assert.Empty(await CallSignSearch.SearchAsync(service, "W"));
        Assert.Equal(["WQZ244"], (await CallSignSearch.SearchAsync(service, "WQ")).Select(r => r.Call));

        // An applicant (WAPP) isn't licensed, so it isn't found
        Assert.Empty(await CallSignSearch.SearchAsync(service, "WAPP"));

        Assert.Equal(1, fcc.Requests); // only the FM list fetched above
    }

    [Fact]
    public async Task Peek_answers_from_memory_after_computing_in_the_background()
    {
        var service = new FrequencyInfoService(Path.Combine(_dir, "svc"), new FakeFcc());
        var ready = new TaskCompletionSource();
        service.Changed += () => ready.TrySetResult();
        Assert.Null(service.Peek(162.55, 12.5));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("NOAA WX1", service.Peek(162.55, 12.5)!.PlanEntry!.Title);
    }
}
