using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RadioSignal.Dsp;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Every SIMD path (Vector256, Vector128, scalar) must match plain scalar loops: exactly for conversion, within float
/// rounding for sums. Each test runs the public dispatcher plus every width this CPU accelerates, so on an AVX2
/// machine the Vector128 path that ARM64 / Android uses is checked too.
/// </summary>
public class SimdKernelsTests
{
    private static IEnumerable<SimdPath> AcceleratedPaths()
    {
        yield return SimdPath.Scalar;
        if (Vector128.IsHardwareAccelerated) yield return SimdPath.Vector128;
        if (Vector256.IsHardwareAccelerated) yield return SimdPath.Vector256;
    }

    private static float SumMagnitudeSquared(ComplexF[] s, SimdPath p) => p switch
    {
        SimdPath.Vector256 => SimdKernels.SumMagnitudeSquared256(s),
        SimdPath.Vector128 => SimdKernels.SumMagnitudeSquared128(s),
        _ => SimdKernels.SumMagnitudeSquaredScalar(MemoryMarshal.Cast<ComplexF, float>(s.AsSpan()), 0, 0f),
    };

    private static ComplexF DotRealTaps(ComplexF[] s, float[] h, SimdPath p) => p switch
    {
        SimdPath.Vector256 => SimdKernels.DotRealTaps256(s, h),
        SimdPath.Vector128 => SimdKernels.DotRealTaps128(s, h),
        _ => SimdKernels.DotRealTapsScalar(s, h),
    };

    private static ComplexF DotComplexTaps(ComplexF[] s, float[] h, float[] hs, SimdPath p) => p switch
    {
        SimdPath.Vector256 => SimdKernels.DotComplexTaps256(s, h, hs),
        SimdPath.Vector128 => SimdKernels.DotComplexTaps128(s, h, hs),
        _ => SimdKernels.DotComplexTapsScalar(s, h, hs),
    };

    private static ComplexF[] RandomSamples(int n, int seed)
    {
        var rng = new Random(seed);
        var s = new ComplexF[n];
        for (int i = 0; i < n; i++) s[i] = new ComplexF((float)(rng.NextDouble() * 200 - 100), (float)(rng.NextDouble() * 200 - 100));
        return s;
    }

