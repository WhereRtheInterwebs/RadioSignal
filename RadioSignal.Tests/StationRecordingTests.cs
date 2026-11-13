using System.Text;
using System.Text.Json;
using RadioSignal.Dsp;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Audio Library recordings: a finished recording is a tagged constant-bit-rate MP3 with a sidecar and an event
/// log; one that is cut off is still a playable MP3 and is completed later from its sidecar and events; and the
/// tag is written into the space reserved for it, or the file rewritten when it does not fit.
/// </summary>
public class StationRecordingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RadioSignalAudioTests_" + Guid.NewGuid().ToString("N"));

    public StationRecordingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static readonly StationSnapshot Jazz = new("JAZZ 911", "WDEF", 0x5CD5, "Jazz", "Miles Davis - So What", Stereo: true, OnAir: true, SnrDb: 34.2);

    /// <summary>Writes <paramref name="seconds"/> of a stereo tone in 50 ms blocks.</summary>
    private static void WriteTone(StationRecording recording, double seconds)
    {
        var left = new float[2400];
        var right = new float[2400];
        long n = 0;
        for (int block = 0; block < seconds * 20; block++)
        {
            for (int i = 0; i < left.Length; i++, n++)
            {
                left[i] = 0.5f * MathF.Sin(2 * MathF.PI * 440 * n / 48_000);
                right[i] = 0.5f * MathF.Sin(2 * MathF.PI * 660 * n / 48_000);
            }
            recording.Write(left, right);
        }
    }

    /// <summary>
    /// Walks the MPEG frames after the tag: each must start with the sync of MPEG-1 Layer III at 128 kbit/s and
    /// 48 kHz, which makes every frame exactly 384 bytes. Returns how many whole frames there are.
    /// </summary>
    private static int CountFrames(byte[] mp3, int tagBytes)
    {
        int frames = 0;
        for (int at = tagBytes; at + 384 <= mp3.Length; at += 384, frames++)
        {
            Assert.True(mp3[at] == 0xFF && (mp3[at + 1] & 0xFE) == 0xFA, $"no frame sync at byte {at}");
            Assert.Equal(0x94, mp3[at + 2] & 0xFE); // bit rate index 9 (128k), sample rate index 1 (48 kHz), no padding
        }
        return frames;
    }

    private RecordingSidecar ReadSidecar(string audioPath) =>
        JsonSerializer.Deserialize<RecordingSidecar>(File.ReadAllText(Path.ChangeExtension(audioPath, ".json")), AudioLibrary.Json)!;

    /// <summary>The tag as searchable text: its UTF-16 strings sit at odd and even offsets, so every byte is kept as a character.</summary>
    private static string TagText(byte[] mp3, int tagBytes) => Encoding.Latin1.GetString(mp3, 0, tagBytes).Replace("    private static string TagText(byte[] mp3, int tagBytes) => Encoding.Unicode.GetString(mp3, 0, tagBytes);", "");

    [Fact]
    public void FinishedRecording_IsATaggedMp3_WithSidecarAndEvents()
    {
        var started = new DateTime(2026, 11, 12, 18, 30, 0, DateTimeKind.Utc);
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz, started);
        WriteTone(recording, 1.0);
        recording.Observe(Jazz with { RadioText = "John Coltrane - Giant Steps" });
        WriteTone(recording, 1.0);
        recording.Observe(Jazz with { RadioText = "John Coltrane - Giant Steps", OnAir = false });
        recording.Finish();
        recording.Finish(); // harmless twice

        Assert.EndsWith("_91.1MHz_JAZZ-911.mp3", recording.AudioPath);
        Assert.Equal(2.0, recording.Seconds, 3);
        var mp3 = File.ReadAllBytes(recording.AudioPath);
        Assert.Equal(StationRecording.ReservedTagBytes, Id3v2Tag.SizeOf(mp3));
        // 2 s at 24 ms a frame, give or take the encoder's delay and final flush
        Assert.InRange(CountFrames(mp3, StationRecording.ReservedTagBytes), 82, 86);

        // The tag, written into the reserved space at the end
        string tag = TagText(mp3, StationRecording.ReservedTagBytes);
        Assert.Contains("JAZZ 911 91.1 MHz", tag);
        Assert.Contains("John Coltrane - Giant Steps", tag);
        Assert.Contains("WDEF", tag);

        var sidecar = ReadSidecar(recording.AudioPath);
        Assert.Equal("complete", sidecar.State);
        Assert.Equal(91.1, sidecar.FrequencyMHz);
        Assert.Equal("FM", sidecar.Modulation);
        Assert.Equal("HackRF One", sidecar.Source);
        Assert.Equal(started, sidecar.StartedUtc);
        Assert.NotNull(sidecar.EndedUtc);
        Assert.Equal(2.0, sidecar.DurationSeconds!.Value, 2);
        Assert.True(sidecar.Stereo);
        Assert.Equal(34.2, sidecar.SnrDbMax);
        Assert.Equal("JAZZ 911", sidecar.Station.Name);
        Assert.Equal("5CD5", sidecar.Station.ProgramId);
        Assert.Equal("John Coltrane - Giant Steps", sidecar.Station.RadioText);
        Assert.Equal(128, sidecar.Audio.BitrateKbps);
        Assert.Equal(Path.GetFileName(recording.AudioPath), sidecar.Files.Audio);

        var events = File.ReadAllLines(Path.Combine(_dir, sidecar.Files.Events))
            .Select(line => JsonSerializer.Deserialize<RecordingEvent>(line, AudioLibrary.Json)!).ToArray();
        // The log opens with how things stood, then holds the changes
        Assert.Equal(new[] { "start", "name", "callSign", "programId", "programType", "radioText", "stereo", "onAir", "radioText", "offAir", "stop" },
            events.Select(e => e.Event).ToArray());
        Assert.All(events.Take(8), e => Assert.Equal(0.0, e.T));
        Assert.Equal("Miles Davis - So What", events[5].Value);
        Assert.Equal(1.0, events[8].T, 2); // the new title, one second into the audio
        Assert.Equal("John Coltrane - Giant Steps", events[8].Value);
        Assert.Equal(2.0, events[10].T, 2);
    }

    [Fact]
    public void RunningRecording_CanBeFollowed_ByItsLogAndSidecar()
    {
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz);
        var sidecar = ReadSidecar(recording.AudioPath);
        var events = new List<RecordingEvent>();
        long read = AudioLibrary.ReadEventsFrom(_dir, sidecar, 0, events);
        Assert.Equal("start", events[0].Event);
        int opening = events.Count;

        // Nothing new: nothing read
        Assert.Equal(read, AudioLibrary.ReadEventsFrom(_dir, sidecar, read, events));
        Assert.Equal(opening, events.Count);

        WriteTone(recording, 1.0);
        recording.Observe(Jazz with { RadioText = "John Coltrane - Giant Steps" });
        WriteTone(recording, 1.1); // past the once-a-second flush

        // Only what was logged since, while it is still recording
        read = AudioLibrary.ReadEventsFrom(_dir, sidecar, read, events);
        Assert.Equal(opening + 1, events.Count);
        Assert.Equal("John Coltrane - Giant Steps", events[^1].Value);
        // The sidecar says so too, so the library's list shows it before the recording ends
        Assert.Equal("John Coltrane - Giant Steps", ReadSidecar(recording.AudioPath).Station.RadioText);
        Assert.Equal("recording", ReadSidecar(recording.AudioPath).State);

        // A line half written is left for next time
        string log = Path.Combine(_dir, sidecar.Files.Events);
        recording.Finish();
        File.AppendAllText(log, "{\"t\":3,\"event\":\"bookm");
        long before = read;
        read = AudioLibrary.ReadEventsFrom(_dir, sidecar, read, events);
        Assert.Equal("stop", events[^1].Event);
        Assert.Equal(new FileInfo(log).Length - "{\"t\":3,\"event\":\"bookm".Length, read);
        Assert.True(read > before);
        Assert.False(File.Exists(Path.ChangeExtension(recording.AudioPath, ".json") + ".tmp"));
    }

    private static StationRds Rds(IReadOnlyList<KeyValuePair<string, string>>? rtPlus = null, int item = 0, bool ta = false,
        long clockCount = 0, string frame = "", long frames = 0, double[]? af = null) => new(
        TrafficProgram: true, TrafficAnnouncement: ta, Music: true, DecoderInfo: 1,
        AlternativeFrequencies: af ?? new[] { 88.1, 101.5 }, ExtendedCountryCode: 0xA0, ProgramTypeLabel: "SMOOTH", LongName: "Jazz 91.1",
        RadioTextPlus: rtPlus ?? Array.Empty<KeyValuePair<string, string>>(), RadioTextPlusItem: item,
        ClockTime: new DateTime(2026, 11, 13, 6, 40, 0, DateTimeKind.Utc), ClockOffset: TimeSpan.FromHours(-6), ClockCount: clockCount,
        NameFrame: frame, NameFrameCount: frames, Synced: true, BlockErrorRate: 0.02, OpenDataApplications: "4BD7 RT+ in 11A");

    private static KeyValuePair<string, string>[] Song(string artist, string title) =>
        new[] { new KeyValuePair<string, string>("Title", title), new KeyValuePair<string, string>("Artist", artist) };

    [Fact]
    public void Recording_LogsAllOfRds_AndKeepsTheRawGroups()
    {
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz with { Rds = Rds(Song("Miles Davis", "So What"), 1) });
        var groups = new[] { new RdsGroup(0x5CD5, 0x2000, 0x4E6F, 0x773A, 0xF), new RdsGroup(0x5CD5, 0x0408, 0xE0CD, 0x4A41, 0xB) };
        recording.WriteRds(groups);
        WriteTone(recording, 6.0);
        // A traffic announcement, a new song, the clock, a frame of scrolling name, more groups
        recording.Observe(Jazz with { Rds = Rds(Song("Bill Evans", "Peace Piece"), 2, ta: true, clockCount: 1, frame: "NOW PLAY", frames: 1) });
        recording.WriteRds(groups[..1]);
        WriteTone(recording, 1.0);
        recording.Finish();

        var events = AudioLibrary.ReadEvents(_dir, ReadSidecar(recording.AudioPath));
        string[] opening = events.Where(e => e.T == 0).Select(e => e.Event).ToArray();
        foreach (string name in new[] { "programId", "tp", "ta", "ms", "di", "af", "ecc", "ptyn", "longName", "oda", "rtPlus", "signal" })
            Assert.Contains(name, opening);
        Assert.Contains(events, e => e.Event == "af" && e.Value == "88.1, 101.5 MHz");
        Assert.Contains(events, e => e.Event == "di" && e.Value == "stereo, static PTY");
        Assert.Contains(events, e => e.Event == "signal" && e.Value == "34.2;0.020;1");

        var later = events.Where(e => e.T > 5.9).Select(e => (e.Event, e.Value)).ToList();
        Assert.Contains(("ta", "on"), later);
        Assert.Contains(("rtPlusItem", (string?)null), later);
        Assert.Contains(("rtPlus", "Artist: Bill Evans"), later);
        Assert.Contains(("clock", "2026-11-13 06:40Z, local −06:00"), later);
        Assert.Contains(("psText", "NOW PLAY"), later);
        Assert.Contains(events, e => e.Event == "signal" && e.T >= 5.0 && e.T < 6.1);

        // The raw groups, at their place in the audio
        var raw = RecordingRds.Read(RecordingRds.PathFor(recording.AudioPath)).ToList();
        Assert.Equal(3, raw.Count);
        Assert.Equal(0.0, raw[0].Seconds);
        Assert.Equal(groups[1], raw[1].Group with { Valid = (byte)(raw[1].Group.Valid) });
        Assert.Equal(0xB, raw[1].Group.Valid);
        Assert.Equal(6.0, raw[2].Seconds, 2);
        var summary = RecordingRds.Summarize(RecordingRds.PathFor(recording.AudioPath));
        Assert.Equal(3, summary.Groups);
        Assert.Equal(1, summary.BadBlocks);
        Assert.Contains(("2A", 2L), summary.Types);
        Assert.Contains(RecordingRds.Lines(RecordingRds.PathFor(recording.AudioPath)), l => l.StartsWith("6.000\t2A\t5CD5\t2000\t4E6F\t773A"));
    }

    [Fact]
    public void SystemTime_FollowsTheLoggedClock_AcrossGapsInTheAudio()
    {
        var started = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
        var sidecar = new RecordingSidecar { StartedUtc = started };
        var events = new List<RecordingEvent>
        {
            new() { T = 0, Utc = started, Event = "start" },
            new() { T = 10, Utc = started.AddSeconds(10), Event = "offAir" },
            // Off the air for a minute: nothing recorded, so audio time stood still while the clock ran on
            new() { T = 10, Utc = started.AddSeconds(70), Event = "onAir" },
            new() { T = 20, Utc = started.AddSeconds(80), Event = "radioText", Value = "Hello" },
            // Added afterwards, pointing back into the audio
            new() { T = 15, Utc = started.AddHours(2), Event = "bookmark", Value = "Here" },
        };
        var clock = AudioLibrary.UtcClock(events, sidecar);
        Assert.Equal(started.AddSeconds(5), clock(5));
        Assert.Equal(started.AddSeconds(75), clock(15));
        Assert.Equal(started.AddSeconds(85), clock(25));
        Assert.Equal(AudioLibrary.UtcAt(events, sidecar, 15), clock(15));

        Assert.Equal(started.AddSeconds(80), AudioLibrary.SystemTimeOf(events[3], clock));
        Assert.Equal(started.AddSeconds(75), AudioLibrary.SystemTimeOf(events[4], clock));

        // The RDS text export carries the system time of each group
        string rds = Path.Combine(_dir, "clock.rds");
        using (var writer = new RecordingRds.Writer(rds))
            writer.Write(15, new[] { new RdsGroup(0x5CD5, 0x2000, 1, 2, 0xF) });
        Assert.Contains(RecordingRds.Lines(rds, clock), l => l.EndsWith("\t2026-11-13T12:01:15.000Z"));
    }

    [Fact]
    public void Cut_OpensWithAllOfRdsAtTheCut_SlicesTheRawGroups_AndTagsTheSong()
    {
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz with { Rds = Rds(Song("Miles Davis", "So What"), 1) });
        WriteTone(recording, 2.0);
        recording.Observe(Jazz with { Rds = Rds(Song("Bill Evans", "Peace Piece"), 2, ta: true) });
        WriteTone(recording, 1.0);
        recording.WriteRds(new[] { new RdsGroup(0x5CD5, 0x2000, 1, 2, 0xF) });
        WriteTone(recording, 1.0);
        recording.WriteRds(new[] { new RdsGroup(0x5CD5, 0x2000, 3, 4, 0xF) });
        WriteTone(recording, 1.0);
        recording.Finish();

        string clipName = AudioLibrary.Cut(_dir, Path.GetFileName(recording.AudioPath), 2.5, 3.5);
        var clipPath = Path.Combine(_dir, clipName);
        var clip = ReadSidecar(clipPath);
        var opening = AudioLibrary.ReadEvents(_dir, clip).Where(e => e.T == 0).Select(e => (e.Event, e.Value)).ToList();
        Assert.Contains(("rtPlus", "Artist: Bill Evans"), opening);
        Assert.Contains(("rtPlus", "Title: Peace Piece"), opening);
        Assert.DoesNotContain(("rtPlus", "Artist: Miles Davis"), opening); // the item before was replaced
        Assert.Contains(("ta", "on"), opening);
        Assert.Contains(("ptyn", "SMOOTH"), opening);
        Assert.Contains(opening, e => e.Event == "signal");

        // The song tags the clip
        Assert.Equal("Peace Piece", clip.Station.Title);
        Assert.Equal("Bill Evans", clip.Station.Artist);
        var tag = Id3v2Tag.Read(clipPath);
        Assert.Contains(tag, f => f.Id == "TIT2" && f.Value == "Peace Piece");
        Assert.Contains(tag, f => f.Id == "TPE1" && f.Value == "Bill Evans");

        // Only the groups inside the clip, at their time in it
        var raw = RecordingRds.Read(RecordingRds.PathFor(clipPath)).ToList();
        Assert.Single(raw);
        Assert.Equal(1, raw[0].Group.C);
        Assert.InRange(raw[0].Seconds, 0.5, 0.52);
    }

    [Fact]
    public void Recording_WritesPeaks_AHundredColumnsASecond()
    {
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz);
        WriteTone(recording, 2.0);
        recording.Finish();

        var peaks = File.ReadAllBytes(RecordingPeaks.PathFor(recording.AudioPath));
        Assert.Equal("RSPK", Encoding.ASCII.GetString(peaks, 0, 4));
        Assert.Equal(200, RecordingPeaks.Columns(peaks.Length));
        // A 0.5 tone: every column spans about −64 to +64 on both channels
        for (int c = 1; c < 200; c++)
        {
            int at = RecordingPeaks.HeaderBytes + 4 * c;
            Assert.InRange((sbyte)peaks[at], -65, -60);
            Assert.InRange((sbyte)peaks[at + 1], 60, 65);
            Assert.InRange((sbyte)peaks[at + 2], -65, -60);
            Assert.InRange((sbyte)peaks[at + 3], 60, 65);
        }
    }

    [Fact]
    public void Cut_StartingJustBeforeTheStationSwitchesSong_IsTaggedWithTheSongThatFillsIt()
    {
        // The station changes its text and RT+ a few seconds after the new song starts; the clip is cut on the song
        var recording = new StationRecording(_dir, 98.1, "HackRF One",
            Jazz with { RadioText = "Jay Sean - Down", Rds = Rds(Song("Jay Sean", "Down"), 1) });
        WriteTone(recording, 2.0);
        recording.Observe(Jazz with { RadioText = "HUNTR/X - Golden", Rds = Rds(Song("Jay Sean", "Down"), 1) });
        WriteTone(recording, 0.5);
        recording.Observe(Jazz with { RadioText = "HUNTR/X - Golden", Rds = Rds(Song("HUNTR/X", "Golden"), 2) });
        WriteTone(recording, 4.0);
        recording.Finish();

        string clipName = AudioLibrary.Cut(_dir, Path.GetFileName(recording.AudioPath), 1.0, 6.0);
        var clipPath = Path.Combine(_dir, clipName);
        var clip = ReadSidecar(clipPath);
        Assert.Equal("HUNTR/X - Golden", clip.Station.RadioText);
        Assert.Equal("HUNTR/X", clip.Station.Artist);
        Assert.Equal("Golden", clip.Station.Title);
        var tag = Id3v2Tag.Read(clipPath);
        Assert.Contains(tag, f => f.Id == "COMM" && f.Value == "HUNTR/X - Golden");
        Assert.Contains(tag, f => f.Id == "TIT2" && f.Value == "Golden");

        // The log still opens with what was really on the air at the cut
        var opening = AudioLibrary.ReadEvents(_dir, clip).Where(e => e.T == 0).Select(e => (e.Event, e.Value)).ToList();
        Assert.Contains(("radioText", "Jay Sean - Down"), opening);
    }

    [Fact]
    public void Cut_CopiesFramesIntoANewRecording_ThatStartsWithTheStateAtTheCut()
    {
        var started = new DateTime(2026, 11, 12, 18, 30, 0, DateTimeKind.Utc);
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz, started);
        WriteTone(recording, 1.0);
        recording.Observe(Jazz with { RadioText = "John Coltrane - Giant Steps" });
        WriteTone(recording, 2.0);
        recording.Observe(Jazz with { RadioText = "Bill Evans - Peace Piece" });
        WriteTone(recording, 1.0);
        recording.AddEvent(2.5, "bookmark", "solo");
        recording.Finish();
        string original = Path.GetFileName(recording.AudioPath);

        string clipName = AudioLibrary.Cut(_dir, original, 1.5, 3.5);
        Assert.EndsWith("_clip.mp3", clipName);

        var clipPath = Path.Combine(_dir, clipName);
        var mp3 = File.ReadAllBytes(clipPath);
        var clip = ReadSidecar(clipPath);
        Assert.Equal(StationRecording.ReservedTagBytes, Id3v2Tag.SizeOf(mp3));
        Assert.Equal(clip.TagBytes, Id3v2Tag.SizeOf(mp3));
        // Whole frames from the one holding 1.5 s to the one holding 3.5 s: 62 to 146
        Assert.Equal(146 - 62, CountFrames(mp3, clip.TagBytes));
        Assert.Equal((146 - 62) * 384, mp3.Length - clip.TagBytes);

        Assert.Equal("complete", clip.State);
        Assert.Equal(original, clip.Clip!.From);
        Assert.Equal(62 * 0.024, clip.Clip.StartSeconds, 3);
        Assert.Equal(146 * 0.024, clip.Clip.EndSeconds, 3);
        Assert.Equal(84 * 0.024, clip.DurationSeconds!.Value, 3);
        // What the station was saying for most of the clip (1.5 of its 2 s), not where the recording ended
        Assert.Equal("John Coltrane - Giant Steps", clip.Station.RadioText);
        Assert.Equal("JAZZ 911", clip.Station.Name);
        Assert.Equal(started.AddSeconds(62 * 0.024), clip.StartedUtc, TimeSpan.FromSeconds(1));
        Assert.Contains("John Coltrane - Giant Steps", TagText(mp3, clip.TagBytes));

        var events = AudioLibrary.ReadEvents(_dir, clip);
        Assert.Equal("start", events[0].Event);
        Assert.Contains(original, events[0].Value);
        var opening = events.TakeWhile(e => e.T == 0).Select(e => (e.Event, e.Value)).ToList();
        Assert.Contains(("radioText", "John Coltrane - Giant Steps"), opening);
        Assert.Contains(("name", "JAZZ 911"), opening);
        Assert.Contains(("onAir", (string?)null), opening);
        var later = events.SkipWhile(e => e.T == 0).ToList();
        Assert.Equal(new[] { "bookmark", "radioText", "stop" }, later.Select(e => e.Event).ToArray());
        Assert.Equal(2.5 - 1.488, later[0].T, 2);
        Assert.Equal("Bill Evans - Peace Piece", later[1].Value);
        Assert.Equal(3.0 - 1.488, later[1].T, 2);

        var peaks = new FileInfo(RecordingPeaks.PathFor(clipPath));
        Assert.InRange(RecordingPeaks.Columns(peaks.Length), 200, 202);

        var listed = AudioLibrary.List(_dir).Select(e => e.FileName).ToList();
        Assert.Contains(clipName, listed);
        Assert.Contains(original, listed);
    }

    [Fact]
    public void Cut_RefusesAnEmptySelection()
    {
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz);
        WriteTone(recording, 1.0);
        recording.Finish();
        Assert.Throws<ArgumentException>(() => AudioLibrary.Cut(_dir, Path.GetFileName(recording.AudioPath), 5.0, 6.0));
    }

    [Fact]
    public void StateAt_FallsBackToTheSidecar_OnlyForFieldsThatNeverChanged()
    {
        // A recording made before the log kept a starting state: only changes are logged
        var sidecar = new RecordingSidecar { Stereo = true };
        sidecar.Station.Name = "JAZZ 911";
        sidecar.Station.RadioText = "Bill Evans - Peace Piece";
        var events = new List<RecordingEvent>
        {
            new() { T = 0, Event = "start" },
            new() { T = 60, Event = "radioText", Value = "Bill Evans - Peace Piece" },
        };
        var early = AudioLibrary.StateAt(events, sidecar, 30);
        Assert.Equal("JAZZ 911", early.Name);     // never changed: the sidecar's is right throughout
        Assert.Null(early.RadioText);              // changed later: what it was before is unknown
        Assert.True(early.Stereo);
        var late = AudioLibrary.StateAt(events, sidecar, 90);
        Assert.Equal("Bill Evans - Peace Piece", late.RadioText);
    }

    [Fact]
    public void Decode_GivesBackTheTone_FromAnyFrame()
    {
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz);
        WriteTone(recording, 2.0);
        recording.Finish();
        var layout = Mp3Layout.For(ReadSidecar(recording.AudioPath))!.Value;
        Assert.Equal(384, layout.FrameBytes);

        long samples = 0;
        float peak = 0;
        Mp3Decoding.Decode(recording.AudioPath, layout, 20, 60, (left, right) =>
        {
            samples += left.Length;
            foreach (float v in left) peak = Math.Max(peak, Math.Abs(v));
        });
        Assert.InRange(samples, 39 * 1152, 40 * 1152);
        Assert.InRange(peak, 0.45f, 0.56f);
    }

    [Fact]
    public void Id3Tag_ReadsBackWhatWasWritten()
    {
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz);
        WriteTone(recording, 0.5);
        recording.Finish();
        var frames = Id3v2Tag.Read(recording.AudioPath);
        Assert.Contains(frames, f => f.Id == "TALB" && f.Value == "Listening Post");
        Assert.Contains(frames, f => f.Id == "COMM" && f.Value == "Miles Davis - So What");
        Assert.Contains(frames, f => f.Id == "TXXX" && f.Description == "CALLSIGN" && f.Value == "WDEF");
    }

    [Fact]
    public void Bookmarks_AreAddedToAndRemovedFromAFinishedRecordingsLog()
    {
        var recording = new StationRecording(_dir, 91.1, "HackRF One", Jazz);
        WriteTone(recording, 1.0);
        recording.Finish();
        var sidecar = ReadSidecar(recording.AudioPath);
        AudioLibrary.AppendEvent(_dir, sidecar, new RecordingEvent { T = 0.42, Event = "bookmark" });
        Assert.Contains(AudioLibrary.ReadEvents(_dir, sidecar), e => e.Event == "bookmark" && e.T == 0.42);
        Assert.True(AudioLibrary.RemoveBookmark(_dir, sidecar, 0.42));
        Assert.DoesNotContain(AudioLibrary.ReadEvents(_dir, sidecar), e => e.Event == "bookmark");
        Assert.False(AudioLibrary.RemoveBookmark(_dir, sidecar, 0.42));
    }

    [Fact]
    public void CutOffRecording_IsStillAnMp3_AndIsCompletedLater()
    {
        var recording = new StationRecording(_dir, 97.1, "HackRF One", Jazz with { Name = "", RadioText = "" });
        WriteTone(recording, 1.5);
        recording.Observe(Jazz with { RadioText = "Late title" }); // the name and the text arrive after the start
        WriteTone(recording, 1.5);
        recording.Abandon(); // as a crash leaves it

        var sidecar = ReadSidecar(recording.AudioPath);
        Assert.Equal("recording", sidecar.State);
        Assert.Null(sidecar.EndedUtc);
        var mp3 = File.ReadAllBytes(recording.AudioPath);
        // Whole frames up to the last flush (once a second), with nothing after the tag but frames
        int frames = CountFrames(mp3, StationRecording.ReservedTagBytes);
        Assert.InRange(frames, 80, 125);

        Assert.Equal(1, AudioLibrary.RecoverInterrupted(_dir));
        Assert.Equal(0, AudioLibrary.RecoverInterrupted(_dir)); // nothing left to recover

        sidecar = ReadSidecar(recording.AudioPath);
        Assert.Equal("recovered", sidecar.State);
        Assert.NotNull(sidecar.EndedUtc);
        Assert.Equal(frames * 0.024, sidecar.DurationSeconds!.Value, 1);
        Assert.Equal("JAZZ 911", sidecar.Station.Name);
        Assert.Equal("Late title", sidecar.Station.RadioText);

        var recovered = File.ReadAllBytes(recording.AudioPath);
        Assert.Equal(mp3.Length, recovered.Length);
        Assert.Contains("JAZZ 911 97.1 MHz", TagText(recovered, StationRecording.ReservedTagBytes));
        Assert.Contains("Late title", TagText(recovered, StationRecording.ReservedTagBytes));
        Assert.Equal(frames, CountFrames(recovered, StationRecording.ReservedTagBytes));
    }

    [Fact]
    public void Tag_IsWrittenInPlace_OrTheFileIsRewrittenWhenItDoesNotFit()
    {
        string path = Path.Combine(_dir, "tag.mp3");
        var audio = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();
        var small = new Id3v2Tag.Content();
        small.Text.Add(("TIT2", "Placeholder"));
        File.WriteAllBytes(path, Id3v2Tag.Build(small, 256).Concat(audio).ToArray());

        // Fits: same size, audio untouched
        var fits = new Id3v2Tag.Content { Comment = "Radio text" };
        fits.Text.Add(("TIT2", "Final title"));
        fits.UserText.Add(("FREQUENCY_MHZ", "91.1"));
        Assert.Equal(256, Id3v2Tag.Apply(path, fits));
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(256 + audio.Length, bytes.Length);
        Assert.Equal(256, Id3v2Tag.SizeOf(bytes));
        Assert.Equal(audio, bytes.AsSpan(256).ToArray());
        Assert.Contains("Final title", TagText(bytes, 256));
        Assert.DoesNotContain("Placeholder", TagText(bytes, 256));

        // Does not fit: the audio moves behind a larger tag, intact
        var large = new Id3v2Tag.Content { Comment = new string('x', 2000) };
        large.Text.Add(("TIT2", "Final title"));
        int size = Id3v2Tag.Apply(path, large);
        Assert.True(size > 4000);
        bytes = File.ReadAllBytes(path);
        Assert.Equal(size, Id3v2Tag.SizeOf(bytes));
        Assert.Equal(audio, bytes.AsSpan(size).ToArray());
        Assert.False(File.Exists(path + ".retag"));
    }

    [Fact]
    public void SecondRecordingInTheSameSecond_GetsItsOwnName()
    {
        var started = new DateTime(2026, 11, 12, 18, 30, 0, DateTimeKind.Utc);
        using var first = new StationRecording(_dir, 91.1, "Simulated air", Jazz, started);
        using var second = new StationRecording(_dir, 91.1, "Simulated air", Jazz, started);
        Assert.NotEqual(first.AudioPath, second.AudioPath);
        Assert.EndsWith("_2.mp3", second.AudioPath);
    }

    [Fact]
    public void Library_ListsNewestFirst_ResolvesOnlyItsOwnMp3s_AndDeletesAllThreeFiles()
    {
        var older = new StationRecording(_dir, 91.1, "HackRF One", Jazz, new DateTime(2026, 11, 12, 18, 0, 0, DateTimeKind.Utc));
        WriteTone(older, 0.5);
        older.Finish();
        var newer = new StationRecording(_dir, 97.1, "HackRF One", Jazz with { Name = "G 97.1" }, new DateTime(2026, 11, 12, 19, 0, 0, DateTimeKind.Utc));
        WriteTone(newer, 0.5);
        newer.Finish();
        File.WriteAllText(Path.Combine(_dir, "notes.json"), "{ \"unrelated\": true }");

        var entries = AudioLibrary.List(_dir);
        Assert.Equal(new[] { 97.1, 91.1 }, entries.Select(e => e.Sidecar.FrequencyMHz).ToArray());
        Assert.Equal(Path.GetFileName(newer.AudioPath), entries[0].FileName);
        Assert.Equal(new FileInfo(newer.AudioPath).Length, entries[0].SizeBytes);
        Assert.Equal("complete", entries[0].Sidecar.State);

        string name = entries[1].FileName;
        Assert.Equal(older.AudioPath, AudioLibrary.ResolveAudioPath(_dir, name));
        Assert.Null(AudioLibrary.ResolveAudioPath(_dir, Path.Combine("..", name)));
        Assert.Null(AudioLibrary.ResolveAudioPath(_dir, older.AudioPath)); // a full path is not a bare name
        Assert.Null(AudioLibrary.ResolveAudioPath(_dir, "notes.json"));
        Assert.Null(AudioLibrary.ResolveAudioPath(_dir, "missing.mp3"));

        Assert.True(AudioLibrary.Delete(_dir, name));
        Assert.False(AudioLibrary.Delete(_dir, name));
        Assert.False(File.Exists(older.AudioPath));
        Assert.False(File.Exists(Path.ChangeExtension(older.AudioPath, ".json")));
        Assert.False(File.Exists(Path.ChangeExtension(older.AudioPath, ".events.jsonl")));
        Assert.False(File.Exists(RecordingPeaks.PathFor(older.AudioPath)));
        Assert.Single(AudioLibrary.List(_dir));
        Assert.True(File.Exists(Path.Combine(_dir, "notes.json")));
    }
}
