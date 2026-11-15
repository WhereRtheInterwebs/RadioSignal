using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace RadioSignalUI.Services;

/// <summary>
/// How the noise remover is set for one frequency: on or off, the engine, and how hard it works (0..100). Applied
/// only to what is heard (noiseRemover.js); recordings keep the audio as received and note the setting in their event
/// log, so the Audio Library player can apply it again (or a setting of its own) on playback.
/// </summary>
public sealed record NoiseSetting(bool On, string Engine, int Strength)
{
    /// <summary>Engines: <see cref="Ai"/> is Voice AI, RNNoise's speech network blended with Voice (noiseRemover.js).</summary>
    public const string Auto = "auto", Music = "music", Voice = "voice", Ai = "ai";

    public static readonly NoiseSetting Default = new(false, Auto, 50);

    /// <summary>Whether <paramref name="engine"/> is one of the engines themselves (not Auto).</summary>
    public static bool IsEngine(string? engine) => engine is Music or Voice or Ai;

    /// <summary>The same setting with an engine it knows and the strength within 0..100.</summary>
    public NoiseSetting Normalized() => this with
    {
        Engine = IsEngine(Engine) ? Engine : Auto,
        Strength = Math.Clamp(Strength, 0, 100),
    };

    /// <summary>
    /// The setting as a recording's event log keeps it: <c>off</c>, or the engine in use and the strength, with
    /// <c>(auto)</c> when Auto chose the engine: <c>voice 60 (auto)</c>.
    /// </summary>
    public string EventValue(string engineInUse) =>
        !On ? "off" : string.Create(CultureInfo.InvariantCulture, $"{engineInUse} {Strength}{(Engine == Auto ? " (auto)" : "")}");

    /// <summary>Reads an <see cref="EventValue"/> back: null when it is not one.</summary>
    public static NoiseSetting? FromEventValue(string? value)
    {
        if (value == "off")
            return Default;
        string[] parts = (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !IsEngine(parts[0]) || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int strength))
            return null;
        return new NoiseSetting(true, parts[0], Math.Clamp(strength, 0, 100));
    }
}

/// <summary>
/// The noise remover's setting for each frequency, kept on the server so it follows the frequency: a station that
/// always needs it at one setting keeps it, in every browser and across restarts. Keyed by band and frequency
/// (<c>fm:97900</c>), so other bands can keep their own.
/// </summary>
public sealed class StationNoiseSettings
{
    public const string FmBand = "fm";

    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, NoiseSetting> _settings = new();
    private Timer? _saveTimer;

    public StationNoiseSettings(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "listening-post-noise.json");
        try
        {
            if (File.Exists(_path))
            {
                var read = JsonSerializer.Deserialize<Dictionary<string, NoiseSetting>>(File.ReadAllText(_path), AudioLibrary.Json);
                if (read != null)
                    _settings = read.ToDictionary(p => p.Key, p => p.Value.Normalized());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.WriteLine($"[ListeningPost] Could not read noise remover settings: {ex.Message}");
        }
    }

    /// <summary>Goes up by one on every change, so a page can tell when to send the settings to its browser again.</summary>
    public int Version { get; private set; }

    private static string Key(string band, int frequencyKHz) => $"{band}:{frequencyKHz.ToString(CultureInfo.InvariantCulture)}";

    public NoiseSetting Get(int frequencyKHz, string band = FmBand)
    {
        lock (_gate)
            return _settings.TryGetValue(Key(band, frequencyKHz), out var setting) ? setting : NoiseSetting.Default;
    }

