using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// <see cref="RadioScheduler"/>: a free radio first, then preempting what allows it, then waiting by priority. Also
/// transmissions that are never cut and run as batches, and background listening that waits a moment after them.
/// </summary>
public class RadioSchedulerTests
{
    private sealed class StubRadio : IRadioDevice
    {
        public StubRadio(string serial, bool transmit = true, double maxRateMHz = 20, RadioKind kind = RadioKind.HackRf)
        {
            Serial = serial;
            Kind = kind;
            SupportsTransmit = transmit;
            Capabilities = RadioCapabilities.HackRf with
            {
                Transmit = transmit ? RadioCapabilities.HackRf.Transmit : null,
                MaxSampleRateMHz = maxRateMHz,
            };
        }

        public RadioKind Kind { get; }
        public string? Serial { get; }
        public RadioCapabilities Capabilities { get; }
        public string Name => $"Stub {Serial}";
        public string Description => Name;
        public bool SupportsSweep => true;
        public bool SupportsTransmit { get; }
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; }
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => throw new NotSupportedException();
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static RadioRequest Background(string owner = "Listening Post") =>
        new() { Owner = owner, Priority = RadioPriority.Background, Preemptible = true };

    private static RadioRequest Tx(string owner = "Transmit") =>
        new() { Owner = owner, Priority = RadioPriority.Transmit, Transmit = true };

    private static RadioRequest Scope(string owner = "Oscilloscope") =>
        new() { Owner = owner, Priority = RadioPriority.Interactive };

    private static (RadioRegistry Registry, RadioScheduler Scheduler) Make(TimeSpan? budget = null, TimeSpan? resume = null,
        params StubRadio[] radios)
    {
        var registry = new RadioRegistry();
        foreach (var radio in radios)
            registry.Add(radio);
        return (registry, new RadioScheduler(registry, budget, resume ?? TimeSpan.Zero));
    }

    [Fact]
    public async Task AFreeRadio_IsHandedOverAtOnce()
    {
        var (registry, scheduler) = Make(radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            using var lease = await scheduler.AcquireAsync(Scope()).WaitAsync(Wait);
            Assert.Equal("hackrf:1", lease.Host.Id);
            Assert.Same(lease, scheduler.LeaseOn("hackrf:1"));
        }
    }

    [Fact]
    public async Task AFreeRadioIsUsed_RatherThanInterruptingAnyone()
    {
        var (registry, scheduler) = Make(radios: new[] { new StubRadio("1"), new StubRadio("2") });
        using (registry)
        using (scheduler)
        {
            using var listening = await scheduler.AcquireAsync(Background()).WaitAsync(Wait);
            using var tx = await scheduler.AcquireAsync(Tx()).WaitAsync(Wait);

            Assert.NotEqual(listening.Host.Id, tx.Host.Id);
            Assert.False(listening.PreemptRequested.IsCancellationRequested);
        }
    }

    [Fact]
    public async Task ReceivingPrefersTheLeastCapableRadio_KeepingTheTransmitterFree()
    {
        var (registry, scheduler) = Make(radios: new[] { new StubRadio("hackrf"), new StubRadio("rtl", transmit: false, maxRateMHz: 2.4) });
        using (registry)
        using (scheduler)
        {
            using var listening = await scheduler.AcquireAsync(Background()).WaitAsync(Wait);
            Assert.Equal("hackrf:rtl", listening.Host.Id);

            // Too wide for the narrow radio: the HackRF it is
            using var wide = await scheduler.AcquireAsync(Scope() with { MinSampleRateMHz = 20 }).WaitAsync(Wait);
            Assert.Equal("hackrf:hackrf", wide.Host.Id);
        }
    }

    [Fact]
    public async Task ALocalRadio_IsPreferredToARemoteProbe_UnlessTheProbeIsPinnedToTheBand()
    {
        var (registry, scheduler) = Make(radios: new[] { new StubRadio("phone", kind: RadioKind.Probe), new StubRadio("local") });
        using (registry)
        using (scheduler)
        {
            var request = Background() with { Span = FrequencyRange.Around(98, 2) };
            Assert.Equal("hackrf:local", scheduler.Place(request)!.Id);

            registry.UpdateProfile(registry.Find("probe:phone")!.Profile with
            {
                Antennas = new[] { new AntennaProfile { Ranges = new[] { new FrequencyRange(88, 108) }, Pin = PinMode.Soft } },
            });
            using var lease = await scheduler.AcquireAsync(request).WaitAsync(Wait);
            Assert.Equal("probe:phone", lease.Host.Id);
        }
    }

