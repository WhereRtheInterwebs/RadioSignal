using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using RadioSignal.Remote;
using RadioSignalUI.Services;
using Xunit;
using Desktop = RadioSignal.Tests.ProbeUplinkTests.Desktop;
using ToneRadio = RadioSignal.Tests.RemoteProbeTests.ToneRadio;

namespace RadioSignal.Tests;

/// <summary>
/// HTTPS straight to the desktop (the LAN path): its own self-signed certificate, which the phone accepts only by
/// the key pin from pairing, or when the user chose to ignore trust.
/// </summary>
public class ProbeTrustTests : IDisposable
{
    private readonly string _certPath = Path.Combine(Path.GetTempPath(), $"probe-tls-{Guid.NewGuid():N}.pfx");
    private readonly X509Certificate2 _certificate;

    public ProbeTrustTests()
    {
        _certificate = ProbeTlsCertificate.LoadOrCreate(_certPath);
    }

    public void Dispose()
    {
        _certificate.Dispose();
        try { File.Delete(_certPath); } catch { }
    }

    private string Pin => ProbeTrust.KeyPin(_certificate);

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
    public void TheCertificate_IsMadeOnce_AndKeepsItsKey()
    {
        Assert.True(_certificate.HasPrivateKey);
        using var again = ProbeTlsCertificate.LoadOrCreate(_certPath);
        Assert.Equal(Pin, ProbeTrust.KeyPin(again));
        Assert.Matches("^[A-Za-z0-9_-]{43}$", Pin); // base64url SHA-256

        string otherPath = Path.Combine(Path.GetTempPath(), $"probe-tls-{Guid.NewGuid():N}.pfx");
        try
        {
            using var other = ProbeTlsCertificate.LoadOrCreate(otherPath);
            Assert.NotEqual(Pin, ProbeTrust.KeyPin(other));
        }
        finally
        {
            File.Delete(otherPath);
        }
    }

    [Fact]
    public async Task WithTheQrCodesPin_ThePhonePairs_AndKeepsThePin()
    {
        await using var desktop = await Desktop.StartAsync(_certificate);
        Assert.StartsWith("https://", desktop.Address);
        var code = desktop.Registry.StartPairing();

        var paired = await ProbePairingClient.PairAsync(desktop.Address, code.Code, "phone-1", "Pixel 9", desktop.Registry.ServerId, keyPin: Pin);

        Assert.Equal(Pin, paired.KeyPin);
        Assert.False(paired.IgnoreTrust);
    }

    [Fact]
    public async Task WithoutAPin_ASelfSignedDesktopIsRefused_AndTheMessageSaysWhatToDo()
    {
        await using var desktop = await Desktop.StartAsync(_certificate);
        var code = desktop.Registry.StartPairing();

        var refused = await Assert.ThrowsAsync<ProbePairingException>(() =>
            ProbePairingClient.PairAsync(desktop.Address, code.Code, "phone-1", "Pixel 9"));

        Assert.Equal(ProbeTrust.CertificateFailureHelp, refused.Message);
        Assert.NotNull(desktop.Registry.ActiveCode); // the code wasn't used: nothing reached the desktop
    }

    [Fact]
    public async Task AnotherKeyThanThePinned_IsRefused()
    {
        await using var desktop = await Desktop.StartAsync(_certificate);
        var code = desktop.Registry.StartPairing();
        string wrongPin = new string('A', 43);

        var refused = await Assert.ThrowsAsync<ProbePairingException>(() =>
            ProbePairingClient.PairAsync(desktop.Address, code.Code, "phone-1", "Pixel 9", keyPin: wrongPin));
        Assert.Equal(ProbeTrust.CertificateFailureHelp, refused.Message);
    }

    [Fact]
    public async Task IgnoringTrust_Pairs_AndLearnsTheKeyFromTheAnswer()
    {
        await using var desktop = await Desktop.StartAsync(_certificate);
        var code = desktop.Registry.StartPairing();

        var paired = await ProbePairingClient.PairAsync(desktop.Address, code.Code, "phone-1", "Pixel 9", ignoreTrust: true);

        Assert.True(paired.IgnoreTrust);
        Assert.Equal(Pin, paired.KeyPin); // from the pairing answer
        // Unpairing goes through the same check
        Assert.True(await ProbePairingClient.UnpairAsync(paired));
        Assert.Empty(desktop.Registry.Devices);
    }

