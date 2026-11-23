using RadioSignal.Dsp;
using RadioSignal.Hardware;
using RadioSignal.ListeningPost;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// Listening Post's receive chain on synthetic air: the resampler and FM demodulator recover a tone at the right
/// level, the detector tells stations from one-sided or masked energy, and the engine finds every station in a
/// 20 MSPS band and hands out each one's own audio.
/// </summary>
public class ListeningPostTests
{
    private const double Rate = 20e6;
    private const int BlockSamples = 1_000_000; // 50 ms
    private readonly ITestOutputHelper _log;

    public ListeningPostTests(ITestOutputHelper log) => _log = log;

    /// <summary>Amplitude of the <paramref name="toneHz"/> component of <paramref name="samples"/>.</summary>
    private static double ToneAmplitude(ReadOnlySpan<float> samples, double toneHz, double sampleRateHz)
    {
        double re = 0, im = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * toneHz * i / sampleRateHz);
            re += samples[i] * cos;
            im += samples[i] * sin;
        }
        return 2 * Math.Sqrt(re * re + im * im) / samples.Length;
    }

    /// <summary>
    /// The tone's power over everything else in <paramref name="samples"/> (noise and distortion), in dB: how clean
    /// the audio is, which the tone's level alone does not say.
    /// </summary>
    private static double Sinad(ReadOnlySpan<float> samples, double toneHz, double sampleRateHz)
    {
        double re = 0, im = 0, total = 0, mean = 0;
        foreach (float s in samples)
            mean += s;
        mean /= samples.Length;
        for (int i = 0; i < samples.Length; i++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * toneHz * i / sampleRateHz);
            double x = samples[i] - mean;
            re += x * cos;
            im += x * sin;
            total += x * x;
        }
        double tone = 2 * (re * re + im * im) / samples.Length / samples.Length; // a sine's mean power, A²/2
        double rest = Math.Max(total / samples.Length - tone, 1e-12);
        return 10 * Math.Log10(tone / rest);
    }

    /// <summary>Gain of a one-pole de-emphasis network at <paramref name="hz"/>.</summary>
    private static double Deemphasis(double hz, double seconds = 75e-6) => 1 / Math.Sqrt(1 + Math.Pow(2 * Math.PI * hz * seconds, 2));

    private static ListeningPostOptions FastDetect => new() { DetectIntervalSeconds = 0.05 };

    /// <summary>Runs <paramref name="blocks"/> blocks of synthetic air through the engine; returns each station's audio from the last <paramref name="keepBlocks"/>.</summary>
    private static Dictionary<double, List<float>> RunBlocks(ListeningPostEngine engine, FmBandSynthesizer air, int blocks, int keepBlocks, int blockSamples = BlockSamples)
    {
        var audio = new Dictionary<double, List<float>>();
        int block = 0;
        ListeningPostEngine.AudioHandler handler = (station, samples, _) =>
        {
            if (block < blocks - keepBlocks)
                return;
            if (!audio.TryGetValue(station.FrequencyMHz, out var list))
                audio[station.FrequencyMHz] = list = new List<float>();
            list.AddRange(samples.ToArray());
        };
        engine.AudioReady += handler;
        var iq = new byte[blockSamples * 2];
        for (; block < blocks; block++)
        {
            air.Fill(iq);
            engine.ProcessBlock(iq);
        }
        engine.AudioReady -= handler;
        return audio;
    }

    [Fact]
    public void FastAtan2_IsCloseToAtan2_InEveryQuadrant()
    {
        double worst = 0;
        for (int i = 0; i < 20_000; i++)
        {
            double angle = -Math.PI + 2 * Math.PI * (i + 0.5) / 20_000;
            float radius = 0.01f + i % 97;
            float y = (float)(radius * Math.Sin(angle)), x = (float)(radius * Math.Cos(angle));
            worst = Math.Max(worst, Math.Abs(WfmDemodulator.FastAtan2(y, x) - Math.Atan2(y, x)));
        }
        _log.WriteLine($"worst error {worst:E2} rad");
        Assert.True(worst < 5e-5, $"worst error {worst}");
        Assert.Equal(0f, WfmDemodulator.FastAtan2(0f, 0f));
    }

    [Fact]
    public void Resampler_KeepsAudio_RejectsThePilot_AndIgnoresChunking()
    {
        const int inRate = 312_500, outRate = 48_000;
        var design = RationalResampler.CreateLowpass(inRate, 96, 625, 15_000, 19_000);

        float[] Tone(double hz) => Enumerable.Range(0, inRate / 5).Select(i => (float)Math.Sin(2 * Math.PI * hz * i / inRate)).ToArray();
        float[] Resample(float[] input, params int[] chunks)
        {
            var resampler = new RationalResampler(design);
            var all = new List<float>();
            int pos = 0, c = 0;
            while (pos < input.Length)
            {
                int n = Math.Min(chunks[c++ % chunks.Length], input.Length - pos);
                var buffer = new float[resampler.MaxOutputCount(n)];
                int got = resampler.Process(input.AsSpan(pos, n), buffer);
                all.AddRange(buffer.AsSpan(0, got).ToArray());
                pos += n;
            }
            return all.ToArray();
        }

        var audio = Resample(Tone(1_000), 16_000);
        Assert.InRange(audio.Length, outRate / 5 - 2, outRate / 5 + 2);
        Assert.Equal(1.0, ToneAmplitude(audio.AsSpan(4_800, 4_800), 1_000, outRate), 2);
        Assert.Equal(1.0, ToneAmplitude(Resample(Tone(14_000), 16_000).AsSpan(4_800, 4_800), 14_000, outRate), 1);

        var pilot = Resample(Tone(19_000), 16_000);
        double pilotDb = 20 * Math.Log10(pilot.Skip(4_800).Max(Math.Abs) + 1e-12);
        _log.WriteLine($"19 kHz pilot after resampling: {pilotDb:F1} dB");
        Assert.True(pilotDb < -50, $"pilot at {pilotDb:F1} dB");

        Assert.Equal(audio, Resample(Tone(1_000), 1, 311, 16_384, 7));
    }

    [Fact]
    public void Demodulator_RecoversTheTone_TheCarrierOffset_AndThePower()
    {
        const int rate = 312_500;
        const double toneHz = 1_000, deviationHz = 37_500, offsetHz = 2_000, amplitude = 30;
        var channel = new ComplexF[rate / 2];
        double phase = 0;
        for (int i = 0; i < channel.Length; i++)
        {
            phase += 2 * Math.PI * (offsetHz + deviationHz * Math.Sin(2 * Math.PI * toneHz * i / rate)) / rate;
            channel[i] = new ComplexF((float)(amplitude * Math.Cos(phase)), (float)(amplitude * Math.Sin(phase)));
        }

        var demodulator = new WfmDemodulator(rate);
        var audio = new List<float>();
        for (int pos = 0; pos < channel.Length; pos += 15_625)
        {
            var buffer = new float[demodulator.MaxAudioCount(15_625)];
            int got = demodulator.Process(channel.AsSpan(pos, 15_625), buffer);
            audio.AddRange(buffer.AsSpan(0, got).ToArray());
        }

        // Half deviation comes out at 0.5, less the de-emphasis at 1 kHz; the constant offset is not audio
        double expected = 0.5 * Deemphasis(toneHz);
        double measured = ToneAmplitude(audio.ToArray().AsSpan(audio.Count - 9_600), toneHz, 48_000);
        Assert.InRange(measured, expected * 0.98, expected * 1.02);
        Assert.InRange(audio.Skip(audio.Count - 9_600).Average(), -0.005, 0.005);
        Assert.InRange(demodulator.CarrierOffsetHz, offsetHz - 100, offsetHz + 100);
        Assert.Equal(amplitude * amplitude, demodulator.ChannelPower, 0);
        Assert.Equal(15_625, demodulator.Multiplex.Length);
    }

    [Fact]
    public void Detector_TurnsAwayOneSidedAndMaskedChannels()
    {
        const int n = 4096;
        double binHz = Rate / n;
        double[] offsets = Enumerable.Range(0, 10).Select(i => -900e3 + i * 200e3).ToArray();
        var detector = new StationDetector(Rate, n, offsets);
        int Bin(int channel) => n / 2 + (int)Math.Round(offsets[channel] / binHz);

        var power = new float[n];
        Array.Fill(power, 1f);
        for (int k = -15; k <= 15; k++)
        {
            power[Bin(1) + k] = 1000f;              // a station
            if (k < 0) power[Bin(2) + k] = 100f;    // its upper digital sideband: one side of the next channel only
            power[Bin(5) + k] = 100_000f;           // a very strong station
            power[Bin(6) + k] = 20f;                // its splatter: symmetric, but 37 dB down
            power[Bin(8) + k] = 5f;                 // too weak: 7 dB above the floor
        }

        Assert.Empty(detector.Update(power));
        Assert.Empty(detector.Update(power));
        Assert.Equal(new[] { 1, 5 }, detector.Update(power));
        Assert.Equal(0.0, detector.NoiseFloorDb, 1);
        Assert.Equal(30.0, detector.Channels[1].SnrDb, 0);
        Assert.True(detector.Channels[1].Active);
        Assert.False(detector.Channels[2].Found);
        Assert.False(detector.Channels[6].Found);
        Assert.False(detector.Channels[8].Found);

        // Off the air: inactive after three updates, but still a station; back at once when it returns
        var quiet = new float[n];
        Array.Fill(quiet, 1f);
        detector.Update(quiet);
        detector.Update(quiet);
        Assert.True(detector.Channels[1].Active);
        Assert.Empty(detector.Update(quiet));
        Assert.False(detector.Channels[1].Active);
        Assert.True(detector.Channels[1].Found);
        Assert.Empty(detector.Update(power));
        Assert.True(detector.Channels[1].Active);
    }

    [Fact]
    public void Engine_FindsEveryStation_AndGivesEachItsOwnAudio()
    {
        // The radio on 98.0 MHz: 88.1 sits at the very edge of the span, 97.9 next to the centre
        var air = new FmBandSynthesizer(Rate, new[]
        {
            new FmBandSynthesizer.Station(-9.9e6, 25, 400),
            new FmBandSynthesizer.Station(-0.1e6, 40, 1_000),
            new FmBandSynthesizer.Station(3.1e6, 12, 3_000),
        });
        var engine = new ListeningPostEngine(FastDetect);
        var found = new List<double>();
        engine.StationFound += s => found.Add(s.FrequencyMHz);
        int spectra = 0;
        engine.SpectrumUpdated += () => spectra++;

        var audio = RunBlocks(engine, air, blocks: 8, keepBlocks: 3);

        Assert.Equal(new[] { 88.1, 97.9, 101.1 }, engine.Stations.Select(s => s.FrequencyMHz).ToArray());
        Assert.Equal(3, found.Count);
        Assert.Equal(8, spectra);
        Assert.Equal(4096, engine.SpectrumDb.Length);

        (double MHz, double ToneHz)[] expected = { (88.1, 400), (97.9, 1_000), (101.1, 3_000) };
        foreach (var (mhz, toneHz) in expected)
        {
            var station = engine.Stations.Single(s => s.FrequencyMHz == mhz);
            var samples = audio[mhz].ToArray();
            Assert.InRange(samples.Length, 7_190, 7_210); // three 50 ms blocks at 48 kHz
            double level = (50e3 / 75e3) * Deemphasis(toneHz);
            double measured = ToneAmplitude(samples, toneHz, 48_000);
            _log.WriteLine($"{mhz} MHz: SNR {station.SnrDb:F1} dB, {toneHz} Hz tone at {measured:F3} (expected {level:F3}), carrier offset {station.CarrierOffsetHz:F0} Hz");
            Assert.InRange(measured, level * 0.95, level * 1.05);
            // Nothing of the other stations' tones
            foreach (var (_, otherHz) in expected.Where(e => e.MHz != mhz))
                Assert.True(ToneAmplitude(samples, otherHz, 48_000) < 0.02, $"{mhz} MHz carries the {otherHz} Hz tone");
            Assert.True(station.Active);
            Assert.True(station.SnrDb > 15);
            Assert.InRange(station.CarrierOffsetHz, -500, 500);
        }
    }

    [Fact]
    public void Engine_FindsNothing_InNoise()
    {
        var engine = new ListeningPostEngine(FastDetect);
        RunBlocks(engine, new FmBandSynthesizer(Rate, Array.Empty<FmBandSynthesizer.Station>()), blocks: 8, keepBlocks: 0);
        Assert.Empty(engine.Stations);
        Assert.All(engine.Detector.Channels, c => Assert.True(c.SnrDb < 6, $"{c.OffsetHz} Hz at {c.SnrDb:F1} dB"));
    }

    [Fact]
    public void Engine_SquelchesAStationThatLeavesTheAir_AndKeepsItsRow()
    {
        var engine = new ListeningPostEngine(FastDetect);
        RunBlocks(engine, new FmBandSynthesizer(Rate, new[] { new FmBandSynthesizer.Station(3.1e6, 30, 1_000) }), blocks: 5, keepBlocks: 0);
        var station = Assert.Single(engine.Stations);
        Assert.True(station.Active);

        var silence = RunBlocks(engine, new FmBandSynthesizer(Rate, Array.Empty<FmBandSynthesizer.Station>(), seed: 2), blocks: 5, keepBlocks: 1);
        Assert.Same(station, Assert.Single(engine.Stations));
        Assert.False(station.Active);
        Assert.NotEmpty(silence[101.1]);
        Assert.All(silence[101.1], sample => Assert.Equal(0f, sample));

        // With the squelch off, the noise comes through
        station.AutoSquelch = false;
        var noise = RunBlocks(engine, new FmBandSynthesizer(Rate, Array.Empty<FmBandSynthesizer.Station>(), seed: 3), blocks: 1, keepBlocks: 1);
        Assert.Contains(noise[101.1], sample => sample != 0f);
    }

    private sealed class SynthStream : IRadioRxStream
    {
        private readonly FmBandSynthesizer _air;
        private readonly CancellationTokenSource _stop;
        private int _reads;

        public SynthStream(FmBandSynthesizer air, CancellationTokenSource stop)
        {
            _air = air;
            _stop = stop;
        }

        public void Read(byte[] buffer)
        {
            _air.Fill(buffer);
            if (++_reads == 6)
                _stop.Cancel(); // the sixth block is read but not processed
        }

        public long DroppedTransfers => _reads >= 3 ? 2 : 0;
        public double RingFill => 0;
        public RxTransferLog? TransferLog => null;
        public void Dispose() { }
    }

    [Fact]
    public void Run_ReadsTheStream_UntilCancelled_AndCountsDrops()
    {
        using var stop = new CancellationTokenSource();
        var stream = new SynthStream(new FmBandSynthesizer(Rate, new[] { new FmBandSynthesizer.Station(-2.9e6, 30, 1_000) }), stop);
        var engine = new ListeningPostEngine(FastDetect);

        engine.Run(stream, stop.Token, BlockSamples);

        Assert.Equal(95.1, Assert.Single(engine.Stations).FrequencyMHz);
        Assert.Equal(2, engine.DroppedTransfers);
        Assert.True(engine.Load > 0);
    }

    // ---- Voice bands ----

    [Theory]
    [InlineData("air", new[] { 118.0, 121.5, 121.525, 136.975 })]
    [InlineData("marine", new[] { 156.0, 156.8, 156.825, 162.55 })]
    [InlineData("frs", new[] { 462.55, 462.5625, 462.575, 467.725 })]
    [InlineData("cb", new[] { 26.965, 27.005, 27.015, 27.405 })]
    [InlineData("2m", new[] { 145.11, 146.52, 146.535, 147.99 })]
    [InlineData("murs", new[] { 151.82, 151.88, 154.57, 154.6 })]
    [InlineData("rail", new[] { 160.215, 160.8, 160.815, 161.565 })]
    [InlineData("70cm", new[] { 442.0, 446.0, 446.025, 449.9875 })]
    public void Engine_FindsTheVoiceChannelsOfABand_AndDemodulatesEachInItsOwnMode(string bandId, double[] channelsMHz)
    {
        var band = ListeningPostBand.Find(bandId)!;
        var options = band.Options;
        double rate = options.SampleRateMHz * 1e6;
        int blockSamples = (int)(rate * 0.05);
        bool am = options.Modulation == ListeningPostModulation.Am;
        double[] tones = { 500, 800, 1_200, 2_000 };
        // The band's edges, and neighbours a channel apart at different strengths
        double[] amplitudes = { 10, 30, 12, 20 };
        var air = new FmBandSynthesizer(rate, channelsMHz.Select((mhz, k) => am
            ? new FmBandSynthesizer.Station((mhz - options.CenterFrequencyMHz) * 1e6, amplitudes[k], tones[k], AmDepth: 0.5)
            : new FmBandSynthesizer.Station((mhz - options.CenterFrequencyMHz) * 1e6, amplitudes[k], tones[k], options.DeviationKHz * 1e3 * 0.6)));
        var engine = new ListeningPostEngine(options);

        var audio = RunBlocks(engine, air, blocks: 12, keepBlocks: 3, blockSamples);

        Assert.Equal(channelsMHz, engine.Stations.Select(s => s.FrequencyMHz).ToArray());
        double depth = am ? 0.5 : 0.6;
        for (int k = 0; k < channelsMHz.Length; k++)
        {
            var station = engine.Stations[k];
            var samples = audio[station.FrequencyMHz].ToArray();
            double measured = ToneAmplitude(samples, tones[k], 48_000);
            _log.WriteLine($"{ListeningPostBand.FormatMHz(station.FrequencyMHz)} MHz {band.Mode}: SNR {station.SnrDb:F1} dB, " +
                           $"{tones[k]} Hz at {measured:F3} (sent {depth:F3}), SINAD {Sinad(samples, tones[k], 48_000):F1} dB, offset {station.CarrierOffsetHz:F0} Hz");
        }
        for (int k = 0; k < channelsMHz.Length; k++)
        {
            var station = engine.Stations[k];
            var samples = audio[station.FrequencyMHz].ToArray();
            Assert.InRange(samples.Length, 7_150, 7_250); // three 50 ms blocks at 48 kHz
            // The voice high-pass (2nd order at 300 Hz) takes a little off the lowest tone
            double level = depth / Math.Sqrt(1 + Math.Pow(300.0 / tones[k], 4));
            double measured = ToneAmplitude(samples, tones[k], 48_000);
            Assert.InRange(measured, level * 0.95, level * 1.05);
            Assert.False(station.Stereo);
            Assert.True(station.Active);
            for (int j = 0; j < channelsMHz.Length; j++)
            {
                if (j != k)
                    Assert.True(ToneAmplitude(samples, tones[j], 48_000) < 0.03, $"{station.FrequencyMHz} MHz carries the {tones[j]} Hz tone");
            }
        }
    }

    /// <summary>A voice band's options with every channel found by power, however weak: only the squelch decides.</summary>
    private static ListeningPostEngine EveryChannelFound(ListeningPostOptions options)
    {
        var engine = new ListeningPostEngine(options);
        engine.Detector.OnSnrDb = -100;
        engine.Detector.ConfirmUpdates = 1;
        return engine;
    }

    [Theory]
    [InlineData("air")]
    [InlineData("marine")]
    [InlineData("frs")]
    [InlineData("cb")]
    [InlineData("2m")]
    [InlineData("rail")]
    [InlineData("70cm")]
    public void Squelch_StaysShutOnNoise_AndListsAChannelOnlyOnceItIsHeardClearly(string bandId)
    {
        // Real noise and interference on the radio put power in channels that carry nothing to hear: played, it is
        // static. Here every channel is found by power on air with only noise, plus one clear signal.
        var options = ListeningPostBand.Find(bandId)!.Options;
        double rate = options.SampleRateMHz * 1e6;
        bool am = options.Modulation == ListeningPostModulation.Am;
        var channels = ListeningPostEngine.ChannelList(options);
        double mhz = channels[channels.Count / 3];
        // About 17 dB over the noise in the channel: weak, but clear enough to hear
        var signal = am
            ? new FmBandSynthesizer.Station((mhz - options.CenterFrequencyMHz) * 1e6, 1.0, 1_000, AmDepth: 0.5)
            : new FmBandSynthesizer.Station((mhz - options.CenterFrequencyMHz) * 1e6, 1.0, 1_000, options.DeviationKHz * 1e3 * 0.6);
        var engine = EveryChannelFound(options);
        var found = new List<double>();
        engine.StationFound += s => found.Add(s.FrequencyMHz);

        var audio = RunBlocks(engine, new FmBandSynthesizer(rate, new[] { signal }), blocks: 12, keepBlocks: 3, (int)(rate * 0.05));

        int foundByPower = engine.Detector.Channels.Count(c => c.Found);
        _log.WriteLine($"{bandId}: {foundByPower} channels found by power, listed: {string.Join(", ", found)}");
        Assert.True(foundByPower > 10);
        Assert.Equal(new[] { mhz }, found);
        var station = Assert.Single(engine.Stations);
        Assert.True(station.Active);
        double sinad = Sinad(audio[mhz].ToArray(), 1_000, 48_000);
        _log.WriteLine($"  {mhz} MHz: noise index {station.NoiseIndex:F4}, SINAD {sinad:F1} dB");
        Assert.True(sinad > 8, $"SINAD {sinad:F1} dB");
    }

    [Theory]
    [InlineData("air")]
    [InlineData("marine")]
    [InlineData("2m")]
    [InlineData("rail")]
    [InlineData("70cm")]
    public void Squelch_ClosesWhenTheTransmissionEnds_AndTheRowStays(string bandId)
    {
        var options = ListeningPostBand.Find(bandId)!.Options;
        double rate = options.SampleRateMHz * 1e6;
        int blockSamples = (int)(rate * 0.05);
        double mhz = ListeningPostEngine.ChannelList(options)[40];
        var station = options.Modulation == ListeningPostModulation.Am
            ? new FmBandSynthesizer.Station((mhz - options.CenterFrequencyMHz) * 1e6, 8, 700, AmDepth: 0.6)
            : new FmBandSynthesizer.Station((mhz - options.CenterFrequencyMHz) * 1e6, 8, 700, options.DeviationKHz * 1e3 * 0.6);
        var talking = new FmBandSynthesizer(rate, new[] { station });
        var quiet = new FmBandSynthesizer(rate, Array.Empty<FmBandSynthesizer.Station>(), seed: 7);
        var engine = new ListeningPostEngine(options);
        var iq = new byte[blockSamples * 2];
        for (int b = 0; b < 10; b++) { talking.Fill(iq); engine.ProcessBlock(iq); }
        var heard = Assert.Single(engine.Stations);
        Assert.True(heard.Active);

        float loudest = 0;
        engine.AudioReady += (_, left, _) => { foreach (float x in left) loudest = Math.Max(loudest, Math.Abs(x)); };
        quiet.Fill(iq);
        engine.ProcessBlock(iq); // the squelch shuts within this block
        loudest = 0;
        for (int b = 0; b < 5; b++) { quiet.Fill(iq); engine.ProcessBlock(iq); }

        Assert.Same(heard, Assert.Single(engine.Stations));
        Assert.False(heard.Active);
        Assert.Equal(0f, loudest);
    }

    [Fact]
    public void TuningError_IsMeasuredOnFmStations_AndCorrectedByTuningHigher()
    {
        // A radio 12 ppm low: every station arrives 12 Hz per MHz above its channel
        const double ppm = 12;
        double[] stations = { 89.3, 93.1, 97.5, 101.9, 106.3 };
        var air = new FmBandSynthesizer(Rate, stations.Select((mhz, k) =>
            new FmBandSynthesizer.Station((mhz - 98.0) * 1e6 + ppm * mhz, 25, 400 + 200 * k)));
        var engine = new ListeningPostEngine(FastDetect);
        RunBlocks(engine, air, blocks: 30, keepBlocks: 1);

        double? measured = TuningErrorEstimator.EstimatePpm(engine.Stations);
        _log.WriteLine($"measured {measured:F2} ppm; offsets {string.Join(", ", engine.Stations.Select(s => $"{s.FrequencyMHz}: {s.CarrierOffsetHz:F0} Hz"))}");
        Assert.NotNull(measured);
        Assert.InRange(measured!.Value, ppm - 0.5, ppm + 0.5);
        // Tuning 12 ppm higher puts a 462.5625 MHz walkie-talkie back on its channel: 5.6 kHz it would otherwise miss by
        Assert.Equal(462.5625 * 12e-6, TuningErrorEstimator.CorrectedTuningMHz(462.5625, 12) - 462.5625, 9);

        // Too few strong stations, or ones that disagree, give no estimate
        Assert.Null(TuningErrorEstimator.EstimatePpm(engine.Stations.Take(2)));
    }

    [Fact]
    public void Bands_FitEveryChannel_InTheirCapture()
    {
        foreach (var band in ListeningPostBand.All)
        {
            var engine = new ListeningPostEngine(band.Options);
            int named = ListeningPostEngine.ChannelList(band.Options).Count;
            _log.WriteLine($"{band.Name}: {engine.Detector.Channels.Count} of {named} channels");
            Assert.Equal(named, engine.Detector.Channels.Count);
            Assert.True(band.Options.FilterBandwidthMHz <= band.Options.SampleRateMHz);
        }
    }

    [Fact]
    public void Bands_CanDemodulateEveryChannel()
    {
        // Every channel found at once: each gets its channel and demodulator, which throws if the channel is too
        // narrow for the band's audio
        foreach (var band in ListeningPostBand.All)
        {
            var options = band.Options;
            var engine = EveryChannelFound(options);
            engine.Detector.PeakOnlyWithinHz = 0; // else only the strongest of neighbouring SSB steps is found
            var noise = new FmBandSynthesizer(options.SampleRateMHz * 1e6, Array.Empty<FmBandSynthesizer.Station>());
            var iq = new byte[(int)(options.SampleRateMHz * 1e6 * options.DetectIntervalSeconds) * 2 + 2];
            noise.Fill(iq);
            engine.ProcessBlock(iq);
            noise.Fill(iq);
            engine.ProcessBlock(iq);
            Assert.Equal(engine.Detector.Channels.Count, engine.Detector.Channels.Count(c => c.Found));
        }
    }

    [Theory]
    [InlineData(NarrowbandDemodulator.Mode.Usb)]
    [InlineData(NarrowbandDemodulator.Mode.Lsb)]
    public void Ssb_RecoversItsOwnSideband_AndRejectsTheOther(NarrowbandDemodulator.Mode mode)
    {
        // The channel is centred on the sideband (1.5 kHz above the dial for USB, below for LSB). A 1 kHz tone sent
        // on the right sideband sits 1 kHz from the dial on that side; a 2 kHz tone on the wrong side, the other.
        const double rate = 15_625;
        double sign = mode == NarrowbandDemodulator.Mode.Usb ? 1 : -1;
        double wanted = sign * (1_000 - NarrowbandDemodulator.SidebandCentreHz);
        double unwanted = sign * (-2_000 - NarrowbandDemodulator.SidebandCentreHz);
        var demodulator = new NarrowbandDemodulator(rate, mode);
        int n = (int)rate; // a second, in 50 ms calls
        var channel = new ComplexF[n];
        var random = new Random(3);
        for (int i = 0; i < n; i++)
        {
            double t = i / rate;
            // Speech comes and goes: the first 100 ms is silence, so the squelch finds the noise floor
            double on = t < 0.1 ? 0 : 1;
            channel[i] = new ComplexF(
                (float)(on * (Math.Cos(2 * Math.PI * wanted * t) + Math.Cos(2 * Math.PI * unwanted * t)) + 0.01 * (random.NextDouble() - 0.5)),
                (float)(on * (Math.Sin(2 * Math.PI * wanted * t) + Math.Sin(2 * Math.PI * unwanted * t)) + 0.01 * (random.NextDouble() - 0.5)));
        }
        var audio = new List<float>();
        int step = (int)(rate * 0.05);
        for (int start = 0; start + step <= n; start += step)
        {
            var output = new float[demodulator.MaxAudioCount(step)];
            int count = demodulator.Process(channel.AsSpan(start, step), output);
            audio.AddRange(output.Take(count));
        }
        var tail = audio.Skip(audio.Count / 2).ToArray();
        double kept = ToneAmplitude(tail, 1_000, 48_000), leaked = ToneAmplitude(tail, 2_000, 48_000);
        _log.WriteLine($"{mode}: 1 kHz at {kept:F3}, the other sideband's 2 kHz at {leaked:F4}, noise index {demodulator.NoiseIndex:F4}");
        Assert.True(demodulator.HasOpened);
        Assert.True(demodulator.SquelchOpen);
        Assert.True(double.IsNaN(demodulator.CarrierOffsetHz));
        Assert.True(kept > 0.3, $"1 kHz at {kept:F3}");
        Assert.True(leaked < kept / 100, $"the other sideband at {leaked:F4}"); // 40 dB down
    }

    [Fact]
    public void Ssb_StaysShutOnAToneThatNeverStops()
    {
        // A steady carrier in an SSB channel (a birdie, the radio's own spurs) has no gaps: never heard as a station
        const double rate = 15_625;
        var demodulator = new NarrowbandDemodulator(rate, NarrowbandDemodulator.Mode.Usb);
        var channel = new ComplexF[(int)(rate * 0.05)];
        double phase = 0;
        for (int call = 0; call < 40; call++)
        {
            for (int i = 0; i < channel.Length; i++, phase += 2 * Math.PI * 300 / rate)
                channel[i] = new ComplexF((float)Math.Cos(phase), (float)Math.Sin(phase));
            demodulator.Measure(channel);
        }
        Assert.False(demodulator.HasOpened);
    }

    [Theory]
    [InlineData("10m", new[] { 29.52, 29.54, 29.6, 29.68 })]
    [InlineData("6m", new[] { 52.525, 52.54, 53.0, 53.98 })]
    [InlineData("125cm", new[] { 223.42, 223.5, 224.5, 224.98 })]
    [InlineData("lowband", new[] { 30.02, 39.5, 39.52, 48.74 })]
    [InlineData("milair", new[] { 233.025, 243.0, 243.025, 252.975 })]
    [InlineData("uhf", new[] { 450.025, 461.0, 461.0125, 469.975 })]
    [InlineData("33cm", new[] { 927.0125, 927.5, 927.5125, 927.9875 })]
    [InlineData("mw", new[] { 0.53, 1.01, 1.02, 1.7 })]
    [InlineData("sw", new[] { 2.3, 6.07, 9.58, 19.02 })]
    public void NewBands_FindTheirChannels_AndDemodulateEachOnItsOwn(string bandId, double[] channelsMHz) =>
        Engine_FindsTheVoiceChannelsOfABand_AndDemodulatesEachInItsOwnMode(bandId, channelsMHz);

    [Theory]
    [InlineData("hf", new[] { 2.182, 5.598, 8.891, 17.946 })]
    [InlineData("cbssb", new[] { 26.965, 27.365, 27.385, 27.405 })]
    [InlineData("hfham", new[] { 3.85, 7.2, 14.25, 21.3 })]
    public void SsbBands_FindTheirChannels_AndPlayEachOnItsSideband(string bandId, double[] channelsMHz)
    {
        var options = ListeningPostBand.Find(bandId)!.Options;
        double rate = options.SampleRateMHz * 1e6;
        // Each station is speech-like: three tones from just past the 300 Hz edge up to about 2 kHz, swelling and
        // fading twice a second (a tone that never stops is taken for interference). Each has its own three.
        double[][] tones = Enumerable.Range(0, channelsMHz.Length)
            .Select(k => new[] { 400.0 + 70 * k, 1_100.0 + 70 * k, 1_900.0 + 70 * k }).ToArray();
        var air = new FmBandSynthesizer(rate, channelsMHz.SelectMany((mhz, k) =>
        {
            double side = ListeningPostEngine.ModulationAt(options, mhz) == ListeningPostModulation.Usb ? 1 : -1;
            return tones[k].Select(tone => new FmBandSynthesizer.Station((mhz - options.CenterFrequencyMHz) * 1e6 + side * tone, 10, 2, AmDepth: 1.0));
        }));
        var engine = new ListeningPostEngine(options);

        var audio = RunBlocks(engine, air, blocks: 24, keepBlocks: 10, (int)(rate * 0.05));

        Assert.Equal(channelsMHz, engine.Stations.Select(s => s.FrequencyMHz).ToArray());
        for (int k = 0; k < channelsMHz.Length; k++)
        {
            var samples = audio[channelsMHz[k]].ToArray();
            double own = tones[k].Min(tone => ToneAmplitude(samples, tone, 48_000));
            _log.WriteLine($"{channelsMHz[k]} MHz {ListeningPostEngine.ModulationAt(options, channelsMHz[k])}: weakest own tone at {own:F3}");
            Assert.True(own > 0.05, $"{channelsMHz[k]} MHz: weakest own tone at {own:F3}");
            for (int j = 0; j < channelsMHz.Length; j++)
            {
                if (j == k)
                    continue;
                foreach (double tone in tones[j])
                    Assert.True(ToneAmplitude(samples, tone, 48_000) < own / 10, $"{channelsMHz[k]} MHz carries the {tone} Hz tone");
            }
        }
    }
}
