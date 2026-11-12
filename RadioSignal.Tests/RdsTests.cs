using RadioSignal.Dsp;
using RadioSignal.ListeningPost;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// RDS: the block code matches the published checkwords, the decoder recovers a station's name and text from a
/// multiplex with a pilot, audio, noise and an off-frequency subcarrier, and the engine shows them for a station
/// found in a 20 MSPS band.
/// </summary>
public class RdsTests
{
    private const int MultiplexRate = 312_500;
    private const string Name = "TEST FM", Text = "Listening Post - now playing: a 1 kHz tone";
    private const ushort ProgramId = 0x54A8 + 3 * 676 + 4 * 26 + 5; // WDEF
    private readonly ITestOutputHelper _log;

    public RdsTests(ITestOutputHelper log) => _log = log;

    /// <summary>A stereo-style multiplex: audio tone, 19 kHz pilot, and the looped RDS chips on 57 kHz plus noise.</summary>
    private static float[] Multiplex(double seconds, sbyte[] chips, double subcarrierOffsetHz = 0, double subcarrierPhase = 1.0,
        double noise = 0.002, double rdsLevel = 2.5 / 75)
    {
        var rng = new Random(4);
        var mpx = new float[(int)(seconds * MultiplexRate)];
        for (int i = 0; i < mpx.Length; i++)
        {
            double t = (double)i / MultiplexRate;
            double chipTime = t * RdsEncoder.ChipRateHz;
            int chip = (int)chipTime % chips.Length;
            double pulse = chips[chip] * Math.Sin(Math.PI * (chipTime - Math.Floor(chipTime)));
            mpx[i] = (float)(0.4 * Math.Sin(2 * Math.PI * 1_000 * t)
                           + 0.1 * Math.Sin(2 * Math.PI * 19_000 * t)
                           + rdsLevel * pulse * Math.Sin(2 * Math.PI * (RdsEncoder.SubcarrierHz + subcarrierOffsetHz) * t + subcarrierPhase)
                           + noise * (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 2));
        }
        return mpx;
    }

    private static void Feed(RdsDecoder decoder, float[] multiplex)
    {
        for (int pos = 0; pos < multiplex.Length; pos += 15_625)
            decoder.Process(multiplex.AsSpan(pos, Math.Min(15_625, multiplex.Length - pos)));
    }

    [Fact]
    public void Checkword_MatchesTheStandard()
    {
        // The standard's generator matrix: the checkword of a word with only its lowest information bit set is
        // the generator polynomial's low ten bits, and of only its highest bit is the matrix's first row
        Assert.Equal(0x1B9, RdsBlock.Crc(0x0001));
        Assert.Equal(0x077, RdsBlock.Crc(0x8000));
        Assert.Equal(0, RdsBlock.Crc(0x0000));

        int block = RdsBlock.Encode(0x1234, RdsBlock.OffsetC);
        Assert.Equal(2, RdsBlock.Position(block, out bool cPrime));
        Assert.False(cPrime);
        Assert.Equal(2, RdsBlock.Position(RdsBlock.Encode(0x1234, RdsBlock.OffsetCPrime), out cPrime));
        Assert.True(cPrime);
        Assert.Equal(0, RdsBlock.Position(RdsBlock.Encode(0xABCD, RdsBlock.OffsetA), out _));
        Assert.Equal(-1, RdsBlock.Position(block ^ 0x40, out _)); // one bit wrong
    }

    [Fact]
    public void CallSign_ComesFromTheProgramId()
    {
        Assert.Equal("WDEF", RdsDecoder.CallSignOf(ProgramId));
        Assert.Equal("KAAA", RdsDecoder.CallSignOf(0x1000));
        Assert.Equal("KZZZ", RdsDecoder.CallSignOf(0x54A7));
        Assert.Equal("WAAA", RdsDecoder.CallSignOf(0x54A8));
        Assert.Null(RdsDecoder.CallSignOf(0xC201)); // a European code
    }

    [Fact]
    public void Bits_DecodeToNameTextTypeAndId()
    {
        var decoder = new RdsDecoder(MultiplexRate);
        var bits = RdsEncoder.StationBits(ProgramId, 5, Name, Text);
        Assert.Equal(19 * 104, bits.Length);
        // Start in the middle of a block, and send the loop twice
        for (int i = 0; i < 2 * bits.Length; i++)
            decoder.PushBit(bits[(i + 37) % bits.Length]);

        Assert.True(decoder.Synced);
        Assert.Equal(ProgramId, decoder.ProgramId);
        Assert.Equal("WDEF", decoder.CallSign);
        Assert.Equal(Name, decoder.ProgramService);
        Assert.Equal(Text, decoder.RadioText);
        Assert.Equal(5, decoder.ProgramType);
        Assert.Equal("Rock", decoder.ProgramTypeName);
        Assert.Equal(0.0, decoder.BlockErrorRate, 2);
    }

