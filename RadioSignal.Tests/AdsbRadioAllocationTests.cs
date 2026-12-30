using RadioSignal;
using RadioSignal.Adsb;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Sky Watch sharing the radios with other tools: it runs on what is free, shows which receiver waits for a
/// radio and starts it when one comes free, and gives everything back when it is stopped at any moment, a start still under way included.
/// </summary>
public class AdsbRadioAllocationTests
{
    private sealed class QuietRadio(string serial, RadioKind kind) : IRadioDevice
    {
        public RadioKind Kind => kind;
        public string? Serial => serial;
        public RadioCapabilities Capabilities => kind == RadioKind.RtlSdr
            ? RadioCapabilities.HackRf with { Transmit = null, MaxSampleRateMHz = 2.56 }
            : RadioCapabilities.HackRf;
        public string Name => $"{kind} {serial}";
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => kind == RadioKind.HackRf;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; }
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => new QuietStream();
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class QuietStream : IRadioRxStream
    {
        private volatile bool _disposed;
        public void Read(byte[] buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Thread.Sleep(20);
            Array.Clear(buffer);
        }
        public long DroppedTransfers => 0;
        public double RingFill => 0;
        public RxTransferLog? TransferLog => null;
        public void Dispose() => _disposed = true;
    }

    /// <summary>A HackRF (the main radio) and two RTL-SDRs, as on the desk where this went wrong.</summary>
    private sealed class Desk : IDisposable
    {
        public RadioRegistry Registry { get; } = new();
        public RadioScheduler Scheduler { get; }
        public RadioPipeline Primary { get; }
        public RadioPipelines Pipelines { get; }
        public AdsbService Service { get; }
        public RadioHost HackRf { get; }
        public RadioHost Rtl1 { get; }
        public RadioHost Rtl2 { get; }

        public Desk()
        {
            Scheduler = new RadioScheduler(Registry, resumeDelay: TimeSpan.Zero);
            Primary = new RadioPipeline(433.92, Registry, Scheduler, () => null);
            var hackRf = new QuietRadio("1", RadioKind.HackRf);
            Primary.ConnectRadio(hackRf);
            HackRf = Registry.FindByDevice(hackRf)!;
            Rtl1 = Registry.Add(new QuietRadio("r1", RadioKind.RtlSdr));
            Rtl2 = Registry.Add(new QuietRadio("r2", RadioKind.RtlSdr));
            Pipelines = new RadioPipelines(Primary);
            Service = new AdsbService(Primary, Pipelines);
        }

        public Task<RadioLease> Take(RadioHost host, RadioPriority priority = RadioPriority.Background) =>
            Scheduler.AcquireAsync(new RadioRequest { Owner = "Listening Post", Priority = priority, Preemptible = true, RadioId = host.Id });

        public IEnumerable<string> HeldBySkyWatch =>
            Scheduler.Leases.Where(l => l.Request.Owner.StartsWith("ADS-B")).Select(l => l.Host.Id);

