using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NAudio.Lame;
using NAudio.Wave;
using RadioSignal.Dsp;

namespace RadioSignalUI.Services;

/// <summary>
/// The Audio Library: where Listening Post keeps its recordings, apart from the Signal Library's captures. Every
/// recording is three files with one name: the <c>.mp3</c>, a <c>.json</c> sidecar with what an MP3 cannot say
/// (frequency, modulation, source, times), and an <c>.events.jsonl</c> log of what changed while it ran.
/// </summary>
public static partial class AudioLibrary
{
    public static string DefaultDirectory
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "Audio Library");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>How sidecars and event lines are written and read.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>One recording in the library: its MP3 and what its sidecar says.</summary>
    public sealed record Entry(string FileName, long SizeBytes, RecordingSidecar Sidecar);

    /// <summary>The recordings in <paramref name="directory"/>, newest first. Sidecars without their MP3 are left out.</summary>
    public static IReadOnlyList<Entry> List(string directory)
    {
        var entries = new List<Entry>();
        if (!Directory.Exists(directory))
            return entries;
        foreach (string sidecarPath in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                var sidecar = JsonSerializer.Deserialize<RecordingSidecar>(File.ReadAllText(sidecarPath), Json);
                if (sidecar == null || string.IsNullOrEmpty(sidecar.Files.Audio))
                    continue;
                var audio = new FileInfo(Path.Combine(directory, sidecar.Files.Audio));
                if (audio.Exists)
                    entries.Add(new Entry(audio.Name, audio.Length, sidecar));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Not a recording's sidecar, or being written right now
            }
        }
        entries.Sort((a, b) => b.Sidecar.StartedUtc.CompareTo(a.Sidecar.StartedUtc));
        return entries;
    }

    /// <summary>
    /// The full path of a recording's MP3 given its bare file name, or null when the name is not a plain MP3 file
    /// name in <paramref name="directory"/> (so a request can never reach outside the library).
    /// </summary>
    public static string? ResolveAudioPath(string directory, string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName != Path.GetFileName(fileName) ||
            !fileName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            return null;
        string path = Path.Combine(directory, fileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>Deletes a recording: its MP3, its sidecar and its event log. False when there is no such recording.</summary>
    public static bool Delete(string directory, string fileName)
    {
        string? audioPath = ResolveAudioPath(directory, fileName);
        if (audioPath == null)
            return false;
        File.Delete(audioPath);
        File.Delete(Path.ChangeExtension(audioPath, ".json"));
        File.Delete(Path.ChangeExtension(audioPath, ".events.jsonl"));
        File.Delete(RecordingPeaks.PathFor(audioPath));
        File.Delete(RecordingRds.PathFor(audioPath));
        return true;
    }

    /// <summary>
    /// Every file of a recording that is there: the MP3 first, then its sidecar, event log, waveform peaks and raw
    /// RDS. Empty when <paramref name="fileName"/> is not a recording's MP3 in <paramref name="directory"/>.
    /// </summary>
    public static IReadOnlyList<string> FilesOf(string directory, string fileName)
    {
        string? audioPath = ResolveAudioPath(directory, fileName);
        if (audioPath == null)
            return Array.Empty<string>();
        var files = new List<string> { audioPath };
        foreach (string path in SidecarPaths(audioPath))
        {
            if (File.Exists(path))
                files.Add(path);
        }
        return files;
    }

    /// <summary>Where a recording's sidecars go, existing or not, with what each one is.</summary>
    public static IEnumerable<string> SidecarPaths(string audioPath) => new[]
    {
        Path.ChangeExtension(audioPath, ".json"),
        Path.ChangeExtension(audioPath, ".events.jsonl"),
        RecordingPeaks.PathFor(audioPath),
        RecordingRds.PathFor(audioPath),
    };

    /// <summary>What a recording's sidecar file holds, from its name.</summary>
    public static string SidecarKind(string path) =>
        path.EndsWith(".events.jsonl", StringComparison.OrdinalIgnoreCase) ? "Event log"
        : path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "Recording metadata"
        : path.EndsWith(".peaks", StringComparison.OrdinalIgnoreCase) ? "Waveform peaks"
        : path.EndsWith(".rds", StringComparison.OrdinalIgnoreCase) ? "Raw RDS groups"
        : "Sidecar";

    /// <summary>
    /// Renames a recording: its MP3 and every sidecar, and the file names its sidecar records. <paramref name="newName"/>
    /// may leave off the .mp3. Returns the new MP3 file name, or throws with the reason it could not be renamed.
    /// </summary>
    public static string Rename(string directory, string fileName, string newName)
    {
        string audioPath = ResolveAudioPath(directory, fileName) ?? throw new FileNotFoundException("No such recording", fileName);
        string target = newName.Trim();
        if (!target.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            target += ".mp3";
        if (target.Length <= 4 || target != Path.GetFileName(target) || target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("The name contains characters that aren't allowed in file names.");
        string newAudio = Path.Combine(directory, target);
        if (string.Equals(newAudio, audioPath, StringComparison.Ordinal))
            return target;
        bool caseOnly = string.Equals(newAudio, audioPath, StringComparison.OrdinalIgnoreCase);

        var moves = new List<(string From, string To)> { (audioPath, newAudio) };
        foreach (var (from, to) in SidecarPaths(audioPath).Zip(SidecarPaths(newAudio)))
        {
            if (File.Exists(from))
                moves.Add((from, to));
        }
        if (!caseOnly && moves.Any(m => File.Exists(m.To)))
            throw new IOException($"A recording named {target} already exists.");

        var done = new List<(string From, string To)>();
        try
        {
            foreach (var move in moves)
            {
                File.Move(move.From, move.To);
                done.Add(move);
            }
        }
        catch
        {
            // Put back what had moved, so the recording stays whole under its old name
            foreach (var (from, to) in Enumerable.Reverse(done))
            {
                try { File.Move(to, from); } catch (IOException) { }
            }
            throw;
        }

        // The sidecar names the MP3 and the event log: point it at the new names
        string sidecarPath = Path.ChangeExtension(newAudio, ".json");
        if (File.Exists(sidecarPath))
        {
            try
            {
                var sidecar = JsonSerializer.Deserialize<RecordingSidecar>(File.ReadAllText(sidecarPath), Json);
                if (sidecar != null)
                {
                    sidecar.Files.Audio = target;
                    sidecar.Files.Events = Path.GetFileName(Path.ChangeExtension(newAudio, ".events.jsonl"));
                    string temp = sidecarPath + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(sidecar, Json));
                    File.Move(temp, sidecarPath, overwrite: true);
                }
            }
            catch (JsonException) { }
        }
        return target;
    }

    /// <summary>
    /// Finishes recordings that were cut off (the app was killed, the power went): their sidecars still say
    /// "recording". The MP3 itself is whole up to its last frame; this fills in its tag from the sidecar and the
    /// event log and marks the sidecar "recovered". Returns how many were recovered.
    /// </summary>
    public static int RecoverInterrupted(string directory)
    {
        int recovered = 0;
        foreach (string sidecarPath in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                var sidecar = JsonSerializer.Deserialize<RecordingSidecar>(File.ReadAllText(sidecarPath), Json);
                if (sidecar is not { State: "recording" })
                    continue;
                string audioPath = Path.Combine(directory, sidecar.Files.Audio);
                if (!File.Exists(audioPath))
                    continue;

                // What the station last said about itself is in the event log
                string eventsPath = Path.Combine(directory, sidecar.Files.Events);
                if (File.Exists(eventsPath))
                {
                    foreach (string line in File.ReadLines(eventsPath))
                    {
                        try
                        {
                            var entry = JsonSerializer.Deserialize<RecordingEvent>(line, Json);
                            if (entry == null) continue;
                            if (entry.Event == "name") sidecar.Station.Name = entry.Value;
                            else if (entry.Event == "radioText") sidecar.Station.RadioText = entry.Value;
                            else if (entry.Event == "callSign") sidecar.Station.CallSign = entry.Value;
                            else if (entry.Event == "programType") sidecar.Station.ProgramType = entry.Value;
                        }
                        catch (JsonException)
                        {
                            // A line cut off mid-write
                        }
                    }
                }

                var audio = new FileInfo(audioPath);
                sidecar.EndedUtc = audio.LastWriteTimeUtc;
                // Constant bit rate: the length follows from the size
                sidecar.DurationSeconds = Math.Round(Math.Max(0, audio.Length - sidecar.TagBytes) * 8.0 / (sidecar.Audio.BitrateKbps * 1000.0), 2);
                sidecar.TagBytes = Id3v2Tag.Apply(audioPath, StationRecording.TagFor(sidecar));
                sidecar.State = "recovered";
                File.WriteAllText(sidecarPath, JsonSerializer.Serialize(sidecar, Json));
                recovered++;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[AudioLibrary] Could not recover {Path.GetFileName(sidecarPath)}: {ex.Message}");
            }
        }
        return recovered;
    }
}

/// <summary>The <c>.json</c> sidecar of a recording.</summary>
public sealed class RecordingSidecar
{
    public int Version { get; set; } = 1;

    /// <summary>"recording" while it runs, then "complete"; "recovered" when it was cut off and finished later.</summary>
    public string State { get; set; } = "recording";
    public double FrequencyMHz { get; set; }
    public string Modulation { get; set; } = "FM";
    public string Source { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public double? DurationSeconds { get; set; }
    public bool Stereo { get; set; }

    /// <summary>
    /// The noise remover as it was set for listening when the recording began (<see cref="NoiseSetting.EventValue"/>;
    /// the event log has each change after). The audio itself is as received: the player applies this on playback.
    /// </summary>
    public string? Noise { get; set; }

    /// <summary>How the player removes noise from this recording when set there, in place of what was noted while recording.</summary>
    public NoiseSetting? PlaybackNoise { get; set; }

    public double? SnrDbMin { get; set; }
    public double? SnrDbMax { get; set; }

    /// <summary>Bytes reserved for the ID3 tag at the start of the MP3: the audio starts there.</summary>
    public int TagBytes { get; set; }
    public AudioInfo Audio { get; set; } = new();
    public StationInfo Station { get; set; } = new();
    public FileNames Files { get; set; } = new();

    /// <summary>Set on a clip cut from another recording: where it came from.</summary>
    public ClipInfo? Clip { get; set; }

    public sealed class AudioInfo
    {
        public string Codec { get; set; } = "mp3";
        public int SampleRateHz { get; set; }
        public int Channels { get; set; }
        public int BitrateKbps { get; set; }
    }

    public sealed class StationInfo
    {
        public string? Name { get; set; }
        public string? CallSign { get; set; }
        public string? ProgramId { get; set; }
        public string? ProgramType { get; set; }
        public string? RadioText { get; set; }

        /// <summary>RT+ artist and title: set on a clip, from where it starts.</summary>
        public string? Artist { get; set; }
        public string? Title { get; set; }
    }

    public sealed class ClipInfo
    {
        /// <summary>The MP3 it was cut from.</summary>
        public string From { get; set; } = "";
        public double StartSeconds { get; set; }
        public double EndSeconds { get; set; }
    }

    public sealed class FileNames
    {
        public string Audio { get; set; } = "";
        public string Events { get; set; } = "";
    }
}

/// <summary>One line of a recording's <c>.events.jsonl</c>: what changed, and how far into the audio.</summary>
public sealed class RecordingEvent
{
    /// <summary>Seconds of recorded audio before the event.</summary>
    public double T { get; set; }
    public DateTime Utc { get; set; }
    public string Event { get; set; } = "";
    public string? Value { get; set; }
}

/// <summary>What a station is saying about itself and how it is being received, as a recording sees it.</summary>
/// <remarks>
/// <see cref="Noise"/>: the noise remover as set for listening to it (<see cref="NoiseSetting.EventValue"/>), or null
/// when unknown. <see cref="FmNoise"/>: broadcast FM's noise as measured in the multiplex, or null when there is none.
/// </remarks>
public readonly record struct StationSnapshot(string Name, string? CallSign, int? ProgramId, string ProgramType, string RadioText,
    bool Stereo, bool OnAir, double SnrDb, StationRds? Rds = null, string? Noise = null, FmNoiseReading? FmNoise = null);

/// <summary>
/// Broadcast FM's noise as the server measured it in the station's multiplex (<c>FmNoiseMeter</c>): the density k
/// (the multiplex's one-sided noise density at f is k·f²), the stereo width applied to the difference (0 for mono) and
/// the de-emphasis. The Music noise remover works out the hiss at every frequency from it, live and, from the
/// <c>fmNoise</c> events a recording keeps, on playback.
/// </summary>
public readonly record struct FmNoiseReading(double Density, double Width, double DeemphasisSeconds)
{
    /// <summary>A change this big (in dB of density, or in width) is worth a new event; smaller ones are not heard.</summary>
    public const double LogStepDb = 1.0, LogStepWidth = 0.05;

    /// <summary>As the event log keeps it: <c>1.234e-18 0.83 75</c> (density, width, de-emphasis in µs).</summary>
    public string EventValue => string.Create(CultureInfo.InvariantCulture, $"{Density:0.###e+00} {Width:0.00} {DeemphasisSeconds * 1e6:0}");

    /// <summary>Reads an <see cref="EventValue"/> back: null when it is not one.</summary>
    public static FmNoiseReading? FromEventValue(string? value)
    {
        string[] parts = (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double density) || !(density > 0)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double width)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double micros))
            return null;
        return new FmNoiseReading(density, Math.Clamp(width, 0, 1), Math.Max(0, micros) * 1e-6);
    }

    /// <summary>Whether this has moved far enough from <paramref name="logged"/> to be logged again.</summary>
    public bool DiffersFrom(FmNoiseReading logged) =>
        Math.Abs(10 * Math.Log10(Density / logged.Density)) >= LogStepDb
        || Math.Abs(Width - logged.Width) >= LogStepWidth
        || Math.Abs(DeemphasisSeconds - logged.DeemphasisSeconds) > 1e-6;
}

