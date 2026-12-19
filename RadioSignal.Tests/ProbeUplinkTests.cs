using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RadioSignal;
using RadioSignal.Remote;
using RadioSignalUI.Services;
using Xunit;
using ToneRadio = RadioSignal.Tests.RemoteProbeTests.ToneRadio;

namespace RadioSignal.Tests;

/// <summary>
/// The usual probe link: the phone (<see cref="ProbeUplink"/>) dials the desktop's WebSocket endpoint
/// (<see cref="ProbeEndpoint"/>, hosted here on loopback Kestrel exactly as RadioSignalUI maps it) and the desktop's
/// pipeline takes it as its radio.
/// </summary>
public class ProbeUplinkTests
{
    internal sealed class Desktop : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _registryPath;

        private Desktop(WebApplication app, RadioPipeline pipeline, ProbeDeviceRegistry registry, string address, string registryPath, string capturesDirectory)
        {
            _app = app;
            Pipeline = pipeline;
            Registry = registry;
            Address = address;
            Endpoint = ProbeUplink.EndpointFromAddress(address);
            _registryPath = registryPath;
            CapturesDirectory = capturesDirectory;
        }

        public RadioPipeline Pipeline { get; }

        /// <summary>Where uploads from phones' outboxes land (a temp folder standing in for Captures).</summary>
        public string CapturesDirectory { get; }

        public ProbeDeviceRegistry Registry { get; }

        /// <summary>The desktop's address as a user would type it (http://127.0.0.1:port).</summary>
        public string Address { get; }

        public Uri Endpoint { get; }

