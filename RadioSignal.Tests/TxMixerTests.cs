using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MathNet.Numerics.IntegralTransforms;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using RadioSignal.Transmit;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// <see cref="TxMixer"/>: transmissions waiting for one radio are mixed into one, each shifted to its offset and the
/// sum scaled by 1/N. The pipeline mixes the ones that fit and sends the rest on their own.
/// </summary>
public class TxMixerTests
{
    private const double Rate = 8e6;

    private static byte[] Carrier(int samples, sbyte level = 100)
    {
        var iq = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
            iq[2 * i] = (byte)level;
        return iq;
    }

    private static double PowerAt(byte[] iq, double hz)
    {
        int n = 1 << 14;
        var x = new Complex[n];
        for (int i = 0; i < n; i++)
            x[i] = new Complex((sbyte)iq[2 * i], (sbyte)iq[2 * i + 1]);
        Fourier.Forward(x, FourierOptions.NoScaling);
        int bin = ((int)Math.Round(hz / Rate * n) % n + n) % n;
        return x[bin].Magnitude / n;
    }

    [Fact]
    public void Mix_PutsEachCarrierAtItsOffset_AtHalfAmplitudeForTwo()
    {
        var mixed = TxMixer.Mix(new[] { (Carrier(20_000), -250_000.0), (Carrier(20_000), 250_000.0) }, Rate);

        Assert.Equal(40_000, mixed.Length);
        Assert.InRange(PowerAt(mixed, -250_000), 45, 55); // 100 / 2
        Assert.InRange(PowerAt(mixed, 250_000), 45, 55);
        Assert.InRange(PowerAt(mixed, 0), 0, 2); // nothing left at the centre
    }

    [Fact]
    public void Mix_IsAsLongAsTheLongest_AndNeverClips()
    {
        var mixed = TxMixer.Mix(new[] { (Carrier(1000, 127), 0.0), (Carrier(3000, 127), 0.0) }, Rate);
        Assert.Equal(6000, mixed.Length);
        Assert.All(mixed.Where((_, i) => i % 2 == 0), b => Assert.InRange((sbyte)b, -127, 127));
    }

    [Fact]
    public void Render_PlaysRepeatsAndDelays_AndRefusesWhatIsTooLong()
    {
        var steps = new[]
        {
            new TxSequenceStep { RawIqBytes = Carrier(1000), Repeats = 3, FrequencyMHz = 433.92 },
            new TxSequenceStep { StepType = TxSequenceStepType.Delay, DelayMs = 1 },
        };
        var iq = TxMixer.Render(steps, Rate)!;
        Assert.Equal(3 * 2000 + 8000 * 2, iq.Length);

        Assert.Null(TxMixer.Render(new[] { new TxSequenceStep { RawIqBytes = Carrier(1000), Repeats = 1 },
            new TxSequenceStep { StepType = TxSequenceStepType.Delay, DelayMs = 5000 } }, Rate));
    }

    [Fact]
    public void IsMixable_OnlyForOneFrequencyAndNoLoop()
    {
        var one = new[] { new TxSequenceStep { RawIqBytes = Carrier(10), FrequencyMHz = 433.92 } };
        Assert.True(TxMixer.IsMixable(one, loop: false, 315, out double f));
        Assert.Equal(433.92, f);
        Assert.False(TxMixer.IsMixable(one, loop: true, 315, out _));
        var two = new[]
        {
            new TxSequenceStep { RawIqBytes = Carrier(10), FrequencyMHz = 433.92 },
            new TxSequenceStep { RawIqBytes = Carrier(10), FrequencyMHz = 315.0 },
        };
        Assert.False(TxMixer.IsMixable(two, loop: false, 315, out _));
    }

    /// <summary>A radio that counts its transmissions and keeps what each one sent.</summary>
    private sealed class CountingRadio : IRadioDevice
    {
        public List<(double TunedMHz, List<byte> Bytes)> Transmissions { get; } = new();
        private double _tuned;
        public RadioKind Kind => RadioKind.HackRf;
        public string? Serial => "tx";
        public string Name => "Counting HackRF";
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => true;
        public double CarrierFrequencyMHz { set => _tuned = value; }
        public double SampleFrequencyMHz { get; set; } = 8;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => throw new NotSupportedException();
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz)
        {
            var bytes = new List<byte>();
            lock (Transmissions)
                Transmissions.Add((_tuned, bytes));
            return new Stream(bytes, sampleRateMHz);
        }
        public void Dispose() { }