    [Fact]
    public void Noise_DecodesToNothing()
    {
        var decoder = new RdsDecoder(MultiplexRate);
        var rng = new Random(9);
        for (int i = 0; i < 200_000; i++)
            decoder.PushBit(rng.Next(2) == 1);
        Assert.Null(decoder.ProgramId);
        Assert.Equal("", decoder.ProgramService);
        Assert.Equal("", decoder.RadioText);
    }

    [Theory]
    [InlineData(0.0, 1.0)]
    [InlineData(3.0, 2.5)]    // the subcarrier a few Hz off, as a receiver clock error makes it
    [InlineData(-8.0, -0.7)]
    public void Multiplex_DecodesToNameAndText(double subcarrierOffsetHz, double subcarrierPhase)
    {
        var chips = RdsEncoder.Chips(RdsEncoder.StationBits(ProgramId, 22, Name, Text));
        var decoder = new RdsDecoder(MultiplexRate);
        Feed(decoder, Multiplex(4.0, chips, subcarrierOffsetHz, subcarrierPhase));

        _log.WriteLine($"offset {subcarrierOffsetHz} Hz: synced {decoder.Synced}, {decoder.GroupCount} groups, block errors {decoder.BlockErrorRate:P0}, '{decoder.ProgramService}' / '{decoder.RadioText}'");
        Assert.True(decoder.Synced);
        Assert.Equal(ProgramId, decoder.ProgramId);
        Assert.Equal(Name, decoder.ProgramService);
        Assert.Equal(Text, decoder.RadioText);
        Assert.Equal("Public", decoder.ProgramTypeName);
        Assert.True(decoder.BlockErrorRate < 0.05, $"block error rate {decoder.BlockErrorRate}");
        Assert.True(decoder.GroupCount > 35);
    }

    [Fact]
    public void Multiplex_WithoutRds_DecodesToNothing()
    {
        var decoder = new RdsDecoder(MultiplexRate);
        Feed(decoder, Multiplex(3.0, new sbyte[] { 1 }, rdsLevel: 0, noise: 0.01));
        Assert.Null(decoder.ProgramId);
        Assert.Equal("", decoder.ProgramService);
        Assert.Equal("", decoder.RadioText);
    }

    [Fact]
    public void Engine_ShowsAStationsNameAndText()
    {
        const double rate = 20e6;
        var chips = RdsEncoder.Chips(RdsEncoder.StationBits(ProgramId, 14, "JAZZ 911", "Miles Davis - So What"));
        var air = new FmBandSynthesizer(rate, new[]
        {
            new FmBandSynthesizer.Station(-6.9e6, 20, 1_000, RdsChips: chips),
            new FmBandSynthesizer.Station(3.1e6, 25, 400), // no RDS
        });
        var engine = new ListeningPostEngine(new ListeningPostOptions { DetectIntervalSeconds = 0.05 });
        var iq = new byte[2_000_000];
        for (int block = 0; block < 50; block++) // 2.5 s: found after 0.15 s, then one pass of the 1.66 s RDS loop and a bit
        {
            air.Fill(iq);
            engine.ProcessBlock(iq);
        }

        var jazz = engine.Stations.Single(s => s.FrequencyMHz == 91.1);
        _log.WriteLine($"91.1: synced {jazz.Rds.Synced}, {jazz.Rds.GroupCount} groups, block errors {jazz.Rds.BlockErrorRate:P0}, '{jazz.Rds.ProgramService}' / '{jazz.Rds.RadioText}'");
        Assert.Equal("JAZZ 911", jazz.Rds.ProgramService);
        Assert.Equal("Miles Davis - So What", jazz.Rds.RadioText);
        Assert.Equal("WDEF", jazz.Rds.CallSign);
        Assert.Equal("Jazz", jazz.Rds.ProgramTypeName);

        var plain = engine.Stations.Single(s => s.FrequencyMHz == 101.1);
        Assert.False(plain.Rds.Synced);
        Assert.Equal("", plain.Rds.ProgramService);
    }
}
