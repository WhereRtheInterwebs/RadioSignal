using System.Runtime.Intrinsics;
using RadioSignal.Dsp;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// <see cref="FloatFft"/> must match a double-precision DFT on every SIMD path, and <see cref="FftChannelBank"/>
/// must deliver each channel as an ideal mix-filter-decimate would: an in-band tone comes out at its offset from
/// the channel centre with unit gain and the stream's own phase, other channels' signals are rejected, and chunking
/// the stream changes nothing.
/// </summary>
public class FftChannelBankTests
{
    private const double Rate = 20e6;
    private readonly ITestOutputHelper _log;

    public FftChannelBankTests(ITestOutputHelper log) => _log = log;

    public static IEnumerable<object[]> PathsAndSizes()
    {
        var paths = new List<SimdPath> { SimdPath.Scalar };
        if (Vector128.IsHardwareAccelerated) paths.Add(SimdPath.Vector128);
        if (Vector256.IsHardwareAccelerated) paths.Add(SimdPath.Vector256);
        foreach (var path in paths)
            foreach (int size in new[] { 4, 8, 16, 64, 1024 })
                yield return new object[] { path, size };
    }

    private static ComplexF[] RandomSamples(int n, int seed)
    {
        var rng = new Random(seed);
        var s = new ComplexF[n];
        for (int i = 0; i < n; i++) s[i] = new ComplexF((float)(rng.NextDouble() * 200 - 100), (float)(rng.NextDouble() * 200 - 100));
        return s;
    }

