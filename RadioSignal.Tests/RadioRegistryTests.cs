using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RadioSignal;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The radio registry (one host per open radio, by a stable id), the user's radio profiles (pins, antennas,
/// corrections), and how <see cref="RadioPipeline"/> takes its radio from the registry.
/// </summary>
public class RadioRegistryTests
{
    private sealed class StubRadio : IRadioDevice
    {
        public StubRadio(RadioKind kind = RadioKind.HackRf, string? serial = null, string name = "Stub")
        {
            Kind = kind;
            Serial = serial;
            Name = name;
        }

        public RadioKind Kind { get; }
        public string? Serial { get; }
        public string Name { get; }
        public string Description => $"{Name} (test)";
        public bool SupportsSweep => true;
        public bool SupportsTransmit { get; init; } = true;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; }
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public int Disposals { get; private set; }
        public bool Disposed => Disposals > 0;
        public IRadioRxStream StartRx(bool enableAmp) => throw new NotSupportedException();
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() => Disposals++;
    }

    // ---- Registry ----

    [Fact]
    public void Add_GivesARadioWithASerialAStableId()
    {
        using var registry = new RadioRegistry();
        var host = registry.Add(new StubRadio(RadioKind.HackRf, "0000000000000000a06063c8"));

        Assert.Equal("hackrf:0000000000000000a06063c8", host.Id);
        Assert.True(host.Persistent);
        Assert.Same(host, registry.Find(host.Id));
    }

    [Fact]
    public void Add_GivesARadioWithoutASerialAnIdForThisRunOnly()
    {
        using var registry = new RadioRegistry();
        var a = registry.Add(new StubRadio(RadioKind.Probe));
        var b = registry.Add(new StubRadio(RadioKind.Probe));

        Assert.False(a.Persistent);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(2, registry.Hosts.Count);
    }

    [Fact]
    public void Add_TheSameRadioTwice_KeepsOneHost()
    {
        using var registry = new RadioRegistry();
        var radio = new StubRadio(serial: "1");
        var first = registry.Add(radio);
        var second = registry.Add(radio);

        Assert.Same(first, second);
        Assert.Single(registry.Hosts);
    }

    [Fact]
    public void Add_ANewerRadioWithTheSameId_DisplacesTheOlder_WithoutDisposingIt()
    {
        using var registry = new RadioRegistry();
        var older = new StubRadio(RadioKind.Probe, "phone-1");
        var newer = new StubRadio(RadioKind.Probe, "phone-1");
        registry.Add(older);

        var host = registry.Add(newer, out var displaced);

        Assert.NotNull(displaced);
        Assert.Same(older, displaced!.Device);
        Assert.False(older.Disposed); // the caller decides: it may still be streaming
        Assert.Same(newer, registry.Find("probe:phone-1")!.Device);
        Assert.Same(host, Assert.Single(registry.Hosts));
    }

    [Fact]
    public void Remove_DisposesTheRadio_AndOnlyARegisteredOne()
    {
        using var registry = new RadioRegistry();
        var radio = new StubRadio(serial: "1");
        registry.Add(radio);

        Assert.True(registry.Remove(radio));
        Assert.True(radio.Disposed);
        Assert.Empty(registry.Hosts);

        Assert.False(registry.Remove(radio));
        Assert.Equal(1, radio.Disposals);
    }

    [Fact]
    public void Dispose_DisposesEveryRadio()
    {
        var registry = new RadioRegistry();
        var a = new StubRadio(serial: "a");
        var b = new StubRadio(RadioKind.Probe, "b");
        registry.Add(a);
        registry.Add(b);

        registry.Dispose();

        Assert.True(a.Disposed);
        Assert.True(b.Disposed);
    }

    [Fact]
    public void Changed_IsRaisedWhenRadiosComeGoAndAreTaken()
    {
        using var registry = new RadioRegistry();
        int changes = 0;
        registry.Changed += () => changes++;
        var radio = new StubRadio(serial: "1");

        var host = registry.Add(radio);
        Assert.True(host.TryAcquire("Test"));
        Assert.False(host.TryAcquire("Someone else"));
        Assert.Equal("Test", host.Holder);
        host.Release();
        registry.Remove(radio);

        Assert.Equal(4, changes);
        Assert.True(host.IsIdle);
    }

    [Fact]
    public void Capabilities_ComeFromTheRadio()
    {
        using var registry = new RadioRegistry();
        var receiveOnly = registry.Add(new StubRadio(serial: "rx") { SupportsTransmit = false });

        Assert.False(receiveOnly.Capabilities.CanTransmit);
        Assert.True(receiveOnly.Capabilities.CanSweep);
        Assert.Equal(16, RadioCapabilities.HackRf.MaxUsableBandwidthMHz, 6);
    }

    // ---- Profiles ----

    [Fact]
    public void DisplayName_FollowsTheProfile()
    {
        using var registry = new RadioRegistry();
        var host = registry.Add(new StubRadio(serial: "1", name: "HackRF One"));
        Assert.Equal("HackRF One", host.DisplayName);

        registry.UpdateProfile(host.Profile with { DisplayName = "HackRF – FM yagi" });

        Assert.Equal("HackRF – FM yagi", host.DisplayName);
    }

    [Fact]
    public void ProfileStore_KeepsProfilesAcrossRestarts()
    {
        string path = Path.Combine(Path.GetTempPath(), $"radios-{Guid.NewGuid():N}.json");
        try
        {
            var store = new RadioProfileStore(path);
            store.Save(new RadioProfile
            {
                Id = "hackrf:1",
                DisplayName = "Roof",
                Correction = new FrequencyCorrection(-11.4, CorrectionSource.FmBroadcast, new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc)),
                Antennas = new[]
                {
                    new AntennaProfile { Name = "Yagi", Ranges = new[] { new FrequencyRange(902, 928) }, Pin = PinMode.Hard, TxAllowed = false },
                },
            });

            var reloaded = new RadioProfileStore(path).Get("hackrf:1");

            Assert.Equal("Roof", reloaded.DisplayName);
            Assert.Equal(-11.4, reloaded.Correction!.Ppm);
            Assert.Equal(CorrectionSource.FmBroadcast, reloaded.Correction.Source);
            var antenna = Assert.Single(reloaded.Antennas);
            Assert.Equal(PinMode.Hard, antenna.Pin);
            Assert.False(antenna.TxAllowed);
            Assert.Equal(new FrequencyRange(902, 928), Assert.Single(antenna.Ranges));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ProfileOfARadioWithoutASerial_IsNotSaved()
    {
        var store = new RadioProfileStore(null);
        using var registry = new RadioRegistry(store);
        var host = registry.Add(new StubRadio(RadioKind.Probe));

        registry.UpdateProfile(host.Profile with { DisplayName = "Kitchen phone" });

        Assert.Equal("Kitchen phone", host.DisplayName);
        Assert.Empty(store.All);
    }

    private static RadioProfile Pinned(PinMode pin, bool txAllowed = true, double low = 902, double high = 928) => new()
    {
        Id = "r",
        Antennas = new[] { new AntennaProfile { Ranges = new[] { new FrequencyRange(low, high) }, Pin = pin, TxAllowed = txAllowed } },
    };

    [Fact]
    public void Fit_NoAntennas_AllowsAnything()
    {
        Assert.Equal(RadioFit.Allowed, new RadioProfile().Fit(new FrequencyRange(88, 108)));
        Assert.Equal(RadioFit.Allowed, new RadioProfile().Fit(FrequencyRange.Around(433.92, 0.1), transmit: true));
    }

    [Fact]
    public void Fit_AntennaWithoutRanges_CoversAnyBand()
    {
        var labelled = new RadioProfile { Antennas = new[] { new AntennaProfile { Name = "Whip" } } };
        Assert.Equal(RadioFit.Allowed, labelled.Fit(FrequencyRange.Around(433.92, 0.1), transmit: true));

        var rxOnly = new RadioProfile { Antennas = new[] { new AntennaProfile { TxAllowed = false } } };
        Assert.Equal(RadioFit.Rejected, rxOnly.Fit(FrequencyRange.Around(433.92, 0.1), transmit: true));
    }

    [Fact]
    public void Fit_Disabled_IsRejected() =>
        Assert.Equal(RadioFit.Rejected, new RadioProfile { Enabled = false }.Fit(new FrequencyRange(88, 108)));

    [Fact]
    public void Fit_HardPin_RejectsJobsOutsideItAndPrefersJobsInside()
    {
        var profile = Pinned(PinMode.Hard);
        Assert.Equal(RadioFit.Preferred, profile.Fit(FrequencyRange.Around(915, 2)));
        Assert.Equal(RadioFit.Rejected, profile.Fit(new FrequencyRange(88, 108)));
        // Partly outside the pinned range is outside
        Assert.Equal(RadioFit.Rejected, profile.Fit(new FrequencyRange(920, 940)));
    }

    [Fact]
    public void Fit_SoftPin_PrefersJobsInsideButLendsTheRadioOut()
    {
        var profile = Pinned(PinMode.Soft);
        Assert.Equal(RadioFit.Preferred, profile.Fit(FrequencyRange.Around(915, 2)));
        Assert.Equal(RadioFit.Allowed, profile.Fit(new FrequencyRange(88, 108)));
    }

    [Fact]
    public void Fit_Transmit_NeedsAnAntennaThatCoversItAndAllowsIt()
    {
        Assert.Equal(RadioFit.Rejected, Pinned(PinMode.Soft, txAllowed: false).Fit(FrequencyRange.Around(915, 0.1), transmit: true));
        Assert.Equal(RadioFit.Rejected, Pinned(PinMode.None).Fit(FrequencyRange.Around(433.92, 0.1), transmit: true));
        Assert.Equal(RadioFit.Allowed, Pinned(PinMode.None).Fit(FrequencyRange.Around(915, 0.1), transmit: true));
        // Receiving outside a receive-only antenna's range is still fine without a hard pin
        Assert.Equal(RadioFit.Allowed, Pinned(PinMode.Soft, txAllowed: false).Fit(new FrequencyRange(88, 108)));
    }

    [Theory]
    [InlineData("902-928", "902–928")]
    [InlineData("88 – 108 MHz, 433.05-434.79", "88–108, 433.05–434.79")]
    [InlineData("162.4 to 162.55; 460-470", "162.4–162.55, 460–470")]
    [InlineData("928-902", "902–928")]
    [InlineData("  ", "")]
    public void FrequencyRanges_ParseAsTyped_AndFormatBack(string typed, string formatted)
    {
        Assert.True(FrequencyRange.TryParseList(typed, out var ranges, out string error), error);
        Assert.Equal(formatted, FrequencyRange.FormatList(ranges));
    }

    [Theory]
    [InlineData("902")]
    [InlineData("902-928, abc")]
    [InlineData("0-10")]
    [InlineData("100-100")]
    public void FrequencyRanges_ThatArentRanges_AreRefusedWithAReason(string typed)
    {
        Assert.False(FrequencyRange.TryParseList(typed, out var ranges, out string error));
        Assert.Empty(ranges);
        Assert.Contains("isn't a range", error);
    }

    [Fact]
    public void LearnCorrection_FromFm_IsTakenWholeThenBlended_AndNeverOverridesACalibration()
    {
        using var registry = new RadioRegistry();
        registry.Add(new StubRadio(serial: "1"));
        const string id = "hackrf:1";

        Assert.Equal(12.0, registry.LearnCorrection(id, 12.0, CorrectionSource.FmBroadcast)!.Ppm);
        Assert.Equal(13.0, registry.LearnCorrection(id, 14.0, CorrectionSource.FmBroadcast)!.Ppm); // halfway
        var unmoved = registry.Find(id)!.Profile.Correction;
        Assert.Same(unmoved, registry.LearnCorrection(id, 13.1, CorrectionSource.FmBroadcast)); // too small to save

        var calibrated = registry.LearnCorrection(id, 11.37, CorrectionSource.Loopback)!;
        Assert.Equal(11.37, calibrated.Ppm);
        Assert.Equal(CorrectionSource.Loopback, calibrated.Source);
        Assert.Same(calibrated, registry.LearnCorrection(id, 20.0, CorrectionSource.FmBroadcast));

        Assert.Null(registry.LearnCorrection("hackrf:nope", 1.0, CorrectionSource.FmBroadcast));
    }

    // ---- The pipeline takes its radio from the registry ----

    [Fact]
    public void Pipeline_ConnectingARadio_AddsItToTheRegistryAsHeld()
    {
        var radio = new StubRadio(serial: "1");
        using var registry = new RadioRegistry();
        using var pipeline = new RadioPipeline(433.92, registry, new RadioScheduler(registry), () => null);

        Assert.True(pipeline.ConnectRadio(radio));

        var host = Assert.Single(registry.Hosts);
        Assert.Same(radio, host.Device);
        Assert.Equal(RadioPipeline.RegistryHolder, host.Holder);
        Assert.Equal("hackrf:1", pipeline.RadioIdInUse);
    }

    [Fact]
    public void Pipeline_Disconnecting_RemovesAndDisposesTheRadio()
    {
        var radio = new StubRadio(serial: "1");
        using var registry = new RadioRegistry();
        using var pipeline = new RadioPipeline(433.92, registry, new RadioScheduler(registry), () => null);
        pipeline.ConnectRadio(radio);

        pipeline.DisconnectHardware("test");

        Assert.Empty(registry.Hosts);
        Assert.Equal(1, radio.Disposals);
        Assert.Null(pipeline.RadioIdInUse);
    }

    [Fact]
    public void Pipeline_TryConnect_TakesAnIdleLocalRadioFromTheRegistry()
    {
        using var registry = new RadioRegistry();
        var probe = new StubRadio(RadioKind.Probe, "phone");
        var local = new StubRadio(RadioKind.HackRf, "2");
        registry.Add(probe);
        registry.Add(local);
        using var pipeline = new RadioPipeline(433.92, registry, new RadioScheduler(registry), () => null);

        Assert.True(pipeline.IsHardwareConnected);
        Assert.Equal("hackrf:2", pipeline.RadioIdInUse);
        Assert.True(registry.Find("probe:phone")!.IsIdle);
    }

    [Fact]
    public void Pipeline_RefusingASecondRadio_LeavesARegisteredOneAlone()
    {
        using var registry = new RadioRegistry();
        var first = new StubRadio(serial: "1");
        var spare = new StubRadio(serial: "2");
        using var pipeline = new RadioPipeline(433.92, registry, new RadioScheduler(registry), () => null);
        pipeline.ConnectRadio(first);
        registry.Add(spare);

        Assert.False(pipeline.ConnectRadio(spare));

        Assert.False(spare.Disposed);
        Assert.True(registry.Find("hackrf:2")!.IsIdle);
    }

    [Fact]
    public void Pipeline_DisablingTheRadio_KeepsItOpen_AndReconnectSkipsIt()
    {
        var radio = new StubRadio(serial: "1");
        using var registry = new RadioRegistry();
        using var pipeline = new RadioPipeline(433.92, registry, new RadioScheduler(registry), () => null);
        pipeline.ConnectRadio(radio);

        registry.UpdateProfile(registry.Find("hackrf:1")!.Profile with { Enabled = false });
        pipeline.DetachRadio("test");

        Assert.False(pipeline.IsHardwareConnected);
        Assert.False(radio.Disposed);
        Assert.True(registry.Find("hackrf:1")!.IsIdle);
        Assert.False(pipeline.TryConnectHardware());

        registry.UpdateProfile(registry.Find("hackrf:1")!.Profile with { Enabled = true });
        Assert.True(pipeline.TryConnectHardware());
        Assert.Equal("hackrf:1", pipeline.RadioIdInUse);
    }

    [Fact]
    public async Task Pipeline_SimulatorMode_KeepsTheRadioOpen_AndATransmissionDoesNotTakeItBack()
    {
        var radio = new StubRadio(serial: "1");
        using var registry = new RadioRegistry();
        using var pipeline = new RadioPipeline(433.92, registry, new RadioScheduler(registry), () => null);
        pipeline.ConnectRadio(radio);

        pipeline.EnterSimulator();

        Assert.True(pipeline.SimulatorChosen);
        Assert.Equal("hackrf:1", pipeline.RadioIdBeforeSimulator);
        Assert.False(radio.Disposed);
        Assert.True(registry.Find("hackrf:1")!.IsIdle);

        await pipeline.TransmitCode(new[] { 300, 300 }, repeats: 1);
        Assert.False(pipeline.IsHardwareConnected);

        Assert.True(pipeline.ConnectRadio(radio));
        Assert.False(pipeline.SimulatorChosen);
    }

    [Fact]
    public void Pipeline_SimulatorMode_NeedsARadioToLeave()
    {
        using var registry = new RadioRegistry();
        using var pipeline = new RadioPipeline(433.92, registry, new RadioScheduler(registry), () => null);
        pipeline.EnterSimulator();
        Assert.False(pipeline.SimulatorChosen);
    }

    [Fact]
    public void Pipeline_Dispose_DisposesARegistryItMade_ButNotAGivenOne()
    {
        var owned = new StubRadio(serial: "1");
        var pipeline = new RadioPipeline(433.92, () => owned);
        var ownRegistry = pipeline.Registry;
        pipeline.Dispose();
        Assert.True(owned.Disposed);
        Assert.Throws<ObjectDisposedException>(() => ownRegistry.Add(new StubRadio(serial: "x")));

        using var given = new RadioRegistry();
        var spare = new StubRadio(RadioKind.Probe, "phone"); // a probe: the pipeline doesn't take it by itself
        given.Add(spare);
        new RadioPipeline(433.92, given, new RadioScheduler(given), () => null).Dispose();
        Assert.False(spare.Disposed);
        given.Add(new StubRadio(serial: "3")); // still usable
        Assert.Equal(2, given.Hosts.Count);
    }
}
