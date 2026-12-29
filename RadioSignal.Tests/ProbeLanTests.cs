using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using RadioSignal.Remote;
using Xunit;
using Desktop = RadioSignal.Tests.ProbeUplinkTests.Desktop;
using ToneRadio = RadioSignal.Tests.RemoteProbeTests.ToneRadio;

namespace RadioSignal.Tests;

/// <summary>
/// The paired LAN link: the desktop dials the phone's listener, both prove they hold the LAN key from pairing, and the
/// probe protocol runs encrypted. And the phone running its uplink beside the listener: a LAN link takes over, the
/// uplink waits, and dials again when the LAN link ends.
/// </summary>
public class ProbeLanTests
{
    private const string ServerId = "desktop-a";
    private static readonly string Key = ProbeLanSecurity.NewKey();

    private static ProbeServer StartPhone(ToneRadio radio, string serverId = ServerId, string? key = null)
    {
        var server = new ProbeServer(radio, port: 0, log: _ => { })
        {
            Identity = new ProbeLanIdentity("phone-1", "Test phone", serverId, key ?? Key),
        };
        server.Start();
        return server;
    }

    private static RemoteProbeRadio Dial(ProbeServer phone, string serverId = ServerId, string? key = null) =>
        RemoteProbeRadio.ConnectLan("127.0.0.1", phone.Port, serverId, id => id == "phone-1" ? key ?? Key : null, TimeSpan.FromSeconds(5));

    private static async Task WaitFor(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMs)
                Assert.Fail($"Timed out waiting for {what}");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task PairedDesktop_DialsThePhone_AndStreamsOverTheSealedLink()
    {
        var radio = new ToneRadio { ToneOffsetHz = 150_000 };
        using var phone = StartPhone(radio);
        var pipeline = new RadioPipeline(433.92, () => Dial(phone)) { TxUseHardware = false };
        try
        {
            Assert.True(pipeline.IsHardwareConnected, pipeline.HardwareStatusMessage);
            Assert.Equal("Tone HackRF (probe)", pipeline.RadioName);
            ProbeUplinkTests.TuneForTheTone(pipeline);

            var frames = await RemoteProbeTests.TakeFrames(pipeline, 4);

            Assert.Equal(4, frames.Count);
            Assert.Equal(433.92, radio.CarrierMHz, 6);
            Assert.InRange(frames[^1].FilteredSpectrum.MaxBy(p => p.y).x, 434.07 - 0.01, 434.07 + 0.01);
        }
        finally
        {
            pipeline.Dispose();
        }
    }

    [Fact]
    public void DialedProbe_SaysWhichPhoneAnswered()
    {
        using var phone = StartPhone(new ToneRadio());
        using var probe = Dial(phone);

        Assert.Equal("phone-1", probe.DeviceId);
    }

    [Fact]
    public void AnotherDesktop_IsToldThePhoneIsNotPairedWithIt()
    {
        var radio = new ToneRadio();
        using var phone = StartPhone(radio);

        var ex = Assert.Throws<ProbeLanException>(() => Dial(phone, serverId: "desktop-b"));

        Assert.Equal(ProbeLanRefusal.NotPaired, ex.Refusal);
        Assert.Equal("phone-1", ex.DeviceId);
        Assert.Equal(0, radio.CarrierMHz); // no session ran
    }

    [Fact]
    public void DesktopThatDoesNotKnowThePhone_RefusesIt()
    {
        using var phone = StartPhone(new ToneRadio());

        var ex = Assert.Throws<ProbeLanException>(() =>
            RemoteProbeRadio.ConnectLan("127.0.0.1", phone.Port, ServerId, _ => null, TimeSpan.FromSeconds(5)));

        Assert.Equal(ProbeLanRefusal.UnknownDevice, ex.Refusal);
    }

    [Fact]
    public void DifferentLanKeys_FailTheCheck_AndNoSessionRuns()
    {
        var radio = new ToneRadio();
        using var phone = StartPhone(radio);

        var ex = Assert.Throws<ProbeLanException>(() => Dial(phone, key: ProbeLanSecurity.NewKey()));

        Assert.Equal(ProbeLanRefusal.WrongKey, ex.Refusal);
        Assert.Equal(0, radio.CarrierMHz);
    }

    [Fact]
    public void UnauthenticatedDesktop_GetsNothingFromAPairedPhone()
    {
        var radio = new ToneRadio();
        using var phone = StartPhone(radio);

        Assert.ThrowsAny<IOException>(() => RemoteProbeRadio.Connect("127.0.0.1", phone.Port, TimeSpan.FromSeconds(3)));
        Assert.Equal(0, radio.CarrierMHz);
    }