/// <summary>The rest of what a station sends over RDS, beyond its name and text, as a recording sees it.</summary>
public sealed record StationRds(
    bool? TrafficProgram, bool? TrafficAnnouncement, bool? Music, int? DecoderInfo,
    IReadOnlyList<double> AlternativeFrequencies, int? ExtendedCountryCode, string ProgramTypeLabel, string LongName,
    IReadOnlyList<KeyValuePair<string, string>> RadioTextPlus, int RadioTextPlusItem,
    DateTime? ClockTime, TimeSpan ClockOffset, long ClockCount,
    string NameFrame, long NameFrameCount,
    bool Synced, double BlockErrorRate, string OpenDataApplications)
{
    /// <summary>
    /// What stands until it changes, as event names and values for the log: traffic flags, music or speech, decoder
    /// information, alternative frequencies, country code, programme type name, long name, open data applications.
    /// (RT+ tags are logged on their own: an item's tags go together.)
    /// </summary>
    public IEnumerable<(string Event, string Value)> State()
    {
        if (TrafficProgram is bool tp) yield return ("tp", tp ? "on" : "off");
        if (TrafficAnnouncement is bool ta) yield return ("ta", ta ? "on" : "off");
        if (Music is bool music) yield return ("ms", music ? "music" : "speech");
        if (DecoderInfo is int di) yield return ("di", DecoderInfoText(di));
        if (AlternativeFrequencies.Count > 0) yield return ("af", string.Join(", ", AlternativeFrequencies.Select(f => f.ToString("0.0", CultureInfo.InvariantCulture))) + " MHz");
        if (ExtendedCountryCode is int ecc) yield return ("ecc", ecc.ToString("X2"));
        if (ProgramTypeLabel.Length > 0) yield return ("ptyn", ProgramTypeLabel);
        if (LongName.Length > 0) yield return ("longName", LongName);
        if (OpenDataApplications.Length > 0) yield return ("oda", OpenDataApplications);
    }

    /// <summary>The four DI bits in words.</summary>
    public static string DecoderInfoText(int di)
    {
        var parts = new List<string> { (di & 1) != 0 ? "stereo" : "mono" };
        if ((di & 2) != 0) parts.Add("artificial head");
        if ((di & 4) != 0) parts.Add("compressed");
        parts.Add((di & 8) != 0 ? "dynamic PTY" : "static PTY");
        return string.Join(", ", parts);
    }

    /// <summary>How the clock time reads in the log: UTC to the minute, then the local offset the station gives.</summary>
    public string? ClockText => ClockTime is DateTime t
        ? $"{t:yyyy-MM-dd HH:mm}Z, local {(ClockOffset < TimeSpan.Zero ? "−" : "+")}{ClockOffset.Duration():hh\\:mm}"
        : null;
}

