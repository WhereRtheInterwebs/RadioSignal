using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Remote;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// A probe says what it is in its hello (platform, version, whether it updates and sets up Wi-Fi), so the Probes page
/// knows a phone from a Pi; the desktop keeps it with the pairing. Probes too old to say send nothing.
/// </summary>
public class ProbeAboutTests
{
    private static readonly ProbeAbout Pi = new(ProbeAbout.Linux, "1.0.0", "linux-arm64", "Raspberry Pi 3 Model B Rev 1.2",
        CanUpdate: true, CanConfigureWifi: true);

    [Fact]
    public void About_CrossesTheHello()
    {
        using var server = new ProbeServer(new RemoteProbeTests.ToneRadio(), port: 0, log: _ => { }) { About = () => Pi };
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        Assert.Equal(Pi, remote.About);
        Assert.False(remote.About!.IsPhone);
        // Nothing before it moved
        Assert.Equal((0, 1), (remote.RadioIndex, remote.RadioCount));
        Assert.True(remote.HasRadio);
    }

    [Fact]
    public void About_CrossesTheHello_OfALinkWithNoRadio()
    {
        // With no radio the hello has one more byte (how many links) before the about
        using var server = new ProbeServer(new ProbeNoRadio(), port: 0, log: _ => { }) { About = () => Pi, RadioCount = 2 };
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        Assert.False(remote.HasRadio);
        Assert.Equal(2, remote.RadioCount);
        Assert.Equal(Pi, remote.About);
    }

    [Fact]
    public void APhone_SaysItsAPhone_AndCantUpdate()
    {
        var phone = new ProbeAbout(ProbeAbout.Android, "0.1", Model: "Google Pixel 9");
        using var server = new ProbeServer(new RemoteProbeTests.ToneRadio(), port: 0, log: _ => { }) { About = () => phone };
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        Assert.True(remote.About!.IsPhone);
        Assert.False(remote.About.CanUpdate);
        Assert.False(remote.About.CanConfigureWifi);
        Assert.Equal("", remote.About.Runtime);
    }

    [Fact]
    public void AnOlderProbe_SaysNothing()
    {
        using var server = new ProbeServer(new RemoteProbeTests.ToneRadio(), port: 0, log: _ => { });
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        Assert.Null(remote.About);
    }

    [Fact]
    public void Malformed_IsIgnored()
    {
        Assert.Null(ProbeProtocol.ReadAbout(ReadOnlySpan<byte>.Empty));
        Assert.Null(ProbeProtocol.ReadAbout(new byte[] { 50, 0, 1, 2 })); // says 50 bytes, has 2
        Assert.Null(ProbeProtocol.ReadAbout(new byte[] { 3, 0, 9, 0, 1 })); // a string longer than the body

        // A later probe's extra fields after the flags are skipped
        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream))
            ProbeProtocol.WriteAbout(w, Pi);
        byte[] bytes = stream.ToArray();
        byte[] longer = new byte[bytes.Length + 4];
        bytes.CopyTo(longer, 0);
        ushort length = (ushort)(bytes.Length - 2 + 4);
        longer[0] = (byte)length;
        longer[1] = (byte)(length >> 8);
        Assert.Equal(Pi, ProbeProtocol.ReadAbout(longer));
    }

    [Fact]
    public async Task TheDesktop_KeepsWhatAProbeSaid_WithItsPairing()
    {
        string path = Path.Combine(Path.GetTempPath(), $"probe-about-{Guid.NewGuid():N}.json");
        try
        {
            var registry = new ProbeDeviceRegistry(path);
            var code = registry.StartPairing();
            registry.Pair(code.Code, "pi-1", "Garage Pi");

            using var server = new ProbeServer(new RemoteProbeTests.ToneRadio(), port: 0, log: _ => { }) { About = () => Pi };
            server.Start();
            var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
            remote.DeviceId = "pi-1";

            // As Program.cs wires it
            var pipeline = new RadioPipeline(433.92, () => null) { AutoUseProbe = false };
            pipeline.ProbeLinkStarted += probe =>
            {
                if (probe.DeviceId is { } id && probe.About is { } about)
                    registry.NoteAbout(id, about);
            };
            using var cts = new CancellationTokenSource();
            var serving = pipeline.ServeProbeAsync(remote, cts.Token);
            Assert.Equal(Pi, registry.Find("pi-1")?.About);
            cts.Cancel();
            await serving.WaitAsync(TimeSpan.FromSeconds(5));

            // Kept across a restart, so an offline row still knows it's a Pi
            Assert.Equal(Pi, new ProbeDeviceRegistry(path).Find("pi-1")?.About);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