    [Fact]
    public async Task TheProbeLink_OverHttps_PassesWithThePin_AndNotWithout()
    {
        await using var desktop = await Desktop.StartAsync(_certificate);
        var code = desktop.Registry.StartPairing();
        var paired = await ProbePairingClient.PairAsync(desktop.Address, code.Code, "phone-1", "Pixel 9", keyPin: Pin);
        Assert.Equal("wss", desktop.Endpoint.Scheme);

        // Without the pin: public trust only, which a self-signed desktop can't pass
        using (var unpinned = new ProbeUplink(new ToneRadio(), desktop.Endpoint, _ => { }) { DeviceToken = paired.DeviceToken })
        {
            unpinned.Start();
            await WaitFor(() => unpinned.State == ProbeUplinkState.Retrying, "the unpinned attempt to fail");
            Assert.Contains("certificate", unpinned.StatusMessage);
            Assert.False(desktop.Pipeline.IsHardwareConnected);
        }

        using var pinned = new ProbeUplink(new ToneRadio(), desktop.Endpoint, _ => { })
        {
            DeviceToken = paired.DeviceToken,
            CertificateValidation = paired.CertificateValidator,
        };
        pinned.Start();
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the pinned link");
    }

    [Fact]
    public void APairedDesktop_SurvivesTheJsonThePhoneStoresItAs()
    {
        // The phone saves its pairing as JSON (DesktopPairingStore); the certificate check is derived, not stored
        var paired = new PairedDesktop("https://192.168.1.20:7443", "id", "SEVEN", "phone-1", "token", Pin, IgnoreTrust: true);

        string json = System.Text.Json.JsonSerializer.Serialize(paired, ProbeJsonContext.Default.PairedDesktop);
        var read = System.Text.Json.JsonSerializer.Deserialize(json, ProbeJsonContext.Default.PairedDesktop);

        Assert.Equal(paired, read);
        Assert.DoesNotContain("certificateValidator", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnInvite_CarriesThePin()
    {
        var invite = new ProbeInvite("https://192.168.1.20:7443", "042917", "abc", "SEVEN", Pin);
        Assert.Contains("&k=", invite.ToUri());
        Assert.True(ProbeInvite.TryParse(invite.ToUri(), out var read));
        Assert.Equal(Pin, read.KeyPin);

        Assert.True(ProbeInvite.TryParse(new ProbeInvite("https://x", "1", "s", "n").ToUri(), out var unpinned));
        Assert.Null(unpinned.KeyPin);
    }

    // ---- The desktop's endpoint list -----------------------------------------------------------------------------

    [Theory]
    [InlineData("https://*:7443", "https", "*", 7443)]
    [InlineData("http://localhost:5306", "http", "localhost", 5306)]
    [InlineData("https://[::]:7443/", "https", "[::]", 7443)]
    [InlineData("http://192.168.1.20", "http", "192.168.1.20", 80)]
    [InlineData("HTTPS://+:8443", "https", "+", 8443)]
    public void ListenUrls_AreReadAsKestrelTakesThem(string url, string scheme, string host, int port)
    {
        Assert.Equal(new ProbeLanHttps.ListenUrl(scheme, host, port), ProbeLanHttps.ParseUrl(url));
    }

    [Fact]
    public void TheProfilesUrls_AreKept_WhenTheLanEndpointIsAdded()
    {
        var fromProfile = new ConfigurationBuilder()
            .AddInMemoryCollection(new[] { new System.Collections.Generic.KeyValuePair<string, string?>("urls", "https://localhost:7028;http://localhost:5206") })
            .Build();
        Assert.Equal(new[]
        {
            new ProbeLanHttps.ListenUrl("https", "localhost", 7028),
            new ProbeLanHttps.ListenUrl("http", "localhost", 5206),
        }, ProbeLanHttps.ConfiguredUrls(fromProfile).ToArray());

        var ports = new ConfigurationBuilder()
            .AddInMemoryCollection(new[] { new System.Collections.Generic.KeyValuePair<string, string?>("http_ports", "8080") })
            .Build();
        Assert.Equal(new[] { new ProbeLanHttps.ListenUrl("http", "*", 8080) }, ProbeLanHttps.ConfiguredUrls(ports).ToArray());

        var nothing = new ConfigurationBuilder().Build();
        Assert.Equal(new[] { new ProbeLanHttps.ListenUrl("http", "localhost", 5000) }, ProbeLanHttps.ConfiguredUrls(nothing).ToArray());
    }
}