    [Fact]
    public async Task LinkStartedAndEnded_FollowTheDesktopsLink()
    {
        using var phone = StartPhone(new ToneRadio());
        int started = 0, ended = 0;
        phone.LinkStarted += () => started++;
        phone.LinkEnded += () => ended++;

        var probe = Dial(phone);
        await WaitFor(() => started == 1, "the link to start");
        probe.Dispose();

        await WaitFor(() => ended == 1, "the link to end");
    }

    [Fact]
    public async Task UnpairedPhone_AnswersThatItIsNotPaired_AndSeesWhichDesktopAsked()
    {
        using var responder = new ProbeLanResponder("phone-1", "Test phone", () => null, port: 0, log: _ => { });
        responder.Start();
        (string Name, bool Paired)? knock = null;
        responder.DesktopKnocked += (name, _, paired) => knock = (name, paired);

        var ex = Assert.Throws<ProbeLanException>(() =>
            RemoteProbeRadio.ConnectLan("127.0.0.1", responder.Port, ServerId, _ => Key, TimeSpan.FromSeconds(5), serverName: "SEVEN"));

        Assert.Equal(ProbeLanRefusal.NotPaired, ex.Refusal);
        Assert.Equal("Test phone", ex.DeviceName);
        await WaitFor(() => knock != null, "the phone to hear the knock");
        Assert.Equal(("SEVEN", false), knock);
    }

    [Fact]
    public void PairedPhoneWithTheProbeStopped_SaysSo()
    {
        using var responder = new ProbeLanResponder("phone-1", "Test phone", () => ServerId, port: 0, log: _ => { });
        responder.Start();

        var ex = Assert.Throws<ProbeLanException>(() =>
            RemoteProbeRadio.ConnectLan("127.0.0.1", responder.Port, ServerId, _ => Key, TimeSpan.FromSeconds(5)));

        Assert.Equal(ProbeLanRefusal.ProbeStopped, ex.Refusal);
    }

    [Fact]
    public void ResponderHandsThePortToTheProbe_WhenItStarts()
    {
        var responder = new ProbeLanResponder("phone-1", "Test phone", () => ServerId, port: 0, log: _ => { });
        responder.Start();
        int port = responder.Port;
        Assert.Throws<ProbeLanException>(() => RemoteProbeRadio.ConnectLan("127.0.0.1", port, ServerId, _ => Key, TimeSpan.FromSeconds(5)));
        responder.Dispose();

        using var phone = new ProbeServer(new ToneRadio(), port, _ => { }) { Identity = new ProbeLanIdentity("phone-1", "Test phone", ServerId, Key) };
        phone.Start();
        using var probe = RemoteProbeRadio.ConnectLan("127.0.0.1", port, ServerId, _ => Key, TimeSpan.FromSeconds(5));

        Assert.Equal("phone-1", probe.DeviceId);
    }

    // ---- Revoke reaches a connected probe -------------------------------------------------------------------------------

    [Fact]
    public async Task TellRevoked_ReachesTheProbe_WhichForgetsTheDesktop()
    {
        int revoked = 0;
        using var phone = new ProbeServer(new ToneRadio(), port: 0, log: _ => { })
        {
            Identity = new ProbeLanIdentity("phone-1", "Test phone", ServerId, Key),
            Revoked = () => Interlocked.Increment(ref revoked),
        };
        phone.Start();
        using var probe = Dial(phone);

        Assert.True(probe.TellRevoked());
        await WaitFor(() => Volatile.Read(ref revoked) == 1, "the probe to forget the desktop");
    }

    [Fact]
    public void TellRevoked_IsFalse_ForAProbeThatCantForget()
    {
        using var phone = StartPhone(new ToneRadio()); // no Revoked handler: like an older probe
        using var probe = Dial(phone);

        Assert.False(probe.TellRevoked());
    }

    // ---- Pairing over the LAN, for a phone that can't reach the desktop's address ---------------------------------------

