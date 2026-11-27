using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using RadioSignal.Adsb;
using RadioSignalUI.Services.Aircraft;
using RadioSignalUI.Services.FrequencyInfo;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Who an aircraft is from its transponder address: the US N-number rule, the FAA registry zip, a BaseStation.sqb,
/// and how the two merge.
/// </summary>
public class AircraftRegistryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RadioSignalAircraftTests_" + Guid.NewGuid().ToString("N"));

    public AircraftRegistryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- N-numbers ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0xA00001u, "N1")]
    [InlineData(0xA00002u, "N1A")]
    [InlineData(0xA00003u, "N1AA")]
    [InlineData(0xA835AFu, "N628TS")]
    [InlineData(0xADF7C7u, "N99999")]
    public void Us_addresses_map_to_their_n_numbers(uint address, string reg)
    {
        Assert.Equal(reg, UsRegistration.FromAddress(address));
        Assert.Equal(address, UsRegistration.ToAddress(reg));
    }

    [Fact]
    public void Every_us_address_round_trips_through_its_n_number()
    {
        var seen = new HashSet<string>();
        for (uint a = UsRegistration.First; a <= UsRegistration.Last; a++)
        {
            string reg = UsRegistration.FromAddress(a)!;
            Assert.True(reg.Length <= 6, reg);
            Assert.True(seen.Add(reg), $"{reg} came up twice");
            Assert.Equal(a, UsRegistration.ToAddress(reg));
        }
    }

    [Theory]
    [InlineData("N0")]
    [InlineData("N1I")]
    [InlineData("N1ABC")]
    [InlineData("N123456")]
    [InlineData("G-EUPT")]
    public void Invalid_n_numbers_have_no_address(string reg) => Assert.Null(UsRegistration.ToAddress(reg));

    [Fact]
    public void Addresses_outside_the_us_block_have_no_n_number()
    {
        Assert.Null(UsRegistration.FromAddress(0x400001));
        Assert.Null(UsRegistration.FromAddress(0xAE0001)); // US military block
    }

    // ---- FAA registry -----------------------------------------------------------------------------------------

    // As the FAA publishes them: a BOM, comma separated, every field padded, a trailing comma
    private const string Master =
        "﻿N-NUMBER,SERIAL NUMBER,MFR MDL CODE,ENG MFR MDL,YEAR MFR,TYPE REGISTRANT,NAME,STREET,STREET2,CITY,STATE,ZIP CODE,REGION,COUNTY,COUNTRY,LAST ACTION DATE,CERT ISSUE DATE,CERTIFICATION,TYPE AIRCRAFT,TYPE ENGINE,STATUS CODE,MODE S CODE,FAST ACTIVE DATE,EXPIRATION DATE,MODE S CODE HEX,UNIQUE ID,KIT MFR, KIT MODEL,MODE S CODE HEX,\r\n" +
        "628TS,6142           ,1152536,54556,2015,3,FALCON LANDING LLC                                ,1 ROCKET RD     ,     ,HAWTHORNE        ,CA,90250    ,4,037,US,20230101,20160101,1T     ,5,5 ,V ,50432657,        ,20290101,A835AF    ,01234567,          ,          ,A835AF    ,\r\n" +
        "12345,172S8001       ,2072738,41514,2001,1,SMITH JOHN Q                                     ,1 MAIN ST       ,     ,WICHITA          ,KS,67202    ,3,173,US,20230101,20160101,1N     ,4,1 ,V ,        ,        ,20290101,          ,01234568,          ,          ,          ,\r\n";

    private const string AcftRef =
        "CODE,MFR,MODEL,TYPE-ACFT,TYPE-ENG,AC-CAT,BUILD-CERT-IND,NO-ENG,NO-SEATS,AC-WEIGHT,SPEED,TC-DATA-SHEET,TC-DATA-HOLDER,\r\n" +
        "1152536,DASSAULT AVIATION             ,FALCON 7X           ,5,5 ,1,0,03,019,CLASS 3,0000,A59NM   ,DASSAULT AVIATION   ,\r\n" +
        "2072738,CESSNA                        ,172S                ,4,1 ,1,0,01,004,CLASS 1,0000,3A12    ,TEXTRON AVIATION INC,\r\n";

    private string FaaZip()
    {
        string path = Path.Combine(_dir, "ReleasableAircraft.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in new[] { ("MASTER.txt", Master), ("ACFTREF.txt", AcftRef) })
        {
            // The FAA writes UTF-8 with a byte order mark; the text itself is ASCII
            using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            w.Write(text.TrimStart('﻿'));
        }
        return path;
    }

    private string BaseStationFile()
    {
        string path = Path.Combine(_dir, "BaseStation.sqb");
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Aircraft (AircraftID INTEGER PRIMARY KEY, ModeS VARCHAR(6), ModeSCountry VARCHAR(24), Registration VARCHAR(20),
                    ICAOTypeCode VARCHAR(10), Manufacturer VARCHAR(60), Type VARCHAR(40), RegisteredOwners VARCHAR(100), OperatorFlagCode VARCHAR(20));
                INSERT INTO Aircraft (ModeS, ModeSCountry, Registration, ICAOTypeCode, Manufacturer, Type, RegisteredOwners, OperatorFlagCode) VALUES
                    ('A835AF', 'United States', 'N628TS', 'FA7X', 'Dassault', 'Falcon 7X', 'Someone Else', NULL),
                    ('4007F2', 'United Kingdom', 'G-EUPT', 'A320', 'Airbus', 'A320-232', 'British Airways', 'BAW'),
                    ('', NULL, 'BAD', NULL, NULL, NULL, NULL, NULL);
                """;
            cmd.ExecuteNonQuery();
        }
        return path;
    }

    [Fact]
    public void Master_rows_are_read_with_make_model_and_owner()
    {
        var models = AircraftRegistry.ParseAcftRef(new StringReader(AcftRef)).ToDictionary(m => m.Code, m => (m.Mfr, m.Model));
        var rows = AircraftRegistry.ParseMaster(new StringReader(Master), models).ToList();

        Assert.Equal(2, rows.Count);
        var falcon = rows[0];
        Assert.Equal(0xA835AFu, falcon.Icao);
        Assert.Equal("N628TS", falcon.Reg);
        Assert.Equal("Dassault Aviation", falcon.Mfr);
        Assert.Equal("FALCON 7X", falcon.Model);
        Assert.Equal("Falcon Landing LLC", falcon.Owner);
        Assert.Equal("Hawthorne, CA", falcon.Place);
        Assert.Equal("Fixed wing multi engine", falcon.Kind);
        // No hex in the file: the address comes from the N-number
        Assert.Equal(UsRegistration.ToAddress("N12345"), rows[1].Icao);
    }

    [Fact]
    public async Task Imports_merge_faa_and_basestation_with_the_faa_winning_for_us_aircraft()
    {
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient());
        await registry.ImportFaaZipAsync(FaaZip(), "ReleasableAircraft.zip", null, deleteAfter: false);
        await registry.ImportBaseStationAsync(BaseStationFile(), "BaseStation.sqb", null, deleteAfter: false);

        Assert.Null(registry.JobFor(AircraftRegistry.Faa)!.Error);
        Assert.Null(registry.JobFor(AircraftRegistry.BaseStation)!.Error);
        Assert.Equal(2, registry.Status(AircraftRegistry.Faa)!.Rows);
        Assert.Equal(2, registry.Status(AircraftRegistry.BaseStation)!.Rows);

        var falcon = registry.Lookup(0xA835AF);
        Assert.Equal("N628TS", falcon.Registration);
        Assert.False(falcon.RegistrationComputed);
        Assert.Equal("Falcon Landing LLC", falcon.Owner);   // FAA, not BaseStation's owner
        Assert.Equal("FA7X", falcon.IcaoType);              // only BaseStation has the type code
        Assert.Equal(new[] { "FAA", "BaseStation" }, falcon.Sources);
        Assert.Equal("Dassault Aviation FALCON 7X (FA7X)", falcon.AircraftText);

        var ba = registry.Lookup(0x4007F2);
        Assert.Equal("G-EUPT", ba.Registration);
        Assert.Equal("BAW", ba.Operator);
        Assert.Equal("United Kingdom", ba.Country);

        // Not in either file, but a US address: its N-number is known anyway
        var unknownUs = registry.Lookup(0xA00001);
        Assert.Equal("N1", unknownUs.Registration);
        Assert.True(unknownUs.RegistrationComputed);
        Assert.Empty(unknownUs.Sources);
    }

    [Fact]
    public async Task Search_finds_registrations_addresses_and_owners()
    {
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient());
        await registry.ImportFaaZipAsync(FaaZip(), "ReleasableAircraft.zip", null, deleteAfter: false);
        await registry.ImportBaseStationAsync(BaseStationFile(), "BaseStation.sqb", null, deleteAfter: false);

        Assert.Equal(0xA835AFu, Assert.Single(registry.Search("n628ts")).Address);
        Assert.Equal("G-EUPT", Assert.Single(registry.Search("GEUPT")).Registration);
        Assert.Equal("N628TS", Assert.Single(registry.Search("A835AF")).Registration);
        Assert.Contains(registry.Search("british"), r => r.Registration == "G-EUPT");
        Assert.Contains(registry.Search("N1"), r => r.Address == 0xA00001);
    }

    [Fact]
    public async Task Removing_a_registry_drops_its_rows_and_cached_lookups()
    {
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient());
        await registry.ImportBaseStationAsync(BaseStationFile(), "BaseStation.sqb", null, deleteAfter: false);
        Assert.Equal("BAW", registry.Lookup(0x4007F2).Operator);
        int version = registry.Version;

        registry.Remove(AircraftRegistry.BaseStation);

        Assert.True(registry.Version > version);
        Assert.Null(registry.Status(AircraftRegistry.BaseStation));
        Assert.Null(registry.Lookup(0x4007F2).Registration);
    }

    [Fact]
    public async Task BaseStation_updates_from_a_path_only_when_the_file_changed()
    {
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient());
        string sqb = BaseStationFile();
        File.SetLastWriteTimeUtc(sqb, new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc));
        registry.SetBaseStationOrigin($"\"{sqb}\"");
        Assert.Equal(sqb, registry.BaseStationOrigin);

        await registry.UpdateBaseStationAsync(allowOnline: false);
        Assert.Null(registry.JobFor(AircraftRegistry.BaseStation)!.Error);
        Assert.Equal(2, registry.Status(AircraftRegistry.BaseStation)!.Rows);
        Assert.Equal(sqb, registry.Status(AircraftRegistry.BaseStation)!.FileName);

        await registry.UpdateBaseStationAsync(allowOnline: false);
        Assert.Equal("Already the latest file", registry.JobFor(AircraftRegistry.BaseStation)!.Message);

        // Kinetic or VRS added an aircraft
        using (var db = new SqliteConnection($"Data Source={sqb};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO Aircraft (ModeS, Registration) VALUES ('3C6444', 'D-AIBD')";
            cmd.ExecuteNonQuery();
        }
        File.SetLastWriteTimeUtc(sqb, new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc));
        await registry.UpdateBaseStationAsync(allowOnline: false);
        Assert.Equal(3, registry.Status(AircraftRegistry.BaseStation)!.Rows);
        Assert.Equal("D-AIBD", registry.Lookup(0x3C6444).Registration);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "store"), "upload-*"));
    }

    [Fact]
    public async Task BaseStation_updates_from_a_url_serving_a_gzip_and_asks_if_modified_since()
    {
        string sqb = BaseStationFile();
        var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionMode.Compress, leaveOpen: true))
            z.Write(File.ReadAllBytes(sqb));
        var modified = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        var handler = new StubHandler(req =>
        {
            if (req.Headers.IfModifiedSince is { } since && since >= modified)
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotModified);
            var content = new ByteArrayContent(gz.ToArray());
            content.Headers.LastModified = modified;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        });
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient(handler));
        registry.SetBaseStationOrigin("https://example.test/BaseStation.sqb.gz");

        await registry.UpdateBaseStationAsync(allowOnline: false);
        Assert.Contains("Online access is off", registry.JobFor(AircraftRegistry.BaseStation)!.Error);
        Assert.Equal(0, handler.Calls);

        await registry.UpdateBaseStationAsync(allowOnline: true);
        Assert.Null(registry.JobFor(AircraftRegistry.BaseStation)!.Error);
        Assert.Equal("BAW", registry.Lookup(0x4007F2).Operator);
        Assert.Equal(modified, registry.Status(AircraftRegistry.BaseStation)!.FileDate);

        await registry.UpdateBaseStationAsync(allowOnline: true);
        Assert.Equal(2, handler.Calls);
        Assert.Equal("Already the latest file", registry.JobFor(AircraftRegistry.BaseStation)!.Message);
    }

    [Fact]
    public async Task A_zipped_basestation_file_is_imported()
    {
        string sqb = BaseStationFile();
        string zipPath = Path.Combine(_dir, "bs.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntry("readme.txt").Open().Dispose();
            zip.CreateEntryFromFile(sqb, "BaseStation.sqb");
        }
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient());
        await registry.ImportBaseStationAsync(zipPath, "bs.zip", null, deleteAfter: false);
        Assert.Null(registry.JobFor(AircraftRegistry.BaseStation)!.Error);
        Assert.Equal("G-EUPT", registry.Lookup(0x4007F2).Registration);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task A_file_that_is_not_a_registry_reports_an_error()
    {
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient());
        string junk = Path.Combine(_dir, "junk.zip");
        File.WriteAllText(junk, "not a zip");
        await registry.ImportFaaZipAsync(junk, "junk.zip", null, deleteAfter: false);
        Assert.NotNull(registry.JobFor(AircraftRegistry.Faa)!.Error);
        Assert.Null(registry.Status(AircraftRegistry.Faa));
    }

    // ---- Sky Watch's aircraft service ---------------------------------------------------------------------------

    [Fact]
    public void Registries_move_out_of_the_frequency_directory_folder_once()
    {
        string old = Path.Combine(_dir, "fcc", "aircraft"), target = Path.Combine(_dir, "aircraft");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "aircraft.db"), "db");

        // An empty folder left by a start when the move failed doesn't stop it
        Directory.CreateDirectory(target);
        AircraftInfoService.MoveFromFrequencyDirectory(old, target);
        Assert.False(Directory.Exists(old));
        Assert.Equal("db", File.ReadAllText(Path.Combine(target, "aircraft.db")));

        // Already moved: a stray old folder is left alone, the new data isn't touched
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "aircraft.db"), "older");
        AircraftInfoService.MoveFromFrequencyDirectory(old, target);
        Assert.Equal("db", File.ReadAllText(Path.Combine(target, "aircraft.db")));
    }

    [Fact]
    public async Task Settings_are_saved_and_downloads_off_means_no_request()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("no request expected"));
        string dir = Path.Combine(_dir, "svc");
        var service = new AircraftInfoService(dir, handler);
        Assert.True(service.Settings.AllowOnline);
        service.UpdateSettings(service.Settings with { AllowOnline = false });

        await service.DownloadFaaAsync();
        Assert.Equal(0, handler.Calls);
        Assert.Null(service.Registry.JobFor(AircraftRegistry.Faa));

        Assert.False(new AircraftInfoService(dir, handler).Settings.AllowOnline);
    }

    // ---- OpenSky ------------------------------------------------------------------------------------------------

    // As OpenSky publishes it (aircraft-database-complete-2025-08.csv): single quotes, '' inside, many empty rows
    private const string OpenSkyCsv =
        "'icao24','timestamp','acars','adsb','built','categoryDescription','country','engines','firstFlightDate','firstSeen','icaoAircraftClass','lineNumber','manufacturerIcao','manufacturerName','model','modes','nextReg','notes','operator','operatorCallsign','operatorIata','operatorIcao','owner','prevReg','regUntil','registered','registration','selCal','serialNumber','status','typecode','vdl'\n" +
        "'000000','2017-10-19 18:30:18',0,0,,'',,'',,,'','','','',unknow,0,'','','','','','','','',,,'','','','','',0\n" +
        "'000002','2018-05-29 02:00:00',0,0,,Light (< 15500 lbs),,'',,,'','','','','',0,'','','','','','','','',,,'','','','','',0\n" +
        "a3b0a6,'2021-03-09 19:00:00',0,0,,'',United States,MATTITUCK TMX IO-360,,,L1P,'','VAN''S',Prickett John M,VANS ACFT INC RV-7A,0,'','','','','','',Prickett John M,'','2028-08-31',,N337JP,'','71821','',RV7,0\n" +
        "a835af,'2024-01-01 00:00:00',0,0,'2015-06-01','',United States,'',,,L2J,'',GULFSTREAM,Gulfstream Aerospace,G650ER,0,'','','Falcon Landing','','','','Someone Else','',,,N628TS,'','6142','',GLF6,0\n" +
        "4007f2,'2024-01-01 00:00:00',0,0,'2009-01-01','',United Kingdom,'',,,L2J,'',AIRBUS,Airbus,A320 232,0,'','',British Airways,SPEEDBIRD,BA,BAW,British Airways,'',,,G-EUPT,'','4017','',A320,0\n";

    [Fact]
    public void OpenSky_rows_are_read_and_empty_ones_skipped()
    {
        var rows = AircraftRegistry.ParseOpenSky(new StringReader(OpenSkyCsv)).ToList();

        Assert.Equal(new[] { 0xA3B0A6u, 0xA835AFu, 0x4007F2u }, rows.Select(r => r.Icao));
        var rv = rows[0];
        Assert.Equal("N337JP", rv.Reg);
        Assert.Equal("RV7", rv.IcaoType);
        Assert.Equal("Prickett John M", rv.Mfr);   // as OpenSky has it
        Assert.Equal("VANS ACFT INC RV-7A", rv.Model);
        Assert.Equal("Landplane, 1 piston", rv.Kind);
        var ba = rows[2];
        Assert.Equal("BAW", ba.Operator);
        Assert.Equal("British Airways", ba.Owner);
        Assert.Equal("2009", ba.Year);
        Assert.Equal("Landplane, 2 jets", ba.Kind);
    }

    [Theory]
    [InlineData("L2J", "Landplane, 2 jets")]
    [InlineData("H1T", "Helicopter, 1 turboprop")]
    [InlineData("L1P", "Landplane, 1 piston")]
    [InlineData("A1P", "Amphibian, 1 piston")]
    [InlineData("", null)]
    [InlineData("XYZ", null)]
    public void Icao_aircraft_classes_read_as_words(string code, string? expected) => Assert.Equal(expected, AircraftRegistry.IcaoClassKind(code));

    [Fact]
    public void The_newest_opensky_file_is_picked_from_the_bucket_listing()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Name>data-samples</Name>
            <Contents><Key>metadata/aircraft-database-complete-2025-02.csv</Key><LastModified>2025-02-04T16:23:49.303Z</LastModified><Size>106269499</Size></Contents>
            <Contents><Key>metadata/aircraft-database-complete-2025-08.csv</Key><LastModified>2025-08-22T15:06:02.218Z</LastModified><Size>107956517</Size></Contents>
            <Contents><Key>metadata/aircraft-database-complete-2024-10.csv</Key><LastModified>2024-11-01T10:21:35.669Z</LastModified><Size>104520861</Size></Contents>
            <Contents><Key>metadata/aircraft-database-complete-2025-08.csv.bak</Key><LastModified>2025-09-01T00:00:00Z</LastModified><Size>1</Size></Contents>
            </ListBucketResult>
            """;
        var latest = AircraftRegistry.LatestOpenSkyKey(xml);
        Assert.Equal("metadata/aircraft-database-complete-2025-08.csv", latest!.Value.Key);
        Assert.Equal(new DateTimeOffset(2025, 8, 22, 15, 6, 2, 218, TimeSpan.Zero), latest.Value.Modified);
    }

    [Fact]
    public async Task OpenSky_downloads_the_newest_file_once_and_ranks_below_faa_and_basestation()
    {
        int downloads = 0;
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.Query.Contains("list-type=2"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("<ListBucketResult><Contents><Key>metadata/aircraft-database-complete-2025-08.csv</Key><LastModified>2025-08-22T15:06:02Z</LastModified></Contents></ListBucketResult>"),
                };
            Assert.EndsWith("/data-samples/metadata/aircraft-database-complete-2025-08.csv", req.RequestUri.AbsolutePath);
            downloads++;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(OpenSkyCsv) };
        });
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient(handler));
        await registry.ImportFaaZipAsync(FaaZip(), "ReleasableAircraft.zip", null, deleteAfter: false);

        await registry.DownloadOpenSkyAsync();
        Assert.Null(registry.JobFor(AircraftRegistry.OpenSky)!.Error);
        Assert.Equal(3, registry.Status(AircraftRegistry.OpenSky)!.Rows);
        Assert.Equal("aircraft-database-complete-2025-08.csv", registry.Status(AircraftRegistry.OpenSky)!.FileName);

        await registry.DownloadOpenSkyAsync();
        Assert.Equal("Already the latest file", registry.JobFor(AircraftRegistry.OpenSky)!.Message);
        Assert.Equal(1, downloads);

        // The FAA has the owner; OpenSky adds the ICAO type code the FAA file lacks
        var g650 = registry.Lookup(0xA835AF);
        Assert.Equal("Falcon Landing LLC", g650.Owner);
        Assert.Equal("GLF6", g650.IcaoType);
        Assert.Equal(new[] { "FAA", "OpenSky" }, g650.Sources);

        // Outside the US, OpenSky alone
        var ba = registry.Lookup(0x4007F2);
        Assert.Equal("G-EUPT", ba.Registration);
        Assert.Equal("BAW", ba.Operator);
        Assert.Equal("Airbus A320 232 (A320)", ba.AircraftText);

        // BaseStation, when there, outranks OpenSky
        await registry.ImportBaseStationAsync(BaseStationFile(), "BaseStation.sqb", null, deleteAfter: false);
        Assert.Equal("FA7X", registry.Lookup(0xA835AF).IcaoType);
    }

    [Fact]
    public async Task A_zipped_opensky_csv_is_imported()
    {
        string zipPath = Path.Combine(_dir, "aircraftDatabase.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        using (var w = new StreamWriter(zip.CreateEntry("aircraft-database-complete-2025-08.csv").Open()))
            w.Write(OpenSkyCsv);
        var registry = new AircraftRegistry(Path.Combine(_dir, "store"), new HttpClient());
        await registry.ImportOpenSkyAsync(zipPath, "aircraftDatabase.zip", null, deleteAfter: false);
        Assert.Null(registry.JobFor(AircraftRegistry.OpenSky)!.Error);
        Assert.Equal("N337JP", registry.Lookup(0xA3B0A6).Registration);
        // The import's write-ahead log was folded into the database, not left as big as the import
        var wal = new FileInfo(Path.Combine(_dir, "store", "aircraft.db-wal"));
        Assert.True(!wal.Exists || wal.Length == 0, $"WAL left at {wal.Length} bytes");
    }
}
