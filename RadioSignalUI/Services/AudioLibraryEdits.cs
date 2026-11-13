using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RadioSignalUI.Services;

/// <summary>How a station stood at one moment of a recording, replayed from its event log.</summary>
public sealed record StationState(string? Name, string? CallSign, string? ProgramId, string? ProgramType, string? RadioText,
    bool? Stereo, bool? OnAir);

public static partial class AudioLibrary
{
    /// <summary>Events that say what a station is (and so are replayed); the rest mark moments.</summary>
    private static readonly HashSet<string> StateEvents = new() { "name", "callSign", "programType", "radioText", "stereo", "mono", "onAir", "offAir" };

    /// <summary>The sidecar of the recording whose MP3 is <paramref name="fileName"/>, or null.</summary>
    public static RecordingSidecar? ReadSidecar(string directory, string fileName)
    {
        string? audioPath = ResolveAudioPath(directory, fileName);
        if (audioPath == null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<RecordingSidecar>(File.ReadAllText(Path.ChangeExtension(audioPath, ".json")), Json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A recording's event log, in the order written (lines cut off mid-write are skipped).</summary>
    public static List<RecordingEvent> ReadEvents(string directory, RecordingSidecar sidecar)
    {
        var events = new List<RecordingEvent>();
        string path = Path.Combine(directory, sidecar.Files.Events);
        if (string.IsNullOrEmpty(sidecar.Files.Events) || !File.Exists(path))
            return events;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0)
                    continue;
                try
                {
                    if (JsonSerializer.Deserialize<RecordingEvent>(line, Json) is { } entry)
                        events.Add(entry);
                }
                catch (JsonException) { }
            }
        }
        catch (IOException) { }
        return events;
    }

    /// <summary>
    /// What the station was saying about itself <paramref name="seconds"/> into the recording: the last value each
    /// field was given at or before then. A field never logged at all takes the sidecar's value (it never changed);
    /// one first logged later is unknown (the recording started before the log kept a starting state).
    /// </summary>
    public static StationState StateAt(IReadOnlyList<RecordingEvent> events, RecordingSidecar sidecar, double seconds)
    {
        string? name = null, call = null, pty = null, text = null;
        bool? stereo = null, onAir = null;
        var seen = new HashSet<string>();
        foreach (var e in events)
        {
            string field = e.Event switch { "stereo" or "mono" => "stereo", "onAir" or "offAir" => "onAir", _ => e.Event };
            seen.Add(field);
            if (e.T > seconds + 1e-6 || !StateEvents.Contains(e.Event))
                continue;
            switch (e.Event)
            {
                case "name": name = e.Value; break;
                case "callSign": call = e.Value; break;
                case "programType": pty = e.Value; break;
                case "radioText": text = e.Value; break;
                case "stereo": stereo = true; break;
                case "mono": stereo = false; break;
                case "onAir": onAir = true; break;
                case "offAir": onAir = false; break;
            }
        }
        var s = sidecar.Station;
        if (!seen.Contains("name")) name ??= s.Name;
        if (!seen.Contains("callSign")) call ??= s.CallSign;
        if (!seen.Contains("programType")) pty ??= s.ProgramType;
        if (!seen.Contains("radioText")) text ??= s.RadioText;
        if (!seen.Contains("stereo")) stereo ??= sidecar.Stereo;
        return new StationState(name, call, s.ProgramId, pty, text, stereo, onAir);
    }

    /// <summary>
    /// The clock time of a point in the audio. Nothing is recorded while a station is off the air, so audio time
    /// and clock time drift apart: the nearest logged event before the point anchors it.
    /// </summary>
    public static DateTime UtcAt(IReadOnlyList<RecordingEvent> events, RecordingSidecar sidecar, double seconds)
    {
        // Event clock times are measured from the log's own start, so they line up with the sidecar's start time
        var startEvent = events.FirstOrDefault(e => e.Event == "start" && e.Utc != default);
        TimeSpan anchor = TimeSpan.Zero;
        double anchorT = 0;
        foreach (var e in events)
        {
            if (startEvent == null || e.Event == "bookmark" || e.T > seconds || e.T < anchorT || e.Utc == default)
                continue;
            anchor = e.Utc - startEvent.Utc;
            anchorT = e.T;
        }
        return sidecar.StartedUtc + anchor + TimeSpan.FromSeconds(seconds - anchorT);
    }

