using RadioSignal.Adsb;
using RadioSignal.Hardware;
using RadioSignal.Remote;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// ADS-B decoded on a probe: the phone runs the demodulators and only the messages cross the link. Here a fake phone
/// radio on simulated air runs behind a real <see cref="ProbeServer"/>, and the desktop's
/// <see cref="RemoteProbeRadio"/> reads the batches.
/// </summary>
public class ProbeAdsbTests
{
    private readonly ITestOutputHelper _log;
    public ProbeAdsbTests(ITestOutputHelper log) => _log = log;

    /// <summary>A radio on simulated traffic: 1090 MHz air when tuned there, 978 MHz UAT when tuned there. Paced in real time.</summary>
    private sealed class SkyRadio : IRadioDevice
    {
        private readonly AdsbFlightSimulator _sim;
        private double _carrier = 1090;
        public SkyRadio(AdsbFlightSimulator sim) => _sim = sim;
        public string Name => "Sky HackRF";
        public string Description => "Sky HackRF (test)";
        public bool SupportsSweep => false;
        public bool SupportsTransmit => false;
        public double CarrierFrequencyMHz { set => _carrier = value; }
        public double SampleFrequencyMHz { get; set; } = 2.4;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => new SkyStream(_sim, _carrier < 1000, SampleFrequencyMHz * 1e6);
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }

        private sealed class SkyStream : IRadioRxStream
        {
            private readonly AdsbFlightSimulator _sim;
            private readonly bool _uat;
            private readonly double _rateHz;
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
            private long _samples;
            private bool _disposed;

            public SkyStream(AdsbFlightSimulator sim, bool uat, double rateHz) { _sim = sim; _uat = uat; _rateHz = rateHz; }

            public void Read(byte[] buffer)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_uat) _sim.FillUat(buffer); else _sim.Fill(buffer);
                _samples += buffer.Length / 2;
                double ahead = _samples / _rateHz - _clock.Elapsed.TotalSeconds;
                if (ahead > 0) Thread.Sleep(TimeSpan.FromSeconds(ahead));
            }

            public long DroppedTransfers => 0;
            public double RingFill => 0;
            public RxTransferLog? TransferLog => null;
            public void Dispose() => _disposed = true;
        }
    }

    [Fact]
    public void Batches_round_trip()
    {
        var df17 = ModeSDecoder.TryDecodeHex("8D4840D6202CC371C32CE0576098")!;
        df17.TimeSeconds = 1.25;
        df17.SignalDb = -12.5f;
        var uat = UatFrame.Parse(UatFrame.Encode(0xA1B2C3, 38.6, -90.2, 4500, 120, 275, -500, callsign: "N123AB"), 3);
        uat.TimeSeconds = 1.5;
        var batch = new AdsbBatch(AdsbLinks.Es1090, 2.0, new[] { df17 }, 120_000, 12, 34, -41.5, 7);
        var back = AdsbBatchCodec.Decode(AdsbBatchCodec.Encode(batch));
        Assert.Equal(2.0, back.EndSeconds);
        Assert.Equal(120_000, back.Samples);
        Assert.Equal(7, back.Dropped);
        Assert.Single(back.Messages);
        Assert.Equal("KLM1023", back.Messages[0].Callsign);
        Assert.Equal(1.25, back.Messages[0].TimeSeconds);
        Assert.Equal(-12.5f, back.Messages[0].SignalDb);

        var u = AdsbBatchCodec.Decode(AdsbBatchCodec.Encode(new AdsbBatch(AdsbLinks.Uat978, 2.0, new[] { uat }, 1, 0, 0, -40, 0)));
        Assert.Equal("N123AB", u.Messages[0].Callsign);
        Assert.Equal(3, u.Messages[0].CorrectedBits);
        Assert.Equal(AdsbLinks.Uat978, u.Messages[0].Link);

        // Moving onto another clock shifts every message by the same amount
        back.MoveToClock(102.0);
        Assert.Equal(101.25, back.Messages[0].TimeSeconds, 6);
    }

    [Theory]
    [InlineData(1090.0, 2.4)]
    [InlineData(978.0, 2.0833333)]
    public void The_phone_decodes_and_only_messages_cross_the_link(double mhz, double rateMHz)
    {
        var sim = new AdsbFlightSimulator(2.4e6, 38.2, -90.4, aircraft: 18, seed: 11, uatEvery: 3) { UatSampleRateHz = rateMHz * 1e6 };
        var radio = new SkyRadio(sim);
        using var server = new ProbeServer(radio, port: 0, log: _ => { });
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        Assert.True(remote.SupportsAdsb);

        remote.SampleFrequencyMHz = rateMHz;
        remote.CarrierFrequencyMHz = mhz;
        var link = mhz < 1000 ? AdsbLinks.Uat978 : AdsbLinks.Es1090;
        var tracker = new AircraftTracker();
        tracker.SetReference(38.2, -90.4);
        long samples = 0;
        int batches = 0, messages = 0;
        using (var stream = remote.StartAdsbRx(link, enableAmp: false))
        {
            var until = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < until)
            {
                var b = stream.Read();
                batches++;
                samples += b.Samples;
                foreach (var m in b.Messages) { tracker.Process(m); messages++; }
            }
        }
        var expected = sim.Aircraft.Where(a => a.Link == link && a.AdsB).ToList();
        int found = expected.Count(e => tracker.Find(e.Icao) is { Lat: not null });
        _log.WriteLine($"{link}: {batches} batches, {messages} messages, {samples} samples on the phone; {found}/{expected.Count} aircraft placed");
        Assert.True(batches > 50);
        Assert.Equal(expected.Count, found);
        // UAT-only aircraft never appear on 1090, and the reverse
        Assert.All(tracker.Aircraft, a => Assert.Equal(link, a.Links));
    }
}
