using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Capture;
using RadioSignal.Remote;
using Xunit;
using Desktop = RadioSignal.Tests.ProbeUplinkTests.Desktop;
using ToneRadio = RadioSignal.Tests.RemoteProbeTests.ToneRadio;

namespace RadioSignal.Tests;

/// <summary>
/// Full-rate recordings with a probe: the desktop asks, the phone records the whole band into its outbox (the link
/// carries only the channel), and uploads it into the desktop's Captures once the desktop stops streaming from it.
/// </summary>
public class ProbeOutboxTests : IDisposable
{
    private readonly string _outboxDir = Path.Combine(Path.GetTempPath(), $"probe-outbox-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_outboxDir, recursive: true); } catch { }
    }

    private static async Task WaitFor(Func<bool> condition, string what, int timeoutMs = 15_000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMs)
                Assert.Fail($"Timed out waiting for {what}");
            await Task.Delay(20);
        }
    }

    /// <summary>Streams from the probe in the background (the phone only reads its radio while the desktop streams).</summary>
    private static (Task Streaming, CancellationTokenSource Stop) StartStreaming(RadioPipeline pipeline)
    {
        var stop = new CancellationTokenSource();
        var streaming = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in pipeline.StreamDsoFramesAsync(stop.Token, samplesPerFrame: 500_000)) { }
            }
            catch (OperationCanceledException) { }
        });
        return (streaming, stop);
    }

    private static async Task StopStreaming((Task Streaming, CancellationTokenSource Stop) live)
    {
        live.Stop.Cancel();
        await live.Streaming;
    }

    private static string Sha256Of(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    [Fact]
    public async Task AFullRateRecording_IsMadeOnThePhone_AndArrivesInCapturesWhole()
    {
        await using var desktop = await Desktop.StartAsync();
        var outbox = new ProbeOutbox(_outboxDir, _ => { });
        var radio = new ToneRadio();
        using var uplink = await desktop.StartPairedUplinkAsync(radio, outbox: outbox);
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the probe");
        Assert.True(desktop.Pipeline.CanRecordOnProbe);
        ProbeUplinkTests.TuneForTheTone(desktop.Pipeline);
        string? arrived = null;
        desktop.Pipeline.ProbeCaptureArrived += path => arrived = path;

        var live = StartStreaming(desktop.Pipeline);
        var info = await desktop.Pipeline.StartProbeRecordingAsync("garage");
        Assert.True(desktop.Pipeline.IsRecordingOnProbe);
        Assert.Equal(8.0, info.SampleRateMHz);
        await Task.Delay(1500);
        await WaitFor(() => desktop.Pipeline.ProbeRecordingProgress?.Bytes > 0, "the phone's progress report");
        var (bytes, dropped) = await desktop.Pipeline.StopProbeRecordingAsync();
        Assert.False(desktop.Pipeline.IsRecordingOnProbe);
        // Around 1.5 s of 8 MSPS at 2 bytes a sample (16 MB/s): the full band. The channel at M = 16 would be ~1.5 MB.
        Assert.InRange(bytes, 8_000_000, 40_000_000);
        Assert.Equal(0, dropped);

        var staged = Assert.Single(outbox.Items);
        Assert.Equal("garage", staged.RequestedName);
        Assert.Equal(433.92, staged.CenterFrequencyMHz, 6);
        string phoneHash = Sha256Of(Path.Combine(_outboxDir, staged.Id + ".cs8"));

        // Nothing uploads while the desktop streams from the phone
        Assert.Equal(0, await outbox.UploadAsync(desktop.LastPairing!, () => !uplink.IsStreaming));
        Assert.Single(outbox.Items);

        await StopStreaming(live);
        await WaitFor(() => !uplink.IsStreaming, "the phone to stop its radio");
        Assert.Equal(1, await outbox.UploadAsync(desktop.LastPairing!, () => !uplink.IsStreaming));

        // In Captures, byte for byte, with a sidecar describing the full band; gone from the phone
        Assert.Empty(outbox.Items);
        Assert.Empty(Directory.GetFiles(_outboxDir, "*.cs8"));
        await WaitFor(() => arrived != null, "the desktop's notice");
        Assert.StartsWith("garage_", Path.GetFileName(arrived));
        Assert.Equal(bytes, new FileInfo(arrived!).Length);
        Assert.Equal(phoneHash, Sha256Of(arrived!));
        var meta = CaptureManager.TryLoadMetadata(arrived!)!;
        Assert.Equal(8.0, meta.SampleRateMHz);
        Assert.Equal(433.92, meta.CenterFrequencyMHz, 6);
        Assert.Equal(Path.GetFileName(arrived), meta.FileName);
        Assert.Contains("probe", meta.Description);
    }

    [Fact]
    public async Task AnInterruptedUpload_ResumesWhereItStopped()
    {
        await using var desktop = await Desktop.StartAsync();
        var outbox = new ProbeOutbox(_outboxDir, _ => { });
        using var uplink = await desktop.StartPairedUplinkAsync(new ToneRadio(), outbox: outbox);
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the probe");
        ProbeUplinkTests.TuneForTheTone(desktop.Pipeline);
        var live = StartStreaming(desktop.Pipeline);
        await desktop.Pipeline.StartProbeRecordingAsync("long");
        // Over 16 MB, so at least three 8 MB chunks
        await WaitFor(() => desktop.Pipeline.ProbeRecordingProgress?.Bytes > 2L * ProbeOutbox.ChunkBytes + 1_000_000, "enough to record");
        var (bytes, _) = await desktop.Pipeline.StopProbeRecordingAsync();
        await StopStreaming(live);
        Assert.True(bytes > 2L * ProbeOutbox.ChunkBytes);

        // The first attempt is cut off after one chunk (as if the desktop started streaming again)
        int checks = 0;
        Assert.Equal(0, await outbox.UploadAsync(desktop.LastPairing!, () => ++checks <= 2));
        var partial = Directory.GetFiles(Path.Combine(desktop.CapturesDirectory, ".incoming"), "*.part").Single();
        Assert.Equal(ProbeOutbox.ChunkBytes, new FileInfo(partial).Length);

        Assert.Equal(1, await outbox.UploadAsync(desktop.LastPairing!, () => true));
        var filed = Directory.GetFiles(desktop.CapturesDirectory, "long_*.cs8").Single();
        Assert.Equal(bytes, new FileInfo(filed).Length);
    }

    [Fact]
    public async Task TheStorageCap_StopsTheRecording_AndTheDesktopIsTold()
    {
        await using var desktop = await Desktop.StartAsync();
        // Room for about 1.25 s of 8 MSPS
        var outbox = new ProbeOutbox(_outboxDir, _ => { }) { CapBytes = () => 20_000_000 };
        using var uplink = await desktop.StartPairedUplinkAsync(new ToneRadio(), outbox: outbox);
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the probe");
        ProbeUplinkTests.TuneForTheTone(desktop.Pipeline);
        string? reason = null;
        desktop.Pipeline.ProbeRecordingEnded += r => reason = r;
        var live = StartStreaming(desktop.Pipeline);

        await desktop.Pipeline.StartProbeRecordingAsync();
        await WaitFor(() => reason != null, "the phone to stop at its cap");
        await StopStreaming(live);

        Assert.Contains("storage cap", reason);
        Assert.False(desktop.Pipeline.IsRecordingOnProbe);
        var staged = Assert.Single(outbox.Items);
        Assert.InRange(staged.SizeBytes, 1, 20_000_000);
        Assert.Contains("storage cap", staged.EndReason);

        // Now full: a new recording is refused up front
        var refused = await Assert.ThrowsAnyAsync<IOException>(() => desktop.Pipeline.StartProbeRecordingAsync());
        Assert.Contains("outbox is full", refused.Message);
    }

    [Fact]
    public async Task DiscardingTheRecording_LeavesNothingOnThePhone()
    {
        await using var desktop = await Desktop.StartAsync();
        var outbox = new ProbeOutbox(_outboxDir, _ => { });
        using var uplink = await desktop.StartPairedUplinkAsync(new ToneRadio(), outbox: outbox);
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the probe");
        ProbeUplinkTests.TuneForTheTone(desktop.Pipeline);
        var live = StartStreaming(desktop.Pipeline);
        await desktop.Pipeline.StartProbeRecordingAsync();
        await Task.Delay(500);

        await desktop.Pipeline.StopProbeRecordingAsync(discard: true);
        await StopStreaming(live);

        Assert.Empty(outbox.Items);
        Assert.Empty(Directory.GetFiles(_outboxDir, "*.cs8"));
    }

    [Fact]
    public async Task WithAProbe_FullRateCanOnlyBeRecordedOnThePhone()
    {
        await using var desktop = await Desktop.StartAsync();
        using var uplink = await desktop.StartPairedUplinkAsync(new ToneRadio()); // no outbox: an older probe app
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the probe");

        Assert.False(desktop.Pipeline.CanRecordOnProbe);
        // The desktop's samples are the channel: recording them as the full band would mislabel the file
        await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Pipeline.StartRecordingAsync(CaptureRecordingMode.FullRaw));
        await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Pipeline.StartProbeRecordingAsync());
    }

    [Fact]
    public void ARecordingCutOffByTheAppStopping_IsStillStaged()
    {
        Directory.CreateDirectory(_outboxDir);
        File.WriteAllBytes(Path.Combine(_outboxDir, "20261110-120000-abcdef.cs8"), new byte[4096]);

        var outbox = new ProbeOutbox(_outboxDir, _ => { });

        var item = Assert.Single(outbox.Items);
        Assert.Equal(4096, item.SizeBytes);
        Assert.Contains("interrupted", item.EndReason);
    }

    // ---- The desktop's receiver ------------------------------------------------------------------------------------

    [Fact]
    public async Task TheReceiver_TakesChunksInOrder_AndRefusesADamagedFile()
    {
        string captures = Path.Combine(Path.GetTempPath(), $"probe-captures-{Guid.NewGuid():N}");
        try
        {
            var receiver = new ProbeOutboxReceiver(captures);
            byte[] data = RandomNumberGenerator.GetBytes(1000);

            Assert.Equal((true, 600L), await receiver.AppendAsync("phone", "rec-1", 0, new MemoryStream(data, 0, 600)));
            // A repeat or a gap: not taken, and the phone learns where the desktop is
            Assert.Equal((false, 600L), await receiver.AppendAsync("phone", "rec-1", 0, new MemoryStream(data, 0, 600)));
            Assert.Equal((false, 600L), await receiver.AppendAsync("phone", "rec-1", 900, new MemoryStream(data, 900, 100)));
            Assert.Equal((true, 1000L), await receiver.AppendAsync("phone", "rec-1", 600, new MemoryStream(data, 600, 400)));
            Assert.Equal(1000, receiver.Status("phone", "rec-1").Received);
            // Another phone's upload with the same id is its own
            Assert.Equal(0, receiver.Status("other-phone", "rec-1").Received);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                receiver.CompleteAsync("phone", "rec-1", new ProbeUploadComplete(new string('0', 64), 1000, "x", "")));
            Assert.Equal(0, receiver.Status("phone", "rec-1").Received); // dropped: the phone sends it again

            await receiver.AppendAsync("phone", "rec-1", 0, new MemoryStream(data));
            string name = await receiver.CompleteAsync("phone", "rec-1", new ProbeUploadComplete(Convert.ToHexString(SHA256.HashData(data)), 1000, "", ""));
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(captures, name)));
            // Asking again (the phone missed the answer) gives the same file
            Assert.Equal(name, receiver.Status("phone", "rec-1").FileName);
            Assert.Equal(name, await receiver.CompleteAsync("phone", "rec-1", new ProbeUploadComplete("", 0, "", "")));
        }
        finally
        {
            try { Directory.Delete(captures, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("20261110-120000-abcdef", true)]
    [InlineData("../escape", false)]
    [InlineData("", false)]
    [InlineData("a/b", false)]
    public void UploadIds_CantNameAnotherFile(string id, bool valid)
    {
        Assert.Equal(valid, ProbeOutboxReceiver.IsValidId(id));
    }
}
