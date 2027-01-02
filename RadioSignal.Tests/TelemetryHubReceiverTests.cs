using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Hardware;
using RadioSignal.TelemetryHub;
using RadioSignal.Protocols;
using RadioSignal.Radios;
using RadioSignal.Transmit;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Telemetry Hub from radio samples to events, on synthesized signals.</summary>
public class TelemetryHubReceiverTests
{
    private const string AcuRite = "AcuRite 606TX";
    private const string AcuRiteBits = "00111110100000000111011100011101"; // 0x3E80771D
    private const string Came = "CAME";
    private static readonly DateTime Start = new(2026, 12, 29, 14, 0, 0, DateTimeKind.Utc);

    /// <summary>Radio samples: noise, with signals laid over it.</summary>
    private sealed class Air
    {
        private readonly float[] _iq;
        private readonly double _rate;

        public Air(double rateMHz, double seconds, double noise = 1.5, int seed = 1)
        {
            _rate = rateMHz * 1e6;
            _iq = new float[(int)(_rate * seconds) * 2];
            // Noise from a table read at random places: as good here as drawing millions of normal numbers, and fast
            var random = new Random(seed);
            var table = new float[1 << 16];
            for (int i = 0; i < table.Length; i++)
                table[i] = (float)(noise * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
            for (int i = 0; i < _iq.Length; i += 64)
                table.AsSpan(random.Next(table.Length - 64), Math.Min(64, _iq.Length - i)).CopyTo(_iq.AsSpan(i));
        }

        public Air Send(double atSeconds, int[] timings, double offsetHz, double amplitude, bool fsk = false, double deviationKHz = 35)
        {
            var tx = TxModulator.GenerateTxBuffer(timings, _rate, fsk, deviationKHz, 0, out _, offsetHz: offsetHz);
            int at = (int)(atSeconds * _rate) * 2;
            for (int i = 0; i < tx.Length && at + i < _iq.Length; i++)
                _iq[at + i] += (sbyte)tx[i] * (float)(amplitude / 127);
            return this;
        }

        /// <summary>A short crackle over the whole band, as from a switch or a motor.</summary>
        public Air Crackle(double atSeconds, double seconds, double amplitude)
        {
            var random = new Random((int)(atSeconds * 1e6));
            int at = (int)(atSeconds * _rate) * 2, end = Math.Min(_iq.Length, at + (int)(seconds * _rate) * 2);
            for (int i = at; i < end; i++)
                _iq[i] += (float)(amplitude * (random.NextDouble() * 2 - 1));
            return this;
        }

        public byte[] ToBytes() => Array.ConvertAll(_iq, v => unchecked((byte)(sbyte)Math.Clamp(MathF.Round(v), -127, 127)));
    }

    private static int[] Timings(string protocol, string bits, int repeats) =>
        PacketDissectorEngine.SynthesizeTimingsForSignature(ProtocolDecoderEngine.FindSignature(protocol)!, bits, repeats);

    private static WatchSpec Watch(double mhz = 433.92, params string[] protocols) =>
        new() { Id = "w", LowMHz = mhz, HighMHz = mhz, Protocols = protocols };

    private sealed record Heard(List<PacketEvent> Trusted, List<PacketEvent> Ended, TelemetryHubReceiver Receiver);

    private static Heard Listen(WatchSpec watch, byte[] iq, double rateMHz, int blockSamples = 120_000, int firstBlock = 0)
    {
        var segment = TelemetryHubPlanner.Plan(new[] { watch }).Single();
        return ListenOn(segment, watch, iq, rateMHz, blockSamples, firstBlock);
    }

    private static Heard ListenOn(WatchSegment segment, WatchSpec watch, byte[] iq, double rateMHz, int blockSamples = 120_000, int firstBlock = 0)
    {
        var trusted = new List<PacketEvent>();
        var ended = new List<PacketEvent>();
        using var receiver = new TelemetryHubReceiver(segment, rateMHz, new[] { watch }, decodeInline: true);
        receiver.Events.Trusted = trusted.Add;
        receiver.Events.Ended = ended.Add;
        int at = 0, next = firstBlock > 0 ? firstBlock : blockSamples;
        while (at < iq.Length)
        {
            int take = Math.Min(next * 2, iq.Length - at);
            at += take;
            receiver.Process(iq.AsSpan(at - take, take), Start + TimeSpan.FromSeconds(at / 2 / (rateMHz * 1e6)));
            next = blockSamples;
        }
        receiver.Dispose();
        return new Heard(trusted, ended, receiver);
    }

