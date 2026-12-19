using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;
using RadioSignal.Remote;
using Xunit;
using FakeProbe = RadioSignal.Tests.ProbeSetupTests.FakeProbe;

namespace RadioSignal.Tests;

/// <summary>
/// Changing a connected probe's Wi-Fi over its probe link: the same sealed setup frames Bluetooth carries, with the
/// pairing key, whoever dialed.
/// </summary>
public class ProbeLinkSetupTests
{
    private static readonly ProbeAbout WifiPi = new(ProbeAbout.Linux, "1.0.0", "linux-arm64", CanConfigureWifi: true);

    private static ProbeServer Serve(IRadioDevice radio, FakeProbe probe, ProbeAbout? about = null)
    {
        var setup = new ProbeSetupServer(probe);
        var server = new ProbeServer(radio, port: 0, log: _ => { }) { About = () => about ?? WifiPi, Setup = setup.HandleAsync };
        server.Start();
        return server;
    }

    [Fact]
    public async Task WiFi_IsChangedOverTheLink_WithThePairingKey_WhileItStreams()
    {
        var probe = new FakeProbe { Paired = true };
        using var server = Serve(new RemoteProbeTests.ToneRadio(), probe);
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        Assert.True(remote.CanSetUpOverLink);
        using var rx = remote.StartRx(false);
        var buffer = new byte[16384];
        rx.Read(buffer);

        using var client = new ProbeSetupClient(remote.SetupExchangeAsync);
        var about = await client.AboutAsync();
        await client.AuthenticateAsync(about.DeviceId, ProbeSetupTests.LanKey, ProbeSetupTests.ServerId);
        Assert.True(client.IsOwner);

        var added = await client.CallAsync(new ProbeSetupRequest("wifi-add", Ssid: "Attic", Password: "secret-pass", Country: "US"));
        Assert.True(added.Ok);
        // A scan answers long after the read loop moved on; a long reply crosses as is
        var scan = await client.CallAsync(new ProbeSetupRequest("scan"));
        Assert.True(scan.Ok);
        Assert.NotEmpty(scan.Networks!);

        var sent = probe.Requests.Single(r => r.Op == "wifi-add");
        Assert.Equal(("Attic", "secret-pass", "US"), (sent.Ssid, sent.Password, sent.Country));
        Assert.All(probe.OwnerFlags, Assert.True);
        rx.Read(buffer); // the stream kept going
    }

    [Fact]
    public async Task ALinkWithNoRadio_TakesWiFiChangesToo()
    {
        var probe = new FakeProbe { Paired = true };
        using var server = Serve(new ProbeNoRadio(), probe);
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        Assert.False(remote.HasRadio);

        using var client = new ProbeSetupClient(remote.SetupExchangeAsync);
        await client.AuthenticateAsync("probe-1", ProbeSetupTests.LanKey, ProbeSetupTests.ServerId);
        Assert.True((await client.CallAsync(new ProbeSetupRequest("wifi-list"))).Ok);
    }

    [Fact]
    public async Task AWrongKey_IsRefused_OverTheLinkAsOverBluetooth()
    {
        var probe = new FakeProbe { Paired = true };
        using var server = Serve(new RemoteProbeTests.ToneRadio(), probe);
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        using var client = new ProbeSetupClient(remote.SetupExchangeAsync);
        await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateAsync("probe-1", "some-other-key-abcdefghijklmnop", ProbeSetupTests.ServerId));
        Assert.Empty(probe.Requests);
        Assert.True(remote.CanSetUpOverLink); // the link stays
    }

    [Fact]
    public async Task AProbeThatDoesntSaySo_IsNotSetUpOverItsLink()
    {
        // A phone (its Wi-Fi is its own business), or an older probe
        using var server = Serve(new RemoteProbeTests.ToneRadio(), new FakeProbe { Paired = true }, new ProbeAbout(ProbeAbout.Android, "0.1"));
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        Assert.False(remote.CanSetUpOverLink);
        await Assert.ThrowsAsync<ProbeSetupException>(() => remote.SetupExchangeAsync(new byte[] { 0 }, CancellationToken.None));
    }

    [Fact]
    public async Task ALostLink_FailsTheExchange_InsteadOfHanging()
    {
        var probe = new FakeProbe { Paired = true };
        var server = Serve(new RemoteProbeTests.ToneRadio(), probe);
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        using var client = new ProbeSetupClient(remote.SetupExchangeAsync);
        await client.AuthenticateAsync("probe-1", ProbeSetupTests.LanKey, ProbeSetupTests.ServerId);

        server.Dispose();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<ProbeSetupException>(() => client.CallAsync(new ProbeSetupRequest("status")).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
    }
}
