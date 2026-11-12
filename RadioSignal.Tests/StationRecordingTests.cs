using System.Text;
using System.Text.Json;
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
        Assert.Equal(new[] { "start", "radioText", "offAir", "stop" }, events.Select(e => e.Event).ToArray());
        Assert.Equal(1.0, events[1].T, 2); // the new title, one second into the audio
        Assert.Equal("John Coltrane - Giant Steps", events[1].Value);
        Assert.Equal(2.0, events[3].T, 2);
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
        Assert.Single(AudioLibrary.List(_dir));
        Assert.True(File.Exists(Path.Combine(_dir, "notes.json")));
    }
}
