using System.Text.Json;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The noise remover's server side: its setting per frequency (kept across restarts), the Auto engine that reads
/// RDS, and what recordings keep of it: the setting noted in the event log (so playback can apply it), replayed at the
/// start of a clip, and a setting made in the player kept in the sidecar. The audio itself is never changed.
/// </summary>
public class NoiseRemoverSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RadioSignalNoiseTests_" + Guid.NewGuid().ToString("N"));

    public NoiseRemoverSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Setting_EventValue_SaysEngineInUseAndWhetherAutoPickedIt_AndReadsBack()
    {
        Assert.Equal("off", NoiseSetting.Default.EventValue(NoiseSetting.Music));
        Assert.Equal("voice 60 (auto)", new NoiseSetting(true, NoiseSetting.Auto, 60).EventValue(NoiseSetting.Voice));
        Assert.Equal("music 35", new NoiseSetting(true, NoiseSetting.Music, 35).EventValue(NoiseSetting.Music));

        Assert.Equal(new NoiseSetting(true, NoiseSetting.Voice, 60), NoiseSetting.FromEventValue("voice 60 (auto)"));
        Assert.Equal(NoiseSetting.Default, NoiseSetting.FromEventValue("off"));
        Assert.Equal("ai 80", new NoiseSetting(true, NoiseSetting.Ai, 80).EventValue(NoiseSetting.Ai));
        Assert.Equal(new NoiseSetting(true, NoiseSetting.Ai, 80), NoiseSetting.FromEventValue("ai 80"));
        Assert.Equal(new NoiseSetting(true, NoiseSetting.Ai, 80), new NoiseSetting(true, NoiseSetting.Ai, 80).Normalized());
        Assert.Null(NoiseSetting.FromEventValue("loud 60"));
        Assert.Null(NoiseSetting.FromEventValue(null));

        Assert.Equal(new NoiseSetting(true, NoiseSetting.Auto, 100), new NoiseSetting(true, "jazz", 250).Normalized());
    }

    [Fact]
    public void Settings_ArePerBandAndFrequency_AndSurviveARestart()
    {
        string path = Path.Combine(_dir, "noise.json");
        var store = new StationNoiseSettings(path);
        Assert.Equal(NoiseSetting.Default, store.Get(97900));

        int version = store.Version;
        store.Set(97900, new NoiseSetting(true, NoiseSetting.Voice, 70));
        store.Set(101100, new NoiseSetting(true, NoiseSetting.Auto, 40));
        store.Set(97900, new NoiseSetting(true, NoiseSetting.Music, 20), band: "am");
        Assert.True(store.Version > version);
        store.Flush();

        var reopened = new StationNoiseSettings(path);
        Assert.Equal(new NoiseSetting(true, NoiseSetting.Voice, 70), reopened.Get(97900));
        Assert.Equal(new NoiseSetting(true, NoiseSetting.Auto, 40), reopened.Get(101100));
        Assert.Equal(new NoiseSetting(true, NoiseSetting.Music, 20), reopened.Get(97900, "am"));
        Assert.Contains("\"fm:97900\"", File.ReadAllText(path));

        // Back to the default: nothing is kept for it
        reopened.Set(101100, NoiseSetting.Default);
        reopened.Flush();
        Assert.DoesNotContain("101100", File.ReadAllText(path));
    }

    [Fact]
    public void Auto_FollowsProgrammeType_ThenTheMusicSpeechFlagOnceItMoves_AfterAHold()
    {
        var auto = new NoiseAutoEngine();
        Assert.Equal(NoiseSetting.Music, auto.For(99500).Engine); // nothing heard yet

        // No RDS yet: music
        Assert.True(auto.Update(99500, null, -1, "", 0.05));
        Assert.Equal(NoiseSetting.Music, auto.For(99500).Engine);

        // A news station: speech, but only once that has stood for the hold time
        Assert.False(auto.Update(99500, true, 1, "News", 1.0));
        Assert.Equal(NoiseSetting.Music, auto.For(99500).Engine);
        Assert.False(auto.Update(99500, true, 1, "News", 1.0));
        Assert.True(auto.Update(99500, true, 1, "News", 1.5));
        Assert.Equal((NoiseSetting.Voice, "programme type News"), auto.For(99500));

        // The flag has said music all along: it is not trusted until it moves. Once it does, it is followed.
        Assert.False(auto.Update(99500, false, 1, "News", 0.05)); // moved: says speech, already voice
        Assert.Equal("RDS says speech now", auto.For(99500).Reason);
        Assert.False(auto.Update(99500, true, 1, "News", 2.0));
        Assert.True(auto.Update(99500, true, 1, "News", 1.0));
        Assert.Equal((NoiseSetting.Music, "RDS says music now"), auto.For(99500));

        // A short burst of speech does not switch it
        Assert.False(auto.Update(99500, false, 1, "News", 1.0));
        Assert.False(auto.Update(99500, true, 1, "News", 0.05));
        Assert.False(auto.Update(99500, false, 1, "News", 2.5));
        Assert.Equal(NoiseSetting.Music, auto.For(99500).Engine);

        // A rock station with a flag that never moves: music
        auto.Update(93300, true, 5, "Rock", 0.05);
        Assert.Equal((NoiseSetting.Music, "programme type Rock"), auto.For(93300));
    }

    private static readonly StationSnapshot Talk = new("TALK 99", "WAAA", 0x54A8, "Talk", "", Stereo: false, OnAir: true, SnrDb: 18,
        Noise: "voice 60 (auto)");

    private static void WriteSilence(StationRecording recording, double seconds)
    {
        var block = new float[2400];
        for (int b = 0; b < seconds * 20; b++)
            recording.Write(block, block);
    }

    [Fact]
    public void Recording_NotesTheSettingAndEachChange_AndKeepsAPlayerSettingInItsSidecar()
    {
        var recording = new StationRecording(_dir, 99.0, "Simulated air", Talk);
        WriteSilence(recording, 1.0);
        recording.Observe(Talk with { Noise = "off" });
        WriteSilence(recording, 1.0);
        recording.Observe(Talk with { Noise = "off" }); // unchanged: nothing logged
        recording.SetPlaybackNoise(new NoiseSetting(true, NoiseSetting.Music, 30));
        recording.Finish();

        string fileName = Path.GetFileName(recording.AudioPath);
        var sidecar = AudioLibrary.ReadSidecar(_dir, fileName)!;
        Assert.Equal("voice 60 (auto)", sidecar.Noise);
        Assert.Equal(new NoiseSetting(true, NoiseSetting.Music, 30), sidecar.PlaybackNoise);

        var noise = AudioLibrary.ReadEvents(_dir, sidecar).Where(e => e.Event == "noise").Select(e => (e.T, e.Value)).ToList();
        Assert.Equal(new[] { (0.0, (string?)"voice 60 (auto)"), (1.0, "off") }, noise);

        // A finished recording: set and cleared in its sidecar
        Assert.True(AudioLibrary.SetPlaybackNoise(_dir, fileName, null));
        Assert.Null(AudioLibrary.ReadSidecar(_dir, fileName)!.PlaybackNoise);
        Assert.True(AudioLibrary.SetPlaybackNoise(_dir, fileName, new NoiseSetting(false, NoiseSetting.Voice, 50)));
        Assert.Equal(new NoiseSetting(false, NoiseSetting.Voice, 50), AudioLibrary.ReadSidecar(_dir, fileName)!.PlaybackNoise);
        Assert.False(AudioLibrary.SetPlaybackNoise(_dir, "nothing.mp3", null));
    }

    [Fact]
    public void Clip_StartsWithTheSettingInForceAtTheCut_AndKeepsThePlayerSetting()
    {
        var recording = new StationRecording(_dir, 99.0, "Simulated air", Talk);
        WriteSilence(recording, 2.0);
        recording.Observe(Talk with { Noise = "music 40" });
        WriteSilence(recording, 2.0);
        recording.Finish();
        string fileName = Path.GetFileName(recording.AudioPath);
        AudioLibrary.SetPlaybackNoise(_dir, fileName, new NoiseSetting(true, NoiseSetting.Voice, 80));

        string clipName = AudioLibrary.Cut(_dir, fileName, 2.5, 3.5);
        var clip = AudioLibrary.ReadSidecar(_dir, clipName)!;
        Assert.Equal("music 40", clip.Noise);
        Assert.Equal(new NoiseSetting(true, NoiseSetting.Voice, 80), clip.PlaybackNoise);
        Assert.Contains(AudioLibrary.ReadEvents(_dir, clip), e => e.Event == "noise" && e.T == 0 && e.Value == "music 40");

        // Cut before the change: the setting from the start
        var early = AudioLibrary.ReadSidecar(_dir, AudioLibrary.Cut(_dir, fileName, 0.5, 1.5))!;
        Assert.Equal("voice 60 (auto)", early.Noise);
    }

    [Fact]
    public void FmNoise_EventValue_ReadsBack()
    {
        var reading = new FmNoiseReading(1.2345e-18, 0.83, 75e-6);
        Assert.Equal("1.235e-18 0.83 75", reading.EventValue);
        var back = FmNoiseReading.FromEventValue(reading.EventValue)!.Value;
        Assert.Equal(1.235e-18, back.Density, 1e-21);
        Assert.Equal(0.83, back.Width, 1e-9);
        Assert.Equal(75e-6, back.DeemphasisSeconds, 1e-12);
        Assert.Null(FmNoiseReading.FromEventValue("0 0.5 75"));
        Assert.Null(FmNoiseReading.FromEventValue("1e-18 0.5"));
        Assert.Null(FmNoiseReading.FromEventValue(null));
    }

    [Fact]
    public void Recording_LogsTheFmNoise_AtTheStartAndOnlyWhenItMovesAudibly_AndAClipStartsWithIt()
    {
        var start = new FmNoiseReading(1e-18, 1.0, 75e-6);
        var recording = new StationRecording(_dir, 99.0, "Simulated air", Talk with { FmNoise = start });
        WriteSilence(recording, 1.0);
        recording.Observe(Talk with { FmNoise = start with { Density = 1.15e-18 } }); // +0.6 dB: not logged
        WriteSilence(recording, 1.0);
        recording.Observe(Talk with { FmNoise = start with { Density = 1.4e-18 } });  // +1.5 dB: logged
        WriteSilence(recording, 1.0);
        recording.Observe(Talk with { FmNoise = start with { Density = 1.4e-18, Width = 0.7 } }); // narrower: logged
        WriteSilence(recording, 1.0);
        recording.Observe(Talk with { FmNoise = null });                                // off the air: nothing
        WriteSilence(recording, 1.0);
        recording.Finish();

        string fileName = Path.GetFileName(recording.AudioPath);
        var sidecar = AudioLibrary.ReadSidecar(_dir, fileName)!;
        var logged = AudioLibrary.ReadEvents(_dir, sidecar).Where(e => e.Event == "fmNoise").Select(e => (e.T, e.Value)).ToList();
        Assert.Equal(new[] { (0.0, (string?)"1e-18 1.00 75"), (2.0, "1.4e-18 1.00 75"), (3.0, "1.4e-18 0.70 75") }, logged);

        // A clip from the middle starts with the noise as it stood there
        var clip = AudioLibrary.ReadSidecar(_dir, AudioLibrary.Cut(_dir, fileName, 2.5, 3.5))!;
        Assert.Contains(AudioLibrary.ReadEvents(_dir, clip), e => e.Event == "fmNoise" && e.T == 0 && e.Value == "1.4e-18 1.00 75");
    }

    [Fact]
    public void Sidecar_WithoutNoise_ReadsAsBefore()
    {
        // Recordings made before the noise remover have neither field
        var sidecar = JsonSerializer.Deserialize<RecordingSidecar>("{\"version\":1,\"state\":\"complete\",\"frequencyMHz\":91.1}", AudioLibrary.Json)!;
        Assert.Null(sidecar.Noise);
        Assert.Null(sidecar.PlaybackNoise);
        Assert.DoesNotContain("noise", JsonSerializer.Serialize(sidecar, AudioLibrary.Json), StringComparison.OrdinalIgnoreCase);
    }
}