/// <summary>
/// One station being recorded to the Audio Library as a constant-bit-rate stereo MP3.
/// <para>
/// Built to survive being cut off: MP3 frames stand on their own, so the file is playable up to whatever was last
/// written; the sidecar exists from the first moment; and metadata that arrives while recording (a new song title)
/// is appended to the event log, never written into the MP3. Only <see cref="Finish"/> touches the MP3's tag, in the
/// space reserved for it at the start. A recording that never reached <see cref="Finish"/> is completed by
/// <see cref="AudioLibrary.RecoverInterrupted"/>.
/// </para>
/// Not thread-safe: one thread at a time.
/// </summary>
public sealed class StationRecording : IDisposable
{
    public const int SampleRateHz = 48_000, BitrateKbps = 128;

    /// <summary>Room for the final tag: far more than a station's text needs, so the file is hardly ever rewritten.</summary>
    public const int ReservedTagBytes = 8192;

    private readonly string _directory;
    private readonly string _sidecarPath;
    private readonly FileStream _file;
    private readonly LameMP3FileWriter _encoder;
    private readonly StreamWriter _events;
    private readonly RecordingPeaks.Writer _peaks;
    private readonly RecordingSidecar _sidecar;
    private StationSnapshot _last;
    private byte[] _pcm = Array.Empty<byte>();
    private long _frames;
    private long _framesAtFlush;
    private bool _finished;