    /// <summary>
    /// Cuts <paramref name="startSeconds"/> to <paramref name="endSeconds"/> of a recording into a new recording
    /// beside it: the frames are copied as they are (no re-encoding, so nothing is lost and it takes no time at any
    /// length), and it works on a recording still running. The clip's event log opens with the station's state at
    /// the cut, its sidecar and tag say what the station was saying there, and its peaks are cut from the
    /// original's. Returns the clip's MP3 file name.
    /// </summary>
    public static string Cut(string directory, string fileName, double startSeconds, double endSeconds)
    {
        string audioPath = ResolveAudioPath(directory, fileName) ?? throw new FileNotFoundException("No such recording", fileName);
        var sidecar = ReadSidecar(directory, fileName) ?? throw new InvalidDataException("The recording has no readable sidecar.");
        var layout = Mp3Layout.For(sidecar) ?? throw new NotSupportedException("Only constant-bit-rate recordings can be cut.");

        long frames = layout.FramesIn(new FileInfo(audioPath).Length);
        long f0 = Math.Clamp(layout.FrameAt(Math.Min(startSeconds, endSeconds)), 0, frames);
        long f1 = Math.Clamp((long)Math.Ceiling(Math.Max(startSeconds, endSeconds) / layout.FrameSeconds - 1e-9), f0, frames);
        if (f1 - f0 < 1)
            throw new ArgumentException("The selection holds no audio.");
        double s0 = f0 * layout.FrameSeconds, s1 = f1 * layout.FrameSeconds;

        var events = ReadEvents(directory, sidecar);
        var state = StateAt(events, sidecar, s0);
        DateTime startedUtc = UtcAt(events, sidecar, s0), endedUtc = UtcAt(events, sidecar, s1);

        bool stereoInside = events.Any(e => e.Event == "stereo" && e.T > s0 && e.T < s1);
        var clip = new RecordingSidecar
        {
            State = "complete",
            FrequencyMHz = sidecar.FrequencyMHz,
            Modulation = sidecar.Modulation,
            Source = sidecar.Source,
            StartedUtc = startedUtc,
            EndedUtc = endedUtc,
            DurationSeconds = Math.Round(s1 - s0, 3),
            Stereo = state.Stereo == true || stereoInside,
            Audio = new RecordingSidecar.AudioInfo
            {
                Codec = sidecar.Audio.Codec, SampleRateHz = sidecar.Audio.SampleRateHz,
                Channels = sidecar.Audio.Channels, BitrateKbps = sidecar.Audio.BitrateKbps,
            },
            Station = new RecordingSidecar.StationInfo
            {
                Name = state.Name, CallSign = state.CallSign, ProgramId = state.ProgramId,
                ProgramType = state.ProgramType, RadioText = state.RadioText,
            },
            Clip = new RecordingSidecar.ClipInfo { From = fileName, StartSeconds = Math.Round(s0, 3), EndSeconds = Math.Round(s1, 3) },
        };

        string label = state.Name ?? state.CallSign ?? "";
        string baseName = $"{startedUtc.ToLocalTime():yyyyMMdd_HHmmss}_{sidecar.FrequencyMHz.ToString("F1", CultureInfo.InvariantCulture)}MHz" +
                          (label.Length > 0 ? "_" + label.Trim().Replace(' ', '-') : "") + "_clip";
        foreach (char c in Path.GetInvalidFileNameChars())
            baseName = baseName.Replace(c, '_');
        string unique = baseName;
        for (int n = 2; File.Exists(Path.Combine(directory, unique + ".mp3")) || File.Exists(Path.Combine(directory, unique + ".json")); n++)
            unique = $"{baseName}_{n}";
        clip.Files = new RecordingSidecar.FileNames { Audio = unique + ".mp3", Events = unique + ".events.jsonl" };
        string clipAudio = Path.Combine(directory, clip.Files.Audio);

        try
        {
            // The audio: a fresh tag (with room to spare, as the recorder leaves), then the frames as they are
            var tag = Id3v2Tag.Build(StationRecording.TagFor(clip), StationRecording.ReservedTagBytes);
            clip.TagBytes = tag.Length;
            using (var source = new FileStream(audioPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var target = new FileStream(clipAudio, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                target.Write(tag);
                source.Position = layout.OffsetOf(f0);
                RecordingPeaks.CopyBytes(source, target, (f1 - f0) * layout.FrameBytes);
            }

            // The event log: where it came from, the state at the cut, then what happened inside it
            var lines = new List<RecordingEvent>
            {
                new() { T = 0, Utc = startedUtc, Event = "start", Value = $"Clip of {fileName} from {Clock(s0)} to {Clock(s1)}" },
            };
            void Add(string name, string? value) => lines.Add(new RecordingEvent { T = 0, Utc = startedUtc, Event = name, Value = value });
            if (state.Name != null) Add("name", state.Name);
            if (state.CallSign != null) Add("callSign", state.CallSign);
            if (state.ProgramType != null) Add("programType", state.ProgramType);
            if (state.RadioText != null) Add("radioText", state.RadioText);
            if (state.Stereo is bool stereo) Add(stereo ? "stereo" : "mono", null);
            if (state.OnAir is bool onAir) Add(onAir ? "onAir" : "offAir", null);
            // In time order (a bookmark may have been added to the log after what follows it)
            foreach (var e in events.OrderBy(e => e.T))
            {
                bool inside = e.T > s0 && e.T < s1 || e.Event == "bookmark" && e.T >= s0 && e.T < s1;
                if (!inside || e.Event is "start" or "stop")
                    continue; // what stood at the cut is already in the state above
                lines.Add(new RecordingEvent { T = Math.Round(e.T - s0, 2), Utc = e.Utc, Event = e.Event, Value = e.Value });
            }
            lines.Add(new RecordingEvent { T = Math.Round(s1 - s0, 2), Utc = endedUtc, Event = "stop" });
            File.WriteAllLines(Path.Combine(directory, clip.Files.Events), lines.Select(l => JsonSerializer.Serialize(l, LineJson)), new UTF8Encoding(false));

            string peaks = RecordingPeaks.PathFor(audioPath);
            if (File.Exists(peaks))
            {
                RecordingPeaks.Slice(peaks, RecordingPeaks.PathFor(clipAudio),
                    (long)Math.Round(s0 * RecordingPeaks.ColumnsPerSecond), (long)Math.Round(s1 * RecordingPeaks.ColumnsPerSecond));
            }

            // The sidecar last: the library lists a recording once its sidecar is there
            File.WriteAllText(Path.Combine(directory, unique + ".json"), JsonSerializer.Serialize(clip, Json));
        }
        catch
        {
            foreach (string leftover in new[] { clipAudio, Path.Combine(directory, clip.Files.Events), RecordingPeaks.PathFor(clipAudio) })
            {
                try { File.Delete(leftover); } catch (IOException) { }
            }
            throw;
        }
        return clip.Files.Audio;
    }

    /// <summary>Appends a line to a finished recording's event log (one being recorded goes through its recorder).</summary>
    public static void AppendEvent(string directory, RecordingSidecar sidecar, RecordingEvent entry)
    {
        File.AppendAllText(Path.Combine(directory, sidecar.Files.Events), JsonSerializer.Serialize(entry, LineJson) + "\n", new UTF8Encoding(false));
    }

    /// <summary>Removes the bookmark at <paramref name="seconds"/> from a finished recording's event log. False when there is none.</summary>
    public static bool RemoveBookmark(string directory, RecordingSidecar sidecar, double seconds)
    {
        var events = ReadEvents(directory, sidecar);
        int index = events.FindIndex(e => e.Event == "bookmark" && Math.Abs(e.T - seconds) < 0.005);
        if (index < 0)
            return false;
        events.RemoveAt(index);
        string path = Path.Combine(directory, sidecar.Files.Events);
        File.WriteAllLines(path + ".tmp", events.Select(e => JsonSerializer.Serialize(e, LineJson)), new UTF8Encoding(false));
        File.Move(path + ".tmp", path, overwrite: true);
        return true;
    }

    // Made on first use: the order static fields start up in across this partial class's files is not to be relied on
    private static JsonSerializerOptions? _lineJson;
    private static JsonSerializerOptions LineJson => _lineJson ??= new(Json) { WriteIndented = false };

    private static string Clock(double seconds)
    {
        int total = (int)seconds;
        return total >= 3600 ? $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}" : $"{total / 60}:{total % 60:00}";
    }
}