    [Fact]
    public async Task ADisabledRadio_IsNotHandedOut_UntilEnabled()
    {
        var (registry, scheduler) = Make(radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            registry.UpdateProfile(registry.Find("hackrf:1")!.Profile with { Enabled = false });
            Assert.Null(scheduler.Place(Background()));
            await Assert.ThrowsAsync<RadioRequestRejectedException>(() => scheduler.AcquireAsync(Scope() with { RadioId = "hackrf:1" }));

            var waiting = scheduler.AcquireAsync(Background());
            Assert.False(waiting.IsCompleted);
            registry.UpdateProfile(registry.Find("hackrf:1")!.Profile with { Enabled = true });
            using var lease = await waiting.WaitAsync(Wait);
        }
    }

    [Fact]
    public async Task ARadioPinnedToTheBand_IsPreferred()
    {
        var pinned = new StubRadio("pinned");
        var (registry, scheduler) = Make(radios: new[] { new StubRadio("any"), pinned });
        using (registry)
        using (scheduler)
        {
            registry.UpdateProfile(registry.Find("hackrf:pinned")!.Profile with
            {
                Antennas = new[] { new AntennaProfile { Ranges = new[] { new FrequencyRange(902, 928) }, Pin = PinMode.Soft } },
            });

            using var lease = await scheduler.AcquireAsync(Background() with { Span = FrequencyRange.Around(915, 2) }).WaitAsync(Wait);
            Assert.Equal("hackrf:pinned", lease.Host.Id);
        }
    }

    [Fact]
    public async Task AHardPinElsewhere_OrAReceiveOnlyRadio_RejectsTheRequestOutright()
    {
        var (registry, scheduler) = Make(radios: new[] { new StubRadio("rx", transmit: false) });
        using (registry)
        using (scheduler)
        {
            await Assert.ThrowsAsync<RadioRequestRejectedException>(() => scheduler.AcquireAsync(Tx() with { RadioId = "hackrf:rx" }));

            registry.UpdateProfile(registry.Find("hackrf:rx")!.Profile with
            {
                Antennas = new[] { new AntennaProfile { Ranges = new[] { new FrequencyRange(88, 108) }, Pin = PinMode.Hard } },
            });
            await Assert.ThrowsAsync<RadioRequestRejectedException>(() => scheduler.AcquireAsync(
                Scope() with { RadioId = "hackrf:rx", Span = FrequencyRange.Around(433.92, 2) }));
        }
    }

    [Fact]
    public async Task ATransmission_PreemptsBackgroundListening_WhichGetsTheRadioBackAfter()
    {
        var (registry, scheduler) = Make(radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            var listening = await scheduler.AcquireAsync(Background()).WaitAsync(Wait);
            var txTask = scheduler.AcquireAsync(Tx());

            Assert.True(listening.PreemptRequested.IsCancellationRequested);
            Assert.Equal("Transmit needs Stub 1", listening.PreemptReason);
            Assert.False(txTask.IsCompleted); // the holder gives it back; the scheduler doesn't take it

            var resume = scheduler.AcquireAsync(Background());
            listening.Dispose();
            var tx = await txTask.WaitAsync(Wait);
            Assert.False(resume.IsCompleted);

            tx.Dispose();
            using var resumed = await resume.WaitAsync(Wait);
            Assert.Equal("hackrf:1", resumed.Host.Id);
        }
    }

    [Fact]
    public async Task TheHistory_RecordsGrantsAskingBackAndReleases_InOrder()
    {
        var (registry, scheduler) = Make(radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            var listening = await scheduler.AcquireAsync(Background()).WaitAsync(Wait);
            listening.PreemptRequested.Register(listening.Dispose);
            using var tx = await scheduler.AcquireAsync(Tx()).WaitAsync(Wait);

            var kinds = scheduler.History.Select(e => (e.Kind, e.Owner)).ToList();
            Assert.Equal(new[]
            {
                (SchedulerEventKind.Granted, "Listening Post"),
                (SchedulerEventKind.AskedBack, "Listening Post"),
                (SchedulerEventKind.Released, "Listening Post"),
                (SchedulerEventKind.Granted, "Transmit"),
            }, kinds);
            Assert.All(scheduler.History, e => Assert.Equal("hackrf:1", e.RadioId));
            Assert.Equal("gave it back", scheduler.History[2].Detail);
        }
    }

