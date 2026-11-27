using System.Text.Json;
using RadioSignal.Adsb;

namespace RadioSignalUI.Services;

/// <summary>
/// The last gain each radio used for Sky Watch, per link, kept on disk. Sky Watch starts a radio at its remembered
/// gain instead of sweeping, so aircraft appear within a second of the page opening. A gain the user picked stays
/// fixed; one the gain finder chose is held and checked against its neighbours a minute later.
/// </summary>
public sealed class AdsbGainMemory
{
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Dictionary<string, Entry> _entries = new();

    /// <summary>One radio's remembered gain on one link.</summary>
    public sealed record Entry(double LnaDb, double VgaDb, bool Amp, bool Manual, DateTime SavedUtc)
    {
        public GainSetting Setting => new(LnaDb, VgaDb, Amp);
    }

    /// <param name="path">The file; null keeps it in memory only (tests).</param>
    public AdsbGainMemory(string? path)
    {
        _path = path;
        if (path == null) return;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)) is { } saved)
            {
                foreach (var (k, v) in saved) _entries[k] = v;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.WriteLine($"[ADS-B] Could not read the remembered gains: {ex.Message}");
        }
    }

    /// <summary>The app's own file, under LocalApplicationData.</summary>
    public AdsbGainMemory() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "sky-watch-gains.json"))
    {
    }

    private static string Key(string radioId, AdsbLinks link) => $"{radioId}|{link}";

    /// <summary>What <paramref name="radioId"/> last used on <paramref name="link"/>, or null.</summary>
    public Entry? Get(string radioId, AdsbLinks link)
    {
        lock (_gate) return _entries.GetValueOrDefault(Key(radioId, link));
    }

    /// <summary>Remembers a gain. Written to disk only when it changed.</summary>
    public void Set(string radioId, AdsbLinks link, GainSetting gain, bool manual)
    {
        // Rare (a gain change), so the small write happens under the lock: two radios never race on the file
        lock (_gate)
        {
            string key = Key(radioId, link);
            if (_entries.TryGetValue(key, out var was) && was.Setting == gain && was.Manual == manual) return;
            _entries[key] = new Entry(gain.LnaDb, gain.VgaDb, gain.Amp, manual, DateTime.UtcNow);
            if (_path == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(_entries));
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[ADS-B] Could not save the remembered gains: {ex.Message}");
            }
        }
    }
}