        public void Dispose()
        {
            Service.Dispose();
            Pipelines.Dispose();
            Scheduler.Dispose();
            Registry.Dispose();
        }
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static async Task Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(20);
        }
    }

    private static AdsbReceiverView Receiver(Desk desk, int id) => desk.Service.Receivers.Single(r => r.Id == id);

    [Theory]
    [InlineData(AdsbRadioPlan.Uat, 2)]
    [InlineData(AdsbRadioPlan.Diversity, 3)]
    [InlineData(AdsbRadioPlan.All, 3)]
    public async Task One_free_radio_receives_while_the_others_wait(AdsbRadioPlan plan, int receivers)
    {
        using var desk = new Desk();
        using var a = await desk.Take(desk.HackRf);
        using var b = await desk.Take(desk.Rtl1);
        desk.Service.Plan = plan;

        await desk.Service.StartAsync().WaitAsync(Wait);

        Assert.True(desk.Service.IsReceiving);
        Assert.False(desk.Service.IsSimulated);
        Assert.Equal(receivers, desk.Service.Receivers.Count);
        Assert.Equal(AdsbLinks.Es1090, Receiver(desk, 0).Link);
        Assert.False(Receiver(desk, 0).Waiting);
        Assert.All(desk.Service.Receivers.Skip(1), r => Assert.True(r.Waiting));
        Assert.Contains("Listening Post has", Receiver(desk, 1).Status);
        Assert.Equal("", desk.Service.Status);
        Assert.Equal(new[] { desk.Rtl2.Id }, desk.HeldBySkyWatch);
        await Task.Delay(1000);
        Assert.Null(a.PreemptReason);
        Assert.Null(b.PreemptReason);

        await desk.Service.StopAsync().WaitAsync(Wait);
        Assert.Empty(desk.HeldBySkyWatch);
        Assert.Empty(desk.Scheduler.Waiting);
        Assert.Empty(desk.Service.Receivers);
    }

    [Fact]
    public async Task A_waiting_receiver_starts_by_itself_when_a_radio_comes_free()
    {
        using var desk = new Desk();
        using var a = await desk.Take(desk.HackRf);
        var b = await desk.Take(desk.Rtl1);
        await desk.Service.StartAsync().WaitAsync(Wait);
        Assert.True(Receiver(desk, 1).Waiting);

        b.Dispose();
        await Until(() => !Receiver(desk, 1).Waiting);
        Assert.Equal(AdsbLinks.Uat978, Receiver(desk, 1).Link);
        Assert.Equal(desk.Rtl1.DisplayName, Receiver(desk, 1).Radio);
        Assert.False(Receiver(desk, 0).Waiting); // went on all along
        Assert.Contains(desk.Rtl1.DisplayName, desk.Service.SourceLabel);
        await desk.Service.StopAsync().WaitAsync(Wait);
        Assert.Empty(desk.HeldBySkyWatch);
    }

    [Fact]
    public async Task A_radio_given_back_for_a_moment_is_left_to_its_tool()
    {
        using var desk = new Desk();
        using var a = await desk.Take(desk.HackRf);
        var b = await desk.Take(desk.Rtl1);
        await desk.Service.StartAsync().WaitAsync(Wait);

        // The Listening Post changing bands
        b.Dispose();
        await Task.Delay(1200);
        using var again = await desk.Take(desk.Rtl1).WaitAsync(TimeSpan.FromSeconds(1));
        await Task.Delay(2500);
        Assert.True(Receiver(desk, 1).Waiting);
        Assert.Null(again.PreemptReason);
        await desk.Service.StopAsync().WaitAsync(Wait);
    }

    [Fact]
    public async Task Two_free_radios_receive_both_links()
    {
        using var desk = new Desk();
        using var a = await desk.Take(desk.HackRf);
        await desk.Service.StartAsync().WaitAsync(Wait);
        Assert.Equal(new[] { AdsbLinks.Es1090, AdsbLinks.Uat978 }, desk.Service.Receivers.Select(r => r.Link));
        Assert.DoesNotContain(desk.Service.Receivers, r => r.Waiting);
        await desk.Service.StopAsync().WaitAsync(Wait);
        Assert.Empty(desk.HeldBySkyWatch);
    }

    [Fact]
    public async Task A_second_radio_is_still_taken_from_unattended_watching()
    {
        using var desk = new Desk();
        using var a = await desk.Take(desk.HackRf);
        var watch = await desk.Take(desk.Rtl1, RadioPriority.Monitor);
        using var gives = watch.PreemptRequested.Register(watch.Dispose);
        await desk.Service.StartAsync().WaitAsync(Wait);
        Assert.DoesNotContain(desk.Service.Receivers, r => r.Waiting);
        await desk.Service.StopAsync().WaitAsync(Wait);
    }

    [Fact]
    public async Task A_second_radio_slow_to_be_given_back_does_not_hold_up_the_first()
    {
        using var desk = new Desk();
        using var a = await desk.Take(desk.HackRf);
        using var watch = await desk.Take(desk.Rtl1, RadioPriority.Monitor); // never answers
        var start = desk.Service.StartAsync();
        await Until(() => desk.Service.IsReceiving);
        Assert.False(start.IsCompleted);
        await start.WaitAsync(Wait);
        Assert.True(Receiver(desk, 1).Waiting);
        await desk.Service.StopAsync().WaitAsync(Wait);
        Assert.Empty(desk.Scheduler.Waiting);
    }

    [Fact]
    public async Task With_every_radio_busy_it_waits_and_takes_whichever_comes_free_for_1090_first()
    {
        using var desk = new Desk();
        var held = new[] { await desk.Take(desk.HackRf), await desk.Take(desk.Rtl1), await desk.Take(desk.Rtl2) };
        await desk.Service.StartAsync().WaitAsync(Wait);
        Assert.False(desk.Service.IsSimulated);
        Assert.False(desk.Service.IsReceiving);
        Assert.All(desk.Service.Receivers, r => Assert.True(r.Waiting));

        held[0].Dispose();
        await Until(() => desk.Service.IsReceiving);
        Assert.False(Receiver(desk, 0).Waiting);
        Assert.True(Receiver(desk, 1).Waiting);
        Assert.Equal(new[] { desk.HackRf.Id }, desk.HeldBySkyWatch);
        await desk.Service.StopAsync().WaitAsync(Wait);
        Assert.Empty(desk.HeldBySkyWatch);
    }

    [Fact]
    public async Task Stopping_while_it_waits_ends_the_wait_and_it_can_start_again()
    {
        using var desk = new Desk();
        var held = new[] { await desk.Take(desk.HackRf), await desk.Take(desk.Rtl1), await desk.Take(desk.Rtl2) };
        await desk.Service.StartAsync().WaitAsync(Wait);
        await desk.Service.StopAsync().WaitAsync(Wait);
        Assert.False(desk.Service.IsRunning);

        foreach (var lease in held) lease.Dispose();
        await desk.Service.EnsureRunningAsync().WaitAsync(Wait);
        Assert.Equal(2, desk.HeldBySkyWatch.Count());
        await desk.Service.StopAsync().WaitAsync(Wait);
        Assert.Empty(desk.Scheduler.Leases);
    }

    [Fact]
    public async Task A_radio_the_user_disables_is_let_go_and_taken_again_when_enabled()
    {
        using var desk = new Desk();
        using var a = await desk.Take(desk.HackRf);
        using var b = await desk.Take(desk.Rtl1);
        desk.Service.Plan = AdsbRadioPlan.One;
        await desk.Service.StartAsync().WaitAsync(Wait);
        Assert.Equal(new[] { desk.Rtl2.Id }, desk.HeldBySkyWatch);

        // As the Radio Manager does it
        desk.Registry.UpdateProfile(desk.Rtl2.Profile with { Enabled = false });
        desk.Scheduler.AskToGiveBack(desk.Rtl2.Id, "disabled");
        await Until(() => Receiver(desk, 0).Waiting && !desk.HeldBySkyWatch.Any());

        desk.Registry.UpdateProfile(desk.Rtl2.Profile with { Enabled = true });
        await Until(() => !Receiver(desk, 0).Waiting);
        Assert.Equal(new[] { desk.Rtl2.Id }, desk.HeldBySkyWatch);
        await desk.Service.StopAsync().WaitAsync(Wait);
    }

    [Fact]
    public async Task The_last_page_closing_during_a_start_leaves_no_radio_held()
    {
        using var desk = new Desk();
        using var a = await desk.Take(desk.HackRf);
        using var watch = await desk.Take(desk.Rtl1, RadioPriority.Monitor); // asked for the second radio, never answers
        desk.Service.AddViewer();
        var start = desk.Service.StartAsync();
        await Until(() => desk.HeldBySkyWatch.Any() && desk.Scheduler.Waiting.Count > 0);
        desk.Service.RemoveViewer();
        await start.WaitAsync(Wait);
        await Until(() => !desk.HeldBySkyWatch.Any() && !desk.Service.IsRunning);
    }

    [Fact]
    public async Task Two_pages_opening_at_once_share_one_start()
    {
        using var desk = new Desk();
        await Task.WhenAll(desk.Service.EnsureRunningAsync(), desk.Service.EnsureRunningAsync()).WaitAsync(Wait);
        Assert.Equal(2, desk.HeldBySkyWatch.Count());
        await desk.Service.StopAsync().WaitAsync(Wait);
        Assert.Empty(desk.HeldBySkyWatch);
    }
}