    private static void AssertClose(double expected, double actual)
    {
        double tol = 1e-4 * Math.Max(1.0, Math.Abs(expected));
        Assert.True(Math.Abs(expected - actual) <= tol, $"expected {expected}, got {actual}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(1000)]
    [InlineData(100_003)]
    public void ConvertFromHackRfBytes_MatchesScalarExactly(int samples)
    {
        var raw = new byte[samples * 2];
        new Random(samples).NextBytes(raw);
        foreach (var path in AcceleratedPaths())
            CheckConversion(raw, samples, path);
    }

    private static void CheckConversion(byte[] raw, int samples, SimdPath path)
    {
        var dst = new ComplexF[samples];
        ComplexF.ConvertFromHackRfBytes(raw, dst, removeDc: true, path);

        // Recover the DC offset the converter chose from the first sample, then check every sample exactly.
        float dcI = (sbyte)raw[0] - dst[0].Real;
        float dcQ = (sbyte)raw[1] - dst[0].Imag;
        for (int i = 0; i < samples; i++)
        {
            Assert.Equal((sbyte)raw[2 * i] - dcI, dst[i].Real);
            Assert.Equal((sbyte)raw[2 * i + 1] - dcQ, dst[i].Imag);
        }
    }

    [Fact]
    public void ConvertFromHackRfBytes_DoesNotWritePastSampleCount()
    {
        var raw = new byte[40]; // 20 samples
        var dst = new ComplexF[25];
        foreach (var path in AcceleratedPaths())
        {
            dst[20] = new ComplexF(7, 7);
            Assert.Equal(20, ComplexF.ConvertFromHackRfBytes(raw, dst, removeDc: true, path));
            Assert.Equal(new ComplexF(7, 7), dst[20]);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(40)]
    [InlineData(511)]
    public void SumMagnitudeSquared_MatchesScalar(int n)
    {
        var s = RandomSamples(n, n);
        double expected = 0;
        foreach (var c in s) expected += (double)c.Real * c.Real + (double)c.Imag * c.Imag;
        AssertClose(expected, SimdKernels.SumMagnitudeSquared(s));
        foreach (var path in AcceleratedPaths())
            AssertClose(expected, SumMagnitudeSquared(s, path));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(31)]
    [InlineData(511)]
    public void DotRealTaps_MatchesScalar(int n)
    {
        var s = RandomSamples(n, n);
        var rng = new Random(n + 1);
        var h = new float[n];
        var pairs = new float[2 * n];
        for (int k = 0; k < n; k++) { h[k] = (float)(rng.NextDouble() - 0.5); pairs[2 * k] = pairs[2 * k + 1] = h[k]; }

        double r = 0, q = 0;
        for (int k = 0; k < n; k++) { r += s[k].Real * (double)h[k]; q += s[k].Imag * (double)h[k]; }

        foreach (var got in AcceleratedPaths().Select(p => DotRealTaps(s, pairs, p)).Append(SimdKernels.DotRealTaps(s, pairs)))
        {
            AssertClose(r, got.Real);
            AssertClose(q, got.Imag);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(31)]
    [InlineData(511)]
    public void DotComplexTaps_MatchesScalar(int n)
    {
        var s = RandomSamples(n, n);
        var h = RandomSamples(n, n + 7);
        var flat = new float[2 * n];
        var swapped = new float[2 * n];
        for (int k = 0; k < n; k++)
        {
            flat[2 * k] = h[k].Real; flat[2 * k + 1] = h[k].Imag;
            swapped[2 * k] = h[k].Imag; swapped[2 * k + 1] = h[k].Real;
        }

        double r = 0, q = 0;
        for (int k = 0; k < n; k++)
        {
            r += (double)s[k].Real * h[k].Real - (double)s[k].Imag * h[k].Imag;
            q += (double)s[k].Real * h[k].Imag + (double)s[k].Imag * h[k].Real;
        }

        double tol = 1e-4 * Math.Max(1.0, n * 1e4); // magnitudes ~1e4 per term; cancellation leaves small sums
        foreach (var got in AcceleratedPaths().Select(p => DotComplexTaps(s, flat, swapped, p)).Append(SimdKernels.DotComplexTaps(s, flat, swapped)))
        {
            Assert.True(Math.Abs(r - got.Real) <= tol, $"real {r} vs {got.Real}");
            Assert.True(Math.Abs(q - got.Imag) <= tol, $"imag {q} vs {got.Imag}");
        }
    }

    [Fact]
    public void FirDecimator_OutputPhaseStaysAccurateDeepIntoLongBuffers()
    {
        // A tone at the offset mixes to DC. The output rotation is ω·centre; computed in single precision it lost
        // ~ulp(|ω·centre|) radians (≈1 rad by 1 s at 20 MSPS / 2.3 MHz) and the DC phase wandered late in the buffer.
        const int n = 4_000_000, m = 40;
        const double rate = 20e6, offset = 2_345_678.0;
        var input = new ComplexF[n];
        for (int i = 0; i < n; i++)
        {
            double ph = 2 * Math.PI * offset * i / rate;
            input[i] = new ComplexF((float)(50 * Math.Cos(ph)), (float)(50 * Math.Sin(ph)));
        }
        var output = new ComplexF[n / m];
        int count = new DecimatingFirFilter().Process(input, n, output, rate, 200e3, m, offset);
        var reference = output[100];
        foreach (int o in new[] { 1_000, 50_000, count / 2, count - 100 })
        {
            Assert.True(Math.Abs(output[o].Real - reference.Real) < 0.05 && Math.Abs(output[o].Imag - reference.Imag) < 0.05,
                $"out {o}: {output[o]} vs {reference}");
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(150_000.0)]
    public void FirDecimator_MatchesNaiveConvolution(double offsetHz)
    {
        const int n = 20_000, m = 40;
        const double rate = 20e6, bw = 200e3;
        var input = RandomSamples(n, 99);
        var fir = new DecimatingFirFilter();
        var output = new ComplexF[n / m];
        int count = fir.Process(input, n, output, rate, bw, m, offsetHz);
        Assert.Equal(n / m, count);

        // Same tap design as the filter: real low-pass shifted to the offset, then mixed back down per output.
        double cutoff = Math.Min(bw * 0.5, rate / m * 0.45);
        int numTaps = Math.Clamp((int)Math.Ceiling(3.3 * rate / Math.Max(15_000.0, bw * 0.35)), m * 3 + 1, 511) | 1;
        var taps = DecimatingFirFilter.DesignLowpassTaps(rate, cutoff, numTaps);
        int half = numTaps / 2;
        double omega = -2 * Math.PI * offsetHz / rate;
        bool shift = Math.Abs(offsetHz) > 1.0;

        foreach (int o in new[] { 0, 1, 5, count / 2, count - 2, count - 1 })
        {
            int c = o * m;
            double r = 0, q = 0;
            for (int k = 0; k < numTaps; k++)
            {
                int idx = c - half + k;
                if (idx < 0 || idx >= n) continue;
                double hr = taps[k], hi = 0;
                if (shift)
                {
                    float ph = (float)(omega * (k - half));
                    var (sn, cs) = MathF.SinCos(ph);
                    hr = taps[k] * cs; hi = taps[k] * sn;
                }
                r += input[idx].Real * hr - input[idx].Imag * hi;
                q += input[idx].Real * hi + input[idx].Imag * hr;
            }
            if (shift)
            {
                var (sn, cs) = MathF.SinCos((float)(omega * c));
                (r, q) = (r * cs - q * sn, r * sn + q * cs);
            }
            Assert.True(Math.Abs(r - output[o].Real) < 1e-3, $"out {o} real {r} vs {output[o].Real}");
            Assert.True(Math.Abs(q - output[o].Imag) < 1e-3, $"out {o} imag {q} vs {output[o].Imag}");
        }
    }
}