        /// <param name="certificate">Serve HTTPS with this (the desktop's own LAN certificate), instead of plain HTTP.</param>
        public static async Task<Desktop> StartAsync(System.Security.Cryptography.X509Certificates.X509Certificate2? certificate = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            if (certificate == null)
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0");
            }
            else
            {
                builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0, o => o.UseHttps(certificate)));
                builder.Services.AddSingleton(ProbeLanHttps.FromCertificate(certificate, "127.0.0.1", 0));
            }
            builder.Logging.ClearProviders();
            builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
            // No local radio: the desktop is in Sim / Replay until a phone dials in
            var pipeline = new RadioPipeline(433.92, () => null) { TxUseHardware = false };
            builder.Services.AddSingleton(pipeline);
            string registryPath = Path.Combine(Path.GetTempPath(), $"probe-devices-{Guid.NewGuid():N}.json");
            var registry = new ProbeDeviceRegistry(registryPath);
            builder.Services.AddSingleton(registry);
            builder.Services.AddSingleton<ProbeLinks>();
            // This desktop's update key, handed to probes as they pair: a throwaway one beside the registry
            builder.Configuration["Probe:UpdateKeyFile"] = registryPath + ".update-key.pem";
            builder.Services.AddSingleton<ProbeUpdateKey>();
            string captures = Path.Combine(Path.GetTempPath(), $"probe-captures-{Guid.NewGuid():N}");
            builder.Services.AddSingleton(new ProbeOutboxReceiver(captures));
            var app = builder.Build();
            app.UseWebSockets();
            app.MapProbeEndpoint();
            await app.StartAsync();
            string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return new Desktop(app, pipeline, registry, address, registryPath, captures);
        }

        /// <summary>Pairs a phone the way the app does: the desktop shows a code, the phone posts it.</summary>
        public Task<PairedDesktop> PairAsync(string deviceId = "phone-1", string name = "Test phone")
        {
            var code = Registry.StartPairing();
            return ProbePairingClient.PairAsync(Address, code.Code, deviceId, name, Registry.ServerId);
        }

        /// <summary>A paired phone's uplink to this desktop.</summary>
        public async Task<ProbeUplink> StartPairedUplinkAsync(ToneRadio radio, string deviceId = "phone-1", ProbeOutbox? outbox = null)
        {
            var paired = await PairAsync(deviceId);
            LastPairing = paired;
            var uplink = new ProbeUplink(radio, Endpoint, _ => { }) { DeviceToken = paired.DeviceToken, Outbox = outbox };
            uplink.Start();
            return uplink;
        }

        /// <summary>The probe links open now (what the Probes page's Disconnect closes).</summary>
        public ProbeLinks Links => _app.Services.GetRequiredService<ProbeLinks>();

        /// <summary>This desktop's probe update key.</summary>
        public ProbeUpdateKey UpdateKey => _app.Services.GetRequiredService<ProbeUpdateKey>();

        /// <summary>What the phone stored from the last <see cref="StartPairedUplinkAsync"/>.</summary>
        public PairedDesktop? LastPairing { get; private set; }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            Pipeline.Dispose();
            try { File.Delete(_registryPath); } catch { }
            try { File.Delete(_registryPath + ".update-key.pem"); File.Delete(ProbeUpdateSigner.PublicPathFor(_registryPath + ".update-key.pem")); } catch { }
            try { Directory.Delete(CapturesDirectory, recursive: true); } catch { }
        }
    }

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

    internal static void TuneForTheTone(RadioPipeline pipeline, int decimation = 16)
    {
        pipeline.SampleRateMHz = 8.0;
        pipeline.DsoSettings.AutoDecimation = false;
        pipeline.DsoSettings.DecimationFactor = decimation;
        pipeline.DsoSettings.FrequencyOffsetKHz = 150;
        pipeline.DsoSettings.ChannelBandwidthKHz = 200;
    }

    [Theory]
    [InlineData("radio.example.com", "wss://radio.example.com/probe/stream")]
    [InlineData("radio.example.com:8443", "wss://radio.example.com:8443/probe/stream")]
    [InlineData("https://radio.example.com/", "wss://radio.example.com/probe/stream")]
    [InlineData("http://192.168.1.20:5206", "ws://192.168.1.20:5206/probe/stream")]
    [InlineData("  https://example.com/radio/probe/stream  ", "wss://example.com/radio/probe/stream")]
    [InlineData("wss://radio.example.com/probe/stream", "wss://radio.example.com/probe/stream")]
    public void EndpointFromAddress_TakesTheAddressAsUsedInTheBrowser(string typed, string expected)
    {
        Assert.Equal(new Uri(expected), ProbeUplink.EndpointFromAddress(typed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://radio.example.com")]
    public void EndpointFromAddress_RejectsWhatIsNotAnAddress(string typed)
    {
        Assert.Throws<FormatException>(() => ProbeUplink.EndpointFromAddress(typed));
    }

    [Fact]
    public async Task Pairing_HandsTheProbeTheDesktopsUpdateKey()
    {
        await using var desktop = await Desktop.StartAsync();

        var paired = await desktop.PairAsync();

        Assert.NotNull(paired.UpdateSigner);
        Assert.True(ProbeUpdateSigner.SameKey(desktop.UpdateKey.Signer.PublicKey, paired.UpdateSigner));
        // An update this desktop signs checks out against what the probe kept
        var offer = desktop.UpdateKey.Signer.Sign("2026.1214.1530", "linux-arm64", 1234, new string('a', 64));
        Assert.Null(ProbeUpdateSigner.Verify(offer, paired.UpdateSigner!));
    }

    [Fact]
    public async Task PhoneDialsTheDesktop_AndBecomesItsRadio_SendingOnlyTheChannel()
    {
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio { ToneOffsetHz = 150_000 };
        using var uplink = await desktop.StartPairedUplinkAsync(radio);

        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the probe to become the desktop's radio");
        Assert.Equal(ProbeUplinkState.Connected, uplink.State);
        Assert.Equal("Tone HackRF (probe)", desktop.Pipeline.RadioName);
        TuneForTheTone(desktop.Pipeline);

        var frames = await RemoteProbeTests.TakeFrames(desktop.Pipeline, 6);

        Assert.Equal(6, frames.Count);
        var last = frames[^1];
        Assert.Equal(0.5, last.Settings!.SampleRateMHz, 6);
        Assert.Equal(433.92 + 0.150, last.Settings.CenterFrequencyMHz, 6);
        Assert.True(last.Settings.ChannelAlreadyFiltered);
        var channelPeak = last.FilteredSpectrum.MaxBy(p => p.y);
        Assert.InRange(channelPeak.x, 434.07 - 0.01, 434.07 + 0.01);
        // Over the WebSocket too, only the 16-bit channel (1/8 of the raw bytes at M = 16) and the spectra cross
        double ratio = (double)uplink.BytesSent / uplink.RadioBytesRead;
        Assert.InRange(ratio, 1.0 / 8 * 0.95, 1.0 / 8 * 1.1);
    }

    [Fact]
    public async Task LargeChannelBlocks_ArriveWhole()
    {
        // M = 2 at 8 MSPS: each ~50 ms block is ~800 KB, sent in 64 KB WebSocket fragments
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio { ToneOffsetHz = 150_000 };
        using var uplink = await desktop.StartPairedUplinkAsync(radio);
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the probe to connect");
        TuneForTheTone(desktop.Pipeline, decimation: 2);

        var frames = await RemoteProbeTests.TakeFrames(desktop.Pipeline, 4);

        Assert.Equal(4, frames.Count);
        Assert.Equal(4.0, frames[^1].Settings!.SampleRateMHz, 6);
        Assert.True(desktop.Pipeline.IsProbeConnected);
    }

    [Fact]
    public async Task AfterTheLinkDrops_ThePhoneRedials_AndIsTheRadioAgain()
    {
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio();
        using var uplink = await desktop.StartPairedUplinkAsync(radio);
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the first link");

        // The desktop loses the link (here: it closes it, as a dropped connection would)
        desktop.Pipeline.DisconnectHardware("test: link lost");
        Assert.False(desktop.Pipeline.IsHardwareConnected);

        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the phone to redial");
        desktop.Pipeline.CenterFrequencyMHz = 315.0;
        await WaitFor(() => radio.CarrierMHz == 315.0, "tuning over the new link");
    }

    [Fact]
    public async Task WhenTheUserDisconnectsTheProbe_ARedialWaitsUntilTheyUseItAgain()
    {
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio();
        using var uplink = await desktop.StartPairedUplinkAsync(radio);
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the first link");

        // What Home's ✕ does for a probe
        desktop.Pipeline.AutoUseProbe = false;
        desktop.Pipeline.DisconnectHardware("disconnected by the user");

        await WaitFor(() => desktop.Pipeline.AvailableProbe != null, "the phone to redial");
        Assert.False(desktop.Pipeline.IsHardwareConnected);

        Assert.True(desktop.Pipeline.UseAvailableProbe());
        Assert.True(desktop.Pipeline.IsProbeConnected);
        Assert.Null(desktop.Pipeline.AvailableProbe);
        Assert.True(desktop.Pipeline.AutoUseProbe);
    }

    [Fact]
    public async Task ASecondPhone_DoesNotTakeTheRadioFromTheFirst_AndCanBeUsedOnAPipelineOfItsOwn()
    {
        await using var desktop = await Desktop.StartAsync();
        var first = new ToneRadio();
        using var firstUplink = await desktop.StartPairedUplinkAsync(first, "phone-1");
        await WaitFor(() => desktop.Pipeline.ProbeDeviceInUse == "phone-1", "the first phone to be the radio");

        var second = new ToneRadio();
        using var secondUplink = await desktop.StartPairedUplinkAsync(second, "phone-2");
        await WaitFor(() => desktop.Pipeline.AvailableProbes.Any(p => p.DeviceId == "phone-2"), "the second phone to connect");
        Assert.Equal("phone-1", desktop.Pipeline.ProbeDeviceInUse);

        // Both are radios of the registry; a tool can take the second on a pipeline of its own
        using var pipelines = new RadioSignal.Radios.RadioPipelines(desktop.Pipeline);
        var host = desktop.Pipeline.Registry.Find("probe:phone-2")!;
        var own = pipelines.For(host);
        Assert.NotNull(own);
        Assert.Equal("phone-2", own!.ProbeDeviceInUse);
        Assert.Equal("phone-1", desktop.Pipeline.ProbeDeviceInUse);
        Assert.Empty(desktop.Pipeline.AvailableProbes);

        own.CenterFrequencyMHz = 315.0;
        await WaitFor(() => second.CarrierMHz == 315.0, "tuning the second phone over its own pipeline");
        Assert.NotEqual(315.0, first.CarrierMHz);
    }

    [Fact]
    public async Task ADisconnectedPhone_IsRefused_UntilTheUserConnectsIt()
    {
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio();
        using var uplink = await desktop.StartPairedUplinkAsync(radio, "phone-1");
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the first link");

        // What the Probes page's Disconnect does: hold it, close its links
        desktop.Registry.SetHeld("phone-1", true);
        desktop.Links.Close("phone-1");
        await WaitFor(() => !desktop.Pipeline.IsProbeConnected && desktop.Pipeline.AvailableProbe == null, "the link to close");

        // The phone redials and is refused, saying why; its radio isn't on the desktop for any tool
        await WaitFor(() => uplink.StatusMessage.Contains("disconnected this probe"), "the phone to be refused");
        Assert.DoesNotContain(desktop.Pipeline.Registry.Hosts, h => h.IsRemote);
        Assert.False(desktop.Links.IsConnected("phone-1"));

        // Connect: its next try gets in
        desktop.Registry.SetHeld("phone-1", false);
        await WaitFor(() => desktop.Pipeline.IsProbeConnected, "the phone to connect again", timeoutMs: 40_000);
    }

    [Fact]
    public async Task AProbeThatDialsIn_IsUpdatedOverItsOwnLink()
    {
        // Behind NAT: the desktop can't dial it, so the update rides the link the probe opened
        await using var desktop = await Desktop.StartAsync();
        desktop.Pipeline.AutoUseProbe = false;
        var paired = await desktop.PairAsync("pi-1");
        var target = new ProbeUpdateTests.MemoryTarget();
        var about = new ProbeAbout(ProbeAbout.Linux, "1.0.0", "linux-arm64", CanUpdate: true);
        using var uplink = new ProbeUplink(new ToneRadio(), desktop.Endpoint, _ => { })
        {
            DeviceToken = paired.DeviceToken,
            About = () => about,
            UpdateTarget = target,
        };
        uplink.Start();
        await WaitFor(() => desktop.Pipeline.UpdateLinkOf("pi-1") != null, "the probe to dial in");

        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = ProbeUpdateTests.SignedBundle(signer);
        string staged = await Task.Run(() => ProbeUpdateClient.Push(desktop.Pipeline.UpdateLinkOf("pi-1")!, offer, new MemoryStream(bundle)));
        Assert.Equal("staged", staged);
        Assert.Equal(bundle, target.Staged);
    }

    [Fact]
    public async Task AProbeThatDialsIn_HasItsWiFiChangedOverItsOwnLink()
    {
        await using var desktop = await Desktop.StartAsync();
        desktop.Pipeline.AutoUseProbe = false;
        var paired = await desktop.PairAsync("pi-1");
        var probe = new ProbeSetupTests.FakeProbe { Paired = true };
        var setup = new ProbeSetupServer(probe);
        using var uplink = new ProbeUplink(new ToneRadio(), desktop.Endpoint, _ => { })
        {
            DeviceToken = paired.DeviceToken,
            About = () => new ProbeAbout(ProbeAbout.Linux, "1.0.0", "linux-arm64", CanConfigureWifi: true),
            Setup = setup.HandleAsync,
        };
        uplink.Start();
        await WaitFor(() => desktop.Pipeline.SetupLinkOf("pi-1") != null, "the probe to dial in");

        using var client = new ProbeSetupClient(desktop.Pipeline.SetupLinkOf("pi-1")!.SetupExchangeAsync);
        await client.AuthenticateAsync("probe-1", ProbeSetupTests.LanKey, ProbeSetupTests.ServerId);
        Assert.True((await client.CallAsync(new ProbeSetupRequest("wifi-add", Ssid: "Barn", Password: "pass-word-1"))).Ok);
        Assert.Equal("Barn", probe.Requests.Single(r => r.Op == "wifi-add").Ssid);
    }

    [Fact]
    public async Task ADisabledProbeRadio_StaysConnected_ButNoToolIsGivenIt()
    {
        await using var desktop = await Desktop.StartAsync();
        desktop.Pipeline.AutoUseProbe = false;
        using var uplink = await desktop.StartPairedUplinkAsync(new ToneRadio(), "phone-1");
        await WaitFor(() => desktop.Pipeline.AvailableProbe != null, "the link");

        var host = desktop.Pipeline.Registry.Hosts.Single(h => h.IsRemote);
        desktop.Pipeline.Registry.UpdateProfile(host.Profile with { Enabled = false });
        var request = new RadioSignal.Radios.RadioRequest { Priority = RadioSignal.Radios.RadioPriority.Background };
        Assert.Null(desktop.Pipeline.Scheduler.Place(request));

        desktop.Pipeline.Registry.UpdateProfile(host.Profile with { Enabled = true });
        Assert.NotNull(desktop.Pipeline.Scheduler.Place(request));
    }

    [Fact]
    public async Task APhoneDialingWhileALocalRadioIsInUse_WaitsAsAvailable()
    {
        await using var desktop = await Desktop.StartAsync();
        // A local radio in use (any IRadioDevice that isn't a probe)
        Assert.True(desktop.Pipeline.ConnectRadio(new ToneRadio()));
        var phoneRadio = new ToneRadio();
        using var uplink = await desktop.StartPairedUplinkAsync(phoneRadio);

        await WaitFor(() => desktop.Pipeline.AvailableProbe != null, "the probe to be offered");
        Assert.False(desktop.Pipeline.IsProbeConnected);

        // The phone going away withdraws the offer
        uplink.Dispose();
        await WaitFor(() => desktop.Pipeline.AvailableProbe == null, "the offer to be withdrawn");
        Assert.True(desktop.Pipeline.IsHardwareConnected);
    }

    [Fact]
    public async Task AProxyWhoseDesktopIsDown_IsReportedInWords()
    {
        // What Cloudflare answers when the tunnel's desktop isn't running
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var proxy = builder.Build();
        proxy.Map(ProbeProtocol.StreamPath, (Microsoft.AspNetCore.Http.HttpContext c) => { c.Response.StatusCode = 502; return Task.CompletedTask; });
        await proxy.StartAsync();
        string address = proxy.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        using var uplink = new ProbeUplink(new ToneRadio(), ProbeUplink.EndpointFromAddress(address), _ => { }) { DeviceToken = "t" };
        uplink.Start();

        await WaitFor(() => uplink.State == ProbeUplinkState.Retrying, "the attempt to fail");
        Assert.Contains("HTTP 502", uplink.StatusMessage);
        Assert.Contains("is the desktop running?", uplink.StatusMessage);
        uplink.Dispose();
        await proxy.StopAsync();
    }

    [Fact]
    public async Task WithNoDesktopThere_ThePhoneKeepsRetrying_AndSaysWhy()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // nothing listens on this port now

        using var uplink = new ProbeUplink(new ToneRadio(), new Uri($"ws://127.0.0.1:{port}/probe/stream"), _ => { });
        uplink.Start();

        await WaitFor(() => uplink.State == ProbeUplinkState.Retrying, "a failed attempt");
        Assert.Contains("Can't reach", uplink.StatusMessage);
        uplink.Dispose();
        Assert.Equal(ProbeUplinkState.Stopped, uplink.State);
    }
}
