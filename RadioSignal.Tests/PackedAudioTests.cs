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
/// The packed band with the stations demodulated on the probe: the phone runs each station's demodulator and sends its
/// audio as Opus, with what the demodulator measured and the RDS groups it received. The desktop must hear and show what
/// it would have demodulating the channel itself, for a small fraction of the channel's bytes.
/// </summary>
public class PackedAudioTests
{
    private readonly ITestOutputHelper _log;

    public PackedAudioTests(ITestOutputHelper log) => _log = log;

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

    [Fact]
    public void ChannelListsAndControls_SurviveTheWire()
    {
        var options = new ListeningPostOptions();
        var list = new[]
        {
            new PackedChannelRequest(4, -1.2e6, 200e3, 64, PackedAudio.For(options, ListeningPostModulation.WidebandFm)),
            new PackedChannelRequest(5, 0.3e6, 200e3, 64), // still I/Q
            new PackedChannelRequest(6, 2.0e6, 12.5e3, 16, PackedAudio.For(options, ListeningPostModulation.Lsb)),
        };
        Assert.Equal(list, PackedBlockCodec.ParseChannels(PackedBlockCodec.FormatChannels(list)));
        // An audio spec that doesn't parse, or names a rate Opus can't code, drops its entry rather than sending I/Q
        Assert.Empty(PackedBlockCodec.ParseChannels("1:0:200000:64:W/44100/75000/3000/7.5E-05/128000;2:0:200000:64:X"));

        var controls = new[]
        {
            new PackedAudioControl(4, new StationControl(true, true, true, 0.42, true)),
            new PackedAudioControl(6, new StationControl(false, false, false, 0, false)),
            new PackedAudioControl(7, new StationControl(true, true, false, 0, true, WantAudio: false, Peaks: true)),
            new PackedAudioControl(8, new StationControl(true, true, false, 0, true, WantAudio: true, Peaks: true)),
        };
        var parsed = PackedAudioControl.Parse(PackedAudioControl.Format(controls));
        Assert.Equal(controls.Select(c => (c.Id, c.Control)), parsed.Select(p => (p.Key, p.Value)).OrderBy(p => p.Key));

        // A desktop from before peaks sends neither flag: every station still gets its audio
        var old = PackedAudioControl.Parse("3:15:0.5")[3];
        Assert.True(old.WantAudio);
        Assert.False(old.Peaks);
    }

