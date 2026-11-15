using RadioSignal.Dsp;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// The FM noise meter: the noise it measures in the multiplex's guard band (15-19 kHz) predicts the hiss in the
/// demodulated audio at every frequency, in the sum and in the stereo difference, which is what the browser's Music
/// noise remover uses instead of guessing the noise from the music. Programme and pilot do not leak into it.
/// </summary>
public class FmNoiseMeterTests
{
    private const int ChannelRate = 312_500, AudioRate = 48_000;
    private readonly ITestOutputHelper _log;

    public FmNoiseMeterTests(ITestOutputHelper log) => _log = log;

    /// <summary>Two seconds of a stereo station (left 1 kHz, right 3 kHz, 10% pilot) plus complex Gaussian noise.</summary>
    private static ComplexF[] Channel(double noiseStdDev, bool stereo = true, int seed = 5)
    {
        var random = new Random(seed);
        var channel = new ComplexF[2 * ChannelRate];
        double phase = 0;
        for (int i = 0; i < channel.Length; i++)
        {
            double t = (double)i / ChannelRate;
            double left = 0.8 * Math.Sin(2 * Math.PI * 1_000 * t), right = 0.8 * Math.Sin(2 * Math.PI * 3_000 * t);
            double pilot = 2 * Math.PI * 19_000 * t;
            double multiplex = stereo
                ? 0.9 * ((left + right) / 2 + (left - right) / 2 * Math.Sin(2 * pilot)) + 0.1 * Math.Sin(pilot)
                : 0.9 * (left + right) / 2;
            phase += 2 * Math.PI * 75_000 * multiplex / ChannelRate;
            double u1 = 1 - random.NextDouble(), u2 = random.NextDouble();
            double r = noiseStdDev * Math.Sqrt(-2 * Math.Log(u1));
            channel[i] = new ComplexF((float)(30 * Math.Cos(phase) + r * Math.Cos(2 * Math.PI * u2)),
                                      (float)(30 * Math.Sin(phase) + r * Math.Sin(2 * Math.PI * u2)));
        }
        return channel;
    }

    private static (float[] Left, float[] Right) Demodulate(WfmDemodulator demodulator, ComplexF[] channel)
    {
        var left = new List<float>();
        var right = new List<float>();
        for (int pos = 0; pos < channel.Length; pos += 15_625)
        {
            int n = Math.Min(15_625, channel.Length - pos);
            var l = new float[demodulator.MaxAudioCount(n)];
            var r = new float[l.Length];
            int got = demodulator.Process(channel.AsSpan(pos, n), l, r);
            left.AddRange(l.AsSpan(0, got).ToArray());
            right.AddRange(r.AsSpan(0, got).ToArray());
        }
        return (left.ToArray(), right.ToArray());
    }

    /// <summary>One-sided density of <paramref name="x"/> between two frequencies (Welch, Hann, 50% overlap).</summary>
    private static double Density(float[] x, double fromHz, double toHz)
    {
        const int size = 1024;
        var window = Enumerable.Range(0, size).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / size)).ToArray();
        double windowPower = window.Sum(w => w * w);
        var fft = new System.Numerics.Complex[size];
        double sum = 0;
        int count = 0;
        for (int start = 0; start + size <= x.Length; start += size / 2)
        {
            for (int i = 0; i < size; i++)
                fft[i] = new System.Numerics.Complex(x[start + i] * window[i], 0);
            MathNet.Numerics.IntegralTransforms.Fourier.Forward(fft, MathNet.Numerics.IntegralTransforms.FourierOptions.NoScaling);
            for (int b = (int)Math.Ceiling(fromHz * size / AudioRate); b <= (int)(toHz * size / AudioRate); b++)
            {
                sum += 2 * (fft[b].Real * fft[b].Real + fft[b].Imaginary * fft[b].Imaginary) / (AudioRate * windowPower);
                count++;
            }
        }
        return sum / count;
    }

    /// <summary>What the model says the audio's density is over a band (the mean over it).</summary>
    private static double Predicted(double k, double fromHz, double toHz, bool difference, double width, double tau = 75e-6)
    {
        double sum = 0;
        int count = 0;
        for (double f = fromHz; f <= toHz; f += 10, count++)
        {
            double deemphasis = 1 / (1 + Math.Pow(2 * Math.PI * f * tau, 2));
            sum += (difference ? 2 * k * (38_000.0 * 38_000 + f * f) * width * width : k * f * f) * deemphasis;
        }
        return sum / count;
    }

    [Theory]
    [InlineData(3.0)]
    [InlineData(6.0)]
    public void MeasuredNoise_PredictsTheHissInTheSumAndTheDifference(double noiseStdDev)
    {
        var demodulator = new WfmDemodulator(ChannelRate, AudioRate);
        var (left, right) = Demodulate(demodulator, Channel(noiseStdDev));
        Assert.True(demodulator.IsStereo);
        double k = demodulator.NoiseDensity;
        Assert.False(double.IsNaN(k));

        // The last second, away from the tones (1 and 3 kHz) and their harmonics' main lobes
        int from = left.Length - AudioRate;
        var sum = new float[AudioRate];
        var difference = new float[AudioRate];
        for (int i = 0; i < AudioRate; i++)
        {
            sum[i] = 0.5f * (left[from + i] + right[from + i]);
            difference[i] = 0.5f * (left[from + i] - right[from + i]);
        }
        foreach (var (lo, hi) in new[] { (4_300.0, 5_700.0), (7_300.0, 8_700.0), (10_300.0, 13_700.0) })
        {
            double sumDb = 10 * Math.Log10(Density(sum, lo, hi) / Predicted(k, lo, hi, false, 1));
            double differenceDb = 10 * Math.Log10(Density(difference, lo, hi) / Predicted(k, lo, hi, true, demodulator.StereoWidth));
            _log.WriteLine($"σ {noiseStdDev}: {lo / 1000:F1}-{hi / 1000:F1} kHz: sum {sumDb:+0.0;-0.0} dB, difference {differenceDb:+0.0;-0.0} dB off the model");
            Assert.InRange(sumDb, -1.0, 1.0);
            Assert.InRange(differenceDb, -1.0, 1.0);
        }
    }

    [Fact]
    public void ProgrammeAndPilot_DoNotLeakIntoTheMeasurement()
    {
        var noisy = new WfmDemodulator(ChannelRate, AudioRate);
        Demodulate(noisy, Channel(3.0));
        var clean = new WfmDemodulator(ChannelRate, AudioRate);
        Demodulate(clean, Channel(0.01));
        _log.WriteLine($"k noisy {noisy.NoiseDensity:E2}, nearly clean {clean.NoiseDensity:E2} ({10 * Math.Log10(clean.NoiseDensity / noisy.NoiseDensity):F0} dB)");
        // 300× less noise power reads at least 40 dB lower: the loud programme and the pilot add nothing near that
        Assert.True(clean.NoiseDensity < noisy.NoiseDensity * 1e-4);
    }

    [Fact]
    public void Mono_MeasuresTheSameNoise()
    {
        var stereo = new WfmDemodulator(ChannelRate, AudioRate);
        Demodulate(stereo, Channel(3.0));
        var mono = new WfmDemodulator(ChannelRate, AudioRate);
        Demodulate(mono, Channel(3.0, stereo: false));
        Assert.InRange(10 * Math.Log10(mono.NoiseDensity / stereo.NoiseDensity), -1.0, 1.0);
    }
}
