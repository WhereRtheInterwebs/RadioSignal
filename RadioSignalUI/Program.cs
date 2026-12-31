using RadioSignal;
using RadioSignalUI.Components;
using RadioSignalUI.Services;

var builder = WebApplication.CreateBuilder(args);

// Settings and logs go in LocalAppData, whose path .NET gives as empty on Linux until the folder exists
Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);

// The user's captures, recordings, remotes, devices, floor plans and protocols: LocalAppData/RadioSignal, shared by every
// build and worktree. Before any service, since some read them as they are made
SavedWork.Root = builder.Configuration["SavedWork:Directory"] ?? "";

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
// Every radio the desktop has open, with the user's profile of each (names, pins, antennas, corrections)
builder.Services.AddSingleton(_ => new RadioSignal.Radios.RadioRegistry(new RadioSignal.Radios.RadioProfileStore(
    builder.Configuration["Radios:ProfilesFile"] ?? RadioSignal.Radios.RadioProfileStore.DefaultPath)));
// Hands the radios out by priority: the Oscilloscope, then transmissions, then background listening, then Telemetry Hub
builder.Services.AddSingleton(x => new RadioSignal.Radios.RadioScheduler(x.GetRequiredService<RadioSignal.Radios.RadioRegistry>()));
builder.Services.AddSingleton(x => new RadioPipeline(315, x.GetRequiredService<RadioSignal.Radios.RadioRegistry>(),
    x.GetRequiredService<RadioSignal.Radios.RadioScheduler>()));
// A pipeline of its own for every other radio, so tools can work on different radios at once
builder.Services.AddSingleton(x => new RadioSignal.Radios.RadioPipelines(x.GetRequiredService<RadioPipeline>()));
builder.Services.AddSingleton<RadioSignal.Protocols.ProtocolRepository>();
builder.Services.AddSingleton<PacketHistoryManager>();
// Listening Post: one engine for the server, shared by every page that opens it
builder.Services.AddSingleton<ListeningPostService>();
// More bands at once, each a session of its own below the Listening Post's band
builder.Services.AddSingleton<ListeningPostHub>();
// ADS-B: one receiver at 1090 MHz for the server, started by the first page to open it
builder.Services.AddSingleton(_ => new AdsbGainMemory());
// Where every aircraft was, for Sky Watch to go back in time, kept in LocalAppData/RadioSignal/sky-watch.db
builder.Services.AddSingleton(_ => new SkyWatchLog(builder.Configuration["SkyWatch:LogFile"]));
builder.Services.AddSingleton<AdsbService>();
// Telemetry Hub: decodes and logs packets unattended, on whatever radio nothing else needs. Settings and log are kept
// under LocalAppData/RadioSignal; TelemetryHub:Simulate=true tries it without a radio, with a log of its own
builder.Services.AddSingleton<RadioSignalUI.Services.TelemetryHub.TelemetryHubService>();
// Which radio is the main one, or simulator mode
builder.Services.AddSingleton<MainRadioSwitch>();
// What a frequency is, here: band plan, FCC licence files and broadcast lists, kept under LocalAppData/RadioSignal/fcc
builder.Services.AddSingleton(_ => new RadioSignalUI.Services.FrequencyInfo.FrequencyInfoService(
    builder.Configuration["FrequencyInfo:DataDirectory"]));
// Who an aircraft is (FAA registry, BaseStation.sqb), for Sky Watch, kept under LocalAppData/RadioSignal/aircraft
builder.Services.AddSingleton(_ => new RadioSignalUI.Services.Aircraft.AircraftInfoService(
    builder.Configuration["AircraftInfo:DataDirectory"]));
// Map tiles for every map in the app, kept under LocalAppData/RadioSignal/map-tiles so the maps work offline
builder.Services.AddSingleton(_ => new RadioSignalUI.Services.MapTiles.MapTileCache(
    builder.Configuration["MapTiles:DataDirectory"], builder.Configuration["MapTiles:Contact"]));
// Phones paired as probes (Probes page); the file is shared by every build of the desktop on this machine
builder.Services.AddSingleton(_ => new RadioSignal.Remote.ProbeDeviceRegistry(
    builder.Configuration["Probe:DevicesFile"] ?? RadioSignal.Remote.ProbeDeviceRegistry.DefaultPath));