    [Fact]
    public void ProbeDemodulated_MutedStationsSendTheirWaveformButNoAudio()
    {
        const double rate = 8e6;
        FmBandSynthesizer.Station[] stations = { new(-1.1e6, 40, 1_000, RightToneHz: 2_500), new(0.7e6, 30, 700) };
        var options = new ListeningPostOptions
        {
            SampleRateMHz = 8.0,
            FirstChannelMHz = 94.1,
            LastChannelMHz = 101.9,
            FilterBandwidthMHz = 8.0,
            DetectIntervalSeconds = 0.05,
        };
        var local = new ListeningPostEngine(options);
        var remote = new ListeningPostEngine(options) { PackedInput = true, PackedAudio = true };
        const double mutedMHz = 98.7;
        var localPeaks = new Dictionary<double, List<byte[]>>();
        var remotePeaks = new Dictionary<double, List<byte[]>>();
        var mutedAudio = new List<float>();
        int block = 0, mutedPackets = 0, mutedReports = 0;
        var firstBlocks = new HashSet<double>();
        local.AudioReady += (s, l, r) =>
        {
            var peaks = new byte[WaveformPeaks.Bytes];
            WaveformPeaks.Compute(l, r, peaks);
            (localPeaks.TryGetValue(s.FrequencyMHz, out var list) ? list : localPeaks[s.FrequencyMHz] = new()).Add(peaks);
        };
        remote.AudioReady += (s, l, _) =>
        {
            // The station's first block comes before the probe has its channel: no peaks yet
            if (s.ProbePeaks is { } peaks)
                (remotePeaks.TryGetValue(s.FrequencyMHz, out var list) ? list : remotePeaks[s.FrequencyMHz] = new()).Add(peaks);
            else
                Assert.True(firstBlocks.Add(s.FrequencyMHz), $"no peaks for {s.FrequencyMHz} MHz in block {block}");
            // The desktop says which it is listening to, as the service does from its pages
            s.AudioWanted = s.FrequencyMHz != mutedMHz || block >= 30;
            if (s.FrequencyMHz == mutedMHz && block >= 30)
                mutedAudio.AddRange(l.ToArray());
            if (s.FrequencyMHz == mutedMHz && block is >= 10 and < 30)
                Assert.True(l.ToArray().All(x => x == 0f), "a muted station's audio should be silence here");
        };

        var air = new FmBandSynthesizer(rate, stations);
        var probe = new ProbeInProcess(rate, options.FftSize);
        var iq = new byte[800_000];
        int mutedId = -1;
        for (; block < 40; block++)
        {
            air.Fill(iq);
            local.ProcessBlock(iq);
            var packed = probe.Next(remote, iq);
            if (mutedId < 0 && remote.PackedChannels.FirstOrDefault(c => Math.Abs(c.OffsetHz - 0.7e6) < 1) is { } muted)
                mutedId = muted.Id;
            foreach (var report in packed.Audio.Where(a => a.Id == mutedId && block is >= 10 and < 30))
            {
                mutedReports++;
                mutedPackets += report.Packets.Count;
                Assert.NotNull(report.Peaks);
            }
            remote.ProcessPacked(packed);
        }

        // While muted: measurements and waveform, no Opus at all
        Assert.True(mutedReports >= 19, $"only {mutedReports} reports for the muted station");
        Assert.Equal(0, mutedPackets);
        // The probe's waveform is the local engine's, block for block (the probe starts a block later, so compare the tails)
        foreach (double mhz in new[] { 96.9, mutedMHz })
        {
            var want = localPeaks[mhz].TakeLast(20).ToList();
            var got = remotePeaks[mhz].TakeLast(20).ToList();
            int worst = want.Zip(got, (a, b) => a.Zip(b, (x, y) => Math.Abs((sbyte)x - (sbyte)y)).Max()).Max();
            _log.WriteLine($"{mhz} MHz: waveform within {worst} steps of 127 of the local engine's");
            Assert.True(worst <= 3, $"{mhz} MHz: waveform off by {worst} steps");
        }
        // Unmuted again: the audio comes back after a packet's buffering
        double level = ToneAmplitude(mutedAudio.Skip(mutedAudio.Count / 2).ToList(), 700);
        _log.WriteLine($"Unmuted: 700 Hz at {level:F3}");
        Assert.True(level > 0.3, $"unmuted tone at only {level:F3}");
    }

    [Fact]
    public void AudioReports_SurviveTheWire()
    {
        var packer = new BandPacker(8e6, 4096);
        packer.SetChannels(new[] { new PackedChannelRequest(1, 0, 200e3, 64, PackedAudio.For(new ListeningPostOptions(), ListeningPostModulation.WidebandFm)) });
        var report = new PackedAudioReport
        {
            Id = 1,
            AudioSamples = 2400,
            Stereo = true,
            RdsSynced = true,
            HasOpened = true,
            CarrierOffsetHz = -312.5f,
            StereoWidth = 0.75f,
            NoiseDensity = 1.5e-18f,
            RdsErrorRate = 0.04f,
            RdsGroups = new[] { new RdsGroup(0x54A8, 0x0408, 0xE0CD, 0x5052, 0x0F) },
            Packets = new[] { new byte[] { 1, 2, 3 }, new byte[300] },
        };
        byte[] body = Array.Empty<byte>();
        int length = PackedBlockCodec.Encode(packer, withPower: false, 0, 0, 98.0, 400_000, ref body, new[] { report });
        var block = PackedBlockCodec.Decode(body.AsSpan(0, length), out _, out _)!;

        Assert.Empty(block.Channels); // the channel went as audio, not as samples
        var got = Assert.Single(block.Audio);
        Assert.Equal((report.Id, report.AudioSamples, report.Stereo, report.RdsSynced, report.HasOpened, report.SquelchOpen),
            (got.Id, got.AudioSamples, got.Stereo, got.RdsSynced, got.HasOpened, got.SquelchOpen));
        Assert.Equal((report.CarrierOffsetHz, report.StereoWidth, report.NoiseDensity, report.RdsErrorRate),
            (got.CarrierOffsetHz, got.StereoWidth, got.NoiseDensity, got.RdsErrorRate));
        Assert.True(float.IsNaN(got.NoiseIndex));
        Assert.Equal(report.RdsGroups, got.RdsGroups);
        Assert.Equal(report.Packets.Select(p => p.Length), got.Packets.Select(p => p.Length));
        Assert.Equal(report.Packets[0], got.Packets[0]);

        // A truncated body is refused, not half read
        Assert.Null(PackedBlockCodec.Decode(body.AsSpan(0, length - 10), out _, out _));
    }

