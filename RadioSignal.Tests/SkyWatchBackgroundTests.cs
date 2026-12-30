using RadioSignal;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Sky Watch receiving for its log with no page open.</summary>
public sealed class SkyWatchBackgroundTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sky-watch-{Guid.NewGuid():N}.db");
    private readonly SkyWatchLog _log;
    private readonly RadioRegistry _registry = new();
    private readonly RadioScheduler _scheduler;
    private readonly RadioPipeline _pipeline;
    private readonly AdsbService _service;

    public SkyWatchBackgroundTests()
    {
        _log = new SkyWatchLog(_path);
        _registry.Add(new SilentRadio());
        _scheduler = new RadioScheduler(_registry, resumeDelay: TimeSpan.Zero);
        _pipeline = new RadioPipeline(315, _registry, _scheduler);
        _service = new AdsbService(_pipeline, new RadioPipelines(_pipeline), log: _log) { Plan = AdsbRadioPlan.One, PageGoneMs = 0 };
    }

    public void Dispose()
    {
        _service.StopAsync().Wait(5000);
        _service.Dispose();
        _pipeline.Dispose();
        _scheduler.Dispose();
        _registry.Dispose();
        _log.Dispose();
        foreach (string f in new[] { _path, _path + "-wal", _path + "-shm" }) File.Delete(f);
    }

    /// <summary>A radio that hears nothing, in real time.</summary>
    private sealed class SilentRadio : IRadioDevice
    {
        public RadioKind Kind => RadioKind.HackRf;
        public string? Serial => "1";
        public RadioCapabilities Capabilities => RadioCapabilities.HackRf;
        public string Name => "Silent radio";
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => true;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; } = 4;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => new Stream();
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }

        private sealed class Stream : IRadioRxStream
        {
            private volatile bool _disposed;
            public void Read(byte[] buffer)
            {
                Thread.Sleep(20);
                ObjectDisposedException.ThrowIf(_disposed, this);
                Array.Clear(buffer);
            }
            public long DroppedTransfers => 0;
            public double RingFill => 0;
            public RxTransferLog? TransferLog => null;
            public void Dispose() => _disposed = true;
        }
    }

    private RadioPriority? Held => _scheduler.LeaseOn("hackrf:1") is { Request.Owner: "ADS-B" } l ? l.Request.Priority : null;

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 250 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }

    [Fact]
    public async Task Off_the_last_page_stops_it_and_nothing_starts_it()
    {
        await _service.SuperviseAsync();
        Assert.False(_service.IsRunning);
        _service.AddViewer();
        await _service.EnsureRunningAsync();
        Assert.False(_service.IsSimulated);
        _service.RemoveViewer();
        await Until(() => !_service.IsRunning && Held == null);
        await _service.SuperviseAsync();
        Assert.False(_service.IsRunning);
    }

    [Fact]
    public async Task On_it_starts_by_itself_logs_and_ranks_below_everything_until_a_page_opens()
    {
        _service.KeepReceiving = true;
        await _service.SuperviseAsync();
        Assert.True(_service.IsRunning);
        Assert.False(_service.IsSimulated);
        Assert.Equal(RadioPriority.Monitor, Held);
        await Until(() => _log.HasAny(false));

        _service.AddViewer();
        await _service.EnsureRunningAsync();
        await Until(() => Held == RadioPriority.Background);
        _service.RemoveViewer();
        await Until(() => Held == RadioPriority.Monitor);
        Assert.True(_service.IsRunning);
    }

    [Fact]
    public async Task On_it_gives_the_radio_up_and_takes_it_back()
    {
        _service.KeepReceiving = true;
        await _service.SuperviseAsync();
        var post = await _scheduler.AcquireAsync(new RadioRequest { Owner = "Listening Post", Priority = RadioPriority.Background, Preemptible = true })
            .WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => _service.IsPaused);

        // A page opening meanwhile waits as a page does, so it outranks a Telemetry Hub that asked before it
        using var cancel = new CancellationTokenSource();
        var watch = _scheduler.AcquireAsync(new RadioRequest { Owner = "Telemetry Hub", Priority = RadioPriority.Monitor, Preemptible = true }, cancel.Token);
        _service.AddViewer();
        await Until(() => _scheduler.Waiting.Any(w => w is { Owner: "ADS-B", Priority: RadioPriority.Background }));
        post.Dispose();
        await Until(() => Held == RadioPriority.Background && !_service.IsPaused);
        Assert.False(watch.IsCompleted);
        cancel.Cancel();
    }

    [Fact]
    public async Task On_it_leaves_a_busy_radio_alone_and_never_simulates()
    {
        _service.KeepReceiving = true;
        using (await _scheduler.AcquireAsync(new RadioRequest { Owner = "Telemetry Hub", Priority = RadioPriority.Monitor, Preemptible = true }))
        {
            await _service.SuperviseAsync();
            Assert.False(_service.IsReceiving);
            Assert.False(_service.IsSimulated);
            Assert.Empty(_scheduler.Waiting);
        }
        await Until(() => Held == RadioPriority.Monitor && _service.IsReceiving);
    }

    [Fact]
    public async Task Stop_holds_until_started_again_and_the_choice_is_remembered()
    {
        _service.KeepReceiving = true;
        await _service.SuperviseAsync();
        await _service.StopAsync();
        await _service.SuperviseAsync();
        Assert.False(_service.IsRunning);
        await _service.StartAsync();
        Assert.True(_service.IsRunning);

        var again = new AdsbService(_pipeline, new RadioPipelines(_pipeline), log: _log);
        Assert.True(again.KeepReceiving);
        Assert.Equal(AdsbRadioPlan.One, again.Plan);
    }

    [Fact]
    public async Task With_the_log_off_it_does_not_run_in_the_background()
    {
        _service.KeepReceiving = true;
        _log.SetRetention(0, DateTime.UtcNow);
        await _service.SuperviseAsync();
        Assert.False(_service.IsRunning);
    }
}