    /// <summary>amplitude · e^{j(2π·f·t/Rate + phase)} for t = 0 .. n − 1, added to <paramref name="into"/>.</summary>
    private static void AddTone(ComplexF[] into, double freqHz, double amplitude, double phase = 0.4)
    {
        for (int t = 0; t < into.Length; t++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * (freqHz * t / Rate % 1.0) + phase);
            into[t] = into[t] + new ComplexF((float)(amplitude * cos), (float)(amplitude * sin));
        }
    }

    private static List<ComplexF>[] Run(FftChannelBank bank, ComplexF[] input, params int[] chunkSizes)
    {
        var outputs = bank.Channels.Select(_ => new List<ComplexF>()).ToArray();
        int pos = 0, c = 0;
        while (pos < input.Length)
        {
            int n = Math.Min(chunkSizes[c++ % chunkSizes.Length], input.Length - pos);
            bank.Process(input.AsSpan(pos, n));
            for (int i = 0; i < outputs.Length; i++)
                outputs[i].AddRange(bank.Channels[i].Output.ToArray());
            pos += n;
        }
        return outputs;
    }

    private static double RmsDb(List<ComplexF> samples, int skip)
    {
        double sum = 0;
        for (int i = skip; i < samples.Count; i++)
            sum += samples[i].MagnitudeSquared;
        return 10 * Math.Log10(sum / (samples.Count - skip) + 1e-30);
    }

    [Theory]
    [MemberData(nameof(PathsAndSizes))]
    internal void Fft_MatchesDoublePrecisionDft(SimdPath path, int size)
    {
        var fft = new FloatFft(size);
        var input = RandomSamples(size, size);
        var forward = new ComplexF[size];
        var back = new ComplexF[size];
        fft.Transform(input, forward, inverse: false, path);
        fft.Transform(forward, back, inverse: true, path);

        double tolerance = 100 * size * 2e-6;
        for (int k = 0; k < size; k++)
        {
            double re = 0, im = 0;
            for (int n = 0; n < size; n++)
            {
                var (sin, cos) = Math.SinCos(-2 * Math.PI * ((long)k * n % size) / size);
                re += input[n].Real * cos - input[n].Imag * sin;
                im += input[n].Real * sin + input[n].Imag * cos;
            }
            Assert.True(Math.Abs(re - forward[k].Real) < tolerance, $"bin {k} real {re} vs {forward[k].Real}");
            Assert.True(Math.Abs(im - forward[k].Imag) < tolerance, $"bin {k} imag {im} vs {forward[k].Imag}");
            // The round trip is the input × size
            Assert.True(Math.Abs(input[k].Real - back[k].Real / size) < 1e-3, $"sample {k} real");
            Assert.True(Math.Abs(input[k].Imag - back[k].Imag / size) < 1e-3, $"sample {k} imag");
        }
    }

    [Fact]
    public void AutoBins_GiveAnFmStationRoomForItsTransitionBand()
    {
        var bank = new FftChannelBank(Rate, 4096);
        var channel = bank.AddChannel(-9.9e6, 200e3);
        Assert.Equal(64, channel.Bins);
        Assert.Equal(64, channel.Decimation);
        Assert.Equal(312_500.0, channel.OutputSampleRateHz, 6);
    }

    [Theory]
    [InlineData(0.0, 30_000.0, 2)]
    [InlineData(150_000.0, -70_000.0, 2)]
    [InlineData(-9_900_000.0, 30_000.0, 2)]   // 88.1 MHz with the radio on 98.0: between two bins
    [InlineData(9_900_000.0, -95_000.0, 2)]   // near the passband edge, at the top of the band
    [InlineData(-2_345_678.0, 12_345.0, 4)]
    public void InBandTone_ComesOutAtItsOffset_WithUnitGainAndStreamPhase(double channelHz, double toneOffsetHz, int overlap)
    {
        const double amplitude = 100, phase = 0.4;
        var input = new ComplexF[400_000];
        AddTone(input, channelHz + toneOffsetHz, amplitude, phase);

        var bank = new FftChannelBank(Rate, 4096, overlap);
        var channel = bank.AddChannel(channelHz, 200e3);
        var output = Run(bank, input, 131_072, 4_999)[0];
        Assert.True(output.Count >= input.Length / channel.Decimation - 2 * channel.Bins);

        // Output i is centred on stream sample i × decimation, and the filter has no phase delay
        double worst = 0;
        for (int i = channel.Bins; i < output.Count; i++)
        {
            double t = (double)i * channel.Decimation;
            var (sin, cos) = Math.SinCos(2 * Math.PI * (toneOffsetHz * t / Rate % 1.0) + phase);
            double error = Math.Sqrt(Math.Pow(output[i].Real - amplitude * cos, 2) + Math.Pow(output[i].Imag - amplitude * sin, 2));
            worst = Math.Max(worst, error / amplitude);
        }
        _log.WriteLine($"channel {channelHz / 1e3:F1} kHz, tone {toneOffsetHz / 1e3:+0.0;-0.0} kHz, overlap {overlap}: worst error {20 * Math.Log10(worst + 1e-12):F1} dB");
        Assert.True(worst < 3e-3, $"worst relative error {worst}");
    }

    [Theory]
    [InlineData(2, 200_000.0, -55.0)]   // the next FM channel's carrier
    [InlineData(2, 400_000.0, -70.0)]
    [InlineData(2, 5_000_000.0, -80.0)]
    [InlineData(4, 200_000.0, -55.0)]
    [InlineData(4, 400_000.0, -70.0)]
    public void OutOfBandTone_IsRejected(int overlap, double toneOffsetHz, double maxDb)
    {
        const double channelHz = -9.9e6 + 4 * 200e3;
        var input = new ComplexF[400_000];
        AddTone(input, channelHz + toneOffsetHz, 100);

        var bank = new FftChannelBank(Rate, 4096, overlap);
        var channel = bank.AddChannel(channelHz, 200e3);
        var output = Run(bank, input, 50_000)[0];

        double db = RmsDb(output, channel.Bins) - 40; // relative to the tone's own level (100 → 40 dB)
        _log.WriteLine($"overlap {overlap}, tone {toneOffsetHz / 1e3:F0} kHz from the channel centre: {db:F1} dB");
        Assert.True(db < maxDb, $"leakage {db:F1} dB");
    }

    [Fact]
    public void EachChannel_SeesOnlyItsOwnStation()
    {
        // Three stations on the US FM raster, one tone each, at different levels
        double[] stations = { -9.9e6, -9.7e6, 3.1e6 };
        double[] tones = { 10e3, -20e3, 40e3 };
        double[] amplitudes = { 20, 100, 5 };
        var input = new ComplexF[300_000];
        for (int s = 0; s < stations.Length; s++)
            AddTone(input, stations[s] + tones[s], amplitudes[s]);

        var bank = new FftChannelBank(Rate, 4096);
        foreach (double station in stations)
            bank.AddChannel(station, 200e3);
        var outputs = Run(bank, input, 100_000);

        for (int s = 0; s < stations.Length; s++)
        {
            var channel = bank.Channels[s];
            double worst = 0;
            for (int i = channel.Bins; i < outputs[s].Count; i++)
            {
                double t = (double)i * channel.Decimation;
                var (sin, cos) = Math.SinCos(2 * Math.PI * (tones[s] * t / Rate % 1.0) + 0.4);
                worst = Math.Max(worst, Math.Sqrt(Math.Pow(outputs[s][i].Real - amplitudes[s] * cos, 2) +
                                                  Math.Pow(outputs[s][i].Imag - amplitudes[s] * sin, 2)));
            }
            // The 100-amplitude neighbour 200 kHz away must stay well under the 20-amplitude station
            Assert.True(worst < 0.3, $"station {s}: worst error {worst}");
        }
    }

    [Fact]
    public void Chunking_DoesNotChangeTheOutput()
    {
        var input = RandomSamples(150_000, 3);
        var whole = new FftChannelBank(Rate, 4096);
        whole.AddChannel(-9.9e6, 200e3);
        whole.AddChannel(1.234e6, 12.5e3);
        var expected = Run(whole, input, input.Length);

        var chunked = new FftChannelBank(Rate, 4096);
        chunked.AddChannel(-9.9e6, 200e3);
        chunked.AddChannel(1.234e6, 12.5e3);
        var actual = Run(chunked, input, 1, 4_095, 4_097, 131_072, 7);

        for (int c = 0; c < expected.Length; c++)
            Assert.Equal(expected[c], actual[c]);
    }

    [Fact]
    public void Reset_StartsTheStreamAgain()
    {
        var input = RandomSamples(40_000, 5);
        var bank = new FftChannelBank(Rate, 4096);
        bank.AddChannel(150e3, 200e3);
        var first = Run(bank, input, 10_000);
        bank.Reset();
        Assert.Equal(0, bank.BlockCount);
        var second = Run(bank, input, 10_000);
        Assert.Equal(first[0], second[0]);
    }

    [Fact]
    public void AccumulatePower_PutsAToneInItsBin_AtItsAmplitudeSquared()
    {
        const int n = 4096;
        var bank = new FftChannelBank(Rate, n);
        int bin = 300; // bins above the centre frequency
        var input = new ComplexF[3 * n];
        AddTone(input, bin * bank.BinHz, 50);

        var power = new float[n];
        int blocks = 0;
        bank.SpectrumReady = (spectrum, block) =>
        {
            if (block == 0) return; // the first block starts in the zero prefix
            bank.AccumulatePower(spectrum, power);
            blocks++;
        };
        bank.Process(input);

        Assert.True(blocks >= 3);
        int peak = Array.IndexOf(power, power.Max());
        Assert.Equal(n / 2 + bin, peak);
        Assert.Equal(2500.0, power[peak] / blocks, 0);
        // The Hann window confines an on-bin tone to three bins
        Assert.True(power[peak + 3] / blocks < 1e-3);
    }
}