    /// <summary>The probe's side in process: what <see cref="ProbeSession"/> does with each block, without the network.</summary>
    private sealed class ProbeInProcess
    {
        private readonly BandPacker _packer;
        private readonly Dictionary<int, PackedAudioEncoder> _encoders = new();
        private readonly List<(PackedAudioEncoder Encoder, int Index)> _jobs = new();
        private IReadOnlyList<PackedChannelRequest>? _applied;
        private Dictionary<int, StationControl> _controls = new();
        private byte[] _body = Array.Empty<byte>();
        private int _blocks;

        public ProbeInProcess(double rateHz, int fftSize) => _packer = new BandPacker(rateHz, fftSize);

        public long Bytes { get; private set; }

        public PackedBlock Next(ListeningPostEngine engine, byte[] iq)
        {
            var wanted = engine.PackedChannels;
            if (!ReferenceEquals(wanted, _applied))
            {
                _packer.SetChannels(wanted);
                ProbeSession.UpdateEncoders(_packer, _encoders, _jobs);
                _applied = wanted;
            }
            if (engine.ChangedControls() is { } changed)
                _controls = PackedAudioControl.Parse(PackedAudioControl.Format(changed));

            var samples = new ComplexF[iq.Length / 2];
            ComplexF.ConvertFromHackRfBytes(iq, samples, removeDc: true);
            _packer.Process(samples);
            var reports = _jobs.Select(j => j.Encoder.Process(_packer.OutputAt(j.Index),
                _controls.TryGetValue(j.Encoder.Request.Id, out var c) ? c : default)).ToArray();
            // The spectrum every other 50 ms block, as the probe sends it (every 100 ms)
            bool withPower = _blocks++ % 2 == 1;
            int length = PackedBlockCodec.Encode(_packer, withPower, 0, 0, 98.0, samples.Length, ref _body, reports);
            if (withPower)
                _packer.Power.Clear();
            Bytes += length;
            return PackedBlockCodec.Decode(_body.AsSpan(0, length), out _, out _)!;
        }
    }

