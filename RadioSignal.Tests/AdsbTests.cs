using RadioSignal.Adsb;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// The Mode S / ADS-B decoder against published example messages, then end to end: messages rendered to IQ at
/// each supported rate, demodulated, corrected and tracked.
/// </summary>
public class AdsbTests
{
    private readonly ITestOutputHelper _log;
    public AdsbTests(ITestOutputHelper log) => _log = log;

    // Widely published examples ("The 1090 MHz Riddle")
    private const string Ident = "8D4840D6202CC371C32CE0576098";      // KLM1023
    private const string PosEven = "8D40621D58C382D690C8AC2863A7";    // 38000 ft
    private const string PosOdd = "8D40621D58C386435CC412692AD6";
    private const string VelGround = "8D485020994409940838175B284F";  // 159.20 kt, 182.88°, -832 fpm
    private const string VelAir = "8DA05F219B06B6AF189400CBC33F";     // heading 243.98°, TAS 375 kt, -2304 fpm

    [Fact]
    public void Clean_messages_have_zero_syndrome()
    {
        foreach (var hex in new[] { Ident, PosEven, PosOdd, VelGround, VelAir })
            Assert.Equal(0u, ModeSCrc.Syndrome(Convert.FromHexString(hex)));
    }

    [Fact]
    public void Identification_decodes()
    {
        var m = ModeSDecoder.TryDecodeHex(Ident)!;
        Assert.Equal(17, m.Df);
        Assert.Equal(0x4840D6u, m.Address);
        Assert.Equal(4, m.TypeCode);
        Assert.Equal("KLM1023", m.Callsign);
        Assert.Equal("A0", m.Category);
    }

    [Fact]
    public void Airborne_position_resolves_globally_and_locally()
    {
        var e = ModeSDecoder.TryDecodeHex(PosEven)!;
        var o = ModeSDecoder.TryDecodeHex(PosOdd)!;
        Assert.Equal(38000, e.AltitudeFt);
        Assert.False(e.Cpr!.Value.Odd);
        Assert.True(o.Cpr!.Value.Odd);

        Assert.True(Cpr.TryGlobalAirborne(e.Cpr.Value, o.Cpr.Value, oddIsNewest: false, out double lat, out double lon));
        Assert.Equal(52.25720, lat, 4);
        Assert.Equal(3.91937, lon, 4);

        Cpr.Local(e.Cpr.Value, 52.258, 3.918, out lat, out lon);
        Assert.Equal(52.25720, lat, 4);
        Assert.Equal(3.91937, lon, 4);
    }

