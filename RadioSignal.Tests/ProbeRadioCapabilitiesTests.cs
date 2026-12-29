using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using RadioSignal.Remote;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// A probe says which radio it has in its hello, so the desktop schedules an RTL-SDR probe within an RTL-SDR's limits
/// instead of taking every probe for a HackRF; a probe too old to say is still taken for a HackRF.
/// </summary>
public class ProbeRadioCapabilitiesTests
{
    /// <summary>An RTL-SDR as the probe host opens it: receive only, 24–1766 MHz, up to 3.2 MSPS.</summary>
    private sealed class RtlLikeRadio : IRadioDevice
    {
        public RadioKind Kind => RadioKind.RtlSdr;
        public RadioCapabilities Capabilities => RtlSdrDevice.DefaultCapabilities;
        public string Name => "RTL-SDR";
        public string Description => "RTL-SDR (test)";
        public bool SupportsSweep => false;
        public bool SupportsTransmit => false;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; } = 2.4;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => throw new NotSupportedException();
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    [Fact]
    public void RtlSdrProbe_IsScheduledWithinAnRtlSdrsLimits()
    {
        using var server = new ProbeServer(new RtlLikeRadio(), port: 0, log: _ => { });
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        Assert.Equal(RadioKind.Probe, ((IRadioDevice)remote).Kind);
        Assert.Equal(RadioKind.RtlSdr, remote.RemoteRadioKind);
        var caps = remote.Capabilities;
        Assert.Equal(new FrequencyRange(24, 1766), caps.Receive);
        Assert.Equal(0.25, caps.MinSampleRateMHz);
        Assert.Equal(3.2, caps.MaxSampleRateMHz);
        Assert.Equal(0.85, caps.UsableBandwidthFraction);
        Assert.False(caps.CanTransmit);
        Assert.False(caps.CanSweep);
        // What the link adds stays: the probe channelizes and packs whatever radio it has
        Assert.True(caps.IsChannelizing);
        Assert.True(caps.CanPackBand);

        using var registry = new RadioRegistry();
        var host = registry.Add(remote);
        Assert.Equal(RadioKind.Probe, host.Kind);
        Assert.Equal(RadioKind.RtlSdr, host.HardwareKind);
        Assert.Equal(3.2, host.Capabilities.MaxSampleRateMHz);
    }

    [Fact]
    public void HackRfProbe_KeepsTheHackRfsRangeAndTransmit()
    {
        var radio = new RemoteProbeTests.ToneRadio();
        using var server = new ProbeServer(radio, port: 0, log: _ => { });
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        var caps = remote.Capabilities;
        Assert.Equal(RadioCapabilities.HackRf.Receive, caps.Receive);
        Assert.Equal(20, caps.MaxSampleRateMHz);
        Assert.True(caps.CanTransmit);
        Assert.True(caps.IsChannelizing);
    }

    [Fact]
    public void ProbeWithTwoRadios_IsTwoRadiosOnTheDesktop()
    {
        // A board with a HackRF and an RTL-SDR: a listener (and an uplink) per radio, each saying which it is
        using var first = new ProbeServer(new RemoteProbeTests.ToneRadio(), port: 0, log: _ => { }) { RadioIndex = 0, RadioCount = 2 };
        using var second = new ProbeServer(new RtlLikeRadio(), port: 0, log: _ => { }) { RadioIndex = 1, RadioCount = 2 };
        first.Start();
        second.Start();
        using var hackrf = RemoteProbeRadio.Connect("127.0.0.1", first.Port);
        using var rtl = RemoteProbeRadio.Connect("127.0.0.1", second.Port);
        hackrf.DeviceId = "board";
        rtl.DeviceId = "board";

        Assert.Equal((0, 2), (hackrf.RadioIndex, hackrf.RadioCount));
        Assert.Equal((1, 2), (rtl.RadioIndex, rtl.RadioCount));
        Assert.Equal(RadioKind.RtlSdr, rtl.RemoteRadioKind);

        // The first keeps the id a one-radio probe had; the second is a radio of its own beside it, not a redial
        using var registry = new RadioRegistry();
        var hackrfHost = registry.Add(hackrf, out var none);
        var rtlHost = registry.Add(rtl, out var displaced);
        Assert.Null(none);
        Assert.Null(displaced);
        Assert.Equal(RadioRegistry.IdFor(RadioKind.Probe, "board"), hackrfHost.Id);
        Assert.Equal(RadioRegistry.IdFor(RadioKind.Probe, "board#2"), rtlHost.Id);
        Assert.Equal(2, registry.Hosts.Count);
    }