    [Fact]
    public void ProbeDemodulated_SoundsAndReadsAsTheLocalEngine()
    {
        // An 8 MHz slice of FM broadcast: a stereo station with RDS, a mono one, and a weak one
        const double rate = 8e6;
        var rds = RdsEncoder.Chips(RdsEncoder.StationBits(0x54A8, 10, "PROBE FM", "Demodulated on the phone"));
        FmBandSynthesizer.Station[] stations =
        {
            new(-1.1e6, 40, 1_000, RdsChips: rds, RightToneHz: 2_500),
            new(0.7e6, 30, 700),
            new(2.3e6, 8, 3_000),
        };
        var options = new ListeningPostOptions
        {
            SampleRateMHz = 8.0,
            FirstChannelMHz = 94.1,
            LastChannelMHz = 101.9,
            FilterBandwidthMHz = 8.0,
            DetectIntervalSeconds = 0.05,
        };
        var local = new ListeningPostEngine(options);
        var remote = new ListeningPostEngine(options) { PackedInput = true, PackedAudio = true };
        Assert.True(remote.DemodulatesOnProbe);
        var localAudio = new Dictionary<double, (List<float> L, List<float> R)>();
        var remoteAudio = new Dictionary<double, (List<float> L, List<float> R)>();
        const int blocks = 40, keep = 8; // 2 s of air, enough for the station's name; the last 0.4 s compared
        int block = 0;
        void Collect(Dictionary<double, (List<float>, List<float>)> into, ListeningPostEngine.Station s, ReadOnlySpan<float> l, ReadOnlySpan<float> r)
        {
            if (!into.TryGetValue(s.FrequencyMHz, out var lists))
                into[s.FrequencyMHz] = lists = (new List<float>(), new List<float>());
            if (block < blocks - keep)
                return;
            lists.Item1.AddRange(l.ToArray());
            lists.Item2.AddRange(r.ToArray());
        }
        local.AudioReady += (s, l, r) => Collect(localAudio, s, l, r);
        remote.AudioReady += (s, l, r) => Collect(remoteAudio, s, l, r);

        var air = new FmBandSynthesizer(rate, stations);
        var probe = new ProbeInProcess(rate, options.FftSize);
        var iq = new byte[800_000]; // 50 ms
        for (; block < blocks; block++)
        {
            air.Fill(iq);
            local.ProcessBlock(iq);
            remote.ProcessPacked(probe.Next(remote, iq));
        }

        Assert.Equal(new[] { 96.9, 98.7, 100.3 }, local.Stations.Select(s => s.FrequencyMHz));
        Assert.Equal(local.Stations.Select(s => s.FrequencyMHz), remote.Stations.Select(s => s.FrequencyMHz));
        foreach (var (mhz, leftHz, rightHz) in new[] { (96.9, 1_000.0, 2_500.0), (98.7, 700.0, 700.0), (100.3, 3_000.0, 3_000.0) })
        {
            var (localL, localR) = localAudio[mhz];
            var (remoteL, remoteR) = remoteAudio[mhz];
            Assert.Equal(localL.Count, remoteL.Count); // the same audio per block: the band's timing is kept
            foreach (var (name, want, got, hz) in new[] { ("left", localL, remoteL, leftHz), ("right", localR, remoteR, rightHz) })
            {
                double a = ToneAmplitude(want, hz), b = ToneAmplitude(got, hz);
                _log.WriteLine($"{mhz} MHz {name}: {hz} Hz at {b:F4} from the probe, {a:F4} here");
                Assert.InRange(b, a * 0.95, a * 1.05);
            }
            var l = local.Stations.Single(s => s.FrequencyMHz == mhz);
            var r = remote.Stations.Single(s => s.FrequencyMHz == mhz);
            Assert.Equal(l.Active, r.Active);
            Assert.Equal(l.Stereo, r.Stereo);
            Assert.Equal(l.StereoWidth, r.StereoWidth, 3);
            // The probe starts a station a block after the local engine would, so its running averages differ a little
            Assert.InRange(r.CarrierOffsetHz, l.CarrierOffsetHz - 5, l.CarrierOffsetHz + 5);
            Assert.Equal(l.DeemphasisSeconds, r.DeemphasisSeconds);
            Assert.InRange(r.NoiseDensity / l.NoiseDensity, 0.9, 1.1);
        }

        var stereo = remote.Stations.Single(s => s.FrequencyMHz == 96.9);
        Assert.True(stereo.Stereo);
        Assert.Equal("PROBE FM", stereo.Rds.ProgramService);
        Assert.Equal(local.Stations[0].Rds.ProgramService, stereo.Rds.ProgramService);
        Assert.Equal(0x54A8, stereo.Rds.ProgramId);
        Assert.True(stereo.Rds.Synced);
        Assert.True(stereo.Rds.RawGroupCount > 10, $"only {stereo.Rds.RawGroupCount} raw groups kept for a recording");

        double perSecond = probe.Bytes * 8.0 / (blocks * 0.05) / 1e6;
        _log.WriteLine($"Link: {perSecond:F2} Mbit/s for three stations and the spectrum");
        // Three stations' Opus is ~0.3 Mbit/s; the band's spectrum, ten a second, ~0.65 Mbit/s
        Assert.InRange(perSecond, 0.1, 1.2);
    }