    private static (ProbeDeviceRegistry Registry, string Path) TempRegistry()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"probe-devices-{Guid.NewGuid():N}.json");
        return (new ProbeDeviceRegistry(path), path);
    }

    private static (string, string) PairOverLan(ProbeDeviceRegistry registry, ProbePairingCode code, int port, string? secret = null) =>
        ProbeLanPairing.PairPhone("127.0.0.1", port, registry.ServerId, "SEVEN", secret ?? code.Secret, (id, name) =>
        {
            var (token, device) = registry.PairOverLan(secret ?? code.Secret, id, name, $"127.0.0.1:{port}");
            return new ProbeLanPairOffer(token, registry.ServerId, registry.ServerName, device.LanKey!);
        }, TimeSpan.FromSeconds(5));

    [Fact]
    public void PhoneThatScannedTheCode_PairsOverTheLan_AndThenConnectsThere()
    {
        var (registry, path) = TempRegistry();
        try
        {
            var code = registry.StartPairing("https://radio.example.com");
            var invite = new ProbeInvite(code.Address, code.Code, registry.ServerId, "SEVEN", PairingSecret: code.Secret);
            PairedDesktop? stored = null;
            using var responder = new ProbeLanResponder("phone-1", "Test phone", () => stored?.ServerId, port: 0, log: _ => { })
            {
                PendingInvite = () => invite,
                StorePairing = p => stored = p,
            };
            responder.Start();

            var (deviceId, name) = PairOverLan(registry, code, responder.Port);

            Assert.Equal(("phone-1", "Test phone"), (deviceId, name));
            Assert.NotNull(stored);
            var device = registry.Find("phone-1")!;
            Assert.Equal(device.LanKey, stored!.LanKey);
            Assert.Equal("https://radio.example.com", stored.Address); // still dials the public address when away
            Assert.Equal("phone-1", registry.Authenticate(stored.DeviceToken)?.DeviceId);
            Assert.Null(registry.ActiveCode); // the code works once
            Assert.Equal($"127.0.0.1:{responder.Port}", device.LanAddress);

            // The new pairing's LAN key admits the desktop to the phone's probe
            int port = responder.Port;
            responder.Dispose();
            using var phone = new ProbeServer(new ToneRadio(), port, _ => { }) { Identity = stored.LanIdentity("Test phone") };
            phone.Start();
            using var probe = RemoteProbeRadio.ConnectLan("127.0.0.1", port, registry.ServerId, id => registry.Find(id)?.LanKey, TimeSpan.FromSeconds(5));
            Assert.Equal("phone-1", probe.DeviceId);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PhoneThatHasNotScannedYet_SaysNotPaired_AndTheCodeStays()
    {
        var (registry, path) = TempRegistry();
        try
        {
            var code = registry.StartPairing("https://radio.example.com");
            using var responder = new ProbeLanResponder("phone-1", "Test phone", () => null, port: 0, log: _ => { })
            {
                PendingInvite = () => null,
                StorePairing = _ => Assert.Fail("nothing to store"),
            };
            responder.Start();

            var ex = Assert.Throws<ProbeLanException>(() => PairOverLan(registry, code, responder.Port));

            Assert.Equal(ProbeLanRefusal.NotPaired, ex.Refusal);
            Assert.NotNull(registry.ActiveCode);
            Assert.Null(registry.Find("phone-1"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DesktopWithoutTheCodesSecret_CannotPairThePhone()
    {
        var (registry, path) = TempRegistry();
        try
        {
            var code = registry.StartPairing("https://radio.example.com");
            var invite = new ProbeInvite(code.Address, code.Code, registry.ServerId, "SEVEN", PairingSecret: code.Secret);
            bool stored = false;
            using var responder = new ProbeLanResponder("phone-1", "Test phone", () => null, port: 0, log: _ => { })
            {
                PendingInvite = () => invite,
                StorePairing = _ => stored = true,
            };
            responder.Start();

            // An impostor on the LAN that knows the desktop's id, but not the secret from the QR code
            var ex = Assert.Throws<ProbeLanException>(() => ProbeLanPairing.PairPhone("127.0.0.1", responder.Port, registry.ServerId, "SEVEN",
                ProbeLanSecurity.NewKey(), (_, _) => throw new InvalidOperationException("must not be reached"), TimeSpan.FromSeconds(5)));

            Assert.Equal(ProbeLanRefusal.WrongKey, ex.Refusal);
            Assert.False(stored);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Invite_CarriesThePairingSecret()
    {
        var invite = new ProbeInvite("https://radio.example.com", "123456", "srv", "SEVEN", "pin", "secret-value");

        Assert.True(ProbeInvite.TryParse(invite.ToUri(), out var parsed));
        Assert.Equal(invite, parsed);
    }

    [Theory]
    [InlineData("192.168.1.40", "192.168.1.40", ProbeProtocol.DefaultPort)]
    [InlineData(" 192.168.1.40:6000 ", "192.168.1.40", 6000)]
    [InlineData("pixel.lan", "pixel.lan", ProbeProtocol.DefaultPort)]
    [InlineData("[fe80::1]:6000", "fe80::1", 6000)]
    [InlineData("fe80::1", "fe80::1", ProbeProtocol.DefaultPort)]
    public void LanEndpoint_ReadsHostAndPort(string typed, string host, int port)
    {
        Assert.Equal((host, port), ProbeAddress.LanEndpoint(typed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.40:99999")]
    [InlineData("192.168.1.40:abc")]
    [InlineData("not a host")]
    public void LanEndpoint_RejectsWhatIsNotOne(string typed)
    {
        Assert.Throws<FormatException>(() => ProbeAddress.LanEndpoint(typed));
    }

    // ---- With the desktop: pairing hands out the LAN key; the LAN link wins over the uplink ----------------------------

    [Fact]
    public async Task Pairing_GivesBothSidesTheSameLanKey_AndRecordsThePhonesLanAddress()
    {
        await using var desktop = await Desktop.StartAsync();
        var code = desktop.Registry.StartPairing();

        var paired = await ProbePairingClient.PairAsync(desktop.Address, code.Code, "phone-1", "Test phone",
            desktop.Registry.ServerId, lanAddress: "192.168.1.40:5317");

        var device = desktop.Registry.Find("phone-1")!;
        Assert.NotNull(paired.LanKey);
        Assert.Equal(device.LanKey, paired.LanKey);
        Assert.Equal("192.168.1.40", device.LanAddress);
    }

    [Fact]
    public async Task LanLinkFromTheDesktop_TakesOverFromTheUplink_WhichComesBackAfter()
    {
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio { ToneOffsetHz = 150_000 };
        var paired = await desktop.PairAsync();
        using var phone = new ProbeServer(radio, port: 0, log: _ => { }) { Identity = paired.LanIdentity("Test phone") };
        using var uplink = new ProbeUplink(radio, desktop.Endpoint, _ => { })
        {
            DeviceToken = paired.DeviceToken,
            PhoneLanAddress = () => $"127.0.0.1:{phone.Port}",
        };
        // Wired as the phone app does
        phone.LinkStarted += uplink.Suspend;
        phone.LinkEnded += uplink.Resume;
        phone.Start();
        uplink.Start();
        await WaitFor(() => desktop.Pipeline.IsProbeConnected && uplink.State == ProbeUplinkState.Connected, "the uplink");
        // The uplink told the desktop where the phone listens
        await WaitFor(() => desktop.Registry.Find("phone-1")?.LanAddress == $"127.0.0.1:{phone.Port}", "the phone's LAN address");

        var lan = RemoteProbeRadio.ConnectLan("127.0.0.1", phone.Port, desktop.Registry.ServerId,
            id => desktop.Registry.Find(id)?.LanKey, TimeSpan.FromSeconds(5));
        var serving = desktop.Pipeline.ServeProbeAsync(lan);

        await WaitFor(() => uplink.State == ProbeUplinkState.Paused, "the uplink to step aside");
        // This link, not just any probe: the uplink's is still the radio until the desktop sees it closed
        await WaitFor(() => ReferenceEquals(desktop.Pipeline.CurrentDevice, lan) && phone.ClientEndPoint != null, "the LAN link to be the radio");
        ProbeUplinkTests.TuneForTheTone(desktop.Pipeline);
        var frames = await RemoteProbeTests.TakeFrames(desktop.Pipeline, 3);
        Assert.Equal(3, frames.Count);
        Assert.Equal(0, uplink.BytesSent); // the uplink carries nothing meanwhile

        lan.Dispose();
        await serving;
        await WaitFor(() => uplink.State == ProbeUplinkState.Connected && desktop.Pipeline.IsProbeConnected, "the uplink to come back");
    }

    [Fact]
    public async Task PhoneSetToWanOnly_IsRefusedOnTheLan()
    {
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio();
        var paired = await desktop.PairAsync();
        desktop.Registry.SetMode("phone-1", ProbeLinkMode.Wan);
        using var uplink = new ProbeUplink(radio, desktop.Endpoint, _ => { }) { DeviceToken = paired.DeviceToken };

        uplink.Start();

        // The test desktop is on loopback, which counts as the LAN
        await WaitFor(() => uplink.State == ProbeUplinkState.Retrying, "the refusal");
        Assert.Contains("public address only", uplink.StatusMessage);
        Assert.False(desktop.Pipeline.IsProbeConnected);
    }

    [Fact]
    public async Task UplinkTriesTheDesktopsLanAddressFirst_ThenItsMainOne()
    {
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio();
        var paired = await desktop.PairAsync();
        // Nothing listens there: the uplink falls back to the main address
        var deadLan = ProbeAddress.StreamUri("http://127.0.0.1:1");
        using var uplink = new ProbeUplink(radio, desktop.Endpoint, _ => { }) { DeviceToken = paired.DeviceToken, LanEndpoint = deadLan };

        uplink.Start();

        await WaitFor(() => uplink.State == ProbeUplinkState.Connected, "the fallback");
        Assert.Equal(desktop.Endpoint, uplink.CurrentEndpoint);
    }
}
