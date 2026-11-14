using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Dsp;
using Xunit;

namespace RadioSignal.Tests;

public class SweepSpectrumAssemblerTests
{
    // TimeOfDay 00:00:00.000 puts both simulated key-fob bursts (315 MHz, 433.92 MHz) in their "on" window
    private static readonly DateTime BurstOnUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(300, 340, 300, 340)]
    [InlineData(433, 434, 433, 453)]
    [InlineData(340, 300, 300, 340)]
    [InlineData(5990, 6000, 5980, 6000)]
    public void NormalizeRange_RoundsToWholeTuningSteps(double start, double stop, int expectedStart, int expectedStop)
    {
        var (s, e) = SweepSpectrumAssembler.NormalizeRange(start, stop);
        Assert.Equal(expectedStart, s);
        Assert.Equal(expectedStop, e);
    }

    [Fact]
    public void TakeFrame_IsNullUntilFirstPassCompletes()
    {
        var assembler = new SweepSpectrumAssembler(420, 440, 2048);
        var sim = new SweepSignalSimulator();
        foreach (var tuning in sim.TuningOrder(assembler.StartMHz, assembler.StopMHz))
            assembler.ProcessBlock(sim.GenerateBlock(tuning, BurstOnUtc), BurstOnUtc);

        Assert.Null(assembler.TakeFrame("test"));
    }

    [Fact]
    public void FullPass_FindsBurstAtCorrectFrequency()
    {
        var assembler = new SweepSpectrumAssembler(420, 440, 2048);
        var frame = RunPass(assembler, BurstOnUtc);

        Assert.NotNull(frame);
        Assert.Equal(1, frame!.PassCount);
        Assert.All(frame.Spectrum, p => Assert.True(double.IsFinite(p.y)));
        Assert.Equal(420.0, frame.Spectrum.First().x, 1);
        Assert.Equal(440.0, frame.Spectrum.Last().x, 1);

        var top = frame.Peaks.First();
        Assert.InRange(top.FrequencyMHz, 433.92 - 0.02, 433.92 + 0.02);
        Assert.True(top.SnrDb > 20, $"SNR {top.SnrDb} dB");

        var maxPoint = frame.Spectrum.MaxBy(p => p.y)!;
        Assert.InRange(maxPoint.x, 433.92 - 0.02, 433.92 + 0.02);
    }

    [Fact]
    public void InterleavedTuning_CoversWholeSpanWithoutGaps()
    {
        // 315 MHz sits on the boundary between quarter-bands from the 300 and 305 MHz tunings
        var assembler = new SweepSpectrumAssembler(300, 340, 1024);
        var frame = RunPass(assembler, BurstOnUtc)!;

        double floor = frame.NoiseFloorDb;
        Assert.Contains(frame.Peaks, p => Math.Abs(p.FrequencyMHz - 315.0) < 0.03);

        // Unfilled bins fall back to exactly the noise floor, so a missed 5 MHz quarter-band shows up as a
        // long run of identical floor values (single noisy points can equal the median by chance).
        double fallback = Math.Round(floor, 2);
        int run = 0, longestFloorRun = 0;
        foreach (var p in frame.Spectrum)
        {
            run = p.y == fallback ? run + 1 : 0;
            longestFloorRun = Math.Max(longestFloorRun, run);
        }
        Assert.True(longestFloorRun < 3, $"Longest run of unfilled points: {longestFloorRun}");
    }

    [Fact]
    public void MaxHold_KeepsBurstAfterItStops_UntilReset()
    {
        // 500 ms later the 433.92 MHz burst is off
        var burstOff = BurstOnUtc.AddMilliseconds(500);
        var assembler = new SweepSpectrumAssembler(420, 440, 2048);
        RunPass(assembler, BurstOnUtc, nextPassUtc: burstOff);

        var frame = RunPass(assembler, burstOff, continuing: true)!;
        Assert.Contains(frame.Peaks, p => Math.Abs(p.FrequencyMHz - 433.92) < 0.02);
        // The display trace (max since last update) no longer shows it: back near the noise floor there. (Not "the
        // highest point is elsewhere": with only noise left, the highest point lands near 433.92 MHz now and then.)
        var at433 = frame.Spectrum.MinBy(p => Math.Abs(p.x - 433.92))!;
        Assert.True(at433.y < frame.NoiseFloorDb + 10, $"433.92 MHz at {at433.y:F1} dB, floor {frame.NoiseFloorDb:F1} dB");

        assembler.ResetMaxHold();
        frame = RunPass(assembler, burstOff, continuing: true)!;
        Assert.DoesNotContain(frame.Peaks, p => Math.Abs(p.FrequencyMHz - 433.92) < 0.02);
    }

    [Fact]
    public void DutyCycle_SeparatesKeyFobBurstFromConstantCarrier()
    {
        // 446.006 MHz is a steady carrier; 433.92 MHz is only on for 160 ms of every 1.5 s
        var assembler = new SweepSpectrumAssembler(420, 460, 2048);
        SweepFrame? frame = null;
        for (int k = 0; k < 40; k++)
        {
            var now = BurstOnUtc.AddMilliseconds(k * 100);
            frame = RunPass(assembler, now, continuing: k > 0, nextPassUtc: now.AddMilliseconds(100));
        }

        var burst = frame!.Peaks.Single(p => Math.Abs(p.FrequencyMHz - 433.92) < 0.02);
        var carrier = frame.Peaks.Single(p => Math.Abs(p.FrequencyMHz - 446.006) < 0.02);
        Assert.True(burst.IsBurst, $"433.92 duty {burst.DutyCycle:P0}");
        Assert.False(carrier.IsBurst, $"446.006 duty {carrier.DutyCycle:P0}");
        Assert.True(carrier.DutyCycle > 0.9, $"446.006 duty {carrier.DutyCycle:P0}");
    }

    [Fact]
    public void ProcessBuffer_ResyncsAfterJunkAndHandlesSplitReads()
    {
        var assembler = new SweepSpectrumAssembler(420, 440, 2048);
        var sim = new SweepSignalSimulator();
        var stream = new List<byte>();
        stream.AddRange(Enumerable.Repeat((byte)0x7F, 3));
        stream.AddRange(Enumerable.Range(0, 997).Select(i => (byte)(i * 31)));
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var tuning in sim.TuningOrder(assembler.StartMHz, assembler.StopMHz))
                stream.AddRange(sim.GenerateBlock(tuning, BurstOnUtc));
        }

        var bytes = stream.ToArray();
        int pos = 0;
        int chunk = 5000;
        while (pos < bytes.Length)
        {
            int len = Math.Min(chunk, bytes.Length - pos);
            assembler.ProcessBuffer(bytes.AsSpan(pos, len), BurstOnUtc);
            pos += len;
            chunk = chunk == 5000 ? 23_456 : 5000;
        }

        var frame = assembler.TakeFrame("test");
        Assert.NotNull(frame);
        Assert.Equal(1, frame!.PassCount);
        Assert.Contains(frame.Peaks, p => Math.Abs(p.FrequencyMHz - 433.92) < 0.02);
    }

    /// <summary>
    /// Feeds one full pass, then the next pass's start-frequency block (which completes it).
    /// When <paramref name="continuing"/> is set, that start block was already fed by the previous call.
    /// </summary>
    private static SweepFrame? RunPass(SweepSpectrumAssembler assembler, DateTime nowUtc, bool continuing = false, DateTime? nextPassUtc = null)
    {
        // Seeded from the pass's time: new noise each pass, and the same noise every run
        var sim = new SweepSignalSimulator(seed: (int)(nowUtc.TimeOfDay.Ticks / TimeSpan.TicksPerMillisecond));
        var tunings = sim.TuningOrder(assembler.StartMHz, assembler.StopMHz).ToArray();
        foreach (var tuning in tunings.Skip(continuing ? 1 : 0))
            assembler.ProcessBlock(sim.GenerateBlock(tuning, nowUtc), nowUtc);

        var next = nextPassUtc ?? nowUtc;
        assembler.ProcessBlock(sim.GenerateBlock(tunings[0], next), next);
        return assembler.TakeFrame("test");
    }
}