builder.Services.AddSingleton<ProbeLinks>();
builder.Services.AddSingleton<ProbeUpdateKey>();
builder.Services.AddSingleton<ProbeLanDialer>();
// Under-voltage on a probe board (a Pi's supply monitor): Probes page, radio status and a notice
builder.Services.AddSingleton<ProbePowerWatch>();
// Software updates for paired Linux probes, sent over the LAN (Probes page > Update)
builder.Services.AddSingleton<ProbeReleaseService>();
builder.Services.AddHostedService(x => x.GetRequiredService<ProbeReleaseService>());
builder.Services.AddSingleton<ProbeUpdateService>();
// Full-rate recordings uploaded from a phone's outbox land in Captures
builder.Services.AddSingleton(_ => new RadioSignal.Remote.ProbeOutboxReceiver(RadioSignal.Capture.CaptureManager.DefaultCaptureDirectory));
// Optional HTTPS for phones on the LAN, with the desktop's own certificate (pinned by the pairing QR code)
var probeLan = ProbeLanHttps.Configure(builder);
builder.Services.AddSingleton(probeLan);
if (probeLan.OtherHttpsPort is int browserHttpsPort)
    builder.Services.AddHttpsRedirection(o => o.HttpsPort = browserHttpsPort);
builder.Services.AddScoped<ToastService>();
builder.Services.AddScoped<CaptureFileLoader>();
// Fires saved remotes' buttons from HTTP webhooks, independent of any open studio
builder.Services.AddSingleton<TelecommandWebhookService>();
builder.Services.AddScoped<TelecommandStudioService>();
builder.Services.AddScoped<PacketAnalyzerService>();
builder.Services.AddScoped<ProtocolStudioState>();
builder.Services.AddScoped<SignalLoadService>();

// The default antiforgery cookie name includes a hash of the content root, so every checkout/worktree run on
// localhost adds another cookie (cookies ignore the port) until Chrome's request headers exceed Kestrel's
// limit and the Blazor handshake fails with HTTP 431. A fixed name makes all checkouts reuse one cookie;
// a token from another checkout simply fails to decrypt and is replaced.
builder.Services.AddAntiforgery(options => options.Cookie.Name = ".RadioSignal.Antiforgery");

var app = builder.Build();

// Every local radio is opened at start (the main pipeline took the first), so the scheduler can hand each one to a
// different tool. Radios:OpenAllAtStartup=false leaves the others for another program to use.
if (!string.Equals(builder.Configuration["Radios:OpenAllAtStartup"], "false", StringComparison.OrdinalIgnoreCase))
{
    var main = app.Services.GetRequiredService<RadioPipeline>();
    int more = RadioSignal.Radios.RadioPipelines.OpenLocalRadios(app.Services.GetRequiredService<RadioSignal.Radios.RadioRegistry>());
    if (more > 0)
        Console.WriteLine($"[Radios] Opened {more} more local radio(s)");
    // The first radio found may have been one the user disabled: the main pipeline takes an enabled one instead
    if (!main.IsHardwareConnected)
        main.TryConnectHardware();
}

// What each probe says it is when it connects (phone or Pi, version, whether it updates), kept with its pairing
{
    var probes = app.Services.GetRequiredService<RadioSignal.Remote.ProbeDeviceRegistry>();
    app.Services.GetRequiredService<RadioPipeline>().ProbeLinkStarted += probe =>
    {
        if (probe.DeviceId is { } id && probe.About is { } about && probe.RadioIndex == 0)
            probes.NoteAbout(id, about);
    };
}
// Watches probes' supplies from the start, not from the first page that asks
app.Services.GetRequiredService<ProbePowerWatch>();

// Telemetry Hub goes on listening if it was when the app closed, with or without a page open
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
{
    try
    {
        await app.Services.GetRequiredService<RadioSignalUI.Services.TelemetryHub.TelemetryHubService>().ResumeAsync();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[TelemetryHub] Could not resume: {ex.Message}");
    }
}));

// Sky Watch goes on receiving for its log with no page open, if its settings say so
app.Lifetime.ApplicationStarted.Register(() =>
    _ = Task.Run(() => app.Services.GetRequiredService<AdsbService>().RunBackgroundAsync(app.Lifetime.ApplicationStopping)));

// Once the app is up, dial every paired phone at its last LAN address, as the Probes page does when it opens.
// Probe:ScanLanAtStartup=false turns it off.
if (!string.Equals(builder.Configuration["Probe:ScanLanAtStartup"], "false", StringComparison.OrdinalIgnoreCase))
{
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
    {
        try
        {
            await app.Services.GetRequiredService<ProbeLanDialer>().ScanAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Probe] Startup LAN scan failed: {ex.Message}");
        }
    }));
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

// With the LAN endpoint on, redirect only to the browser's own HTTPS port (if the profile has one), never to the
// self-signed LAN port, which browsers would warn about
if (!probeLan.Enabled || probeLan.OtherHttpsPort != null)
    app.UseHttpsRedirection();

app.MapStaticAssets();
app.UseAntiforgery();

// Phones dial in here to become the probe (same address as the UI)
app.UseWebSockets();
app.MapProbeEndpoint();
// Listening Post pages play their stations from here
app.MapListeningPostAudio();
// Telecommand Studio buttons with "Enable Webhook" on
app.MapTelecommandWebhooks();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .WithStaticAssets();