    [Fact]
    public void ProbeDemodulated_VoiceChannelsListOnlyOnceHeard()
    {
        // Narrowband FM: a channel with a voice on it is listed; one carrying only noise-like power is not
        const double rate = 2e6;
        var options = new ListeningPostOptions
        {
            CenterFrequencyMHz = 462.6,
            SampleRateMHz = 2.0,
            FftSize = 1024,
            ChannelsMHz = new[] { 462.5625, 462.5875, 462.6125, 462.6375 },
            ChannelBandwidthKHz = 12.5,
            OccupiedWidthKHz = 12.5,
            Modulation = ListeningPostModulation.NarrowbandFm,
            FilterBandwidthMHz = 1.75,
            DetectIntervalSeconds = 0.05,
        };
        FmBandSynthesizer.Station[] stations = { new(-37.5e3, 30, 800, DeviationHz: 2_500) };
        var local = new ListeningPostEngine(options);
        var remote = new ListeningPostEngine(options) { PackedInput = true, PackedAudio = true };
        var localAudio = new List<float>();
        var remoteAudio = new List<float>();
        const int blocks = 30, keep = 8;
        int block = 0;
        local.AudioReady += (s, l, _) => { if (block >= blocks - keep) localAudio.AddRange(l.ToArray()); };
        remote.AudioReady += (s, l, _) => { if (block >= blocks - keep) remoteAudio.AddRange(l.ToArray()); };

        var air = new FmBandSynthesizer(rate, stations);
        var probe = new ProbeInProcess(rate, options.FftSize);
        var iq = new byte[200_000];
        for (; block < blocks; block++)
        {
            air.Fill(iq);
            local.ProcessBlock(iq);
            remote.ProcessPacked(probe.Next(remote, iq));
        }

        Assert.Equal(new[] { 462.5625 }, local.Stations.Select(s => s.FrequencyMHz));
        Assert.Equal(local.Stations.Select(s => s.FrequencyMHz), remote.Stations.Select(s => s.FrequencyMHz));
        Assert.True(remote.Stations[0].Active);
        Assert.Equal(local.Stations[0].NoiseIndex, remote.Stations[0].NoiseIndex, 3);
        Assert.Equal(localAudio.Count, remoteAudio.Count);
        double a = ToneAmplitude(localAudio, 800), b = ToneAmplitude(remoteAudio, 800);
        _log.WriteLine($"800 Hz at {b:F4} from the probe, {a:F4} here");
        Assert.InRange(b, a * 0.9, a * 1.1);
    }

    /// <summary>A link that holds every write until it's let go, as Wi-Fi in power save does.</summary>
    private sealed class StallingLink : IProbeFrameLink
    {
        public readonly ManualResetEventSlim Open = new(false);
        public readonly List<ProbeMessageType> Written = new();
        public string RemoteEndPoint => "stalled";
        public void Write(ReadOnlyMemory<byte> frame)
        {
            Open.Wait();
            lock (Written)
                Written.Add((ProbeMessageType)frame.Span[4]);
        }
        public (ProbeMessageType Type, byte[] Body) Read() => throw new NotSupportedException();
        public void Dispose() { }
    }