    [Fact]
    public void Velocities_decode()
    {
        var g = ModeSDecoder.TryDecodeHex(VelGround)!;
        Assert.Equal(159.20, g.GroundSpeedKt!.Value, 1);
        Assert.Equal(182.88, g.TrackDeg!.Value, 1);
        Assert.Equal(-832, g.VerticalRateFpm);

        var a = ModeSDecoder.TryDecodeHex(VelAir)!;
        Assert.Equal(243.98, a.HeadingDeg!.Value, 1);
        Assert.Equal(375, a.AirspeedKt!.Value);
        Assert.True(a.AirspeedIsTrue);
        Assert.Equal(-2304, a.VerticalRateFpm);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Bit_errors_in_DF17_are_corrected(int errors)
    {
        var rng = new Random(errors);
        byte[] clean = Convert.FromHexString(Ident);
        for (int trial = 0; trial < 200; trial++)
        {
            var bad = (byte[])clean.Clone();
            var flipped = new HashSet<int>();
            while (flipped.Count < errors) flipped.Add(rng.Next(5, 112));
            foreach (int b in flipped) bad[b >> 3] ^= (byte)(0x80 >> (b & 7));

            var m = ModeSDecoder.TryDecode(bad, maxCorrectedBits: 2)!;
            Assert.NotNull(m);
            Assert.Equal(errors, m.CorrectedBits);
            Assert.Equal(clean, m.Bytes);
        }
        // Not allowed to correct: rejected
        var one = (byte[])clean.Clone();
        one[5] ^= 0x10;
        Assert.Null(ModeSDecoder.TryDecode(one, maxCorrectedBits: 0));
    }

    [Fact]
    public void Three_bit_errors_are_never_miscorrected_into_the_same_address()
    {
        // Three errors exceed what is corrected. Whatever comes out must not pass as the original aircraft with
        // altered data more often than chance
        var rng = new Random(3);
        byte[] clean = Convert.FromHexString(PosEven);
        int passedAsSame = 0;
        for (int trial = 0; trial < 2000; trial++)
        {
            var bad = (byte[])clean.Clone();
            var flipped = new HashSet<int>();
            while (flipped.Count < 3) flipped.Add(rng.Next(5, 112));
            foreach (int b in flipped) bad[b >> 3] ^= (byte)(0x80 >> (b & 7));
            var m = ModeSDecoder.TryDecode(bad, maxCorrectedBits: 2);
            if (m is not null && m.Address == 0x40621D && !m.Bytes.SequenceEqual(clean)) passedAsSame++;
        }
        _log.WriteLine($"3-bit errors miscorrected to the same address: {passedAsSame}/2000");
        Assert.True(passedAsSame < 40);
    }

    [Fact]
    public void Squawk_and_altitude_codes_round_trip()
    {
        foreach (int sq in new[] { 0, 1200, 7500, 7600, 7700, 4321, 7777 })
            Assert.Equal(sq, ModeSCodes.DecodeSquawk(ModeSCodes.EncodeSquawk(sq)));
        foreach (int ft in new[] { -1000, 0, 25, 1250, 38000, 50175 })
        {
            Assert.Equal(ft, ModeSCodes.DecodeAc12(ModeSCodes.EncodeAc12(ft)));
            Assert.Equal(ft, ModeSCodes.DecodeAc13(ModeSCodes.EncodeAc13(ft)));
        }
    }

    [Fact]
    public void Gillham_altitudes_are_a_gray_code()
    {
        // Each 100 ft altitude has exactly one valid code, and neighbouring altitudes differ in one bit
        var byAltitude = new Dictionary<int, int>();
        for (int ac13 = 0; ac13 < 8192; ac13++)
        {
            if ((ac13 & 0x50) != 0) continue; // M and Q clear: Gillham
            if (ModeSCodes.DecodeAc13(ac13) is { } ft)
            {
                Assert.False(byAltitude.ContainsKey(ft), $"{ft} ft has two codes");
                byAltitude[ft] = ac13;
            }
        }
        Assert.Equal(-1200, byAltitude.Keys.Min());
        for (int ft = -1200; ft < 30000; ft += 100)
        {
            Assert.True(byAltitude.ContainsKey(ft) && byAltitude.ContainsKey(ft + 100), $"missing {ft}");
            Assert.Equal(1, System.Numerics.BitOperations.PopCount((uint)(byAltitude[ft] ^ byAltitude[ft + 100])));
        }
    }

    [Fact]
    public void Replies_need_a_known_address()
    {
        const uint icao = 0xABC123;
        var df4 = ModeSEncoder.AltitudeReply(icao, 12500);
        Assert.Null(ModeSDecoder.TryDecode(df4));
        var m = ModeSDecoder.TryDecode(df4, isKnownAddress: a => a == icao)!;
        Assert.Equal(icao, m.Address);
        Assert.True(m.AddressFromParity);
        Assert.Equal(12500, m.AltitudeFt);

        var df5 = ModeSDecoder.TryDecode(ModeSEncoder.IdentityReply(icao, 7700, flightStatus: 2), isKnownAddress: a => a == icao)!;
        Assert.Equal(7700, df5.Squawk);
        Assert.True(df5.Alert);

        var df20 = ModeSDecoder.TryDecode(ModeSEncoder.CommBIdentification(icao, 9000, "TEST42"), isKnownAddress: a => a == icao)!;
        Assert.Equal("TEST42", df20.Callsign);
        Assert.Equal(9000, df20.AltitudeFt);

        var df11 = ModeSDecoder.TryDecode(ModeSEncoder.AllCall(icao, iid: 3))!;
        Assert.Equal(icao, df11.Address);
        Assert.Equal(3, df11.Iid);
    }

    [Fact]
    public void Cpr_encode_decode_round_trips_everywhere()
    {
        var rng = new Random(5);
        for (int k = 0; k < 2000; k++)
        {
            double lat = rng.NextDouble() * 170 - 85, lon = rng.NextDouble() * 360 - 180;
            var e = Cpr.Encode(lat, lon, odd: false);
            var o = Cpr.Encode(lat, lon, odd: true);
            if (Cpr.TryGlobalAirborne(e, o, oddIsNewest: true, out double la, out double lo))
            {
                Assert.True(AdsbGeo.DistanceNm(lat, lon, la, lo) < 0.05, $"{lat},{lon} -> {la},{lo}");
            }
            // Local decode against a reference 100 NM away
            var (rLat, rLon) = AdsbGeo.Offset(lat, lon, rng.NextDouble() * 360, 100);
            Cpr.Local(e, rLat, rLon, out la, out lo);
            Assert.True(AdsbGeo.DistanceNm(lat, lon, la, lo) < 0.05, $"local {lat},{lon} -> {la},{lo}");
            // Surface, reference 20 NM away
            var s = Cpr.Encode(lat, lon, odd: k % 2 == 1, surface: true);
            (rLat, rLon) = AdsbGeo.Offset(lat, lon, rng.NextDouble() * 360, 20);
            Cpr.Local(s, rLat, rLon, out la, out lo);
            Assert.True(AdsbGeo.DistanceNm(lat, lon, la, lo) < 0.02, $"surface {lat},{lon} -> {la},{lo}");
        }
    }

    public static IEnumerable<object[]> Rates() => new[] { 2e6, 2.4e6, 4e6, 8e6, 10e6 }.Select(r => new object[] { r });

    [Theory]
    [MemberData(nameof(Rates))]
    public void Demodulates_rendered_messages_at_any_rate(double rate)
    {
        var rng = new Random((int)(rate / 1000));
        var synth = new ModeSSignalSynth(rate, noiseRms: 3, seed: 11) { CarrierOffsetHz = 37_000 };
        var sent = new List<byte[]>();
        int samples = (int)(rate * 0.05); // 50 ms
        synth.Begin(samples);
        double t = 100 * rate / 1e6;
        while (t < samples - 200 * rate / 1e6)
        {
            uint icao = (uint)rng.Next(0x100000, 0xFFFFFF);
            byte[] msg = rng.Next(3) switch
            {
                0 => ModeSEncoder.Identification(icao, "T" + rng.Next(1000, 9999)),
                1 => ModeSEncoder.AirbornePosition(icao, rng.NextDouble() * 120 - 60, rng.NextDouble() * 340 - 170, rng.Next(0, 40000), rng.Next(2) == 0),
                _ => ModeSEncoder.AllCall(icao),
            };
            // Start at an arbitrary fractional sample, 12–40 dB above the noise
            synth.Add(msg, t + rng.NextDouble(), 15 + rng.NextDouble() * 80);
            sent.Add(msg);
            t += (130 + rng.Next(0, 200)) * rate / 1e6;
        }
        var iq = new byte[samples * 2];
        synth.End(iq);

        // Feed it in odd-sized pieces so messages straddle reads
        var demod = new ModeSDemodulator(rate);
        var got = new List<ModeSMessage>();
        int pos = 0;
        while (pos < iq.Length)
        {
            int len = Math.Min(iq.Length - pos, 2 * rng.Next(1000, 60000));
            demod.Process(iq.AsSpan(pos, len), got.Add);
            pos += len;
        }

        var gotHex = got.Select(m => m.Hex).ToHashSet();
        int missing = sent.Count(m => !gotHex.Contains(Convert.ToHexString(m)));
        _log.WriteLine($"{rate / 1e6} MSPS: sent {sent.Count}, decoded {got.Count}, missing {missing}, corrected {demod.Stats.Corrected}, preambles {demod.Stats.Preambles}, noise {demod.Stats.NoiseFloorDb:F1} dBFS");
        // At exactly 2 MSPS a message half a sample off the grid leaves the mid-bit samples with no information, so
        // a few are lost; 2.4 MSPS and up have no such phase
        int allowed = rate < 2.2e6 ? sent.Count / 10 : sent.Count / 50;
        Assert.True(missing <= allowed, $"missed {missing} of {sent.Count}");
        Assert.Equal(got.Count, gotHex.Count); // no duplicates
        Assert.All(got, m => Assert.Contains(m.Hex, sent.Select(Convert.ToHexString)));
    }

    [Theory]
    [InlineData(2e6)]
    [InlineData(8e6)]
    public void Noise_alone_decodes_nothing_that_survives_the_tracker(double rate)
    {
        var synth = new ModeSSignalSynth(rate, noiseRms: 6, seed: 3);
        var demod = new ModeSDemodulator(rate);
        var tracker = new AircraftTracker();
        demod.IsKnownAddress = tracker.IsKnownAddress;
        int chunk = (int)(rate / 10);
        var iq = new byte[chunk * 2];
        int raw = 0;
        for (int k = 0; k < 20; k++) // 2 s
        {
            synth.Begin(chunk);
            synth.End(iq);
            demod.Process(iq, m => { raw++; tracker.Process(m); });
        }
        _log.WriteLine($"{rate / 1e6} MSPS noise: {demod.Stats.Preambles} preambles, {raw} parity passes, {tracker.Aircraft.Count} aircraft");
        Assert.Empty(tracker.Aircraft);
    }

    [Theory]
    [InlineData(2.4e6)]
    [InlineData(8e6)]
    public void Simulated_traffic_is_tracked_where_it_is(double rate)
    {
        const double lat0 = 39.5, lon0 = -104.8;
        var sim = new AdsbFlightSimulator(rate, lat0, lon0, aircraft: 15, seed: 21);
        var demod = new ModeSDemodulator(rate);
        var tracker = new AircraftTracker(); // no reference: it must work one out
        demod.IsKnownAddress = tracker.IsKnownAddress;

        var iq = new byte[(int)(rate * 0.05) * 2];
        for (int k = 0; k < 300; k++) // 15 s
        {
            sim.Fill(iq);
            demod.Process(iq, m => tracker.Process(m));
        }

        _log.WriteLine($"messages {demod.Stats.Messages}, corrected {demod.Stats.Corrected}, aircraft {tracker.Aircraft.Count}, reference {tracker.Reference}");
        foreach (var s in sim.Aircraft)
        {
            var a = tracker.Find(s.Icao);
            Assert.NotNull(a);
            Assert.Equal(s.Callsign, a.Callsign);
            Assert.Equal((int)Math.Round(s.AltitudeFt / 25) * 25, a.AltitudeFt!.Value, 100.0);
            if (s.AdsB)
            {
                Assert.True(a.HasAdsb);
                Assert.Equal(s.Category, a.Category);
                Assert.NotNull(a.Lat);
                double err = AdsbGeo.DistanceNm(s.Lat, s.Lon, a.Lat!.Value, a.Lon!.Value);
                Assert.True(err < 1.0, $"{s.Callsign} position off by {err:F2} NM");
                Assert.Equal(s.GroundSpeedKt, a.GroundSpeedKt!.Value, 2.0);
            }
            else
            {
                Assert.False(a.HasAdsb);
                Assert.Equal(s.Squawk, a.Squawk);
            }
        }
        Assert.Contains(tracker.Aircraft, a => a.Category == "A7"); // the simulated helicopters
        Assert.Equal(sim.Aircraft.Count, tracker.Aircraft.Count);
        Assert.True(tracker.ReferenceIsEstimated);
        Assert.True(AdsbGeo.DistanceNm(lat0, lon0, tracker.Reference!.Value.Lat, tracker.Reference.Value.Lon) < 100);
    }

    [Fact]
    public void Tracker_rejects_a_position_jump()
    {
        var tracker = new AircraftTracker();
        tracker.SetReference(52.25, 3.9);
        const uint icao = 0x40621D;
        Message(ModeSEncoder.AirbornePosition(icao, 52.25, 3.9, 30000, odd: false), 0);
        Message(ModeSEncoder.AirbornePosition(icao, 52.26, 3.91, 30000, odd: true), 0.5);
        var a = tracker.Find(icao)!;
        Assert.Equal(52.26, a.Lat!.Value, 2);

        // 1 s later, 60 NM away: impossible
        var (jLat, jLon) = AdsbGeo.Offset(52.26, 3.91, 90, 60);
        Message(ModeSEncoder.AirbornePosition(icao, jLat, jLon, 30000, odd: false), 1.5);
        Assert.Equal(52.26, a.Lat!.Value, 2);
        Assert.Equal(1, a.RejectedPositions);

        void Message(byte[] bytes, double t)
        {
            var m = ModeSDecoder.TryDecode(bytes)!;
            m.TimeSeconds = t;
            tracker.Process(m);
        }
    }
}

/// <summary>The demodulator's speed. Run alone (<see cref="RealTimeCollection"/>): other tests' load would be measured too.</summary>
[Collection(nameof(RealTimeCollection))]
public class AdsbSpeedTests
{
    private readonly ITestOutputHelper _log;
    public AdsbSpeedTests(ITestOutputHelper log) => _log = log;

