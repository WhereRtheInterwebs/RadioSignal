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