    [Fact]
    public async Task ATransmission_IsNeverPreempted_TheOscilloscopeWaits()
    {
        var (registry, scheduler) = Make(radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            var tx = await scheduler.AcquireAsync(Tx()).WaitAsync(Wait);
            var scope = scheduler.AcquireAsync(Scope());

            Assert.False(tx.PreemptRequested.IsCancellationRequested);
            Assert.False(scope.IsCompleted);

            tx.Dispose();
            using var lease = await scope.WaitAsync(Wait);
        }
    }

    [Fact]
    public async Task QueuedTransmissions_RunAsABatch_AheadOfAWaitingOscilloscope_WithinTheBudget()
    {
        var (registry, scheduler) = Make(budget: TimeSpan.FromSeconds(30), resume: TimeSpan.FromSeconds(30), radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            var first = await scheduler.AcquireAsync(Tx("TX 1")).WaitAsync(Wait);
            var scope = scheduler.AcquireAsync(Scope());
            var second = scheduler.AcquireAsync(Tx("TX 2"));

            first.Dispose();
            var secondLease = await second.WaitAsync(Wait);
            Assert.False(scope.IsCompleted);

            secondLease.Dispose();
            using var scopeLease = await scope.WaitAsync(Wait);
        }
    }

    [Fact]
    public async Task OnceTheBatchBudgetIsSpent_TheWaitingOscilloscopeGoesNext()
    {
        var clock = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        var registry = new RadioRegistry();
        registry.Add(new StubRadio("1"));
        using var scheduler = new RadioScheduler(registry, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), () => clock);
        using (registry)
        {
            var first = await scheduler.AcquireAsync(Tx("TX 1")).WaitAsync(Wait);
            var scope = scheduler.AcquireAsync(Scope());
            var second = scheduler.AcquireAsync(Tx("TX 2"));

            clock = clock.AddSeconds(3); // the batch has held the radio past its budget
            first.Dispose();

            using var scopeLease = await scope.WaitAsync(Wait);
            Assert.False(second.IsCompleted);
        }
    }

    [Fact]
    public async Task AfterATransmission_BackgroundWaitsTheResumeDelay_SoTheNextPressGoesStraightOut()
    {
        var (registry, scheduler) = Make(resume: TimeSpan.FromMilliseconds(400), radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            var tx = await scheduler.AcquireAsync(Tx()).WaitAsync(Wait);
            var resume = scheduler.AcquireAsync(Background());
            tx.Dispose();

            await Task.Delay(100);
            Assert.False(resume.IsCompleted);
            using var nextPress = await scheduler.AcquireAsync(Tx("TX 2")).WaitAsync(Wait);
            nextPress.Dispose();

            using var resumed = await resume.WaitAsync(Wait);
        }
    }

    [Fact]
    public async Task TheOscilloscope_PreemptsBackgroundListening()
    {
        var (registry, scheduler) = Make(radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            var listening = await scheduler.AcquireAsync(Background()).WaitAsync(Wait);
            listening.PreemptRequested.Register(() => listening.Dispose());

            using var scope = await scheduler.AcquireAsync(Scope()).WaitAsync(Wait);
            Assert.True(listening.IsReleased);
        }
    }

    [Fact]
    public async Task WaitersOfEqualPriority_AreServedInTheOrderTheyAsked()
    {
        var (registry, scheduler) = Make(radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            var holder = await scheduler.AcquireAsync(Tx("TX 0")).WaitAsync(Wait);
            var a = scheduler.AcquireAsync(Tx("TX A"));
            var b = scheduler.AcquireAsync(Tx("TX B"));
            Assert.Equal(new[] { "TX A", "TX B" }, scheduler.Waiting.Select(r => r.Owner));

            holder.Dispose();
            var leaseA = await a.WaitAsync(Wait);
            Assert.False(b.IsCompleted);
            leaseA.Dispose();
            using var leaseB = await b.WaitAsync(Wait);
        }
    }

    [Fact]
    public async Task CancellingAWait_LeavesTheQueue()
    {
        var (registry, scheduler) = Make(radios: new StubRadio("1"));
        using (registry)
        using (scheduler)
        {
            using var holder = await scheduler.AcquireAsync(Scope()).WaitAsync(Wait);
            using var cts = new CancellationTokenSource();
            var waiting = scheduler.AcquireAsync(Scope("Second"), cts.Token);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Empty(scheduler.Waiting);
        }
    }

    [Fact]
    public async Task ARadioThatJoinsLater_ServesAWaitingRequest()
    {
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        var waiting = scheduler.AcquireAsync(Background());
        Assert.False(waiting.IsCompleted);

        registry.Add(new StubRadio("late"));

        using var lease = await waiting.WaitAsync(Wait);
        Assert.Equal("hackrf:late", lease.Host.Id);
    }
}