    private static double Offset(WatchSpec watch, double mhz) => (mhz - TelemetryHubPlanner.Plan(new[] { watch }).Single().CenterMHz) * 1e6;

    [Theory]
    [InlineData(0, 20)]
    [InlineData(45, 20)]
    [InlineData(-60, 8)]
    [InlineData(0, 90)]
    public void AWeatherStation_IsOneEvent_WithItsTimeAndFrequency(double errorKHz, double amplitude)
    {
        var watch = Watch(protocols: AcuRite);
        var iq = new Air(2.4, 1.6).Send(0.5, Timings(AcuRite, AcuRiteBits, 1), Offset(watch, 433.92) + errorKHz * 1e3, amplitude).ToBytes();

        var heard = Listen(watch, iq, 2.4);

        var only = Assert.Single(heard.Ended);
        Assert.Equal(AcuRite, only.Protocol);
        Assert.Equal(AcuRiteBits, only.Bits);
        Assert.True(only.HasValidChecksum);
        Assert.Equal(5, only.Copies);
        Assert.InRange((only.StartUtc - Start).TotalSeconds, 0.49, 0.53);
        Assert.InRange(only.Strongest.FrequencyMHz, 433.92 + errorKHz / 1000 - 0.004, 433.92 + errorKHz / 1000 + 0.004);
    }

    [Fact]
    public void NoPacketIsLost_WhereverTheBlocksAreCut()
    {
        var watch = Watch(protocols: AcuRite);
        var iq = new Air(2.4, 1.3).Send(0.3, Timings(AcuRite, AcuRiteBits, 1), Offset(watch, 433.92), 15).ToBytes();
        System.Threading.Tasks.Parallel.For(0, 40, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            var heard = Listen(watch, iq, 2.4, blockSamples: 240_000, firstBlock: 1 + i * 5_987);
            var only = Assert.Single(heard.Ended);
            Assert.Equal(AcuRiteBits, only.Bits);
        });
    }

    [Fact]
    public void AnFskSignal_IsDecodedToo()
    {
        var watch = Watch(protocols: AcuRite);
        var iq = new Air(2.4, 1.6).Send(0.5, Timings(AcuRite, AcuRiteBits, 1), Offset(watch, 433.92), 25, fsk: true).ToBytes();
        Assert.Equal(AcuRiteBits, Assert.Single(Listen(watch, iq, 2.4).Ended).Bits);
    }

    [Fact]
    public void WithoutAChecksum_OneCopyIsNotTrusted_AndSeveralAre()
    {
        var watch = Watch(protocols: Came);
        const string bits = "101110111000";
        var one = new Air(2.4, 1.2).Send(0.4, Timings(Came, bits, 1), Offset(watch, 433.92), 25).ToBytes();
        var heard = Listen(watch, one, 2.4);
        Assert.Empty(heard.Trusted);

        var four = new Air(2.4, 1.4).Send(0.4, Timings(Came, bits, 4), Offset(watch, 433.92), 25).ToBytes();
        var only = Assert.Single(Listen(watch, four, 2.4).Ended);
        Assert.Equal(bits, only.Bits);
        Assert.InRange(only.Copies, 3, 4);
    }

