using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using RadioSignal.Remote;
using Xunit;
using Desktop = RadioSignal.Tests.ProbeUplinkTests.Desktop;
using ToneRadio = RadioSignal.Tests.RemoteProbeTests.ToneRadio;

namespace RadioSignal.Tests;

/// <summary>
/// Pairing a phone with the desktop: the one-time code, the device token on the probe link, revoking, forgetting,
/// and the QR invite format.
/// </summary>
public class ProbePairingTests
{
    private static string TempRegistryPath() => Path.Combine(Path.GetTempPath(), $"probe-devices-{Guid.NewGuid():N}.json");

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

    // ---- The registry (desktop) ----------------------------------------------------------------------------------

    [Fact]
    public void ACode_PairsOnce_AndTheTokenAuthenticatesThePhone()
    {
        string path = TempRegistryPath();
        try
        {
            var registry = new ProbeDeviceRegistry(path);
            var code = registry.StartPairing();
            Assert.Matches("^[0-9]{6}$", code.Code);

            var (token, device) = registry.Pair(code.Code, "phone-1", "Pixel 9");

            Assert.Equal("Pixel 9", registry.Authenticate(token)?.Name);
            Assert.Null(registry.Authenticate(token + "x"));
            Assert.Null(registry.Authenticate(null));
            Assert.NotEqual(token, device.TokenHash); // only the hash is kept
            Assert.DoesNotContain(token, File.ReadAllText(path));
            // Once: the same code can't pair a second phone
            Assert.Throws<ProbePairingException>(() => registry.Pair(code.Code, "phone-2", "Other"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WrongCodes_AreRefused_AndFiveOfThemEndTheCode()
    {
        string path = TempRegistryPath();
        try
        {
            var registry = new ProbeDeviceRegistry(path);
            var code = registry.StartPairing();
            string wrong = code.Code == "000000" ? "111111" : "000000";
            for (int i = 1; i < ProbeDeviceRegistry.MaxCodeAttempts; i++)
                Assert.Contains("Wrong pairing code", Assert.Throws<ProbePairingException>(() => registry.Pair(wrong, "x", "x")).Message);
            Assert.Contains("too many", Assert.Throws<ProbePairingException>(() => registry.Pair(wrong, "x", "x")).Message);

            // Even the right code no longer works
            Assert.Throws<ProbePairingException>(() => registry.Pair(code.Code, "x", "x"));
            Assert.Null(registry.ActiveCode);
            Assert.Empty(registry.Devices);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ACode_Expires()
    {
        string path = TempRegistryPath();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var registry = new ProbeDeviceRegistry(path, () => now);
            var code = registry.StartPairing();
            now += ProbeDeviceRegistry.CodeLifetime + TimeSpan.FromSeconds(1);

            Assert.Null(registry.ActiveCode);
            Assert.Contains("expired", Assert.Throws<ProbePairingException>(() => registry.Pair(code.Code, "x", "x")).Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PairingAgain_ReplacesThePhonesOldToken()
    {
        string path = TempRegistryPath();
        try
        {
            var registry = new ProbeDeviceRegistry(path);
            string? removed = null;
            registry.DeviceRemoved += id => removed = id;
            var (oldToken, _) = registry.Pair(registry.StartPairing().Code, "phone-1", "Pixel 9");
            var (newToken, _) = registry.Pair(registry.StartPairing().Code, "phone-1", "Pixel 9");

            Assert.Null(registry.Authenticate(oldToken));
            Assert.NotNull(registry.Authenticate(newToken));
            Assert.Single(registry.Devices);
            Assert.Equal("phone-1", removed); // the old token's live link closes
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PairedPhones_AndTheDesktopsId_SurviveARestart()
    {
        string path = TempRegistryPath();
        try
        {
            var first = new ProbeDeviceRegistry(path);
            var (token, _) = first.Pair(first.StartPairing().Code, "phone-1", "Pixel 9");

            var second = new ProbeDeviceRegistry(path);

            Assert.Equal(first.ServerId, second.ServerId);
            Assert.Equal("Pixel 9", second.Authenticate(token)?.Name);
            Assert.True(second.Revoke("phone-1"));
            Assert.Null(new ProbeDeviceRegistry(path).Authenticate(token));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PairingAndDialAddresses_SurviveARestart()
    {
        string path = TempRegistryPath();
        try
        {
            var first = new ProbeDeviceRegistry(path);
            Assert.Null(first.PairingAddress);
            first.StartPairing("https://radio.example.com");
            first.RememberDialAddress(" 192.168.1.40:5600 ");

            var second = new ProbeDeviceRegistry(path);

            Assert.Equal("https://radio.example.com", second.PairingAddress);
            Assert.Equal("192.168.1.40:5600", second.DialAddress);
            second.RememberPairingAddress("https://192.168.1.10:7443");
            Assert.Equal("https://192.168.1.10:7443", new ProbeDeviceRegistry(path).PairingAddress);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PairingAgain_KeepsTheLanAddressAndMode_ButIssuesANewLanKey()
    {
        string path = TempRegistryPath();
        try
        {
            var registry = new ProbeDeviceRegistry(path);
            var (_, first) = registry.Pair(registry.StartPairing().Code, "phone-1", "Pixel 9", "192.168.1.40:5317");
            Assert.True(registry.SetMode("phone-1", ProbeLinkMode.Lan));
            Assert.True(registry.SetLanAddress("phone-1", "192.168.1.41:6000"));

            var (_, again) = registry.Pair(registry.StartPairing().Code, "phone-1", "Pixel 9");

            Assert.NotNull(first.LanKey);
            Assert.NotEqual(first.LanKey, again.LanKey);
            var reloaded = new ProbeDeviceRegistry(path).Find("phone-1")!;
            Assert.Equal("192.168.1.41:6000", reloaded.LanAddress);
            Assert.Equal(ProbeLinkMode.Lan, reloaded.Mode);
            Assert.Equal(again.LanKey, reloaded.LanKey);
            Assert.Throws<FormatException>(() => registry.SetLanAddress("phone-1", "not an address"));
            Assert.False(registry.SetMode("phone-2", ProbeLinkMode.Wan));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- The invite (QR code) ------------------------------------------------------------------------------------

    [Fact]
    public void AnInvite_RoundTripsThroughItsUri()
    {
        var invite = new ProbeInvite("https://radio.example.com", "042917", "abc123", "DESKTOP & co");
        Assert.True(ProbeInvite.TryParse(invite.ToUri(), out var read));
        Assert.Equal(invite, read);
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("rsprobe://pair?v=2&a=https%3A%2F%2Fx&c=1&s=2")]
    [InlineData("rsprobe://pair?v=1&c=1&s=2")]
    [InlineData("rsprobe://pair?v=1&a=ftp%3A%2F%2Fx&c=1&s=2")]
    [InlineData("")]
    public void SomethingElse_IsNotAnInvite(string text)
    {
        Assert.False(ProbeInvite.TryParse(text, out _));
    }

    // ---- Over HTTP, end to end -----------------------------------------------------------------------------------

    [Fact]
    public async Task APhone_PairsOverHttp_AndTheWrongCodeSaysSo()
    {
        await using var desktop = await Desktop.StartAsync();
        var code = desktop.Registry.StartPairing();
        string wrong = code.Code == "000000" ? "111111" : "000000";

        var refused = await Assert.ThrowsAsync<ProbePairingException>(() =>
            ProbePairingClient.PairAsync(desktop.Address, wrong, "phone-1", "Pixel 9"));
        Assert.Contains("Wrong pairing code", refused.Message);

        var paired = await ProbePairingClient.PairAsync(desktop.Address, code.Code, "phone-1", "Pixel 9", desktop.Registry.ServerId);
        Assert.Equal(desktop.Registry.ServerId, paired.ServerId);
        Assert.Equal("phone-1", paired.DeviceId);
        Assert.Equal("Pixel 9", desktop.Registry.Authenticate(paired.DeviceToken)?.Name);
    }

    [Fact]
    public async Task AQrCodeFromAnotherDesktop_IsRefused()
    {
        await using var desktop = await Desktop.StartAsync();
        var code = desktop.Registry.StartPairing();

        var refused = await Assert.ThrowsAsync<ProbePairingException>(() =>
            ProbePairingClient.PairAsync(desktop.Address, code.Code, "phone-1", "Pixel 9", expectedServerId: "some-other-desktop"));
        Assert.Contains("different desktop", refused.Message);
    }

    [Fact]
    public async Task WithoutAToken_TheLinkIsRefused_AndThePhoneStopsRedialing()
    {
        await using var desktop = await Desktop.StartAsync();
        using var uplink = new ProbeUplink(new ToneRadio(), desktop.Endpoint, _ => { }) { DeviceToken = "not-a-token" };
        uplink.Start();

        await WaitFor(() => uplink.State == ProbeUplinkState.Unpaired, "the desktop to refuse the token");
        Assert.Contains("Pair it again", uplink.StatusMessage);
        Assert.False(desktop.Pipeline.IsHardwareConnected);
        Assert.Null(desktop.Pipeline.AvailableProbe);
    }

    [Fact]
    public async Task RevokingAConnectedPhone_ClosesItsLink_AndItStaysOut()
    {
        await using var desktop = await Desktop.StartAsync();
        using var uplink = await desktop.StartPairedUplinkAsync(new ToneRadio());
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the probe to connect");

        Assert.True(desktop.Registry.Revoke("phone-1"));

        await WaitFor(() => !desktop.Pipeline.IsHardwareConnected, "the link to close");
        await WaitFor(() => uplink.State == ProbeUplinkState.Unpaired, "the phone to learn it was revoked");
        Assert.False(desktop.Pipeline.IsHardwareConnected);
    }

    [Fact]
    public async Task ForgettingTheDesktop_OnThePhone_UnpairsIt()
    {
        await using var desktop = await Desktop.StartAsync();
        var paired = await desktop.PairAsync();

        Assert.True(await ProbePairingClient.UnpairAsync(paired));

        Assert.Empty(desktop.Registry.Devices);
        Assert.Null(desktop.Registry.Authenticate(paired.DeviceToken));
        // Already gone: still a success from the phone's point of view
        Assert.True(await ProbePairingClient.UnpairAsync(paired));
    }

    [Fact]
    public async Task UnpairingADesktopThatIsGone_ReturnsFalse_WithoutThrowing()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var paired = new PairedDesktop($"http://127.0.0.1:{port}", "id", "name", "phone-1", "token");
        Assert.False(await ProbePairingClient.UnpairAsync(paired));
    }
}
