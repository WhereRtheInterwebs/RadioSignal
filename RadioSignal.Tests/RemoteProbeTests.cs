using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Dsp;
using RadioSignal.Hardware;
using RadioSignal.Remote;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The remote probe end to end over loopback TCP: a <see cref="ProbeServer"/> serves a fake radio that radiates a
/// known tone, a <see cref="RemoteProbeRadio"/> connects to it, and a <see cref="RadioPipeline"/> streams from it.
/// The key property: only the filtered channel (plus a small spectrum) crosses the network.
/// </summary>
public class RemoteProbeTests
{
    /// <summary>A radio whose RX stream is a tone at <see cref="ToneOffsetHz"/> from the carrier, paced in real time.</summary>
    internal sealed class ToneRadio : IRadioDevice
    {
        public double ToneOffsetHz { get; init; } = 150_000;
        public double ToneAmplitude { get; init; } = 60;
        /// <summary>Gaussian noise per I and Q, in 8-bit steps (a HackRF idles around 3-5).</summary>
        public double NoiseSigma { get; init; } = 0;
        /// <summary>The RX stream fails after this many reads (-1: never).</summary>
        public int FailAfterReads { get; init; } = -1;
        public double CarrierMHz { get; private set; }
        public double LnaDb { get; private set; }
        public bool? LastAmp { get; private set; }
        public ToneStream? Rx { get; private set; }

        public string Name => "Tone HackRF";
        public string Description => "Tone HackRF (test)";
        public bool SupportsSweep => true;
        public bool SupportsTransmit => true;

        public double CarrierFrequencyMHz
        {
            set
            {
                if (value > 7250)
                    throw new ArgumentOutOfRangeException(nameof(value), "Carrier frequency must be between 0 and 7250 MHz.");
                if (double.IsNegative(value))
                    throw new IOException("radio fell over");
                CarrierMHz = value;
            }
        }