    public StationRecording(string directory, double frequencyMHz, string source, StationSnapshot station, DateTime? startedUtc = null, string modulation = "FM")
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        var started = startedUtc ?? DateTime.UtcNow;

        string label = station.Name.Length > 0 ? station.Name : station.CallSign ?? "";
        string baseName = $"{started.ToLocalTime():yyyyMMdd_HHmmss}_{RadioSignal.ListeningPost.ListeningPostBand.FormatMHz(frequencyMHz)}MHz" +
                          (label.Length > 0 ? "_" + label.Trim().Replace(' ', '-') : "");
        foreach (char c in Path.GetInvalidFileNameChars())
            baseName = baseName.Replace(c, '_');
        string unique = baseName;
        for (int n = 2; File.Exists(Path.Combine(directory, unique + ".mp3")); n++)
            unique = $"{baseName}_{n}";

        AudioPath = Path.Combine(directory, unique + ".mp3");
        _sidecarPath = Path.Combine(directory, unique + ".json");
        _sidecar = new RecordingSidecar
        {
            FrequencyMHz = frequencyMHz,
            Modulation = modulation,
            Source = source,
            StartedUtc = started,
            TagBytes = ReservedTagBytes,
            Stereo = station.Stereo,
            Noise = station.Noise,
            Audio = new RecordingSidecar.AudioInfo { SampleRateHz = SampleRateHz, Channels = 2, BitrateKbps = BitrateKbps },
            Files = new RecordingSidecar.FileNames { Audio = unique + ".mp3", Events = unique + ".events.jsonl" },
        };
        _last = station;
        CopyStation(station);

