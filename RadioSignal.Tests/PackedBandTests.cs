using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using RadioSignal.Dsp;
using RadioSignal.Hardware;
using RadioSignal.ListeningPost;
using RadioSignal.Remote;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// The packed band: a probe splits the whole band with a <see cref="BandPacker"/> and sends only the channels the
/// desktop's Listening Post asks for (the stations it found) plus the band's power spectrum. The desktop must hear
/// exactly what it would have heard splitting the band itself, for a fraction of the band's bytes.
/// </summary>
public class PackedBandTests
{
    private readonly ITestOutputHelper _log;

    public PackedBandTests(ITestOutputHelper log) => _log = log;

    private static double ToneAmplitude(IReadOnlyList<float> samples, double toneHz, double sampleRateHz = 48_000)
    {
        double re = 0, im = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * toneHz * i / sampleRateHz);
            re += samples[i] * cos;
            im += samples[i] * sin;
        }
        return 2 * Math.Sqrt(re * re + im * im) / samples.Count;
    }

    private static ComplexF[] Convert(byte[] iq)
    {
        var samples = new ComplexF[iq.Length / 2];
        ComplexF.ConvertFromHackRfBytes(iq, samples, removeDc: true);
        return samples;
    }

    [Fact]
    public void Packer_GivesTheLocalBanksSamples_AndTheWireKeepsThem()
    {
        const double rate = 8e6;
        var air = new FmBandSynthesizer(rate, new[]
        {
            new FmBandSynthesizer.Station(-1.2e6, 40, 1_000),
            new FmBandSynthesizer.Station(2.0e6, 2, 700), // weak: its noise floor must survive the trip
        });
        var local = new FftChannelBank(rate, 4096);
        var a = local.AddChannel(-1.2e6, 200e3);
        var b = local.AddChannel(2.0e6, 200e3);
        var packer = new BandPacker(rate, 4096);
        int bins = FftChannelBank.DefaultBins(rate, 4096, 2, 200e3);
        Assert.Equal(a.Bins, bins);
        Assert.Equal(0, packer.SetChannels(new[]
        {
            new PackedChannelRequest(7, -1.2e6, 200e3, bins),
            new PackedChannelRequest(3, 2.0e6, 200e3, bins),
            new PackedChannelRequest(9, 5.0e6, 200e3, bins), // past the band's edge: left out, the rest still packed
        }) - 1);

        var iq = new byte[400_000];
        byte[] body = Array.Empty<byte>();
        double worst = 0;
        for (int block = 0; block < 4; block++)
        {
            air.Fill(iq);
            var samples = Convert(iq);
            local.Process(samples);
            packer.Process(samples);
            Assert.Equal(2, packer.ChannelCount);

            int length = PackedBlockCodec.Encode(packer, withPower: block == 3, dropped: 5, ringFill: 0.25f, centreMHz: 98.0,
                inputSamples: samples.Length, ref body);
            var decoded = PackedBlockCodec.Decode(body.AsSpan(0, length), out long dropped, out float fill)!;
            Assert.Equal(5, dropped);
            Assert.Equal(0.25f, fill);
            Assert.Equal(samples.Length, decoded.InputSamples);
            Assert.Equal(8.0, decoded.SampleRateMHz);
            Assert.Equal(block == 3, decoded.PowerDb != null);

            foreach (var (id, expected) in new[] { (7, a), (3, b) })
            {
                var got = decoded.Channels.Single(c => c.Id == id).Samples;
                var want = expected.Output;
                Assert.Equal(want.Length, got.Length);
                double peak = 0, error = 0;
                for (int i = 0; i < got.Length; i++)
                {
                    peak = Math.Max(peak, Math.Max(Math.Abs(want[i].Real), Math.Abs(want[i].Imag)));
                    error = Math.Max(error, Math.Max(Math.Abs(want[i].Real - got[i].Real), Math.Abs(want[i].Imag - got[i].Imag)));
                }
                // Each channel is scaled to its own peak: rounding is half a step of 1/32767 of it, weak or strong
                Assert.True(error <= peak / 32767 * 0.51, $"channel {id}: error {error} for a peak of {peak}");
                worst = Math.Max(worst, error / peak);
            }
        }
        _log.WriteLine($"Worst rounding error: {worst:E2} of the channel's peak");
    }

    [Fact]
    public void ChannelList_SurvivesTheWire()
    {
        var list = new[] { new PackedChannelRequest(0, -9.9e6, 200e3, 64), new PackedChannelRequest(65535, 1234.5678, 12.5e3, 16) };
        Assert.Equal(list, PackedBlockCodec.ParseChannels(PackedBlockCodec.FormatChannels(list)));
        Assert.Empty(PackedBlockCodec.ParseChannels("junk;1:2;70000:0:1:16;1:NaN:1:16"));
    }

    /// <summary>The probe's side in process: what <see cref="ProbeSession"/> does with each block, without the network.</summary>
    private static PackedBlock PackOnProbe(BandPacker packer, ListeningPostEngine engine, byte[] iq, ref byte[] body, out int length)
    {
        packer.SetChannels(engine.PackedChannels);
        var samples = Convert(iq);
        packer.Process(samples);
        length = PackedBlockCodec.Encode(packer, withPower: true, 0, 0, 98.0, samples.Length, ref body);
        packer.Power.Clear();
        return PackedBlockCodec.Decode(body.AsSpan(0, length), out _, out _)!;
    }

    [Fact]
    public void PackedEngine_FindsAndHearsWhatTheLocalEngineDoes()
    {
        const double rate = 20e6;
        FmBandSynthesizer.Station[] stations =
        {
            new(-9.9e6, 25, 400),
            new(-0.1e6, 40, 1_000),
            new(3.1e6, 12, 3_000),
        };
        var options = new ListeningPostOptions { DetectIntervalSeconds = 0.05 };
        var local = new ListeningPostEngine(options);
        var packed = new ListeningPostEngine(options) { PackedInput = true };
        var localAudio = new Dictionary<double, List<float>>();
        var packedAudio = new Dictionary<double, List<float>>();
        const int blocks = 8, keep = 3;
        int block = 0;
        void Collect(Dictionary<double, List<float>> into, ListeningPostEngine.Station s, ReadOnlySpan<float> left)
        {
            if (block < blocks - keep)
                return;
            if (!into.TryGetValue(s.FrequencyMHz, out var list))
                into[s.FrequencyMHz] = list = new List<float>();
            list.AddRange(left.ToArray());
        }
        local.AudioReady += (s, left, _) => Collect(localAudio, s, left);
        packed.AudioReady += (s, left, _) => Collect(packedAudio, s, left);

        var air = new FmBandSynthesizer(rate, stations);
        var packer = new BandPacker(rate, options.FftSize);
        var iq = new byte[2_000_000];
        byte[] body = Array.Empty<byte>();
        long packedBytes = 0;
        for (; block < blocks; block++)
        {
            air.Fill(iq);
            local.ProcessBlock(iq);
            var packedBlock = PackOnProbe(packer, packed, iq, ref body, out int length);
            packedBytes += length;
            packed.ProcessPacked(packedBlock);
        }

        Assert.Equal(new[] { 88.1, 97.9, 101.1 }, local.Stations.Select(s => s.FrequencyMHz));
        Assert.Equal(local.Stations.Select(s => s.FrequencyMHz), packed.Stations.Select(s => s.FrequencyMHz));
        Assert.Equal(3, packed.PackedChannels.Count);
        foreach (var (mhz, toneHz) in new[] { (88.1, 400.0), (97.9, 1_000.0), (101.1, 3_000.0) })
        {
            double want = ToneAmplitude(localAudio[mhz], toneHz);
            double got = ToneAmplitude(packedAudio[mhz], toneHz);
            _log.WriteLine($"{mhz} MHz: {toneHz} Hz at {got:F4} packed, {want:F4} local");
            Assert.Equal(localAudio[mhz].Count, packedAudio[mhz].Count);
            Assert.InRange(got, want * 0.99, want * 1.01);
            var station = packed.Stations.Single(s => s.FrequencyMHz == mhz);
            Assert.True(station.Active);
            Assert.InRange(station.CarrierOffsetHz, -500, 500);
        }
        // The spectrum is the band's, as the local engine sees it (to the wire's 0.01 dB)
        Assert.Equal(local.SpectrumDb.Length, packed.SpectrumDb.Length);
        double spectrumError = local.SpectrumDb.Zip(packed.SpectrumDb, (x, y) => Math.Abs(x - y)).Max();
        Assert.True(spectrumError < 0.05, $"spectra differ by up to {spectrumError:F3} dB");
        _log.WriteLine($"Packed blocks: {packedBytes / blocks / 1024} KB each, against {iq.Length / 1024} KB of raw band");
    }

    /// <summary>A radio on synthetic FM air, paced in real time.</summary>
    private sealed class AirRadio : IRadioDevice
    {
        private readonly FmBandSynthesizer.Station[] _stations;
        public AirRadio(FmBandSynthesizer.Station[] stations) => _stations = stations;
        public string Name => "Air HackRF";
        public string Description => "Air HackRF (test)";
        public bool SupportsSweep => false;
        public bool SupportsTransmit => false;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; } = 8.0;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => new AirStream(new FmBandSynthesizer(SampleFrequencyMHz * 1e6, _stations));
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }

        private sealed class AirStream : IRadioRxStream
        {
            private readonly FmBandSynthesizer _air;
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
            private readonly double _rateHz;
            private long _samples;
            private bool _disposed;
            public AirStream(FmBandSynthesizer air) { _air = air; _rateHz = 8e6; }
            public void Read(byte[] buffer)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _air.Fill(buffer);
                _samples += buffer.Length / 2;
                double ahead = _samples / _rateHz - _clock.Elapsed.TotalSeconds;
                if (ahead > 0)
                    Thread.Sleep(TimeSpan.FromSeconds(ahead));
            }
            public long DroppedTransfers => 0;
            public double RingFill => 0;
            public RxTransferLog? TransferLog => null;
            public void Dispose() => _disposed = true;
        }
    }

    [Fact]
    public void OverTheProbeLink_OnlyTheStationsFoundCrossTheNetwork()
    {
        // An 8 MHz slice of FM broadcast around 98.0 MHz with two stations
        var options = new ListeningPostOptions
        {
            SampleRateMHz = 8.0,
            FirstChannelMHz = 94.1,
            LastChannelMHz = 101.9,
            FilterBandwidthMHz = 8.0,
            DetectIntervalSeconds = 0.1,
        };
        var radio = new AirRadio(new FmBandSynthesizer.Station[] { new(-1.1e6, 30, 1_000), new(2.3e6, 20, 2_000) });
        using var server = new ProbeServer(radio, port: 0, log: _ => { });
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        Assert.True(remote.SupportsPacking);

        remote.SampleFrequencyMHz = 8.0;
        remote.CarrierFrequencyMHz = 98.0;
        var engine = new ListeningPostEngine(options) { PackedInput = true };
        var heard = new Dictionary<double, List<float>>();
        engine.AudioReady += (s, left, _) =>
        {
            if (!heard.TryGetValue(s.FrequencyMHz, out var list))
                heard[s.FrequencyMHz] = list = new List<float>();
            list.AddRange(left.ToArray());
        };

        using var stream = remote.StartPackedRx(options.FftSize, enableAmp: false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            engine.RunPacked(stream, stop.Token);
        }
        catch (IOException) when (stop.IsCancellationRequested)
        {
        }

        Assert.Equal(new[] { 96.9, 100.3 }, engine.Stations.Select(s => s.FrequencyMHz));
        foreach (var (mhz, toneHz) in new[] { (96.9, 1_000.0), (100.3, 2_000.0) })
        {
            var audio = heard[mhz];
            var last = audio.Skip(Math.Max(0, audio.Count - 24_000)).ToList(); // the last half second
            double level = ToneAmplitude(last, toneHz);
            _log.WriteLine($"{mhz} MHz: {toneHz} Hz tone at {level:F3}");
            Assert.True(level > 0.4, $"{mhz} MHz: tone at only {level:F3}");
        }

        double rawBytes = 3.0 * 8e6 * 2;
        double share = stream.BytesReceived / rawBytes;
        _log.WriteLine($"Link carried {stream.BytesReceived / 1e6:F1} MB, {share:P1} of the raw band's {rawBytes / 1e6:F0} MB");
        Assert.InRange(share, 0.01, 0.35);
        Assert.Equal(0, stream.DroppedTransfers);
    }
}
