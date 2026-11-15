using System.Globalization;
using System.Text;
using System.Text.Json;

namespace RadioSignalUI.Services;

/// <summary>
/// How a station stood at one moment of a recording, replayed from its event log: the main fields, and all of it as
/// the events that would set it up again (<see cref="Events"/>, for the start of a clip).
/// </summary>
public sealed record StationState(string? Name, string? CallSign, string? ProgramId, string? ProgramType, string? RadioText,
    bool? Stereo, bool? OnAir, IReadOnlyList<RecordingEvent> Events);

public static partial class AudioLibrary
{
    /// <summary>
    /// Events that say what a station is, and so are replayed, by the field each sets: a later one of the same field
    /// replaces it. RT+ tags are fields by their content type. The rest (start, stop, bookmark, clock, psText,
    /// signal) mark moments. fmNoise (the noise measured in the multiplex) is a field, so a clip starts with the
    /// station's noise as it stood there.
    /// </summary>
    private static string? FieldOf(RecordingEvent e) => e.Event switch
    {
        "name" or "callSign" or "programId" or "programType" or "radioText" or "tp" or "ta" or "ms" or "di" or "af" or "ecc"
            or "ptyn" or "longName" or "oda" or "noise" or "fmNoise" => e.Event,
        "stereo" or "mono" => "stereo",
        "onAir" or "offAir" => "onAir",
        "rtPlus" => "rtPlus:" + (e.Value is { } v && v.IndexOf(':') is int i and > 0 ? v[..i] : ""),
        _ => null,
    };