        public double SampleFrequencyMHz { get; set; } = 8.0;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set => LnaDb = value; }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set => LastAmp = value; }
        public bool IsStreaming => Rx is { Disposed: false };

        public IRadioRxStream StartRx(bool enableAmp)
        {
            LastAmp = enableAmp;
            return Rx = new ToneStream(this);
        }

        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    internal sealed class ToneStream : IRadioRxStream
    {
        private readonly ToneRadio _radio;
        private long _sample;
        private int _reads;

        public ToneStream(ToneRadio radio) => _radio = radio;
        public bool Disposed { get; private set; }

        public void Read(byte[] buffer)
        {
            if (Disposed)
                throw new ObjectDisposedException(nameof(ToneStream));
            if (_radio.FailAfterReads >= 0 && _reads >= _radio.FailAfterReads)
                throw new IOException("HackRF stopped streaming");
            _reads++;
            double fs = _radio.SampleFrequencyMHz * 1e6;
            // Real-time pacing keeps the probe's queues as they would be with a radio
            Thread.Sleep(TimeSpan.FromSeconds(buffer.Length / 2 / fs));
            double w = 2 * Math.PI * _radio.ToneOffsetHz / fs;
            for (int i = 0; i < buffer.Length / 2; i++, _sample++)
            {
                double ph = w * _sample;
                buffer[2 * i] = Sample(_radio.ToneAmplitude * Math.Cos(ph));
                buffer[2 * i + 1] = Sample(_radio.ToneAmplitude * Math.Sin(ph));
            }
        }

        private readonly Random _rng = new(7);

        /// <summary>One 8-bit sample: <paramref name="value"/> plus Gaussian noise, rounded and clipped as an ADC would.</summary>
        private byte Sample(double value)
        {
            if (_radio.NoiseSigma > 0)
            {
                double u1 = 1.0 - _rng.NextDouble(), u2 = _rng.NextDouble();
                value += _radio.NoiseSigma * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            }
            return unchecked((byte)(sbyte)Math.Clamp(Math.Round(value), -128, 127));
        }

        /// <summary>The same signal as a standalone buffer, for processing locally (no probe) as a reference.</summary>
        public static byte[] Reference(ToneRadio radio, int samples)
        {
            var stream = new ToneStream(new ToneRadio
            {
                ToneOffsetHz = radio.ToneOffsetHz,
                ToneAmplitude = radio.ToneAmplitude,
                NoiseSigma = radio.NoiseSigma,
                SampleFrequencyMHz = 1e6, // no pacing for the reference
            });
            var buffer = new byte[samples * 2];
            double fs = radio.SampleFrequencyMHz * 1e6;
            double w = 2 * Math.PI * radio.ToneOffsetHz / fs;
            for (int i = 0; i < samples; i++)
            {
                buffer[2 * i] = stream.Sample(radio.ToneAmplitude * Math.Cos(w * i));
                buffer[2 * i + 1] = stream.Sample(radio.ToneAmplitude * Math.Sin(w * i));
            }
            return buffer;
        }

        public long DroppedTransfers => 0;
        public double RingFill => 0.1;
        public RxTransferLog? TransferLog => null;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task PhoneBatteryReachesTheDesktop()
    {
        using var server = new ProbeServer(new ToneRadio(), port: 0, log: _ => { })
        {
            DeviceStatus = () => new ProbeDeviceStatus(42, Charging: true),
        };
        server.Start();
        using var probe = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        var reported = new TaskCompletionSource();
        probe.DeviceStatusChanged += () => reported.TrySetResult();
        if (probe.DeviceStatus == null)
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new ProbeDeviceStatus(42, true), probe.DeviceStatus);
        Assert.True(probe.BytesReceived > 0);
    }

    private static ProbeServer StartServer(ToneRadio radio)
    {
        var server = new ProbeServer(radio, port: 0, log: _ => { });
        server.Start();
        return server;
    }

    private static RadioPipeline CreatePipeline(ProbeServer server)
    {
        var pipeline = new RadioPipeline(433.92, () => RemoteProbeRadio.Connect("127.0.0.1", server.Port)) { TxUseHardware = false };
        Assert.True(pipeline.IsHardwareConnected, pipeline.HardwareStatusMessage);
        pipeline.SampleRateMHz = 8.0;
        pipeline.DsoSettings.AutoDecimation = false;
        pipeline.DsoSettings.DecimationFactor = 16;
        pipeline.DsoSettings.FrequencyOffsetKHz = 150;
        pipeline.DsoSettings.ChannelBandwidthKHz = 200;
        return pipeline;
    }

    internal static async Task<List<DsoFrameResult>> TakeFrames(RadioPipeline pipeline, int count)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var frames = new List<DsoFrameResult>();
        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: 500_000))
        {
            frames.Add(frame);
            if (frames.Count == count) break;
        }
        return frames;
    }

    [Fact]
    public void Handshake_DescribesTheRemoteRadioAndItsLimits()
    {
        var radio = new ToneRadio();
        using var server = StartServer(radio);
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        Assert.Equal("Tone HackRF (probe)", remote.Name);
        Assert.Contains("Tone HackRF (test)", remote.Description);
        Assert.Contains("127.0.0.1", remote.Description);
        // The raw firmware sweep can't cross the link; the probe sweeps and assembles on the phone instead.
        // Transmit is offered over the link (ProbeTransmitTests)
        Assert.False(remote.SupportsSweep);
        Assert.True(remote.SupportsProbeSweep);
        Assert.True(remote.SupportsTransmit);
    }

    [Fact]
    public void Settings_ReachTheRemoteRadio_AndErrorsKeepTheirMeaning()
    {
        var radio = new ToneRadio();
        using var server = StartServer(radio);
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

        remote.CarrierFrequencyMHz = 915.0;
        remote.LNAGainDb = 24;
        remote.SampleFrequencyMHz = 2.0;
        Assert.Equal(915.0, radio.CarrierMHz);
        Assert.Equal(24, radio.LnaDb);
        Assert.Equal(2.0, radio.SampleFrequencyMHz);
        Assert.Equal(2.0, remote.SampleFrequencyMHz);

        Assert.Throws<ArgumentOutOfRangeException>(() => remote.CarrierFrequencyMHz = 9000);
        Assert.Throws<IOException>(() => remote.CarrierFrequencyMHz = -1);
        Assert.Throws<NotSupportedException>(() => remote.StartSweepRx(null!, false));
    }

    [Fact]
    public void Connect_ToSomethingThatIsNotAProbe_FailsCleanly()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var accept = Task.Run(() =>
        {
            using var s = listener.AcceptSocket();
            s.Send(new byte[] { 5, 0, 0, 0, 2, 1, 2, 3, 4, 5 }); // a frame, but not a probe hello
            Thread.Sleep(200);
        });
        Assert.ThrowsAny<IOException>(() => RemoteProbeRadio.Connect("127.0.0.1", port, TimeSpan.FromSeconds(3)));
        accept.Wait();
        listener.Stop();
    }

    [Fact]
    public async Task Pipeline_ReceivesOnlyTheFilteredChannel_AndTheProbesSpectrum()
    {
        var radio = new ToneRadio { ToneOffsetHz = 150_000 };
        using var server = StartServer(radio);
        var pipeline = CreatePipeline(server);

        var frames = await TakeFrames(pipeline, 8);

        Assert.Equal(8, frames.Count);
        var last = frames[^1];
        // The channel the probe sent: 8 MSPS / 16 = 500 kSPS, centred on carrier + offset, already filtered
        Assert.Equal(0.5, last.Settings!.SampleRateMHz, 6);
        Assert.Equal(433.92 + 0.150, last.Settings.CenterFrequencyMHz, 6);
        Assert.True(last.Settings.ChannelAlreadyFiltered);
        // A frame covers the same air time as a raw frame would (500 000 samples at 8 MSPS = 62.5 ms)
        Assert.Equal(500_000 / 16 * 2, last.RawIqBytes.Length);

        // The wideband spectrum is the probe's, over its full 8 MHz, with the tone 150 kHz above the carrier
        Assert.Equal(512, last.WidebandSpectrum.Length);
        Assert.Equal(433.92 - 4.0, last.WidebandSpectrum[0].x, 3);
        var peak = last.WidebandSpectrum.MaxBy(p => p.y);
        Assert.InRange(peak.x, 433.92 + 0.150 - 0.03, 433.92 + 0.150 + 0.03);

        // The tone sits at the offset, so in the channel it is at DC: the channel spectrum peaks at its centre
        var channelPeak = last.FilteredSpectrum.MaxBy(p => p.y);
        Assert.InRange(channelPeak.x, 434.07 - 0.01, 434.07 + 0.01);

        // What crossed the network: the channel at 1/16 of the rate in 16-bit samples (1/8 of the raw bytes), plus
        // the small spectra
        double ratio = (double)server.BytesSent / server.RadioBytesRead;
        Assert.InRange(ratio, 1.0 / 8 * 0.95, 1.0 / 8 * 1.1);
    }

    [Fact]
    public async Task ChannelKeepsItsNoiseFloor_SameAsProcessingTheRawBandLocally()
    {
        // Noise only, at a typical HackRF level. Filtering 200 kHz out of 8 MHz drops it ~16 dB below one 8-bit step,
        // so an 8-bit channel would round it to nothing (that is what the first version of the probe did): the floor
        // the desktop sees through the probe must match processing the same raw band locally.
        var radio = new ToneRadio { ToneAmplitude = 0, NoiseSigma = 4 };
        using var server = StartServer(radio);
        var pipeline = CreatePipeline(server);

        var frames = await TakeFrames(pipeline, 6);
        double remoteFloor = frames.Skip(2).Average(f => f.Slicer.NoiseFloorDb);

        var local = new DsoSettings
        {
            CenterFrequencyMHz = 433.92,
            SampleRateMHz = 8.0,
            AutoDecimation = false,
            DecimationFactor = 16,
            FrequencyOffsetKHz = 150,
            ChannelBandwidthKHz = 200,
            EnableNarrowbandFirFilter = true,
            RemoveDcOffset = true,
        };
        var localFrame = new DsoFrameProcessor().ProcessFrame(ToneStream.Reference(radio, 500_000), local, "local reference");

        Assert.InRange(remoteFloor, localFrame.Slicer.NoiseFloorDb - 1.5, localFrame.Slicer.NoiseFloorDb + 1.5);
    }

    [Fact]
    public async Task Retuning_TheChannel_MovesWhatTheProbeSends()
    {
        var radio = new ToneRadio { ToneOffsetHz = -300_000 };
        using var server = StartServer(radio);
        var pipeline = CreatePipeline(server);
        pipeline.DsoSettings.FrequencyOffsetKHz = -300;

        var frames = await TakeFrames(pipeline, 6);

        Assert.Equal(433.92 - 0.300, frames[^1].Settings!.CenterFrequencyMHz, 6);
        var channelPeak = frames[^1].FilteredSpectrum.MaxBy(p => p.y);
        Assert.InRange(channelPeak.x, 433.62 - 0.01, 433.62 + 0.01);
    }

    [Fact]
    public async Task ProbeRadioFailure_EndsTheStream_AndDisconnects()
    {
        var radio = new ToneRadio { FailAfterReads = 3 };
        using var server = StartServer(radio);
        var pipeline = CreatePipeline(server);
        string? reason = null;
        pipeline.HardwareDisconnected += m => reason = m;

        var frames = await TakeFrames(pipeline, 50);

        Assert.True(frames.Count < 50);
        Assert.False(pipeline.IsHardwareConnected);
        Assert.Contains("probe's radio stopped", reason);
    }

    [Fact]
    public async Task LosingTheLink_EndsTheStream_AndDisconnects()
    {
        var radio = new ToneRadio();
        var server = StartServer(radio);
        var pipeline = CreatePipeline(server);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int count = 0;
        await foreach (var frame in pipeline.StreamDsoFramesAsync(cts.Token, samplesPerFrame: 500_000))
        {
            if (++count == 2)
                server.Dispose(); // the phone goes away mid-stream
            if (count > 200) break;
        }

        Assert.True(count < 200);
        Assert.False(pipeline.IsHardwareConnected);
        Assert.False(radio.IsStreaming); // the probe stopped the radio when the session closed
        Assert.False(radio.LastAmp);
    }

    [Fact]
    public void ASecondDesktop_TakesOverTheProbe()
    {
        var radio = new ToneRadio();
        using var server = StartServer(radio);
        using var first = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        first.CarrierFrequencyMHz = 300;

        using var second = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        second.CarrierFrequencyMHz = 315;
        Assert.Equal(315, radio.CarrierMHz);

        // The first desktop's link was closed by the probe
        Assert.Throws<IOException>(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                first.CarrierFrequencyMHz = 300;
                Thread.Sleep(20);
            }
        });
    }
}