    [Fact]
    public void OneRadioProbe_SaysItIsTheOnlyOne()
    {
        using var server = new ProbeServer(new RtlLikeRadio(), port: 0, log: _ => { });
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        Assert.Equal((0, 1), (remote.RadioIndex, remote.RadioCount));
    }

    [Fact]
    public async Task ProbeWithNoRadio_ConnectsButIsNoRadioOnTheDesktop()
    {
        using var server = new ProbeServer(new ProbeNoRadio(), port: 0, log: _ => { });
        server.Start();
        var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        remote.DeviceId = "empty-board";
        Assert.False(remote.HasRadio);
        Assert.Equal(1, remote.RadioCount);

        // Tuning is harmless; a stream fails with why
        remote.CarrierFrequencyMHz = 433.92;
        Assert.ThrowsAny<Exception>(() => remote.StartRx(false));

        // The desktop holds the link (the probe shows online) but never takes it as a radio
        var pipeline = new RadioPipeline(433.92, () => null);
        using var cts = new CancellationTokenSource();
        var serving = pipeline.ServeProbeAsync(remote, cts.Token);
        Assert.Same(remote, pipeline.ProbeWithoutRadio("empty-board"));
        Assert.Empty(pipeline.AvailableProbes);
        Assert.False(pipeline.IsProbeConnected);

        cts.Cancel();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(pipeline.ProbeWithoutRadio("empty-board"));
    }

