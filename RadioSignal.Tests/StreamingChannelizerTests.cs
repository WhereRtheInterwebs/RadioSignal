using RadioSignal.Dsp;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The streaming channelizer must give the same output however the stream is chunked, match the one-shot
/// <see cref="DecimatingFirFilter"/> away from the end of the buffer, and keep the mixer phase continuous across
/// chunk boundaries.
/// </summary>
public class StreamingChannelizerTests
{
    private const double Rate = 20e6, Bandwidth = 200e3;
    private const int M = 16;

    private static ComplexF[] RandomSamples(int n, int seed)
    {
        var rng = new Random(seed);
        var s = new ComplexF[n];
        for (int i = 0; i < n; i++) s[i] = new ComplexF((float)(rng.NextDouble() * 200 - 100), (float)(rng.NextDouble() * 200 - 100));
        return s;
    }

    /// <summary>Feeds <paramref name="input"/> in chunks cycling through <paramref name="chunkSizes"/>.</summary>
    private static List<ComplexF> Stream(StreamingChannelizer ch, ComplexF[] input, params int[] chunkSizes)
    {
        var all = new List<ComplexF>();
        int pos = 0, c = 0;
        while (pos < input.Length)
        {
            int n = Math.Min(chunkSizes[c++ % chunkSizes.Length], input.Length - pos);
            var outBuf = new ComplexF[ch.MaxOutputCount(n)];
            int got = ch.Process(input.AsSpan(pos, n), outBuf);
            all.AddRange(outBuf.AsSpan(0, got).ToArray());
            pos += n;
        }
        return all;
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(150_000.0)]
    [InlineData(-2_345_678.0)]
    public void MatchesOneShotFilter_AwayFromTheEnd(double offsetHz)
    {
        const int n = 200_000;
        var input = RandomSamples(n, 1);
        var oneShot = new ComplexF[n / M];
        int expectedCount = new DecimatingFirFilter().Process(input, n, oneShot, Rate, Bandwidth, M, offsetHz);

        var ch = new StreamingChannelizer(Rate, Bandwidth, M, offsetHz);
        var streamed = Stream(ch, input, 131_072); // the probe's 256 KB USB transfers
        // The one-shot filter truncates its last windows at the buffer end; the stream waits for more input instead
        int tail = (ch.TapCount / 2 + M - 1) / M;
        Assert.True(streamed.Count >= expectedCount - tail);
        for (int i = 0; i < expectedCount - tail; i++)
        {
            Assert.True(Math.Abs(oneShot[i].Real - streamed[i].Real) < 2e-3, $"out {i} real {oneShot[i].Real} vs {streamed[i].Real}");
            Assert.True(Math.Abs(oneShot[i].Imag - streamed[i].Imag) < 2e-3, $"out {i} imag {oneShot[i].Imag} vs {streamed[i].Imag}");
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(150_000.0)]
    [InlineData(-2_345_678.0)]
    public void MatchesDoublePrecisionConvolution(double offsetHz)
    {
        // Mix-then-filter in double precision: y[o] = Σ_k x[c−half+k]·e^{jω(c−half+k)}·h[k], c = o·M, zeros before 0
        const int n = 200_000;
        var input = RandomSamples(n, 8);
        var ch = new StreamingChannelizer(Rate, Bandwidth, M, offsetHz);
        var streamed = Stream(ch, input, 131_072, 4_999);
        double omega = -2 * Math.PI * offsetHz / Rate;
        bool shift = Math.Abs(offsetHz) > 1.0;
        int half = ch.TapCount / 2;

        foreach (int o in new[] { 0, 1, 2, 17, 1000, 5510, 8191, 8192, streamed.Count / 2, streamed.Count - 1 })
        {
            long c = (long)o * M;
            double r = 0, q = 0;
            for (int k = 0; k < ch.TapCount; k++)
            {
                long idx = c - half + k;
                if (idx < 0) continue;
                double xr = input[idx].Real, xi = input[idx].Imag;
                if (shift)
                {
                    double ph = omega * idx;
                    (xr, xi) = (xr * Math.Cos(ph) - xi * Math.Sin(ph), xr * Math.Sin(ph) + xi * Math.Cos(ph));
                }
                r += xr * ch.Taps[k];
                q += xi * ch.Taps[k];
            }
            Assert.True(Math.Abs(r - streamed[o].Real) < 1e-3, $"out {o} real {r} vs {streamed[o].Real}");
            Assert.True(Math.Abs(q - streamed[o].Imag) < 1e-3, $"out {o} imag {q} vs {streamed[o].Imag}");
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(150_000.0)]
    public void OutputDoesNotDependOnChunking(double offsetHz)
    {
        var input = RandomSamples(150_000, 2);
        var reference = Stream(new StreamingChannelizer(Rate, Bandwidth, M, offsetHz), input, input.Length);
        foreach (var chunks in new[] { new[] { 1 }, new[] { 7 }, new[] { 15, 16, 17 }, new[] { 1000 }, new[] { 4096, 3, 100_000 } })
        {
            var streamed = Stream(new StreamingChannelizer(Rate, Bandwidth, M, offsetHz), input, chunks);
            Assert.Equal(reference.Count, streamed.Count);
            for (int i = 0; i < reference.Count; i++)
            {
                // Only the per-call phase base differs (reduced once per call), so allow float rounding
                Assert.True(Math.Abs(reference[i].Real - streamed[i].Real) < 1e-3 && Math.Abs(reference[i].Imag - streamed[i].Imag) < 1e-3,
                    $"chunks [{string.Join(",", chunks)}] out {i}: {reference[i]} vs {streamed[i]}");
            }
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(150_000.0)]
    public void ArrayOverload_MatchesSpanOverload(double offsetHz)
    {
        var input = RandomSamples(150_000, 9);
        var viaSpans = Stream(new StreamingChannelizer(Rate, Bandwidth, M, offsetHz), input, 4096, 3, 50_000);

        var ch = new StreamingChannelizer(Rate, Bandwidth, M, offsetHz);
        var viaArrays = new List<ComplexF>();
        int pos = 0, c = 0;
        int[] sizes = { 4096, 3, 50_000 };
        while (pos < input.Length)
        {
            int n = Math.Min(sizes[c++ % sizes.Length], input.Length - pos);
            var outBuf = new ComplexF[ch.MaxOutputCount(n)];
            int got = ch.Process(input, pos, n, outBuf);   // reads input[pos..pos+n) in place
            viaArrays.AddRange(outBuf.AsSpan(0, got).ToArray());
            pos += n;
        }
        Assert.Equal(viaSpans, viaArrays);
    }

    [Fact]
    public void ArrayOverload_ValidatesItsRange()
    {
        var ch = new StreamingChannelizer(Rate, Bandwidth, M);
        var input = new ComplexF[10];
        var output = new ComplexF[10];
        Assert.Throws<ArgumentOutOfRangeException>(() => ch.Process(input, 5, 6, output));
        Assert.Throws<ArgumentOutOfRangeException>(() => ch.Process(input, 11, 0, output));
        Assert.Throws<ArgumentOutOfRangeException>(() => ch.Process(input, -1, 2, output));
        Assert.Equal(0, ch.Process(input, 10, 0, output));
    }

    [Fact]
    public void OutputCount_FollowsTheInput()
    {
        var ch = new StreamingChannelizer(Rate, Bandwidth, M);
        int half = ch.TapCount / 2;
        long fed = 0, produced = 0;
        var rng = new Random(3);
        for (int i = 0; i < 200; i++)
        {
            int n = rng.Next(0, 5000);
            var outBuf = new ComplexF[ch.MaxOutputCount(n)];
            produced += ch.Process(new ComplexF[n], outBuf);
            fed += n;
            // Output k is ready once sample k·M + half has arrived
            long expected = fed - 1 - half < 0 ? 0 : (fed - 1 - half) / M + 1;
            Assert.Equal(expected, produced);
            Assert.Equal(produced, ch.OutputCount);
        }
    }

    [Fact]
    public void ToneAtTheOffset_ComesOutAsSteadyDc_AcrossChunks()
    {
        // A tone exactly at the tuned offset mixes to DC: every output (after the start-up transient) must have the
        // same phase and amplitude, whichever chunk it came from. A mixer phase that jumped at chunk boundaries
        // would show up here as a step.
        const double offset = 150_000.0;
        const int n = 400_000;
        var input = new ComplexF[n];
        for (int i = 0; i < n; i++)
        {
            double ph = 2 * Math.PI * offset * i / Rate;
            input[i] = new ComplexF((float)(50 * Math.Cos(ph)), (float)(50 * Math.Sin(ph)));
        }
        var ch = new StreamingChannelizer(Rate, Bandwidth, M, offset);
        var outs = Stream(ch, input, 131_072, 999, 50_001);
        int settle = ch.TapCount / M + 1;
        var first = outs[settle];
        Assert.InRange(Math.Sqrt(first.Real * first.Real + first.Imag * first.Imag), 49.0, 51.0);
        for (int i = settle; i < outs.Count; i++)
        {
            Assert.True(Math.Abs(outs[i].Real - first.Real) < 0.05 && Math.Abs(outs[i].Imag - first.Imag) < 0.05,
                $"out {i}: {outs[i]} drifted from {first}");
        }
    }

    [Fact]
    public void ShortDestination_LeavesTheRestPending()
    {
        var input = RandomSamples(50_000, 4);
        var reference = Stream(new StreamingChannelizer(Rate, Bandwidth, M), input, input.Length);

        var ch = new StreamingChannelizer(Rate, Bandwidth, M);
        var got = new List<ComplexF>();
        var small = new ComplexF[100];
        int n = ch.Process(input, small);
        got.AddRange(small.AsSpan(0, n).ToArray());
        while ((n = ch.Process(ReadOnlySpan<ComplexF>.Empty, small)) > 0)
            got.AddRange(small.AsSpan(0, n).ToArray());

        Assert.Equal(reference.Count, got.Count);
        for (int i = 0; i < got.Count; i++)
            Assert.Equal(reference[i], got[i]);
    }

    [Fact]
    public void Retuning_KeepsTheStreamContinuous()
    {
        var ch = new StreamingChannelizer(Rate, Bandwidth, M, 100_000);
        var input = RandomSamples(40_000, 5);
        var buf = new ComplexF[ch.MaxOutputCount(input.Length)];
        int a = ch.Process(input, buf);
        ch.SetFrequencyOffset(-300_000);
        int b = ch.Process(input, buf);
        Assert.Equal(-300_000, ch.FrequencyOffsetHz);
        // History is kept: the second call yields exactly one buffer's worth more outputs, with no restart transient
        Assert.Equal((2L * input.Length - 1 - ch.TapCount / 2) / M + 1, a + b);
    }

    [Fact]
    public void Reset_StartsOver()
    {
        var input = RandomSamples(30_000, 6);
        var ch = new StreamingChannelizer(Rate, Bandwidth, M, 150_000);
        var first = new ComplexF[ch.MaxOutputCount(input.Length)];
        int n1 = ch.Process(input, first);
        ch.Process(RandomSamples(12_345, 7), new ComplexF[2000]);
        ch.Reset();
        var second = new ComplexF[ch.MaxOutputCount(input.Length)];
        int n2 = ch.Process(input, second);
        Assert.Equal(n1, n2);
        Assert.Equal(first.AsSpan(0, n1).ToArray(), second.AsSpan(0, n2).ToArray());
    }
}