    /// <summary>
    /// Sets a frequency's noise remover. The file is written half a second after the last change, so dragging the
    /// strength does not write it on every step; <see cref="Flush"/> writes it at once.
    /// </summary>
    public void Set(int frequencyKHz, NoiseSetting setting, string band = FmBand)
    {
        setting = setting.Normalized();
        lock (_gate)
        {
            if (setting == NoiseSetting.Default)
                _settings.Remove(Key(band, frequencyKHz));
            else
                _settings[Key(band, frequencyKHz)] = setting;
            Version++;
            _saveTimer ??= new Timer(_ => Flush());
            _saveTimer.Change(TimeSpan.FromMilliseconds(500), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Writes the settings to disk now.</summary>
    public void Flush()
    {
        string json;
        lock (_gate)
            json = JsonSerializer.Serialize(_settings.OrderBy(p => p.Key).ToDictionary(p => p.Key, p => p.Value), AudioLibrary.Json);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            lock (_path)
            {
                File.WriteAllText(temp, json);
                File.Move(temp, _path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[ListeningPost] Could not save noise remover settings: {ex.Message}");
        }
    }
}

/// <summary>
/// The noise remover's Auto engine for FM: Voice or Music for each station, from what it sends over RDS.
/// <list type="number">
/// <item>A station seen switching its music/speech flag keeps that flag up to date: follow it.</item>
/// <item>Otherwise its programme type: news, information, sports, talk and the like are speech; the rest music.</item>
/// <item>No programme type yet (or no RDS at all): music, the safe choice for broadcast FM.</item>
/// </list>
/// A change has to stand for <see cref="HoldSeconds"/> before the engine follows it, so a short advert or a flag
/// flickering on a weak signal does not switch it back and forth. Updated on the engine thread; read from any.
/// </summary>
public sealed class NoiseAutoEngine
{
    public const double HoldSeconds = 3;

    /// <summary>RBDS programme types that are speech: News, Information, Sports, Talk, Religious Talk, Personality,
    /// Spanish Talk, Weather, Emergency Test, Emergency.</summary>
    private static readonly HashSet<int> SpeechTypes = new() { 1, 2, 3, 4, 20, 21, 24, 29, 30, 31 };

    private sealed class State
    {
        public bool? LastFlag;
        public bool FlagMoves;
        public string? Engine;
        public string Reason = "";
        public string? Pending;
        public double PendingSeconds;
    }

    private readonly ConcurrentDictionary<int, State> _states = new();

    /// <summary>The engine Auto chose for a station and why. Music, with no reason, for one not heard yet.</summary>
    public (string Engine, string Reason) For(int frequencyKHz) =>
        _states.TryGetValue(frequencyKHz, out var s) && s.Engine != null ? (s.Engine, s.Reason) : (NoiseSetting.Music, "");

    /// <summary>
    /// Takes what a station's RDS says now, <paramref name="elapsedSeconds"/> after the last call. Returns whether the
    /// engine chosen for it changed.
    /// </summary>
    public bool Update(int frequencyKHz, bool? musicFlag, int programType, string programTypeName, double elapsedSeconds)
    {
        var s = _states.GetOrAdd(frequencyKHz, _ => new State());
        if (musicFlag is bool flag)
        {
            if (s.LastFlag is bool last && last != flag)
                s.FlagMoves = true;
            s.LastFlag = flag;
        }

        string engine, reason;
        if (s.FlagMoves && musicFlag is bool now)
        {
            engine = now ? NoiseSetting.Music : NoiseSetting.Voice;
            reason = now ? "RDS says music now" : "RDS says speech now";
        }
        else if (programType > 0)
        {
            engine = SpeechTypes.Contains(programType) ? NoiseSetting.Voice : NoiseSetting.Music;
            reason = $"programme type {programTypeName}";
        }
        else
        {
            engine = NoiseSetting.Music;
            reason = "no programme type sent";
        }

        if (s.Engine == null)
        {
            s.Engine = engine;
            s.Reason = reason;
            return true;
        }
        if (engine == s.Engine)
        {
            s.Pending = null;
            s.Reason = reason;
            return false;
        }
        if (s.Pending != engine)
        {
            s.Pending = engine;
            s.PendingSeconds = 0;
        }
        s.PendingSeconds += elapsedSeconds;
        if (s.PendingSeconds < HoldSeconds)
            return false;
        s.Engine = engine;
        s.Reason = reason;
        s.Pending = null;
        return true;
    }

    /// <summary>Forgets every station (listening stopped).</summary>
    public void Clear() => _states.Clear();
}