    [Fact]
    public void AHeldButton_IsOneEvent_ReportedWhileItIsHeld()
    {
        var watch = Watch(protocols: Came);
        const string bits = "101110111000";
        // Each call repeats up to 20 times; one after the other makes a button held for some 3.5 s
        var timings = Enumerable.Repeat(Timings(Came, bits, 20), 6).SelectMany((t, i) => t.Length % 2 == 0 ? t : t[..^1]).ToArray();
        double seconds = timings.Sum() / 1e6;
        Assert.InRange(seconds, 2.5, 4.5);
        var iq = new Air(2.4, seconds + 1.5).Send(0.3, timings, Offset(watch, 433.92), 25).ToBytes();

        DateTime? reportedAt = null;
        var segment = TelemetryHubPlanner.Plan(new[] { watch }).Single();
        var ended = new List<PacketEvent>();
        using var receiver = new TelemetryHubReceiver(segment, 2.4, new[] { watch }, decodeInline: true);
        var now = Start;
        receiver.Events.Trusted = _ => reportedAt ??= now;
        receiver.Events.Ended = ended.Add;
        for (int at = 0; at < iq.Length; at += 240_000)
        {
            int take = Math.Min(240_000, iq.Length - at);
            now = Start + TimeSpan.FromSeconds((at + take) / 2 / 2.4e6);
            receiver.Process(iq.AsSpan(at, take), now);
        }
        receiver.Dispose();

        Assert.InRange((reportedAt!.Value - Start).TotalSeconds, 0.3, 1.0);
        var only = Assert.Single(ended);
        Assert.Equal(bits, only.Bits);
        Assert.InRange((only.EndUtc - only.StartUtc).TotalSeconds, seconds - 0.3, seconds + 0.1);
        Assert.InRange(only.Copies, 100, 120);
    }

    [Fact]
    public void TheSameReadingLater_IsANewEvent()
    {
        var watch = Watch(protocols: AcuRite);
        var timings = Timings(AcuRite, AcuRiteBits, 1);
        var iq = new Air(2.4, 3.2).Send(0.3, timings, Offset(watch, 433.92), 20).Send(1.8, timings, Offset(watch, 433.92), 20).ToBytes();
        Assert.Equal(2, Listen(watch, iq, 2.4).Ended.Count);
    }

    [Fact]
    public void ABand_HearsEachSignalOnce_ThoughItsChannelsOverlap()
    {
        var watch = Watch(protocols: AcuRite) with { LowMHz = 433.05, HighMHz = 434.79 };
        var segment = TelemetryHubPlanner.Plan(new[] { watch }).Single();
        double[] at = { 433.12, 433.92, 434.37 };
        var air = new Air(2.4, 4.6);
        for (int i = 0; i < at.Length; i++)
            air.Send(0.3 + i * 1.4, Timings(AcuRite, AcuRiteBits, 1), (at[i] - segment.CenterMHz) * 1e6, 40);

        var heard = ListenOn(segment, watch, air.ToBytes(), 2.4);

        Assert.Equal(at.Length, heard.Ended.Count);
        for (int i = 0; i < at.Length; i++)
            Assert.InRange(heard.Ended[i].Strongest.FrequencyMHz, at[i] - 0.005, at[i] + 0.005);
    }

    [Fact]
    public void NoiseAlone_GivesNoEvents()
    {
        // Every registered protocol on a whole band: the most chances to misread noise
        var watch = Watch() with { LowMHz = 433.05, HighMHz = 434.79 };
        var totals = new System.Collections.Concurrent.ConcurrentBag<(int Events, long Bursts)>();
        System.Threading.Tasks.Parallel.For(0, 4, i =>
        {
            var heard = Listen(watch, new Air(2.4, 15, seed: 100 + i).ToBytes(), 2.4);
            totals.Add((heard.Trusted.Count, heard.Receiver.BurstsFound));
        });
        Assert.Equal(0, totals.Sum(t => t.Events));
        Assert.True(totals.Sum(t => t.Bursts) <= 2, $"{totals.Sum(t => t.Bursts)} bursts found in noise");
    }

    /// <summary>A 13 MHz band on a HackRF: 129 channels, twice what may wait for the decoder.</summary>
    private static (WatchSpec Watch, WatchSegment Segment) WideBand()
    {
        var watch = Watch(protocols: Came) with { LowMHz = 303, HighMHz = 316 };
        return (watch, TelemetryHubPlanner.Plan(new[] { watch }, new[] { RadioCapabilities.HackRf }).Single());
    }

