using System.Text.Json;

namespace RadioSignalUI.Services;

/// <summary>
/// The Listening Post's favourite stations, by frequency in kHz, kept on the server so every browser sees the same
/// stars and a station is starred again whenever it is found on the same frequency.
/// </summary>
public sealed class StationFavorites
{
    private readonly object _gate = new();
    private readonly string _path;
    private HashSet<int> _khz = new();

    public StationFavorites(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "listening-post-favorites.json");
        try
        {
            if (File.Exists(_path))
                _khz = JsonSerializer.Deserialize<int[]>(File.ReadAllText(_path))?.ToHashSet() ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.WriteLine($"[ListeningPost] Could not read favourites: {ex.Message}");
        }
    }

    /// <summary>Goes up by one on every change, so a page can tell when to send the list to its browser again.</summary>
    public int Version { get; private set; }

    public bool Contains(int frequencyKHz)
    {
        lock (_gate)
            return _khz.Contains(frequencyKHz);
    }

    public int[] ToArray()
    {
        lock (_gate)
            return _khz.Order().ToArray();
    }

    /// <summary>Stars or unstars a station and saves the list. Returns whether it is now a favourite.</summary>
    public bool Toggle(int frequencyKHz)
    {
        int[] snapshot;
        bool now;
        lock (_gate)
        {
            now = _khz.Add(frequencyKHz);
            if (!now)
                _khz.Remove(frequencyKHz);
            Version++;
            snapshot = _khz.Order().ToArray();
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[ListeningPost] Could not save favourites: {ex.Message}");
        }
        return now;
    }
}