    [Theory]
    [InlineData(2.4e6)]
    [InlineData(4e6)]
    [InlineData(8e6)]
    public void Keeps_up_with_the_radio(double rate)
    {
        // Busy traffic plus noise for 5 s of signal; the demodulator must run several times faster than real time
        var sim = new AdsbFlightSimulator(rate, 40, -105, aircraft: 60, seed: 4);
        var chunks = new List<byte[]>();
        for (int k = 0; k < 100; k++) { var b = new byte[(int)(rate * 0.05) * 2]; sim.Fill(b); chunks.Add(b); }
        var demod = new ModeSDemodulator(rate);
        var tracker = new AircraftTracker();
        demod.IsKnownAddress = tracker.IsKnownAddress;
        demod.Process(chunks[0], m => tracker.Process(m)); // warm up
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int k = 1; k < chunks.Count; k++) demod.Process(chunks[k], m => tracker.Process(m));
        sw.Stop();
        double realTime = (chunks.Count - 1) * 0.05 / sw.Elapsed.TotalSeconds;
        _log.WriteLine($"{rate / 1e6} MSPS: {realTime:F1}x real time, {demod.Stats.Messages} messages, {demod.Stats.Preambles} preambles, {tracker.Aircraft.Count} aircraft");
        Assert.True(realTime > 3, $"only {realTime:F1}x real time");
    }
}
