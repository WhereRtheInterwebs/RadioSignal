using RadioSignal.Adsb;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>UAT (978 MHz): the Reed–Solomon codes, the frame layout, and IQ through the demodulator.</summary>
public class UatTests
{
    private readonly ITestOutputHelper _log;
    public UatTests(ITestOutputHelper log) => _log = log;

    [Theory]
    [InlineData(12, 18)]
    [InlineData(14, 34)]
    [InlineData(20, 72)]
    public void Reed_solomon_corrects_up_to_half_its_parity(int nroots, int dataBytes)
    {
        var rs = new ReedSolomon(nroots);
        var rng = new Random(nroots);
        for (int trial = 0; trial < 300; trial++)
        {
            var cw = new byte[dataBytes + nroots];
            rng.NextBytes(cw.AsSpan(0, dataBytes));
            rs.Encode(cw.AsSpan(0, dataBytes), cw.AsSpan(dataBytes));
            Assert.Equal(0, rs.Decode((byte[])cw.Clone()));

            int errors = trial % (nroots / 2 + 1);
            var bad = (byte[])cw.Clone();
            var at = new HashSet<int>();
            while (at.Count < errors) at.Add(rng.Next(cw.Length));
            foreach (int p in at) bad[p] ^= (byte)rng.Next(1, 256);
            Assert.Equal(errors, rs.Decode(bad));
            Assert.Equal(cw, bad);
        }
    }

    [Fact]
    public void Reed_solomon_refuses_too_many_errors()
    {
        var rs = new ReedSolomon(12);
        var rng = new Random(9);
        int refused = 0, wrong = 0;
        for (int trial = 0; trial < 500; trial++)
        {
            var cw = new byte[30];
            rng.NextBytes(cw.AsSpan(0, 18));
            rs.Encode(cw.AsSpan(0, 18), cw.AsSpan(18));
            var bad = (byte[])cw.Clone();
            var at = new HashSet<int>();
            while (at.Count < 9) at.Add(rng.Next(30));
            foreach (int p in at) bad[p] ^= (byte)rng.Next(1, 256);
            int r = rs.Decode(bad);
            if (r < 0) refused++;
            else if (!bad.SequenceEqual(cw)) wrong++;
        }
        _log.WriteLine($"9 errors in RS(30,18): refused {refused}/500, miscorrected {wrong}");
        Assert.True(refused > 450);
    }

    [Fact]
    public void Frames_round_trip()
    {
        var basic = UatFrame.Encode(0xA1B2C3, 38.6270, -90.1994, 4500, 120, 275, -500);
        Assert.Equal(UatFrame.BasicBytes, basic.Length);
        var c = UatFrame.TryCorrect(Pad(UatFrame.Seal(basic)))!.Value;
        var m = UatFrame.Parse(c.Payload, c.Errors);
        Assert.Equal(0xA1B2C3u, m.Address);
        Assert.Equal(AdsbLinks.Uat978, m.Link);
        Assert.Equal(38.6270, m.Position!.Value.Lat, 4);
        Assert.Equal(-90.1994, m.Position!.Value.Lon, 4);
        Assert.Equal(4500, m.AltitudeFt);
        Assert.Equal(120, m.GroundSpeedKt!.Value, 0);
        Assert.Equal(275, m.TrackDeg!.Value, 0);
        Assert.Equal(-512, m.VerticalRateFpm);
        Assert.Null(m.Callsign);

        var longer = UatFrame.Encode(0xABCDEF, -33.9, 151.2, 9000, 95, 10, 0, callsign: "N123AB", category: "A1", emergency: 0);
        Assert.Equal(UatFrame.LongBytes, longer.Length);
        var sealedLong = UatFrame.Seal(longer);
        // Damage 7 bytes: the long code still corrects them
        foreach (int p in new[] { 0, 5, 9, 17, 22, 30, 47 }) sealedLong[p] ^= 0x5A;
        c = UatFrame.TryCorrect(sealedLong)!.Value;
        Assert.Equal(7, c.Errors);
        m = UatFrame.Parse(c.Payload, c.Errors);
        Assert.Equal("N123AB", m.Callsign);
        Assert.Equal("A1", m.Category);
        Assert.Equal(-33.9, m.Position!.Value.Lat, 4);
        Assert.Equal(151.2, m.Position!.Value.Lon, 4);

        var ground = UatFrame.Parse(UatFrame.Encode(0x111111, 38.75, -90.37, 500, 12, 120, 0, onGround: true), 0);
        Assert.True(ground.OnGround);
        Assert.Equal(12, ground.GroundSpeedKt);
        Assert.Equal(120, ground.TrackDeg!.Value, 0);
    }

