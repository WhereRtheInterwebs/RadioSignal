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

    /// <summary>Gain of a one-pole de-emphasis network at <paramref name="hz"/>.</summary>
    private static double Deemphasis(double hz, double seconds = 75e-6) => 1 / Math.Sqrt(1 + Math.Pow(2 * Math.PI * hz * seconds, 2));

    private static ListeningPostOptions FastDetect => new() { DetectIntervalSeconds = 0.05 };

    /// <summary>Runs <paramref name="blocks"/> blocks of synthetic air through the engine; returns each station's audio from the last <paramref name="keepBlocks"/>.</summary>
    private static Dictionary<double, List<float>> RunBlocks(ListeningPostEngine engine, FmBandSynthesizer air, int blocks, int keepBlocks)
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
        var iq = new byte[BlockSamples * 2];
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
}