    [Theory]
    [InlineData(20, 24, 8)]
    [InlineData(20, 4, 2)]
    [InlineData(20, 1, 1)]
    [InlineData(8, 24, 3)]
    [InlineData(2.4, 24, 1)]
    public void AWideBandIsSplitOnSeveralCores_ButNotOnAllOfThem(double rateMHz, int cores, int pieces) =>
        Assert.Equal(pieces, TelemetryHubReceiver.SplitPieces(rateMHz, cores));

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(2, "on 303.10, 303.20 MHz,", false)]
    [InlineData(20, "on 20 of 129 channels from 303 to 305.1 MHz,", false)]
    [InlineData(108, "on 108 of 129 channels from 303 to 313.9 MHz,", true)]
    public void TheBusyWarning_StaysShort_HoweverManyChannelsAreBusy(int busy, string? expected, bool everywhere)
    {
        var channels = WideBand().Segment.Channels.Select((c, i) => new WatchChannelState(c, -44, IsBusy: i < busy, IsDeaf: false)).ToArray();
        string? warning = RadioSignalUI.Components.Pages.TelemetryHub.BusyWarning(channels, out bool widespread);
        Assert.Equal(everywhere, widespread);
        if (expected == null)
            Assert.Null(warning);
        else
            Assert.Contains(expected, warning);
    }

    [Fact]
    public void Clicks_AreNotSignals()
    {
        var (watch, segment) = WideBand();
        var air = new Air(20, 3);
        for (double at = 0.5; at < 2.8; at += 0.25)
            air.Crackle(at, 50e-6, 60);
        var heard = ListenOn(segment, watch, air.ToBytes(), 20, blockSamples: 1_000_000);
        Assert.Equal(0, heard.Receiver.BurstsFound);
    }

    [Fact]
    public void InterferenceAcrossTheBand_IsLeftOut_ButAPacketInItIsHeard()
    {
        var (watch, segment) = WideBand();
        const string bits = "101110111000";
        var air = new Air(20, 3).Send(1.2, Timings(Came, bits, 6), (315.0 - segment.CenterMHz) * 1e6, 10);
        for (double at = 0.5; at < 2.2; at += 1 / 120.0)
            air.Crackle(at, 100e-6, 25);
        var heard = ListenOn(segment, watch, air.ToBytes(), 20, blockSamples: 1_000_000);
        Assert.True(heard.Receiver.BurstsFound >= segment.Channels.Count);
        Assert.Equal(0, heard.Receiver.BurstsDropped);
        Assert.True(heard.Receiver.HasInterference);
        Assert.Equal(bits, Assert.Single(heard.Trusted).Bits);
    }

    [Fact]
    public void ACarrierThatNeverStops_IsShownAsBusy()
    {
        var watch = Watch(protocols: AcuRite);
        var iq = new Air(2.4, 9).Send(1, new[] { 0, 8_000_000 }, Offset(watch, 433.92), 30).ToBytes();
        var segment = TelemetryHubPlanner.Plan(new[] { watch }).Single();
        using var receiver = new TelemetryHubReceiver(segment, 2.4, new[] { watch }, decodeInline: true);
        for (int at = 0; at < iq.Length; at += 480_000)
            receiver.Process(iq.AsSpan(at, Math.Min(480_000, iq.Length - at)), Start);
        Assert.True(receiver.Channels.Single().IsBusy);
    }

    [Fact]
    public void ARadioThatStartsSilent_IsNotTakenForBusy()
    {
        var watch = Watch(protocols: AcuRite);
        var iq = new Air(2.4, 8).Send(3, Timings(AcuRite, AcuRiteBits, 1), Offset(watch, 433.92), 20)
            .Send(6, Timings(AcuRite, AcuRiteBits, 1), Offset(watch, 433.92), 20).ToBytes();
        Array.Clear(iq, 0, 480_000); // 100 ms
        var heard = Listen(watch, iq, 2.4);
        Assert.False(heard.Receiver.Channels.Single().IsBusy);
        Assert.Equal(2, heard.Trusted.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterAGainChange_TheHigherNoiseIsNotTakenForSomethingBusy(bool told)
    {
        var watch = Watch(protocols: AcuRite);
        var segment = TelemetryHubPlanner.Plan(new[] { watch }).Single();
        using var receiver = new TelemetryHubReceiver(segment, 2.4, new[] { watch }, decodeInline: true);
        var random = new Random(5);
        var iq = new byte[240_000];
        void Noise(int amplitude, double seconds)
        {
            for (int block = 0; block < seconds * 20; block++)
            {
                for (int i = 0; i < iq.Length; i++)
                    iq[i] = (byte)(sbyte)random.Next(-amplitude, amplitude + 1);
                receiver.Process(iq, Start);
            }
        }
        Noise(4, 1.5);
        if (told)
            receiver.GainChanged();
        Noise(30, 4);
        Assert.Equal(!told, receiver.Channels.Single().IsBusy);
    }

    [Fact]
    public void ARadioWithoutGain_IsShownAsDeaf_NotBusy()
    {
        // As a HackRF sent it with its gains at 0: the same sample all the time
        var iq = new byte[2_400_000 * 2 * 7];
        for (int i = 0; i < iq.Length; i += 2)
            (iq[i], iq[i + 1]) = (1, unchecked((byte)-3));
        var heard = Listen(Watch(protocols: AcuRite), iq, 2.4);
        Assert.True(heard.Receiver.Channels.Single() is { IsBusy: false, IsDeaf: true });
        Assert.Equal(0, heard.Receiver.BurstsFound);
        Assert.False(Listen(Watch(protocols: AcuRite), new Air(2.4, 2).ToBytes(), 2.4).Receiver.Channels.Single().IsDeaf);
    }

    [Fact]
    public void AProbesPackedChannels_GiveTheSameEvents()
    {
        var watch = Watch(protocols: AcuRite);
        var segment = TelemetryHubPlanner.Plan(new[] { watch }).Single();
        var iq = new Air(2.4, 1.6).Send(0.5, Timings(AcuRite, AcuRiteBits, 1), Offset(watch, 433.92), 20).ToBytes();
        var ended = new List<PacketEvent>();
        using var receiver = new TelemetryHubReceiver(segment, 2.4, new[] { watch }, decodeInline: true);
        receiver.Events.Ended = ended.Add;
        // What the probe does: split the band and send only the channels asked for
        var bank = new Dsp.FftChannelBank(2.4e6, TelemetryHubReceiver.FftSize);
        var channels = receiver.PackedChannels.Select(r => (r.Id, Channel: bank.AddChannel(r.OffsetHz, r.BandwidthHz, r.Bins))).ToList();
        var samples = new Dsp.ComplexF[120_000];
        for (int at = 0; at + 240_000 <= iq.Length; at += 240_000)
        {
            Dsp.ComplexF.ConvertFromHackRfBytes(iq.AsSpan(at, 240_000), samples, removeDc: false);
            bank.Process(samples);
            receiver.Process(new PackedBlock
            {
                CenterMHz = segment.CenterMHz,
                SampleRateMHz = 2.4,
                InputSamples = samples.Length,
                Channels = channels.Select(c => (c.Id, c.Channel.Output.ToArray())).ToArray(),
            }, Start + TimeSpan.FromSeconds((at + 240_000) / 2 / 2.4e6));
        }
        receiver.Dispose();
        Assert.Equal(AcuRiteBits, Assert.Single(ended).Bits);
    }

    [Fact]
    public void OneRtlSdrCoversThe433Band_WithItsCentreOffTheCommonFrequency()
    {
        var segment = TelemetryHubPlanner.Plan(new[] { Watch() with { LowMHz = 433.05, HighMHz = 434.79 } }).Single();
        Assert.Equal(2.4, segment.SampleRateMHz);
        Assert.InRange(Math.Abs(segment.CenterMHz - 433.92), 0.08, 0.0901);
        Assert.True(segment.Span.LowMHz >= segment.CenterMHz - 0.96 - 1e-6 && segment.Span.HighMHz <= segment.CenterMHz + 0.96 + 1e-6);
    }

    [Fact]
    public void WatchesFarApart_GetARadioEach_UnlessOneWideRadioIsAllThereIs()
    {
        var watches = new[] { Watch(433.92) with { Id = "a" }, Watch(438.5) with { Id = "b" } };
        var rtl = RadioCapabilities.HackRf with { Transmit = null, MaxSampleRateMHz = 2.4 };
        Assert.Equal(2, TelemetryHubPlanner.Plan(watches, new[] { rtl, rtl }).Count);
        var wide = Assert.Single(TelemetryHubPlanner.Plan(watches, new[] { RadioCapabilities.HackRf }));
        Assert.Equal(8, wide.SampleRateMHz);
        Assert.Equal("a", TelemetryHubPlanner.Plan(watches, new[] { rtl })[0].WatchIds.Single());
        Assert.Empty(TelemetryHubPlanner.Plan(watches.Select(w => w with { Enabled = false })));
    }
}