    [Fact]
    public async Task RadioUnpluggedAndPluggedBackIn_LinkStaysUp()
    {
        var slot = new ProbeRadioSlot(new RemoteProbeTests.ToneRadio());
        using var server = new ProbeServer(slot, port: 0, log: _ => { });
        server.Start();
        var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        remote.DeviceId = "board";
        Assert.True(remote.HasRadio);

        var pipeline = new RadioPipeline(433.92, () => null) { AutoUseProbe = false };
        using var cts = new CancellationTokenSource();
        var serving = pipeline.ServeProbeAsync(remote, cts.Token);
        await WaitUntil(() => pipeline.AvailableProbes.Contains(remote));

        // Unplugged in the middle of a stream: the stream ends, the link stays, but it's no radio any more
        var rx = remote.StartRx(false);
        var buffer = new byte[4096];
        rx.Read(buffer);
        slot.Swap(new ProbeNoRadio()).Dispose();
        await Assert.ThrowsAnyAsync<IOException>(() => Task.Run(() =>
        {
            while (true)
                rx.Read(buffer);
        }).WaitAsync(TimeSpan.FromSeconds(5)));
        rx.Dispose();
        await WaitUntil(() => pipeline.ProbeWithoutRadio("board") == remote);
        Assert.False(remote.HasRadio);
        Assert.DoesNotContain(remote, pipeline.AvailableProbes);
        Assert.False(remote.Closed.IsCompleted);
        Assert.ThrowsAny<Exception>(() => remote.StartRx(false));

        // Plugged back in: the same link is a radio again
        slot.Swap(new RemoteProbeTests.ToneRadio()).Dispose();
        await WaitUntil(() => pipeline.AvailableProbes.Contains(remote));
        Assert.True(remote.HasRadio);
        Assert.Null(pipeline.ProbeWithoutRadio("board"));
        Assert.False(remote.Closed.IsCompleted);

        cts.Cancel();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task MainRadioUnplugged_OnlyItsLinkChanges_AndTheOtherRadioStays()
    {
        // A board with two radios: a link each
        var slotA = new ProbeRadioSlot(new RemoteProbeTests.ToneRadio());
        var slotB = new ProbeRadioSlot(new RemoteProbeTests.ToneRadio());
        using var serverA = new ProbeServer(slotA, port: 0, log: _ => { }) { RadioIndex = 0, RadioCount = 2 };
        using var serverB = new ProbeServer(slotB, port: 0, log: _ => { }) { RadioIndex = 1, RadioCount = 2 };
        serverA.Start();
        serverB.Start();
        var a = RemoteProbeRadio.Connect("127.0.0.1", serverA.Port);
        var b = RemoteProbeRadio.Connect("127.0.0.1", serverB.Port);
        a.DeviceId = b.DeviceId = "board";

        var pipeline = new RadioPipeline(433.92, () => null) { AutoUseProbe = true };
        using var cts = new CancellationTokenSource();
        var servingA = pipeline.ServeProbeAsync(a, cts.Token);
        await WaitUntil(() => pipeline.CurrentDevice == a);
        var servingB = pipeline.ServeProbeAsync(b, cts.Token);
        await WaitUntil(() => pipeline.AvailableProbes.Contains(b));

        // The main radio is unplugged mid-stream; the stream's reader lets the radio go, as a tool's does
        var rx = a.StartRx(false);
        var buffer = new byte[4096];
        rx.Read(buffer);
        slotA.Swap(new ProbeNoRadio()).Dispose();
        var error = await Assert.ThrowsAnyAsync<IOException>(() => Task.Run(() =>
        {
            while (true)
                rx.Read(buffer);
        }).WaitAsync(TimeSpan.FromSeconds(5)));
        rx.Dispose();
        pipeline.DisconnectHardware(error.Message);

        // Its link stays up as a probe with no radio; the other radio's link isn't touched
        await WaitUntil(() => pipeline.ProbeWithoutRadio("board") == a);
        Assert.False(a.Closed.IsCompleted);
        Assert.False(b.Closed.IsCompleted);
        Assert.Contains(b, pipeline.AvailableProbes);

        // Plugged back in: the same link is the main radio again
        slotA.Swap(new RemoteProbeTests.ToneRadio()).Dispose();
        await WaitUntil(() => pipeline.CurrentDevice == a);
        Assert.False(a.Closed.IsCompleted);
        Assert.False(b.Closed.IsCompleted);

        // A stream the probe ends itself (its radio stopped) lets the radio go, but keeps the link, and the radio comes back
        var rx2 = a.StartRx(false);
        rx2.Read(buffer);
        slotA.Swap(new RemoteProbeTests.ToneRadio()).Dispose(); // another radio in its place: the stream ends
        await Assert.ThrowsAnyAsync<IOException>(() => Task.Run(() =>
        {
            while (true)
                rx2.Read(buffer);
        }).WaitAsync(TimeSpan.FromSeconds(5)));
        rx2.Dispose();
        pipeline.DisconnectHardware("The probe's radio stopped");
        Assert.False(a.Closed.IsCompleted);
        await WaitUntil(() => pipeline.CurrentDevice == a);

        cts.Cancel();
        await Task.WhenAll(servingA, servingB).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task UsingAnotherProbe_KeepsTheFirstConnected_AndARadioForOtherTools()
    {
        using var serverA = new ProbeServer(new RemoteProbeTests.ToneRadio(), port: 0, log: _ => { });
        using var serverB = new ProbeServer(new RemoteProbeTests.ToneRadio(), port: 0, log: _ => { });
        serverA.Start();
        serverB.Start();
        var a = RemoteProbeRadio.Connect("127.0.0.1", serverA.Port);
        var b = RemoteProbeRadio.Connect("127.0.0.1", serverB.Port);
        a.DeviceId = "phone";
        b.DeviceId = "pi";

        var pipeline = new RadioPipeline(433.92, () => null) { AutoUseProbe = true };
        using var cts = new CancellationTokenSource();
        var servingA = pipeline.ServeProbeAsync(a, cts.Token);
        await WaitUntil(() => pipeline.CurrentDevice == a);
        var servingB = pipeline.ServeProbeAsync(b, cts.Token);
        await WaitUntil(() => pipeline.AvailableProbes.Contains(b));

        // A streams while the user picks B: A's stream ends, its link doesn't
        var rx = a.StartRx(false);
        var buffer = new byte[4096];
        rx.Read(buffer);
        Assert.True(pipeline.UseProbe("pi"));
        Assert.Same(b, pipeline.CurrentDevice);
        var error = await Assert.ThrowsAnyAsync<IOException>(() => Task.Run(() =>
        {
            while (true)
                rx.Read(buffer);
        }).WaitAsync(TimeSpan.FromSeconds(5)));
        rx.Dispose();
        Assert.False(a.Closed.IsCompleted);
        Assert.Contains(a, pipeline.AvailableProbes);
        Assert.NotNull(pipeline.Registry.FindByDevice(a));

        // That stream's error, reported late, doesn't take the new main radio down
        typeof(RadioPipeline).GetMethod("DisconnectHardware", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            [typeof(string), typeof(RadioSignal.Hardware.IRadioDevice)])!.Invoke(pipeline, [error.Message, a]);
        Assert.Same(b, pipeline.CurrentDevice);

        // And back: B stays connected too
        Assert.True(pipeline.UseProbe("phone"));
        Assert.Same(a, pipeline.CurrentDevice);
        Assert.False(b.Closed.IsCompleted);
        Assert.Contains(b, pipeline.AvailableProbes);

        cts.Cancel();
        await Task.WhenAll(servingA, servingB).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DesktopSetsAutoPowerDownOnTheProbesRtlSdr_AndHearsItIsPoweredDown()
    {
        var rtl = RtlSdrDevice.CreateDetachedForTests("LP-1"); // no native device: reads as powered down
        var slot = new ProbeRadioSlot(rtl);
        using var server = new ProbeServer(slot, port: 0, log: _ => { }) { DeviceStatus = () => new ProbeDeviceStatus(-1, false) };
        server.Start();
        var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        try
        {
            Assert.Equal(RadioKind.RtlSdr, remote.RemoteRadioKind);
            Assert.True(remote.TellPowerDownWhenIdle(true));
            Assert.True(rtl.PowerDownWhenIdle);
            Assert.True(remote.TellPowerDownWhenIdle(false));
            Assert.False(rtl.PowerDownWhenIdle);
            Assert.False(slot.PowerDownWhenIdle);

            // The setting outlives the dongle: one plugged in later takes it on
            var replacement = RtlSdrDevice.CreateDetachedForTests("LP-2");
            replacement.PowerDownWhenIdle = true; // the probe's default
            slot.Swap(replacement);
            Assert.False(replacement.PowerDownWhenIdle);

            await WaitUntil(() => remote.IsRadioPoweredDown);
        }
        finally
        {
            remote.Dispose();
            slot.Current.Dispose();
            rtl.Dispose();
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("The condition never came true.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task OlderProbe_WithoutARadioDescription_IsTakenForAHackRf()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(() =>
        {
            using var socket = listener.AcceptSocket();
            var hello = new byte[5 + 6];
            int got = 0;
            while (got < hello.Length)
                got += socket.Receive(hello, got, hello.Length - got, SocketFlags.None);

            // The hello an older probe sends: magic, version, name, description and its eight flags, nothing after
            using var body = new MemoryStream();
            using (var w = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(ProbeProtocol.Magic);
                w.Write(ProbeProtocol.Version);
                WriteString(w, "HackRF One");
                WriteString(w, "old probe");
                w.Write(new byte[] { 0, 0, 1, 1, 1, 1, 1, 1 });
            }
            var frame = new byte[5 + body.Length];
            BitConverter.TryWriteBytes(frame.AsSpan(0, 4), (uint)body.Length);
            frame[4] = 2; // ServerHello
            body.ToArray().CopyTo(frame, 5);
            socket.Send(frame);
            System.Threading.Thread.Sleep(500);
        });

        using (var remote = RemoteProbeRadio.Connect("127.0.0.1", port, TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(RadioKind.HackRf, remote.RemoteRadioKind);
            Assert.Equal(RadioCapabilities.HackRf.Receive, remote.Capabilities.Receive);
            Assert.Equal(20, remote.Capabilities.MaxSampleRateMHz);
            Assert.True(remote.Capabilities.CanTransmit);
        }
        await serve;
        listener.Stop();
    }

    [Fact]
    public void RadioDescription_RoundTrips_AndNonsenseIsIgnored()
    {
        using var body = new MemoryStream();
        using (var w = new BinaryWriter(body))
            ProbeProtocol.WriteRadioCapabilities(w, new RtlLikeRadio());
        byte[] bytes = body.ToArray();
        Assert.Equal(ProbeProtocol.RadioCapabilitiesBytes, bytes.Length);

        var read = ProbeProtocol.ReadRadioCapabilities(bytes);
        Assert.NotNull(read);
        Assert.Equal(RadioKind.RtlSdr, read.Value.Kind);
        Assert.Equal(RtlSdrDevice.DefaultCapabilities.Receive, read.Value.Capabilities.Receive);
        Assert.Null(read.Value.Capabilities.Transmit);

        Assert.Null(ProbeProtocol.ReadRadioCapabilities(bytes.AsSpan(0, bytes.Length - 1)));
        var badKind = (byte[])bytes.Clone();
        badKind[0] = 200;
        Assert.Null(ProbeProtocol.ReadRadioCapabilities(badKind));
        var badRate = (byte[])bytes.Clone();
        BitConverter.TryWriteBytes(badRate.AsSpan(1 + 8 * 5), double.NaN); // max sample rate
        Assert.Null(ProbeProtocol.ReadRadioCapabilities(badRate));
    }

    private static void WriteString(BinaryWriter w, string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }
}
