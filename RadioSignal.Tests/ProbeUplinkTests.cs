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
    private sealed class Desktop : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private Desktop(WebApplication app, RadioPipeline pipeline, Uri endpoint)
        {
            _app = app;
            Pipeline = pipeline;
            Endpoint = endpoint;
        }

        public RadioPipeline Pipeline { get; }

        public Uri Endpoint { get; }

        public static async Task<Desktop> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
            // No local radio: the desktop is in Sim / Replay until a phone dials in
            var pipeline = new RadioPipeline(433.92, () => null) { TxUseHardware = false };
            builder.Services.AddSingleton(pipeline);
            var app = builder.Build();
            app.UseWebSockets();
            app.MapProbeEndpoint();
            await app.StartAsync();
            string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return new Desktop(app, pipeline, ProbeUplink.EndpointFromAddress(address));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            Pipeline.Dispose();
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

    private static void TuneForTheTone(RadioPipeline pipeline, int decimation = 16)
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
    public async Task PhoneDialsTheDesktop_AndBecomesItsRadio_SendingOnlyTheChannel()
    {
        await using var desktop = await Desktop.StartAsync();
        var radio = new ToneRadio { ToneOffsetHz = 150_000 };
        using var uplink = new ProbeUplink(radio, desktop.Endpoint, _ => { });
        uplink.Start();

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
        using var uplink = new ProbeUplink(radio, desktop.Endpoint, _ => { });
        uplink.Start();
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
        using var uplink = new ProbeUplink(radio, desktop.Endpoint, _ => { });
        uplink.Start();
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
        using var uplink = new ProbeUplink(radio, desktop.Endpoint, _ => { });
        uplink.Start();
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
    public async Task APhoneDialingWhileALocalRadioIsInUse_WaitsAsAvailable()
    {
        await using var desktop = await Desktop.StartAsync();
        // A local radio in use (any IRadioDevice that isn't a probe)
        Assert.True(desktop.Pipeline.ConnectRadio(new ToneRadio()));
        var phoneRadio = new ToneRadio();
        using var uplink = new ProbeUplink(phoneRadio, desktop.Endpoint, _ => { });
        uplink.Start();

        await WaitFor(() => desktop.Pipeline.AvailableProbe != null, "the probe to be offered");
        Assert.False(desktop.Pipeline.IsProbeConnected);

        // The phone going away withdraws the offer
        uplink.Dispose();
        await WaitFor(() => desktop.Pipeline.AvailableProbe == null, "the offer to be withdrawn");
        Assert.True(desktop.Pipeline.IsHardwareConnected);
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