        // The tag's space comes first; the encoder then writes its frames behind it and never seeks back
        _file = new FileStream(AudioPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        _file.Write(Id3v2Tag.Build(TagFor(_sidecar), ReservedTagBytes));
        _encoder = new LameMP3FileWriter(_file, new WaveFormat(SampleRateHz, 16, 2), new LameConfig
        {
            BitRate = BitrateKbps,
            Mode = MPEGMode.JointStereo,
            WriteVBRTag = false, // constant bit rate needs no index frame, which would have to be rewritten at the end
        });

        _peaks = new RecordingPeaks.Writer(RecordingPeaks.PathFor(AudioPath), SampleRateHz);
        _rds = new RecordingRds.Writer(RecordingRds.PathFor(AudioPath));

        _events = new StreamWriter(Path.Combine(directory, _sidecar.Files.Events), append: false, new UTF8Encoding(false)) { AutoFlush = true };
        WriteSidecar();
        Log("start", $"{RadioSignal.ListeningPost.ListeningPostBand.FormatMHz(frequencyMHz)} MHz {modulation} from {source}");
        // The log holds changes; it starts with how things stand, so any point in it can be replayed (a clip cut
        // from the middle knows what the station was saying where it begins)
        if (station.Name.Length > 0) Log("name", station.Name);
        if (station.CallSign != null) Log("callSign", station.CallSign);
        if (station.ProgramId is int pi) Log("programId", pi.ToString("X4"));
        if (station.ProgramType.Length > 0) Log("programType", station.ProgramType);
        if (station.RadioText.Length > 0) Log("radioText", station.RadioText);
        Log(station.Stereo ? "stereo" : "mono", null);
        Log(station.OnAir ? "onAir" : "offAir", null);
        if (station.Noise != null) Log("noise", station.Noise);
        LogFmNoise(station);
        if (station.Rds is { } rds)
        {
            foreach (var (name, value) in rds.State())
                Log(name, value);
            foreach (var tag in rds.RadioTextPlus)
                Log("rtPlus", $"{tag.Key}: {tag.Value}");
            LogSignal(station);
        }
    }