// The Frequency Directory map: every site with coordinates in the offline data around the saved location
app.MapGet("/api/frequency-map", async (RadioSignalUI.Services.FrequencyInfo.FrequencyInfoService info, CancellationToken cancel) =>
    await RadioSignalUI.Services.FrequencyInfo.FrequencyMap.BuildAsync(info, cancel) is { } map
        ? Results.Json(map)
        : Results.NotFound("Set a location first."));

// The maps' tiles: from the offline cache, or fetched from OpenStreetMap and kept
app.MapGet(RadioSignalUI.Services.MapTiles.MapTileCache.RoutePrefix + "/{z:int}/{x:int}/{y:int}.png",
    async (int z, int x, int y, HttpContext http, RadioSignalUI.Services.MapTiles.MapTileCache tiles) =>
    {
        var bytes = await tiles.GetAsync(z, x, y, http.RequestAborted);
        if (bytes == null)
        {
            // Not here and not reachable: the map shows a blank square and asks again next time
            http.Response.Headers.CacheControl = "no-store";
            return Results.NotFound();
        }
        http.Response.Headers.CacheControl = "public, max-age=3600";
        return Results.Bytes(bytes, "image/png");
    });

app.MapGet("/api/captures/download", (string? file) =>
{
    if (string.IsNullOrWhiteSpace(file))
        return Results.BadRequest("File parameter is required.");

    string fileName = Path.GetFileName(file);
    string filePath = Path.Combine(RadioSignal.Capture.CaptureManager.DefaultCaptureDirectory, fileName);

    if (!File.Exists(filePath))
    {
        if (File.Exists(file) && Path.GetFullPath(file).StartsWith(RadioSignal.Capture.CaptureManager.DefaultCaptureDirectory, StringComparison.OrdinalIgnoreCase))
        {
            filePath = file;
            fileName = Path.GetFileName(filePath);
        }
        else
        {
            return Results.NotFound($"Capture file '{fileName}' not found.");
        }
    }

    string contentType = fileName.EndsWith(".sub", StringComparison.OrdinalIgnoreCase)
        ? "text/plain; charset=utf-8"
        : "application/octet-stream";

    return Results.File(filePath, contentType, fileDownloadName: fileName, enableRangeProcessing: true);
});

// The Telemetry Hub's address when it was called Packet Watch, for bookmarks
app.MapGet("/packet-watch", () => Results.Redirect("/telemetry-hub", permanent: true));

// Telemetry Hub's log as a spreadsheet: ?device= for one device, else every named one; ?from= and ?to= in UTC
app.MapGet("/api/telemetry-hub/log.csv", (string? device, DateTimeOffset? from, DateTimeOffset? to,
    RadioSignalUI.Services.TelemetryHub.TelemetryHubService hub) =>
{
    var names = hub.Settings.Devices.ToDictionary(d => d.Id, d => d.Name);
    var events = hub.Log.Events(string.IsNullOrEmpty(device) ? null : device, from?.UtcDateTime, to?.UtcDateTime, 500_000,
        devicesOnly: string.IsNullOrEmpty(device));
    string csv = RadioSignalUI.Services.TelemetryHub.TelemetryHubLog.ToCsv(events, id => names.GetValueOrDefault(id, "Removed device"));
    return Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray(),
        "text/csv; charset=utf-8", $"telemetry-hub-{DateTime.Now:yyyy-MM-dd}.csv");
});

// Telecommand devices (.device) live in their own folder; only files directly in it are served.
app.MapGet("/api/devices/download", (string? file) =>
{
    if (string.IsNullOrWhiteSpace(file))
        return Results.BadRequest("File parameter is required.");

    string fileName = Path.GetFileName(file);
    if (!fileName.EndsWith(RadioSignalUI.Models.RemoteDevice.FileExtension, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest("Not a device file.");
    string? filePath = RadioSignalUI.Services.DeviceFileManager.ResolvePath(fileName);
    if (filePath == null)
        return Results.NotFound($"Device file '{fileName}' not found.");

    return Results.File(filePath, "application/json; charset=utf-8", fileDownloadName: fileName);
});

// Floor plans saved from the RF Calculator (.plan), for it to open and the Capture Vault to download
app.MapGet("/api/floor-plans/download", (string? file) =>
    FloorPlanLibrary.ResolvePath(file) is { } path
        ? Results.File(path, "application/json; charset=utf-8", fileDownloadName: Path.GetFileName(path))
        : Results.NotFound("There is no saved floor plan of that name."));

// Optional "app window" mode: open the UI in a chromeless browser window (Chrome/Edge --app) instead of a tab.
// Enable with AppWindow=true (env var, appsettings, or --AppWindow=true); AppWindow:Browser picks the executable.
if (app.Configuration.GetValue<bool>("AppWindow"))
{
    app.Lifetime.ApplicationStarted.Register(() => AppWindowLauncher.Launch(app));
}

app.Run();