    [Fact]
    public void SendQueue_RidesOutAStall_AndDropsTheOldestPastTwoSeconds()
    {
        var link = new StallingLink();
        using var connection = new ProbeConnection(link);
        var queue = new ProbeSendQueue(connection);
        // 3 s of 50 ms blocks while the link is stalled: the pump never waits, and only the newest 2 s are kept
        // (one block is already in the stalled send)
        var started = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 60; i++)
            queue.Enqueue(ProbeMessageType.PackedBlock, new byte[100], 0.05);
        queue.Enqueue(ProbeMessageType.PumpStatus, ProbeSendQueue.EncodeStatus(new ProbePumpStatus(0.5, 0.7, 0.2, 1.0, 3)), 0);
        Assert.True(started.ElapsedMilliseconds < 500, "the pump waited on the link");
        Assert.InRange(queue.QueuedSeconds, 1.95, 2.001);
        Assert.InRange(queue.DroppedBlocks, 19, 20);

        link.Open.Set();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (queue.QueuedSeconds > 0 && DateTime.UtcNow < deadline)
            Thread.Sleep(10);
        queue.Dispose();
        lock (link.Written)
        {
            Assert.Equal(ProbeMessageType.PumpStatus, link.Written[^1]);
            Assert.Equal(60 - queue.DroppedBlocks, link.Written.Count(t => t == ProbeMessageType.PackedBlock));
        }
        Assert.Equal(new ProbePumpStatus(0.5f, 0.7f, 0.2f, 1.0, 3, "libopus 1.5.2"),
            ProbeSendQueue.DecodeStatus(ProbeSendQueue.EncodeStatus(new ProbePumpStatus(0.5, 0.7, 0.2, 1.0, 3, "libopus 1.5.2"))));
        // A status from a probe before the encoder name still reads, with no name
        Assert.Equal("", ProbeSendQueue.DecodeStatus(ProbeSendQueue.EncodeStatus(new ProbePumpStatus(0.5, 0.7, 0.2, 1.0, 3)).AsSpan(0, 24))!.Value.Codec);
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
            private long _samples;
            private bool _disposed;
            public AirStream(FmBandSynthesizer air) => _air = air;
            public void Read(byte[] buffer)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _air.Fill(buffer);
                _samples += buffer.Length / 2;
                double ahead = _samples / 8e6 - _clock.Elapsed.TotalSeconds;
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
    public void OverTheProbeLink_StationsArriveAsAudio()
    {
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
        Assert.True(remote.SupportsPackedAudio);

        remote.SampleFrequencyMHz = 8.0;
        remote.CarrierFrequencyMHz = 98.0;
        using var stream = remote.StartPackedRx(options.FftSize, enableAmp: false);
        Assert.True(stream.SupportsAudio);
        var engine = new ListeningPostEngine(options) { PackedInput = true, PackedAudio = stream.SupportsAudio };
        var heard = new Dictionary<double, List<float>>();
        engine.AudioReady += (s, left, _) =>
        {
            if (!heard.TryGetValue(s.FrequencyMHz, out var list))
                heard[s.FrequencyMHz] = list = new List<float>();
            list.AddRange(left.ToArray());
        };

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
            Assert.True(engine.Stations.Single(s => s.FrequencyMHz == mhz).Active);
        }

        double rawBytes = 3.0 * 8e6 * 2;
        double share = stream.BytesReceived / rawBytes;
        _log.WriteLine($"Link carried {stream.BytesReceived / 1e6:F2} MB, {share:P2} of the raw band's {rawBytes / 1e6:F0} MB");
        Assert.InRange(share, 0.001, 0.02);
        Assert.Equal(0, stream.DroppedTransfers);

        // The phone reports on itself: keeping up, nothing held back or lost
        var pump = Assert.IsType<ProbePumpStatus>(stream.PumpStatus);
        _log.WriteLine($"Probe: load {pump.Load:P0} (peak {pump.PeakLoad:P0}), link busy {pump.SendBusy:P0}, queue {pump.QueueSeconds:F2} s");
        Assert.InRange(pump.Load, 0.0001, 1.0);
        Assert.Equal(0, pump.DroppedBlocks);
        // No libopus on this machine: the C# encoder, named so the page can say so
        _log.WriteLine($"Probe codes with {pump.Codec}");
        Assert.StartsWith("Concentus", pump.Codec);
    }
}