    /// <summary>How often reception is sampled into the log, in seconds of audio.</summary>
    public const double SignalEverySeconds = 5;

    private readonly RecordingRds.Writer _rds;
    private double _nextSignal = SignalEverySeconds;

    /// <summary>For the engine thread only: how many of the station's raw RDS groups have been handed over.</summary>
    internal long RdsCursor { get; set; } = -1;

    /// <summary>Keeps RDS groups as received, at the current position in the audio.</summary>
    public void WriteRds(ReadOnlySpan<RdsGroup> groups)
    {
        if (!_finished && groups.Length > 0)
            _rds.Write(Seconds, groups);
    }

    private FmNoiseReading? _fmNoiseLogged;

    /// <summary>
    /// Logs broadcast FM's measured noise (<c>fmNoise</c>) when it is first known and whenever it moves by a step
    /// that can be heard, so the player removes noise on playback as it was removed live.
    /// </summary>
    private void LogFmNoise(StationSnapshot now)
    {
        if (now.FmNoise is not { } reading || (_fmNoiseLogged is { } logged && !reading.DiffersFrom(logged)))
            return;
        Log("fmNoise", reading.EventValue);
        _fmNoiseLogged = reading;
    }

    /// <summary>A reception sample: SNR in dB, the share of RDS blocks that failed, and whether RDS is locked.</summary>
    private void LogSignal(StationSnapshot now)
    {
        if (now.Rds is not { } rds)
            return;
        Log("signal", string.Create(CultureInfo.InvariantCulture,
            $"{now.SnrDb:0.0};{(rds.Synced ? rds.BlockErrorRate : 1.0):0.000};{(rds.Synced ? 1 : 0)}"));
    }

    public string AudioPath { get; }

    public double FrequencyMHz => _sidecar.FrequencyMHz;

    /// <summary>Seconds of audio recorded so far.</summary>
    public double Seconds => (double)Interlocked.Read(ref _frames) / SampleRateHz;

    /// <summary>
    /// Notes what the station says and how it is received now; anything that changed since the last call goes into
    /// the event log, at the current position in the audio.
    /// </summary>
    public void Observe(StationSnapshot now)
    {
        if (_finished)
            return;
        if (now.Name != _last.Name && now.Name.Length > 0) Log("name", now.Name);
        if (now.CallSign != _last.CallSign && now.CallSign != null) Log("callSign", now.CallSign);
        if (now.ProgramType != _last.ProgramType && now.ProgramType.Length > 0) Log("programType", now.ProgramType);
        if (now.RadioText != _last.RadioText && now.RadioText.Length > 0) Log("radioText", now.RadioText);
        if (now.ProgramId != _last.ProgramId && now.ProgramId is int pi) Log("programId", pi.ToString("X4"));
        if (now.Stereo != _last.Stereo) Log(now.Stereo ? "stereo" : "mono", null);
        if (now.OnAir != _last.OnAir) Log(now.OnAir ? "onAir" : "offAir", null);
        if (now.Noise != _last.Noise && now.Noise != null) Log("noise", now.Noise);
        LogFmNoise(now);
        if (now.Rds is { } rds)
            ObserveRds(now, rds, _last.Rds);
        if (now.OnAir)
        {
            double? lo = _sidecar.SnrDbMin, hi = _sidecar.SnrDbMax;
            _sidecar.SnrDbMin = Math.Min(_sidecar.SnrDbMin ?? now.SnrDb, Math.Round(now.SnrDb, 1));
            _sidecar.SnrDbMax = Math.Max(_sidecar.SnrDbMax ?? now.SnrDb, Math.Round(now.SnrDb, 1));
            _sidecarDirty |= lo != _sidecar.SnrDbMin || hi != _sidecar.SnrDbMax;
        }
        _sidecarDirty |= now.Stereo && !_sidecar.Stereo;
        _sidecar.Stereo |= now.Stereo;
        _last = now;
        CopyStation(now);
    }