        private sealed class Stream : IRadioTxStream
        {
            private readonly List<byte> _bytes;
            public Stream(List<byte> bytes, double rate) { _bytes = bytes; SampleRateMHz = rate; }
            public double SampleRateMHz { get; }
            public long QueuedBytes => 0;
            public bool IdleExpected { get; set; }
            public void Write(byte[] buffer, int offset, int count) { lock (_bytes) _bytes.AddRange(new ArraySegment<byte>(buffer, offset, count)); }
            public IReadOnlyList<(long AtByte, long Bytes)> TakeUnderruns() => Array.Empty<(long, long)>();
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task WhileTheMainRadioIsBusy_ATransmissionGoesOutOnAnotherFreeRadio()
    {
        var main = new CountingRadio();
        var spare = new CountingRadio2();
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        var primary = new RadioPipeline(433.92, registry, scheduler, () => null) { TxUseHardware = true, TxRecordFile = false };
        primary.ConnectRadio(main);
        registry.Add(spare);
        using var pipelines = new RadioPipelines(primary);
        TxSessionResult? reported = null;
        primary.TransmissionCompleted += r => reported = r;

        // Free main radio: it transmits there
        await primary.TransmitRawIq(Carrier(10_000), 433.92).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(main.Transmissions);
        Assert.Empty(spare.Transmissions);

        // The Oscilloscope has the main radio: the transmission goes to the spare, at once
        using var scope = await scheduler.AcquireAsync(new RadioRequest
        {
            Owner = "Oscilloscope",
            Priority = RadioPriority.Interactive,
            RadioId = primary.RadioIdInUse,
        }).WaitAsync(TimeSpan.FromSeconds(5));
        reported = null;
        await primary.TransmitRawIq(Carrier(10_000), 433.92).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(main.Transmissions);
        Assert.Single(spare.Transmissions);
        Assert.NotNull(reported); // reported on the main pipeline, where pages listen
    }

    /// <summary>The same as <see cref="CountingRadio"/> with a serial of its own.</summary>
    private sealed class CountingRadio2 : IRadioDevice
    {
        private readonly CountingRadio _inner = new();
        public List<(double TunedMHz, List<byte> Bytes)> Transmissions => _inner.Transmissions;
        public RadioKind Kind => RadioKind.HackRf;
        public string? Serial => "spare";
        public string Name => "Spare HackRF";
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => true;
        public double CarrierFrequencyMHz { set => _inner.CarrierFrequencyMHz = value; }
        public double SampleFrequencyMHz { get; set; } = 8;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => throw new NotSupportedException();
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => _inner.StartTx(enableAmp, sampleRateMHz);
        public void Dispose() { }
    }

    [Fact]
    public async Task TransmissionsWaitingTogether_AreMixed_AndOneTooFarAwayGoesAlone()
    {
        var radio = new CountingRadio();
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry, resumeDelay: TimeSpan.Zero);
        var pipeline = new RadioPipeline(433.92, registry, scheduler, () => null) { TxUseHardware = true, TxRecordFile = false };
        pipeline.ConnectRadio(radio);
        var host = registry.FindByDevice(radio)!;

        // The Oscilloscope has the radio: transmissions queue behind it
        var scope = await scheduler.AcquireAsync(new RadioRequest { Owner = "Oscilloscope", Priority = RadioPriority.Interactive, RadioId = host.Id })
            .WaitAsync(TimeSpan.FromSeconds(5));
        var a = pipeline.TransmitRawIq(Carrier(80_000), 433.92, label: "A");
        var b = pipeline.TransmitRawIq(Carrier(80_000), 434.42, label: "B");
        var far = pipeline.TransmitRawIq(Carrier(80_000), 315.0, label: "far");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (scheduler.Waiting.Count < 3 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(3, scheduler.Waiting.Count);

        scope.Dispose();
        await Task.WhenAll(a, b, far).WaitAsync(TimeSpan.FromSeconds(20));

        // Two transmissions: A and B together around 434.17 MHz, then the far one alone
        Assert.Equal(2, radio.Transmissions.Count);
        var tuned = radio.Transmissions.Select(t => t.TunedMHz).OrderBy(f => f).ToList();
        Assert.Equal(315.0, tuned[0], 6);
        Assert.Equal(434.17, tuned[1], 6);
        var mix = radio.Transmissions.Single(t => Math.Abs(t.TunedMHz - 434.17) < 1e-6).Bytes.ToArray();
        // Past the lead-in silence: both carriers, each at half strength
        int start = Array.FindIndex(mix, v => v != 0);
        Assert.True(start >= 0);
        var body = mix.Skip(start - start % 2).Take(2 * (1 << 14)).ToArray();
        Assert.InRange(PowerAt(body, -250_000), 40, 55);
        Assert.InRange(PowerAt(body, 250_000), 40, 55);
        Assert.Empty(scheduler.Leases);
    }
}
