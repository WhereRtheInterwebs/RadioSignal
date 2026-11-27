using System.Text.Json;

namespace RadioSignalUI.Services.Aircraft;

/// <summary>Sky Watch's own settings for who-is-this-aircraft lookups; saved beside the aircraft data.</summary>
public sealed record AircraftInfoSettings
{
    /// <summary>
    /// When off, nothing is fetched (the FAA registry, a BaseStation URL, online lookups, photos); files already here
    /// still answer.
    /// </summary>
    public bool AllowOnline { get; init; } = true;

    /// <summary>
    /// Which online lookups are on, by id ("adsbdb", "hexdb", and <see cref="AircraftInfoService.Photos"/>). All off
    /// until turned on: asking about the aircraft you hear tells the service roughly where you are.
    /// </summary>
    public IReadOnlyDictionary<string, bool> Providers { get; init; } = new Dictionary<string, bool>();

    public bool IsOn(string id) => AllowOnline && Providers.TryGetValue(id, out bool on) && on;

    public AircraftInfoSettings WithProvider(string id, bool on) =>
        this with { Providers = new Dictionary<string, bool>(Providers) { [id] = on } };
}

/// <summary>
/// Who an aircraft is, for Sky Watch: the offline registries (FAA, BaseStation) and their settings. Kept apart
/// from the Frequency Directory, which is about frequencies; only the home location is shared between them. Data
/// lives under LocalAppData/RadioSignal/aircraft.
/// </summary>
public sealed class AircraftInfoService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _settingsPath;

    public AircraftInfoService(string? dataDirectory = null, HttpMessageHandler? handler = null)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal");
        DataDirectory = dataDirectory ?? Path.Combine(root, "aircraft");
        if (dataDirectory == null)
            MoveFromFrequencyDirectory(Path.Combine(root, "fcc", "aircraft"), DataDirectory);
        Directory.CreateDirectory(DataDirectory);
        _settingsPath = Path.Combine(DataDirectory, "settings.json");
        Settings = LoadSettings();
        var http = handler == null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RadioSignal/1.0");
        Registry = new AircraftRegistry(DataDirectory, http);
        Registry.Changed += () => Changed?.Invoke();
        Online = new OnlineLookups(Path.Combine(DataDirectory, "online.db"),
            new IOnlineProvider[] { new AdsbdbProvider(http), new HexdbProvider(http) }, () => Settings);
        Online.Changed += () => Changed?.Invoke();
    }

    /// <summary>
    /// Planespotters.net photos. The page fetches them itself: Planespotters refuses server requests that don't put
    /// a contact address in the User-Agent, and a browser's own request needs none.
    /// </summary>
    public const string Photos = "planespotters";

    public string DataDirectory { get; }
    public AircraftInfoSettings Settings { get; private set; }
    public AircraftRegistry Registry { get; }

    /// <summary>Routes and aircraft from free online databases, cached here.</summary>
    public OnlineLookups Online { get; }

    /// <summary>Raised when a registry import reports progress or finishes, or the settings change.</summary>
    public event Action? Changed;

    public void UpdateSettings(AircraftInfoSettings settings)
    {
        Settings = settings;
        try { File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, Json)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[AircraftInfo] Could not save settings: {ex.Message}");
        }
        Changed?.Invoke();
    }

    public Task DownloadFaaAsync() => Settings.AllowOnline ? Registry.DownloadFaaAsync() : Task.CompletedTask;

    public Task UpdateBaseStationAsync() => Registry.UpdateBaseStationAsync(Settings.AllowOnline);

    public Task DownloadOpenSkyAsync() => Settings.AllowOnline ? Registry.DownloadOpenSkyAsync() : Task.CompletedTask;

    /// <summary>
    /// The registries were first kept under the Frequency Directory's folder (fcc/aircraft). Moved, so an imported
    /// FAA file isn't downloaded again. If another copy of the app has the old database open, the move fails and is
    /// tried again on the next start (an empty folder made meanwhile doesn't count as moved).
    /// </summary>
    public static void MoveFromFrequencyDirectory(string old, string target)
    {
        try
        {
            if (!File.Exists(Path.Combine(old, "aircraft.db")) || File.Exists(Path.Combine(target, "aircraft.db")))
                return;
            if (Directory.Exists(target))
            {
                if (Directory.EnumerateFileSystemEntries(target).Any())
                    return;
                Directory.Delete(target);
            }
            Directory.Move(old, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[AircraftInfo] Could not move {old} to {target}: {ex.Message}");
        }
    }

    private AircraftInfoSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                return JsonSerializer.Deserialize<AircraftInfoSettings>(File.ReadAllText(_settingsPath)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.WriteLine($"[AircraftInfo] Could not read settings: {ex.Message}");
        }
        return new AircraftInfoSettings();
    }
}