    /// <summary>
    /// Sets how the player removes noise from a finished recording (null: as noted while recording), in its sidecar.
    /// False when there is no such recording.
    /// </summary>
    public static bool SetPlaybackNoise(string directory, string fileName, NoiseSetting? setting)
    {
        string? audioPath = ResolveAudioPath(directory, fileName);
        var sidecar = ReadSidecar(directory, fileName);
        if (audioPath == null || sidecar == null)
            return false;
        sidecar.PlaybackNoise = setting;
        string path = Path.ChangeExtension(audioPath, ".json"), temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(sidecar, Json));
        File.Move(temp, path, overwrite: true);
        return true;
    }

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

    /// <summary>
    /// Reads the event log of a recording from byte <paramref name="offset"/> on into <paramref name="into"/>, and
    /// returns where to read from next time: past the last whole line, so a line being written now is read once it
    /// is finished. For following a recording that is still running without reading it all again.
    /// </summary>
    public static long ReadEventsFrom(string directory, RecordingSidecar sidecar, long offset, List<RecordingEvent> into)
    {
        string path = Path.Combine(directory, sidecar.Files.Events);
        if (string.IsNullOrEmpty(sidecar.Files.Events) || !File.Exists(path))
            return offset;
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length <= offset)
                return offset;
            stream.Position = offset;
            bytes = new byte[stream.Length - offset];
            stream.ReadExactly(bytes);
        }
        catch (IOException)
        {
            return offset;
        }

        int end = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        foreach (string line in Encoding.UTF8.GetString(bytes, 0, end).Split('\n'))
        {
            if (line.Trim() is not { Length: > 0 } json)
                continue;
            try
            {
                if (JsonSerializer.Deserialize<RecordingEvent>(json, Json) is { } entry)
                    into.Add(entry);
            }
            catch (JsonException) { }
        }
        // A last line with no line end yet: kept if it is whole (a JSON object is never whole cut short)
        if (end < bytes.Length)
        {
            try
            {
                if (JsonSerializer.Deserialize<RecordingEvent>(Encoding.UTF8.GetString(bytes, end, bytes.Length - end), Json) is { } entry)
                {
                    into.Add(entry);
                    end = bytes.Length;
                }
            }
            catch (JsonException) { }
        }
        return offset + end;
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
        // The last event of each field at or before the moment, in the order the fields first appeared
        var fields = new Dictionary<string, RecordingEvent>();
        var order = new List<string>();
        var seen = new HashSet<string>();
        foreach (var e in events.Where(e => e.T <= seconds + 1e-6).OrderBy(e => e.T))
        {
            if (e.Event == "rtPlusItem")
            {
                // A new RT+ item: the tags of the last one no longer apply
                foreach (string key in fields.Keys.Where(k => k.StartsWith("rtPlus:", StringComparison.Ordinal)).ToList())
                    fields.Remove(key);
                continue;
            }
            if (FieldOf(e) is not { } field)
                continue;
            if (!fields.ContainsKey(field) && !order.Contains(field))
                order.Add(field);
            fields[field] = e;
        }
        foreach (var e in events)
        {
            if (FieldOf(e) is { } field)
                seen.Add(field);
        }

        // A field never logged at all never changed: the sidecar's value stood throughout
        var s = sidecar.Station;
        void Fallback(string field, string eventName, string? value)
        {
            if (value != null && !seen.Contains(field) && !fields.ContainsKey(field))
            {
                fields[field] = new RecordingEvent { Event = eventName, Value = value };
                order.Add(field);
            }
        }
        Fallback("name", "name", s.Name);
        Fallback("callSign", "callSign", s.CallSign);
        Fallback("programId", "programId", s.ProgramId);
        Fallback("programType", "programType", s.ProgramType);
        Fallback("radioText", "radioText", s.RadioText);
        if (!seen.Contains("stereo") && !fields.ContainsKey("stereo"))
        {
            fields["stereo"] = new RecordingEvent { Event = sidecar.Stereo ? "stereo" : "mono" };
            order.Add("stereo");
        }

        string? Value(string field) => fields.TryGetValue(field, out var e) ? e.Value : null;
        bool? Flag(string field, string onEvent) => fields.TryGetValue(field, out var e) ? e.Event == onEvent : null;
        var stateEvents = order.Where(fields.ContainsKey)
            .Select(f => new RecordingEvent { T = 0, Event = fields[f].Event, Value = fields[f].Value }).ToList();
        return new StationState(Value("name"), Value("callSign"), Value("programId") ?? s.ProgramId, Value("programType"),
            Value("radioText"), Flag("stereo", "stereo"), Flag("onAir", "onAir"), stateEvents);
    }

    /// <summary>
    /// The clock time of a point in the audio. Nothing is recorded while a station is off the air, so audio time
    /// and clock time drift apart: the nearest logged event before the point anchors it.
    /// </summary>
    public static DateTime UtcAt(IReadOnlyList<RecordingEvent> events, RecordingSidecar sidecar, double seconds) =>
        UtcClock(events, sidecar)(seconds);

    /// <summary>
    /// <see cref="UtcAt"/> for many points of one recording: the anchors are found once, then each point is a
    /// binary search (an hour of RDS groups is some 40,000 points).
    /// </summary>
    public static Func<double, DateTime> UtcClock(IReadOnlyList<RecordingEvent> events, RecordingSidecar sidecar)
    {
        // Event clock times are measured from the log's own start, so they line up with the sidecar's start time.
        // Bookmarks are stamped when they were added, not when they point to, so they anchor nothing.
        var startEvent = events.FirstOrDefault(e => e.Event == "start" && e.Utc != default);
        var times = new List<double> { 0 };
        var offsets = new List<TimeSpan> { TimeSpan.Zero };
        if (startEvent != null)
        {
            foreach (var e in events)
            {
                if (e.Event == "bookmark" || e.Utc == default || e.T < times[^1])
                    continue;
                times.Add(e.T);
                offsets.Add(e.Utc - startEvent.Utc);
            }
        }
        DateTime started = sidecar.StartedUtc;
        return seconds =>
        {
            int i = times.BinarySearch(seconds);
            if (i < 0)
                i = Math.Max(0, ~i - 1);
            else
                while (i + 1 < times.Count && times[i + 1] == seconds) i++; // the last of equal times, as logged
            return started + offsets[i] + TimeSpan.FromSeconds(seconds - times[i]);
        };
    }

    /// <summary>
    /// The system time of an event. Every line is stamped with the computer's clock as it was logged; a bookmark's
    /// stamp is when it was added, so its time is worked out from where in the audio it points.
    /// </summary>
    public static DateTime SystemTimeOf(RecordingEvent e, Func<double, DateTime> clock) =>
        e.Event != "bookmark" && e.Utc != default ? e.Utc : clock(e.T);

    /// <summary>
    /// Cuts <paramref name="startSeconds"/> to <paramref name="endSeconds"/> of a recording into a new recording
    /// beside it: the frames are copied as they are (no re-encoding, so nothing is lost and it takes no time at any
    /// length), and it works on a recording still running. The clip's event log opens with the station's state at
    /// the cut, its sidecar and tag say what the station was saying for most of it, and its peaks are cut from the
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
        // What the clip is of: the text and song that stand for most of it. Stations change their text some
        // seconds into a song, so the state at the very start is often still the last one's.
        var (radioText, artist, title) = MostOf(events, sidecar, s0, s1);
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
            // The noise removal it was heard with at the cut, and any the player was set to for the original
            Noise = state.Events.LastOrDefault(e => e.Event == "noise")?.Value ?? sidecar.Noise,
            PlaybackNoise = sidecar.PlaybackNoise,
            Audio = new RecordingSidecar.AudioInfo
            {
                Codec = sidecar.Audio.Codec, SampleRateHz = sidecar.Audio.SampleRateHz,
                Channels = sidecar.Audio.Channels, BitrateKbps = sidecar.Audio.BitrateKbps,
            },
            Station = new RecordingSidecar.StationInfo
            {
                Name = state.Name, CallSign = state.CallSign, ProgramId = state.ProgramId,
                ProgramType = state.ProgramType, RadioText = radioText,
                Artist = artist, Title = title,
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
            foreach (var e in state.Events)
                lines.Add(new RecordingEvent { T = 0, Utc = startedUtc, Event = e.Event, Value = e.Value });
            // The last reception sample before the cut, so the clip's signal strip starts filled in
            if (events.LastOrDefault(e => e.Event == "signal" && e.T <= s0) is { } signal)
                lines.Add(new RecordingEvent { T = 0, Utc = startedUtc, Event = "signal", Value = signal.Value });
            // In time order (a bookmark may have been added to the log after what follows it)
            foreach (var e in events.OrderBy(e => e.T))
            {
                bool moment = FieldOf(e) == null && e.Event != "rtPlusItem";
                bool inside = e.T > s0 && e.T < s1 || moment && e.Event != "signal" && e.T >= s0 && e.T < s1;
                if (!inside || e.Event is "start" or "stop")
                    continue; // what stood at the cut is already in the state above
                lines.Add(new RecordingEvent { T = Math.Round(e.T - s0, 2), Utc = e.Utc, Event = e.Event, Value = e.Value });
            }
            lines.Add(new RecordingEvent { T = Math.Round(s1 - s0, 2), Utc = endedUtc, Event = "stop" });
            File.WriteAllLines(Path.Combine(directory, clip.Files.Events), lines.Select(l => JsonSerializer.Serialize(l, LineJson)), new UTF8Encoding(false));

            string rds = RecordingRds.PathFor(audioPath);
            if (File.Exists(rds))
                RecordingRds.Slice(rds, RecordingRds.PathFor(clipAudio), s0, s1);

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
            foreach (string leftover in new[] { clipAudio, Path.Combine(directory, clip.Files.Events), RecordingPeaks.PathFor(clipAudio), RecordingRds.PathFor(clipAudio) })
            {
                try { File.Delete(leftover); } catch (IOException) { }
            }
            throw;
        }
        return clip.Files.Audio;
    }

    /// <summary>
    /// The radio text and RT+ artist and title that stood for the longest time between <paramref name="s0"/> and
    /// <paramref name="s1"/> seconds: the text on its own, the artist and title as a pair (a song's tags often come
    /// in some seconds after its text, and only while they stand are they known).
    /// </summary>
    internal static (string? RadioText, string? Artist, string? Title) MostOf(IReadOnlyList<RecordingEvent> events,
        RecordingSidecar sidecar, double s0, double s1)
    {
        // The state changes only at these events: replay it at each, and add up how long each value stood
        var cuts = events.Where(e => e.T > s0 && e.T < s1 && e.Event is "radioText" or "rtPlus" or "rtPlusItem")
            .Select(e => e.T).Prepend(s0).Append(s1).Distinct().Order().ToList();
        var text = new Dictionary<string, double>();
        var song = new Dictionary<(string? Artist, string? Title), double>();
        for (int i = 0; i + 1 < cuts.Count; i++)
        {
            var state = StateAt(events, sidecar, cuts[i]);
            double seconds = cuts[i + 1] - cuts[i];
            if (state.RadioText is { } t)
                text[t] = text.GetValueOrDefault(t) + seconds;
            var pair = (RtPlus(state, "Artist"), RtPlus(state, "Title"));
            if (pair != (null, null))
                song[pair] = song.GetValueOrDefault(pair) + seconds;
        }
        var best = song.Count == 0 ? default : song.MaxBy(p => p.Value).Key;
        return (text.Count == 0 ? null : text.MaxBy(p => p.Value).Key, best.Artist, best.Title);
    }

    /// <summary>The value of an RT+ tag in a replayed state ("Artist", "Title"), or null.</summary>
    private static string? RtPlus(StationState state, string type) =>
        state.Events.Where(e => e.Event == "rtPlus" && e.Value != null && e.Value.StartsWith(type + ": ", StringComparison.Ordinal))
            .Select(e => e.Value![(type.Length + 2)..]).LastOrDefault();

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