    private void ObserveRds(StationSnapshot now, StationRds rds, StationRds? last)
    {
        // What stands until it changes
        var before = last?.State().ToDictionary(p => p.Event, p => p.Value) ?? new Dictionary<string, string>();
        foreach (var (name, value) in rds.State())
        {
            if (!before.TryGetValue(name, out var had) || had != value)
                Log(name, value);
        }

        // RT+: a new item clears the tags of the last; then each tag as it is read
        bool newItem = last != null && rds.RadioTextPlusItem != last.RadioTextPlusItem;
        if (newItem)
            Log("rtPlusItem", null);
        if (newItem || last == null || !ReferenceEquals(rds.RadioTextPlus, last.RadioTextPlus))
        {
            var had = newItem || last == null ? new Dictionary<string, string>() : last.RadioTextPlus.ToDictionary(p => p.Key, p => p.Value);
            foreach (var tag in rds.RadioTextPlus)
            {
                if (!had.TryGetValue(tag.Key, out var value) || value != tag.Value)
                    Log("rtPlus", $"{tag.Key}: {tag.Value}");
            }
        }

        // Moments: the clock time each time it is sent, a scrolling name's frames
        if (last != null && rds.ClockCount != last.ClockCount && rds.ClockText is { } clock)
            Log("clock", clock);
        if (last != null && rds.NameFrameCount != last.NameFrameCount && rds.NameFrame.Trim().Length > 0)
            Log("psText", rds.NameFrame);

        // Reception, every few seconds of audio while on the air
        if (now.OnAir && Seconds >= _nextSignal)
        {
            _nextSignal = Math.Floor(Seconds / SignalEverySeconds + 1) * SignalEverySeconds;
            LogSignal(now);
        }
    }

    /// <summary>Appends audio (±1.0 full scale).</summary>
    public void Write(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        if (_finished || left.Length == 0)
            return;
        int bytes = left.Length * 4;
        if (_pcm.Length < bytes)
            _pcm = new byte[bytes];
        for (int i = 0; i < left.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(_pcm.AsSpan(4 * i), (short)Math.Clamp(left[i] * 32767f, -32767f, 32767f));
            BinaryPrimitives.WriteInt16LittleEndian(_pcm.AsSpan(4 * i + 2), (short)Math.Clamp(right[i] * 32767f, -32767f, 32767f));
        }
        _encoder.Write(_pcm, 0, bytes);
        _peaks.Write(left, right);
        long frames = Interlocked.Add(ref _frames, left.Length);

        // Hand what is encoded to the operating system about once a second, so little is lost if the app dies
        if (frames - _framesAtFlush >= SampleRateHz)
        {
            _framesAtFlush = frames;
            _file.Flush();
            _peaks.Flush();
            _rds.Flush();
            // The library lists recordings by their sidecars: keep what it shows (name, text, SNR) current
            if (_sidecarDirty)
                _sidecarDirty = !TryWriteSidecar();
        }
    }

    private bool _sidecarDirty;

    /// <summary>Ends the recording: closes the audio, writes the final tag into the reserved space and completes the sidecar.</summary>
    public void Finish()
    {
        if (_finished)
            return;
        _finished = true;
        Log("stop", null);
        _events.Dispose();
        try { _peaks.Dispose(); } catch (IOException ex) { Console.WriteLine($"[AudioLibrary] Peaks close failed: {ex.Message}"); }
        try { _rds.Dispose(); } catch (IOException ex) { Console.WriteLine($"[AudioLibrary] RDS close failed: {ex.Message}"); }
        try { _encoder.Dispose(); } catch (Exception ex) { Console.WriteLine($"[AudioLibrary] Encoder close failed: {ex.Message}"); }
        try { _file.Dispose(); } catch { }

        _sidecar.EndedUtc = DateTime.UtcNow;
        _sidecar.DurationSeconds = Math.Round(Seconds, 2);
        try
        {
            _sidecar.TagBytes = Id3v2Tag.Apply(AudioPath, TagFor(_sidecar));
            _sidecar.State = "complete";
        }
        catch (IOException ex)
        {
            // The audio is safe; the sidecar still says "recording", so the tag is filled in at the next start
            Console.WriteLine($"[AudioLibrary] Could not tag {Path.GetFileName(AudioPath)}: {ex.Message}");
        }
        WriteSidecar();
    }

    /// <summary>Closes the files as a crash would leave them, without finishing. For tests of recovery.</summary>
    public void Abandon()
    {
        _finished = true;
        _events.Dispose();
        _peaks.Dispose();
        _rds.Dispose();
        _file.Flush();
        _file.Dispose();
    }

    public void Dispose() => Finish();