    private static byte[] Pad(byte[] frame)
    {
        var padded = new byte[UatFrame.LongBytes + UatFrame.LongParity];
        frame.CopyTo(padded, 0);
        new Random(5).NextBytes(padded.AsSpan(frame.Length)); // whatever follows a basic frame on the air
        return padded;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Demodulates_rendered_frames(int samplesPerBit)
    {
        double rate = UatDemodulator.RateFor(samplesPerBit);
        var synth = new UatSignalSynth(rate, noiseRms: 4, seed: 3) { CarrierOffsetHz = -45_000 };
        var rng = new Random(samplesPerBit);
        int samples = (int)(rate * 0.2);
        synth.Begin(samples);
        var sent = new List<uint>();
        double t = 50 * samplesPerBit;
        while (t < samples - 500 * samplesPerBit)
        {
            uint addr = (uint)rng.Next(0x100000, 0xFFFFFF);
            var payload = rng.Next(2) == 0
                ? UatFrame.Encode(addr, 38 + rng.NextDouble(), -90 - rng.NextDouble(), rng.Next(0, 17000), 100, rng.Next(0, 360), 0)
                : UatFrame.Encode(addr, 38 + rng.NextDouble(), -90 - rng.NextDouble(), rng.Next(0, 17000), 100, rng.Next(0, 360), 0, callsign: "N" + rng.Next(100, 999));
            var frame = UatFrame.Seal(payload);
            synth.Add(frame, t + rng.NextDouble(), 20 + rng.NextDouble() * 60, rng.NextDouble() * 6.28);
            sent.Add(addr);
            t += synth.DurationSamples(frame.Length) + rng.Next(50, 800) * samplesPerBit;
        }
        var iq = new byte[samples * 2];
        synth.End(iq);

        var demod = new UatDemodulator(rate);
        var got = new List<ModeSMessage>();
        int pos = 0;
        while (pos < iq.Length)
        {
            int len = Math.Min(iq.Length - pos, 2 * rng.Next(5000, 90000));
            demod.Process(iq.AsSpan(pos, len), got.Add);
            pos += len;
        }
        _log.WriteLine($"{samplesPerBit} sps: sent {sent.Count}, got {got.Count}, corrected {demod.Stats.Corrected}, syncs {demod.Stats.Preambles}");
        Assert.True(got.Count >= sent.Count - 1, $"got {got.Count} of {sent.Count}");
        Assert.All(got, m => Assert.Contains(m.Address, sent));
        Assert.Equal(got.Count, got.Select(m => m.Address).Distinct().Count());
    }

    [Fact]
    public void Inverted_spectrum_still_decodes()
    {
        double rate = UatDemodulator.RateFor(4);
        var synth = new UatSignalSynth(rate, noiseRms: 3, seed: 8);
        int samples = (int)(rate * 0.01);
        synth.Begin(samples);
        synth.Add(UatFrame.Seal(UatFrame.Encode(0x123456, 40, -100, 5000, 110, 45, 0)), 1000, 60, 0);
        var iq = new byte[samples * 2];
        synth.End(iq);
        // Swap I and Q: the spectrum mirrors and every FSK bit reads inverted
        for (int k = 0; k < samples; k++) (iq[2 * k], iq[2 * k + 1]) = (iq[2 * k + 1], iq[2 * k]);
        var got = new List<ModeSMessage>();
        new UatDemodulator(rate).Process(iq, got.Add);
        Assert.Single(got);
        Assert.Equal(0x123456u, got[0].Address);
    }

    [Fact]
    public void Noise_alone_decodes_nothing()
    {
        double rate = UatDemodulator.RateFor(4);
        var synth = new UatSignalSynth(rate, noiseRms: 8, seed: 2);
        var demod = new UatDemodulator(rate);
        int chunk = (int)(rate / 10);
        var iq = new byte[chunk * 2];
        int got = 0;
        for (int k = 0; k < 20; k++)
        {
            synth.Begin(chunk);
            synth.End(iq);
            demod.Process(iq, _ => got++);
        }
        _log.WriteLine($"2 s of noise: {demod.Stats.Preambles} sync matches, {got} frames");
        Assert.Equal(0, got);
    }
}
