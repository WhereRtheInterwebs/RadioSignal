using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// <see cref="Calibration"/>: one radio's tone measured by another gives the second radio's frequency error. Here two
/// fake radios share simulated air, each with a known error.
/// </summary>
public class CalibrationTests
{
    /// <summary>A tone and its noise, as interleaved signed 8-bit I/Q.</summary>
    private static byte[] Tone(double offsetHz, double sampleRateHz, int samples, double amplitude = 40, double noise = 3, int seed = 1)
    {
        var random = new Random(seed);
        var bytes = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double phase = 2 * Math.PI * offsetHz * i / sampleRateHz;
            double re = amplitude * Math.Cos(phase) + noise * (random.NextDouble() * 2 - 1);
            double im = amplitude * Math.Sin(phase) + noise * (random.NextDouble() * 2 - 1);
            bytes[2 * i] = (byte)(sbyte)Math.Clamp(Math.Round(re), -127, 127);
            bytes[2 * i + 1] = (byte)(sbyte)Math.Clamp(Math.Round(im), -127, 127);
        }
        return bytes;
    }

    [Theory]
    [InlineData(-100_000.0)]
    [InlineData(-94_793.3)]
    [InlineData(-105_212.7)]
    public void MeasureTone_FindsTheToneToWithinAHertz(double offsetHz)
    {
        var (found, snr) = Calibration.MeasureTone(Tone(offsetHz, 2.4e6, Calibration.CaptureSamples), 2.4e6, -100_000, 70_000);
        Assert.InRange(found, offsetHz - 1, offsetHz + 1);
        Assert.True(snr > 40, $"snr {snr}");
    }

    [Fact]
    public void MeasureTone_InNoiseAlone_ReportsNoClearTone()
    {
        var (_, snr) = Calibration.MeasureTone(Tone(0, 2.4e6, Calibration.CaptureSamples, amplitude: 0, noise: 20), 2.4e6, -100_000, 70_000);
        Assert.True(snr < Calibration.MinSnrDb, $"snr {snr}");
    }

    [Fact]
    public void PpmFromOffset_IsPositiveForARadioTuningLow()
    {
        // A radio 10 ppm low, set to 434.02 MHz, really sits at 434.02 × (1 − 10e-6): the true 433.92 MHz tone lands
        // 4340.2 Hz higher than −100 kHz
        double offset = (433.92 - 434.02 * (1 - 10e-6)) * 1e6;
        Assert.Equal(10, Calibration.PpmFromOffset(offset, 433.92, 434.02), 6);
    }

    /// <summary>What both fake radios share: where the reference's carrier really is.</summary>
    private sealed class Air
    {
        public double? CarrierMHz;
    }

    /// <summary>A radio tuning <see cref="ErrorPpm"/> low; it transmits a carrier into the air, and hears it.</summary>
    private sealed class AirRadio : IRadioDevice
    {
        private readonly Air _air;
        private double _tunedMHz;

        public AirRadio(Air air, string serial, double errorPpm, RadioKind kind)
        {
            _air = air;
            Serial = serial;
            ErrorPpm = errorPpm;
            Kind = kind;
        }

        public double ErrorPpm { get; }
        public RadioKind Kind { get; }
        public string? Serial { get; }
        public RadioCapabilities Capabilities => Kind == RadioKind.RtlSdr
            ? RadioCapabilities.HackRf with { Transmit = null, MinSampleRateMHz = 0.25, MaxSampleRateMHz = 3.2 }
            : RadioCapabilities.HackRf;
        public string Name => Kind.ToString();
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => Kind == RadioKind.HackRf;
        public double CarrierFrequencyMHz { set => _tunedMHz = value; }
        public double TunedMHz => _tunedMHz;
        public double SampleFrequencyMHz { get; set; } = 8;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public List<bool> AmpWrites { get; } = new();
        public bool AMPEnable { set => AmpWrites.Add(value); }
        public bool IsStreaming => false;
        public bool? TxAmp { get; private set; }

        private double ActualMHz => _tunedMHz * (1 - ErrorPpm * 1e-6);

        public IRadioRxStream StartRx(bool enableAmp)
        {
            double rate = SampleFrequencyMHz * 1e6;
            double offsetHz = _air.CarrierMHz is double carrier ? (carrier - ActualMHz) * 1e6 : 0;
            return new ToneStream(_air.CarrierMHz != null ? Tone(offsetHz, rate, Calibration.CaptureSamples) : Tone(0, rate, Calibration.CaptureSamples, 0, 20));
        }

        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();

        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz)
        {
            TxAmp = enableAmp;
            _air.CarrierMHz = ActualMHz;
            return new CarrierStream(this, sampleRateMHz);
        }

        public void StopTx() => _air.CarrierMHz = null;

        public void Dispose() { }
    }

    private sealed class ToneStream : IRadioRxStream
    {
        private readonly byte[] _samples;
        public ToneStream(byte[] samples) => _samples = samples;
        public void Read(byte[] buffer) => Array.Copy(_samples, buffer, Math.Min(buffer.Length, _samples.Length));
        public long DroppedTransfers => 0;
        public double RingFill => 0;
        public RxTransferLog? TransferLog => null;
        public void Dispose() { }
    }

    private sealed class CarrierStream : IRadioTxStream
    {
        private readonly AirRadio _radio;
        public CarrierStream(AirRadio radio, double rate)
        {
            _radio = radio;
            SampleRateMHz = rate;
        }
        public double SampleRateMHz { get; }
        public long QueuedBytes => 0;
        public bool IdleExpected { get; set; }
        public void Write(byte[] buffer, int offset, int count) => Thread.Sleep(5);
        public IReadOnlyList<(long AtByte, long Bytes)> TakeUnderruns() => Array.Empty<(long, long)>();
        public void Dispose() => _radio.StopTx();
    }

    [Fact]
    public async Task ACalibratedReference_GivesTheOtherRadioItsTrueError_AndSavesIt()
    {
        var air = new Air();
        var hackrf = new AirRadio(air, "h", errorPpm: 12.0, RadioKind.HackRf);
        var rtl = new AirRadio(air, "r", errorPpm: -37.5, RadioKind.RtlSdr);
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        var primary = new RadioPipeline(433.92, registry, scheduler, () => null);
        primary.ConnectRadio(hackrf);
        var rtlHost = registry.Add(rtl);
        var reference = registry.FindByDevice(hackrf)!;
        // The HackRF's own error, learned on FM broadcast
        registry.LearnCorrection(reference.Id, 12.0, CorrectionSource.FmBroadcast);
        using var pipelines = new RadioPipelines(primary);

        var result = await Calibration.RunAsync(pipelines, reference, rtlHost, 433.92).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.InRange(result.MeasuredPpm, -37.5 - 0.05, -37.5 + 0.05);
        Assert.True(result.ReferenceWasCalibrated);
        Assert.Equal(CorrectionSource.Loopback, rtlHost.Profile.Correction!.Source);
        Assert.Equal(Math.Round(result.MeasuredPpm, 2), rtlHost.Profile.Correction.Ppm);
        Assert.False(hackrf.TxAmp); // never the amplifier
        Assert.Null(air.CarrierMHz); // the tone is off again
        Assert.Empty(scheduler.Leases);
    }

    [Fact]
    public async Task WithoutATone_TheCalibrationFails_AndSavesNothing()
    {
        var air = new Air();
        var hackrf = new AirRadio(air, "h", 0, RadioKind.HackRf);
        var deaf = new AirRadio(new Air(), "r", 5, RadioKind.RtlSdr); // hears other air
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        var primary = new RadioPipeline(433.92, registry, scheduler, () => null);
        primary.ConnectRadio(hackrf);
        var target = registry.Add(deaf);
        using var pipelines = new RadioPipelines(primary);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Calibration.RunAsync(pipelines, registry.FindByDevice(hackrf)!, target, 433.92));
        Assert.Contains("didn't hear", error.Message);
        Assert.Null(target.Profile.Correction);
        Assert.Empty(scheduler.Leases);
    }

    [Fact]
    public async Task AReferenceWhoseAntennaMayNotTransmitThere_IsRefused()
    {
        var air = new Air();
        var hackrf = new AirRadio(air, "h", 0, RadioKind.HackRf);
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        var primary = new RadioPipeline(433.92, registry, scheduler, () => null);
        primary.ConnectRadio(hackrf);
        var target = registry.Add(new AirRadio(air, "r", 0, RadioKind.RtlSdr));
        var reference = registry.FindByDevice(hackrf)!;
        registry.UpdateProfile(reference.Profile with
        {
            Antennas = new[] { new AntennaProfile { Ranges = new[] { new FrequencyRange(400, 500) }, TxAllowed = false } },
        });
        using var pipelines = new RadioPipelines(primary);

        await Assert.ThrowsAsync<RadioRequestRejectedException>(() => Calibration.RunAsync(pipelines, reference, target, 433.92));
        Assert.Null(air.CarrierMHz);
    }

    /// <summary>The main radio, hard-pinned to 902–928 MHz in the Radio Manager.</summary>
    private static (RadioPipeline Primary, AirRadio Radio, RadioRegistry Registry, RadioScheduler Scheduler) HardPinnedMain(double tunedMHz)
    {
        var hackrf = new AirRadio(new Air(), "h", 0, RadioKind.HackRf);
        var registry = new RadioRegistry();
        var scheduler = new RadioScheduler(registry);
        var primary = new RadioPipeline(tunedMHz, registry, scheduler, () => null);
        primary.ConnectRadio(hackrf);
        var host = registry.FindByDevice(hackrf)!;
        registry.UpdateProfile(host.Profile with
        {
            Antennas = new[] { new AntennaProfile { Ranges = new[] { new FrequencyRange(902, 928) }, Pin = PinMode.Hard } },
        });
        return (primary, hackrf, registry, scheduler);
    }

    [Fact]
    public async Task TheOscilloscope_RefusesAMainRadioHardPinnedToOtherBands()
    {
        var (primary, _, registry, scheduler) = HardPinnedMain(433.92);
        using var _r = registry;
        using var _s = scheduler;

        var error = await Assert.ThrowsAsync<RadioRequestRejectedException>(async () =>
        {
            await foreach (var _ in primary.StreamDsoFramesAsync(CancellationToken.None, samplesPerFrame: 16_384)) { }
        });
        Assert.Contains("is forced to", error.Message);
        Assert.Empty(scheduler.Leases);
    }

    [Fact]
    public async Task TheOscilloscopeSweep_RefusesARangeOutsideTheHardPin()
    {
        var (primary, _, registry, scheduler) = HardPinnedMain(915);
        using var _r = registry;
        using var _s = scheduler;

        await Assert.ThrowsAsync<RadioRequestRejectedException>(async () =>
        {
            await foreach (var _ in primary.StreamSweepAsync(400, 950, 256, CancellationToken.None)) { }
        });
        Assert.Empty(scheduler.Leases);
    }

    [Fact]
    public void RetuningAHardPinnedRadio_OutsideItsBand_LeavesTheRadioWhereItWas()
    {
        var (primary, radio, registry, scheduler) = HardPinnedMain(915);
        using var _r = registry;
        using var _s = scheduler;
        primary.CenterFrequencyMHz = 915;
        Assert.Equal(915, radio.TunedMHz, 3);

        primary.CenterFrequencyMHz = 433.92;

        Assert.Equal(915, radio.TunedMHz, 3);
    }
}