    /// <summary>Adds a line to the event log at <paramref name="seconds"/> into the audio (a bookmark), wherever recording is now.</summary>
    public void AddEvent(double seconds, string name, string? value)
    {
        if (_finished)
            return;
        var entry = new RecordingEvent { T = Math.Round(seconds, 2), Utc = DateTime.UtcNow, Event = name, Value = value };
        _events.WriteLine(JsonSerializer.Serialize(entry, LineJson));
    }

    /// <summary>Sets how the player removes noise from this recording (null: as noted while recording).</summary>
    public void SetPlaybackNoise(NoiseSetting? setting)
    {
        _sidecar.PlaybackNoise = setting;
        _sidecarDirty = !TryWriteSidecar();
    }

    private void CopyStation(StationSnapshot station)
    {
        var s = _sidecar.Station;
        string? name = s.Name, call = s.CallSign, pi = s.ProgramId, pty = s.ProgramType, text = s.RadioText;
        if (station.Name.Length > 0) s.Name = station.Name;
        if (station.CallSign != null) s.CallSign = station.CallSign;
        if (station.ProgramId is int id) s.ProgramId = id.ToString("X4");
        if (station.ProgramType.Length > 0) s.ProgramType = station.ProgramType;
        if (station.RadioText.Length > 0) s.RadioText = station.RadioText;
        if (name != s.Name || call != s.CallSign || pi != s.ProgramId || pty != s.ProgramType || text != s.RadioText)
            _sidecarDirty = true;
    }

    private void Log(string name, string? value)
    {
        var entry = new RecordingEvent { T = Math.Round(Seconds, 2), Utc = DateTime.UtcNow, Event = name, Value = value };
        _events.WriteLine(JsonSerializer.Serialize(entry, LineJson));
    }

    private static readonly JsonSerializerOptions LineJson = new(AudioLibrary.Json) { WriteIndented = false };

    private void WriteSidecar() => File.WriteAllText(_sidecarPath, JsonSerializer.Serialize(_sidecar, AudioLibrary.Json));

    /// <summary>
    /// Rewrites the sidecar while recording, whole or not at all (written aside, then swapped in), so the library
    /// never reads half of one. False when a reader has it open just now: try again later.
    /// </summary>
    private bool TryWriteSidecar()
    {
        string temp = _sidecarPath + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_sidecar, AudioLibrary.Json));
            File.Move(temp, _sidecarPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The MP3 tag that says what a sidecar says, as far as a tag can.</summary>
    internal static Id3v2Tag.Content TagFor(RecordingSidecar sidecar)
    {
        string frequency = RadioSignal.ListeningPost.ListeningPostBand.FormatMHz(sidecar.FrequencyMHz);
        string who = sidecar.Station.Name ?? sidecar.Station.CallSign ?? sidecar.Modulation;
        var local = sidecar.StartedUtc.ToLocalTime();
        var tag = new Id3v2Tag.Content { Comment = sidecar.Station.RadioText };
        string station = sidecar.Station.CallSign is { } call && call != who ? $"{who} ({call})" : who;
        if (sidecar.Station.Title is { Length: > 0 } title)
        {
            // A clip of a song the station tagged with RT+: the song is what it is
            tag.Text.Add(("TIT2", title));
            tag.Text.Add(("TPE1", sidecar.Station.Artist ?? station));
            tag.UserText.Add(("STATION", $"{station} {frequency} MHz, {local:yyyy-MM-dd HH:mm}"));
        }
        else
        {
            tag.Text.Add(("TIT2", $"{who} {frequency} MHz, {local:yyyy-MM-dd HH:mm}"));
            tag.Text.Add(("TPE1", station));
        }
        tag.Text.Add(("TALB", "Listening Post"));
        tag.Text.Add(("TYER", local.Year.ToString(CultureInfo.InvariantCulture)));
        tag.Text.Add(("TCON", sidecar.Station.ProgramType ?? ""));
        tag.UserText.Add(("FREQUENCY_MHZ", frequency));
        tag.UserText.Add(("MODULATION", sidecar.Modulation));
        tag.UserText.Add(("CALLSIGN", sidecar.Station.CallSign ?? ""));
        tag.UserText.Add(("RDS_PI", sidecar.Station.ProgramId ?? ""));
        tag.UserText.Add(("SOURCE", sidecar.Source));
        tag.UserText.Add(("STARTED_UTC", sidecar.StartedUtc.ToString("o", CultureInfo.InvariantCulture)));
        tag.UserText.Add(("ENDED_UTC", sidecar.EndedUtc?.ToString("o", CultureInfo.InvariantCulture) ?? ""));
        return tag;
    }
}
