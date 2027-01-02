using System.Diagnostics;
using RadioSignal;
using RadioSignal.TelemetryHub;
using RadioSignal.Protocols;
using RadioSignal.Radios;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>What one radio's worth of watches is doing, for the page.</summary>
public sealed record SegmentState(WatchSegment Segment, bool Listening, string? Radio, string Status, IReadOnlyList<WatchChannelState> Channels,
    double ClippedFraction, long DroppedTransfers, long BurstsDropped, bool HasInterference = false)
{
    /// <summary>The radio's gain, or null without a radio.</summary>
    public RadioGainState? Gain { get; init; }
}

/// <summary>The gain a radio listens with. <paramref name="Refused"/>: the radio did not take it.</summary>
public sealed record RadioGainState(string RadioId, RadioKind Kind, WatchGain Gain, bool Refused);

/// <summary>What is known of a device now, for the page.</summary>
public sealed record DeviceState(WatchDevice Device, DeviceEvent? Latest, LoggedEvent? Logged, bool Overdue, TimeSpan? Interval, bool LayoutMissing);

/// <summary>
/// Telemetry Hub: listens on the chosen frequencies with whatever radio is spare, logs the packets of the devices the
/// user named and passes them on. One for the server. It runs until it is stopped by hand, whether or not a page is
/// open, and starts again with the app if it was running.
/// <para>
/// One loop (<see cref="SuperviseAsync"/>) hands radios to segments; each segment then has a thread reading its radio
/// and one decoding. All state is behind <see cref="_gate"/>.
/// </para>
/// </summary>
public sealed class TelemetryHubService : IAsyncDisposable
{
    public const string Owner = "Telemetry Hub";

    private const double BlockSeconds = 0.05;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);

    private readonly RadioPipelines _pipelines;
    private readonly TelemetryHubSettingsStore _store;
    private readonly TelemetryHubLog _log;
    private readonly SignalStore _signals;
    private readonly WebhookSender _webhooks;
    private readonly MqttPublisher _mqtt;
    private readonly Func<DateTime> _utcNow;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _startStop = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly WebhookTriggers _triggers = new();
    private readonly Dictionary<string, DeviceEvent> _latest = new();
    private readonly Dictionary<string, LoggedEvent> _latestLogged = new();
    private readonly Dictionary<string, (IntervalLearner Learner, string WatchId)> _learners = new();
    private readonly HashSet<string> _overdue = new();
    private readonly Dictionary<string, DateTime> _setAside = new();
    private readonly Dictionary<string, bool> _covered = new();
    private readonly HashSet<Guid> _loggedNow = new();
    private List<SegmentRun> _runs = new();
    private bool _replan;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private DateTime _nextUpkeep, _nextAlive;
    private int _newSenders;

    private sealed class SegmentRun
    {
        public required WatchSegment Segment { get; init; }
        public required IReadOnlyList<WatchSpec> Watches { get; init; }
        public CancellationTokenSource? Cts;
        public Task? Task;
        public RadioHost? Host;
        public TelemetryHubReceiver? Receiver;
        public const string Starting = "Starting…";
        public string Status = Starting;
        public long DroppedTransfers;
        public bool Active => Task is { IsCompleted: false };
        public RadioPipeline.RxLease? Lease;
        /// <summary>Held while the radio's gain is set, which takes a while on a probe.</summary>
        public readonly object GainGate = new();
        public WatchGain? AppliedGain;
        public bool GainRefused;
    }

    /// <param name="protocols">Only asked for so that the protocols saved in Protocol Studio are loaded before the first packet, with no page open.</param>
    public TelemetryHubService(RadioPipelines pipelines, IConfiguration configuration, ProtocolRepository protocols)
        : this(pipelines, DirectoryFor(configuration), simulate: configuration.GetValue<bool>("TelemetryHub:Simulate"))
    {
    }

    /// <summary>Simulated packets go in a log of their own, never among real ones.</summary>
    private static string DirectoryFor(IConfiguration configuration) => configuration["TelemetryHub:DataDirectory"]
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal",
            configuration.GetValue<bool>("TelemetryHub:Simulate") ? "telemetry-hub-simulated" : "");

    public TelemetryHubService(RadioPipelines pipelines, string directory, bool simulate = false, WebhookSender? webhooks = null,
        Func<IMqttLink>? mqttLink = null, Func<DateTime>? utcNow = null)
    {
        _pipelines = pipelines;
        IsSimulated = simulate;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        var files = TelemetryHubFiles.In(directory);
        _store = new TelemetryHubSettingsStore(files.Settings);
        _log = new TelemetryHubLog(files.Log);
        _signals = new SignalStore(files.Signals);
        _webhooks = webhooks ?? new WebhookSender();
        _webhooks.Changed += RaiseChanged;
        _mqtt = new MqttPublisher(() => _store.Current.MqttTopics, topics => _store.Update(s => s with { MqttTopics = topics }), mqttLink, _utcNow);
        _mqtt.Changed += RaiseChanged;
        _pipelines.Scheduler.Changed += Wake;
        _pipelines.Scheduler.Registry.Changed += OnRadiosChanged;

        _log.CloseAfterRestart("RadioSignal was closed");
        _newSenders = _log.Senders().Count(s => !s.Seen);
        foreach (var device in _store.Current.Devices)
            LoadDevice(device);
        ConfigureMqtt();
    }

    public bool IsSimulated { get; }

    /// <summary>Started, whether or not a radio is free right now.</summary>
    public bool IsRunning { get; private set; }

    public TelemetryHubSettings Settings => _store.Current;

    public string? SettingsError => _store.Error;

    /// <summary>Unknown senders that appeared since the user last looked at the inbox.</summary>
    public int NewSenders => Volatile.Read(ref _newSenders);

    public string MqttStatus => _mqtt.Status;

    public bool MqttConnected => _mqtt.IsConnected;

    public TelemetryHubLog Log => _log;

    public WebhookSender Webhooks => _webhooks;

    /// <summary>Something the page shows changed. Raised from any thread, and often.</summary>
    public event Action? Changed;

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Console.WriteLine($"[TelemetryHub] A page failed to update: {ex.Message}"); }
    }

    // ---- What the page shows ----

    /// <summary>In words: what it is doing, or what keeps it from listening.</summary>
    public string Status
    {
        get
        {
            if (!IsRunning)
                return "Stopped";
            lock (_gate)
            {
                if (_runs.Count == 0)
                    return "Nothing to listen for: add a watch";
                var on = _runs.Where(r => r.Receiver != null).ToList();
                if (on.Count == 0)
                    return _runs[0].Status;
                string radios = string.Join(", ", on.Select(r => r.Host?.DisplayName ?? "simulated air").Distinct());
                return on.Count == _runs.Count ? $"Listening on {radios}" : $"Listening on {radios}; part of it is waiting";
            }
        }
    }

    public bool IsListening
    {
        get { lock (_gate) return IsRunning && _runs.Any(r => r.Receiver != null); }
    }

    public IReadOnlyList<SegmentState> Segments
    {
        get
        {
            lock (_gate)
                return _runs.Select(r => new SegmentState(r.Segment, r.Receiver != null, r.Host?.DisplayName, r.Status,
                    r.Receiver?.Channels ?? Array.Empty<WatchChannelState>(), r.Receiver?.ClippedFraction ?? 0, r.DroppedTransfers,
                    r.Receiver?.BurstsDropped ?? 0, r.Receiver?.HasInterference ?? false)
                {
                    Gain = r.Host is { } host ? new RadioGainState(host.Id, host.HardwareKind, GainFor(r, host), r.GainRefused) : null,
                }).ToArray();
        }
    }

    public IReadOnlyList<DeviceState> Devices
    {
        get
        {
            lock (_gate)
                return _store.Current.Devices.Select(d => new DeviceState(d, _latest.GetValueOrDefault(d.Id), _latestLogged.GetValueOrDefault(d.Id),
                    _overdue.Contains(d.Id), _learners.TryGetValue(d.Id, out var l) ? l.Learner.Interval : null, PacketMatcher.IsLayoutMissing(d))).ToArray();
        }
    }

    public IReadOnlyList<InboxSender> Inbox => _log.Senders();

    public bool HasSignal(string senderKey) => _signals.Has(senderKey);

    public void MarkInboxSeen()
    {
        if (Interlocked.Exchange(ref _newSenders, 0) == 0)
            return;
        _log.MarkSeen();
        RaiseChanged();
    }

    // ---- Start and stop ----

    /// <summary>Starts listening, and remembers to do so again when the app restarts.</summary>
    public async Task StartAsync()
    {
        await _startStop.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsRunning)
                return;
            _store.Update(s => s.Running ? s : s with { Running = true });
            IsRunning = true;
            _replan = true;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => SuperviseAsync(_cts.Token));
            ConfigureMqtt();
        }
        finally
        {
            _startStop.Release();
        }
        RaiseChanged();
    }

    /// <summary>Starts if it was running when the app closed.</summary>
    public Task ResumeAsync() => _store.Current.Running ? StartAsync() : Task.CompletedTask;

    public Task StopAsync() => StopAsync("Stopped", forget: true);

    private async Task StopAsync(string reason, bool forget)
    {
        await _startStop.WaitAsync().ConfigureAwait(false);
        try
        {
            if (forget)
                _store.Update(s => s.Running ? s with { Running = false } : s);
            if (!IsRunning)
                return;
            _cts!.Cancel();
            try { await _loop!.ConfigureAwait(false); }
            catch (Exception ex) { Console.WriteLine($"[TelemetryHub] Stopping: {ex.Message}"); }
            IsRunning = false;
            _cts.Dispose();
            lock (_gate)
            {
                foreach (var watch in _store.Current.Watches)
                    Cover(watch.Id, false, reason);
                _covered.Clear();
            }
            ConfigureMqtt();
        }
        finally
        {
            _startStop.Release();
        }
        RaiseChanged();
    }

    /// <summary>
    /// Gives a radio back and leaves it alone for a little while, so that something which can't ask the scheduler for it
    /// (making it the main radio) can take it.
    /// </summary>
    public async Task GiveBackAsync(RadioHost host)
    {
        Task? task = null;
        lock (_gate)
        {
            _setAside[host.Id] = _utcNow() + TimeSpan.FromSeconds(5);
            if (_runs.FirstOrDefault(r => r.Host?.Id == host.Id && r.Active) is { } run)
            {
                run.Cts!.Cancel();
                task = run.Task;
            }
        }
        if (task != null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void OnRadiosChanged()
    {
        lock (_gate)
            _replan = true;
        Wake();
    }

    // ---- Radios ----

    private async Task SuperviseAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await ArrangeAsync(token).ConfigureAwait(false);
                    CheckOverdue();
                    Upkeep();
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Console.WriteLine($"[TelemetryHub] {ex}");
                }
                await _wake.WaitAsync(Tick, token).ConfigureAwait(false);
                // Several changes come together when a radio changes hands
                await Task.Delay(50, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            List<SegmentRun> runs;
            lock (_gate)
            {
                runs = _runs;
                _runs = new();
            }
            await StopRunsAsync(runs).ConfigureAwait(false);
        }
    }

    private static async Task StopRunsAsync(IReadOnlyList<SegmentRun> runs)
    {
        foreach (var run in runs)
            run.Cts?.Cancel();
        foreach (var run in runs)
        {
            if (run.Task != null)
                await run.Task.ConfigureAwait(false);
        }
    }

    /// <summary>Gives every segment that has no radio one, in the watches' order.</summary>
    private async Task ArrangeAsync(CancellationToken token)
    {
        bool replan;
        lock (_gate)
            (replan, _replan) = (_replan, false);
        if (replan)
            await ReplanAsync().ConfigureAwait(false);

        List<SegmentRun> runs;
        lock (_gate)
            runs = _runs;
        for (int i = 0; i < runs.Count && !token.IsCancellationRequested; i++)
        {
            var run = runs[i];
            if (run.Active)
                continue;
            if (IsSimulated)
            {
                Launch(run, null, t => ReadSimulated(run, t), token);
                continue;
            }
            var host = FreeRadioFor(run);
            if (host == null)
            {
                // Watches are served in the order listed: a later one gives its radio up
                var later = runs.Skip(i + 1).LastOrDefault(r => r.Active && r.Host != null && CanServe(r.Host, run));
                if (later != null)
                {
                    later.Cts!.Cancel();
                    await later.Task!.ConfigureAwait(false);
                    host = FreeRadioFor(run);
                }
            }
            if (host == null)
                SetWaiting(run, WhyNone(run));
            else
                await OpenAsync(run, host, token).ConfigureAwait(false);
        }
    }

    private async Task ReplanAsync()
    {
        var settings = _store.Current;
        var radios = _pipelines.Scheduler.Registry.Hosts.Where(h => h.Profile.Enabled).Select(h => h.Capabilities).ToList();
        var plan = TelemetryHubPlanner.Plan(settings.Watches, radios);
        List<SegmentRun> old;
        lock (_gate)
        {
            old = _runs;
            // A radio that comes or goes usually changes nothing for the others
            if (old.Select(r => Describe(r.Segment, r.Watches)).SequenceEqual(plan.Select(p => Describe(p, settings.Watches))))
                return;
            _runs = plan.Select(p => new SegmentRun { Segment = p, Watches = settings.Watches.Where(w => p.WatchIds.Contains(w.Id)).ToArray() }).ToList();
        }
        await StopRunsAsync(old).ConfigureAwait(false);
        RaiseChanged();
    }

    private static string Describe(WatchSegment segment, IReadOnlyList<WatchSpec> watches) =>
        $"{segment.CenterMHz:R} {segment.SampleRateMHz:R} {string.Join(';', segment.Channels)} "
        + string.Join(';', watches.Where(w => segment.WatchIds.Contains(w.Id)).Select(w => $"{w.Id} {string.Join(',', w.Protocols)}"));

    /// <summary>How <paramref name="host"/> would be set for a segment.</summary>
    private static (double RateMHz, double FilterMHz) SetupFor(WatchSegment segment, RadioHost host)
    {
        double reach = 2 * Math.Max(segment.Span.HighMHz - segment.CenterMHz, segment.CenterMHz - segment.Span.LowMHz);
        if (host.HardwareKind == RadioKind.RtlSdr)
            return (segment.SampleRateMHz, segment.SampleRateMHz);
        // A HackRF's narrowest filters are too wide for 2.4 MSPS: sample faster, or neighbours fold into the band
        double rate = Math.Max(segment.SampleRateMHz, Math.Min(4, host.Capabilities.MaxSampleRateMHz));
        return (rate, Math.Clamp(reach * 1.2, 1.75, Math.Max(1.75, rate * 0.9)));
    }

    private static RadioRequest RequestFor(SegmentRun run, RadioHost host)
    {
        var (_, filter) = SetupFor(run.Segment, host);
        return new RadioRequest
        {
            Owner = Owner,
            Priority = RadioPriority.Monitor,
            Preemptible = true,
            Span = FrequencyRange.Around(run.Segment.CenterMHz, filter),
            MinSampleRateMHz = run.Segment.SampleRateMHz,
        };
    }

    private static bool CanServe(RadioHost host, SegmentRun run) =>
        (!host.Capabilities.IsChannelizing || host.Capabilities.CanPackBand) && RadioScheduler.CanServe(host, RequestFor(run, host), out _);

    private bool IsSetAside(RadioHost host)
    {
        lock (_gate)
            return _setAside.TryGetValue(host.Id, out var until) && until > _utcNow();
    }

    private RadioHost? FreeRadioFor(SegmentRun run)
    {
        var scheduler = _pipelines.Scheduler;
        var waiting = scheduler.Waiting;
        var free = scheduler.Registry.Hosts.Where(h => CanServe(h, run) && !IsSetAside(h) && scheduler.LeaseOn(h.Id) == null
            && !waiting.Any(w => RadioScheduler.CanServe(h, w, out _))).ToList();
        if (free.Count == 0)
            return null;
        string? main = _pipelines.Primary.RadioIdInUse;
        // The request is the same for every radio but for its filter's width, which doesn't rank them
        return scheduler.Place(RequestFor(run, free[0]) with { Span = run.Segment.Span, Match = free.Contains }, h => h.Id == main ? 1 : 0);
    }

    private string WhyNone(SegmentRun run)
    {
        var hosts = _pipelines.Scheduler.Registry.Hosts;
        if (hosts.Count == 0)
            return "No radio is connected";
        var able = hosts.Where(h => CanServe(h, run)).ToList();
        if (able.Count == 0)
        {
            RadioScheduler.CanServe(hosts[0], RequestFor(run, hosts[0]), out string why);
            return hosts.Count == 1 && why.Length > 0 ? $"{hosts[0].DisplayName} can't be used: {why}" : $"No radio can receive {run.Segment.Span}";
        }
        var holders = able.Select(h => (Host: h, Lease: _pipelines.Scheduler.LeaseOn(h.Id))).Where(x => x.Lease != null).ToList();
        if (holders.Count == 0)
        {
            // Released since it was found taken, or set aside for a moment: why it stopped listening still holds, and is what the log should say
            lock (_gate)
                return run.Status == SegmentRun.Starting ? "No radio free" : run.Status;
        }
        return holders.All(h => h.Lease!.Request.Owner == Owner)
            ? "No radio free: the watches above it have them all"
            : "Paused: " + string.Join(", ", holders.Where(h => h.Lease!.Request.Owner != Owner).Select(h => $"{h.Lease!.Request.Owner} has {h.Host.DisplayName}"));
    }

    private async Task OpenAsync(SegmentRun run, RadioHost host, CancellationToken token)
    {
        var pipeline = _pipelines.For(host);
        if (pipeline == null)
        {
            SetWaiting(run, $"{host.DisplayName} could not be opened");
            SetAside(host, 10);
            return;
        }
        var (rate, filter) = SetupFor(run.Segment, host);
        var gain = GainFor(run, host);
        RadioPipeline.RxLease? lease = null;
        using (var patience = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            // Someone more urgent may ask for it at this moment. Don't wait behind them: another radio may be free
            patience.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                lease = host.Capabilities.IsChannelizing
                    ? await pipeline.OpenPackedRxAsync(run.Segment.CenterMHz, rate, filter, TelemetryHubReceiver.FftSize, gain.Amp,
                        patience.Token, Owner, gain.LnaDb, gain.VgaDb, RadioPriority.Monitor).ConfigureAwait(false)
                    : await pipeline.OpenRawRxAsync(run.Segment.CenterMHz, rate, filter, gain.Amp, patience.Token, Owner,
                        gain.LnaDb, gain.VgaDb, RadioPriority.Monitor).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                SetWaiting(run, WhyNone(run));
                return;
            }
            catch (RadioRequestRejectedException ex)
            {
                SetWaiting(run, ex.Message);
                return;
            }
        }
        if (lease == null)
        {
            SetWaiting(run, $"{host.DisplayName} could not be started");
            SetAside(host, 10);
            return;
        }
        lock (_gate)
            (run.Lease, run.AppliedGain, run.GainRefused) = (lease, gain, false);
        Launch(run, host, t => ReadRadio(run, lease, rate, t), token);
    }

    /// <summary>The gain as it is set now, not when the segment was planned.</summary>
    private WatchGain GainFor(SegmentRun run, RadioHost host) =>
        WatchGain.Of(_store.Current.Watches.Where(w => run.Segment.WatchIds.Contains(w.Id)).ToArray(), host.Id, host.HardwareKind);

    /// <summary>
    /// Sets the gain of a radio that is listening, live, and remembers it for that radio in every watch it serves now.
    /// </summary>
    public void SetGain(string radioId, WatchGain gain)
    {
        SegmentRun? run;
        RadioHost? host;
        lock (_gate)
        {
            run = _runs.FirstOrDefault(r => r.Host?.Id == radioId);
            host = run?.Host;
        }
        if (run == null || host == null)
            return;
        string key = WatchGain.KeyFor(host.Id, host.HardwareKind);
        gain = gain.For(host.HardwareKind);
        Update(s => s with
        {
            Watches = s.Watches.Select(w => run.Segment.WatchIds.Contains(w.Id)
                ? w with { Gains = new Dictionary<string, WatchGain>(w.Gains) { [key] = gain } } : w).ToArray(),
        });
        // A probe answers over the network: the page doesn't wait for it
        _ = Task.Run(() => ApplyGain(run));
    }

    /// <summary>Gives a segment's radio the gain that is set now, if it has another. Whichever call comes last applies the latest.</summary>
    private void ApplyGain(SegmentRun run)
    {
        lock (run.GainGate)
        {
            RadioPipeline.RxLease? lease;
            WatchGain wanted;
            lock (_gate)
            {
                if (run.Lease == null || run.Host == null)
                    return;
                lease = run.Lease;
                wanted = GainFor(run, run.Host);
                if (wanted == run.AppliedGain && !run.GainRefused)
                    return;
            }
            bool taken = lease.SetGains(wanted.LnaDb, wanted.VgaDb, wanted.Amp);
            lock (_gate)
            {
                if (run.Lease != lease)
                    return;
                run.GainRefused = !taken;
                if (taken)
                    run.AppliedGain = wanted;
                // Even a refused change may have been made in part
                run.Receiver?.GainChanged();
            }
        }
        RaiseChanged();
    }

    private void SetAside(RadioHost host, double seconds)
    {
        lock (_gate)
            _setAside[host.Id] = _utcNow() + TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Starts the thread that reads a segment's samples until it is stopped or loses its radio.</summary>
    private void Launch(SegmentRun run, RadioHost? host, Func<CancellationToken, string> read, CancellationToken token)
    {
        lock (_gate)
        {
            run.Host = host;
            run.Cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var stop = run.Cts.Token;
            run.Task = Task.Factory.StartNew(() =>
            {
                string ended;
                try { ended = read(stop); }
                catch (Exception ex)
                {
                    Console.WriteLine($"[TelemetryHub] {host?.DisplayName}: {ex}");
                    ended = $"Stopped: {ex.Message}";
                }
                lock (_gate)
                {
                    run.Receiver = null;
                    run.Host = null;
                    run.Lease = null;
                }
                if (!token.IsCancellationRequested)
                    SetWaiting(run, ended);
                Wake();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private TelemetryHubReceiver NewReceiver(SegmentRun run, double rateMHz)
    {
        string radio = run.Host?.DisplayName ?? "Simulated";
        var receiver = new TelemetryHubReceiver(run.Segment, rateMHz, run.Watches)
        {
            PreferredProtocols = () => _store.Current.Devices.Select(d => d.Protocol).ToHashSet(StringComparer.OrdinalIgnoreCase),
        };
        receiver.Events.CopiesNeeded = CopiesNeeded;
        receiver.Events.Trusted = e => Handle(e, radio, run.Segment);
        receiver.Events.Ended = HandleEnd;
        lock (_gate)
        {
            run.Receiver = receiver;
            run.Status = $"Listening on {radio}";
        }
        CoverRun(run, true, "");
        RaiseChanged();
        return receiver;
    }

    /// <summary>Reads a radio until told to stop, or until it is wanted back. Returns why it ended.</summary>
    private string ReadRadio(SegmentRun run, RadioPipeline.RxLease lease, double rateMHz, CancellationToken token)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        string radio = run.Host!.DisplayName;
        var host = run.Host;
        using (lease)
        using (lease.PreemptRequested.Register(lease.Dispose))
        using (token.Register(lease.Dispose))
        using (var receiver = NewReceiver(run, rateMHz))
        {
            // It may have been changed while the radio was being opened
            ApplyGain(run);
            try
            {
                if (lease is RadioPipeline.PackedRxLease packed)
                {
                    packed.Stream.SetChannels(receiver.PackedChannels);
                    while (!token.IsCancellationRequested && !lease.IsPreempted)
                    {
                        receiver.Process(packed.Stream.ReadBlock(), _utcNow());
                        run.DroppedTransfers = packed.Stream.DroppedTransfers;
                    }
                }
                else
                {
                    var raw = (RadioPipeline.RawRxLease)lease;
                    var buffer = new byte[(int)(rateMHz * 1e6 * BlockSeconds) * 2];
                    while (!token.IsCancellationRequested && !lease.IsPreempted)
                    {
                        raw.Stream.Read(buffer);
                        receiver.Process(buffer, _utcNow());
                        run.DroppedTransfers = raw.Stream.DroppedTransfers;
                    }
                }
            }
            catch (Exception) when (lease.IsPreempted || token.IsCancellationRequested)
            {
                // The read was cut short by giving the radio back
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TelemetryHub] {radio}: the stream ended: {ex.Message}");
                SetAside(host, 10);
                return $"{radio} stopped: {ex.Message}";
            }
        }
        return lease.IsPreempted ? $"Paused: {lease.PreemptReason}" : "Waiting for a radio";
    }

    private string ReadSimulated(SegmentRun run, CancellationToken token)
    {
        double rate = run.Segment.SampleRateMHz;
        using var receiver = NewReceiver(run, rate);
        var air = new TelemetryHubSimulator(rate, run.Segment.CenterMHz);
        var buffer = new byte[(int)(rate * 1e6 * BlockSeconds) * 2];
        var clock = Stopwatch.StartNew();
        for (long block = 1; !token.IsCancellationRequested; block++)
        {
            double ahead = block * BlockSeconds - clock.Elapsed.TotalSeconds;
            if (ahead > 0)
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(ahead));
            air.Fill(buffer);
            receiver.Process(buffer, _utcNow());
        }
        return "Stopped";
    }

    private void SetWaiting(SegmentRun run, string status)
    {
        lock (_gate)
        {
            if (run.Status == status)
                return;
            run.Status = status;
        }
        CoverRun(run, false, status);
        RaiseChanged();
    }

    // ---- Coverage ----

    private void CoverRun(SegmentRun run, bool listening, string reason)
    {
        lock (_gate)
        {
            if (!_runs.Contains(run))
                return;
            foreach (string id in run.Segment.WatchIds)
            {
                // A band over several radios is only covered while all of them listen
                var missing = _runs.FirstOrDefault(r => r != run && r.Segment.WatchIds.Contains(id) && r.Receiver == null);
                Cover(id, listening && missing == null, listening && missing != null ? missing.Status : reason);
            }
        }
    }

    private void Cover(string watchId, bool listening, string reason)
    {
        var now = _utcNow();
        _log.SetCoverage(watchId, now, listening, reason);
        if (_covered.TryGetValue(watchId, out bool was) && was == listening)
            return;
        _covered[watchId] = listening;
        foreach (var (learner, heardOn) in _learners.Values)
        {
            if (heardOn != watchId)
                continue;
            learner.GapEnded(now);
            if (!listening)
                learner.Gap(now, null);
        }
    }

    private void CheckOverdue()
    {
        var due = new List<(WatchDevice Device, IReadOnlyList<Webhook> Hooks, DeviceEvent Last)>();
        lock (_gate)
        {
            var now = _utcNow();
            foreach (var device in _store.Current.Devices)
            {
                if (device.Kind == WatchDeviceKind.Sensor && _learners.TryGetValue(device.Id, out var l) && l.Learner.IsOverdue(now)
                    && _latest.TryGetValue(device.Id, out var last) && _overdue.Add(device.Id))
                    due.Add((device, _triggers.OnOverdue(device, true, now), last with { Device = device }));
            }
        }
        foreach (var (device, hooks, last) in due)
        {
            Console.WriteLine($"[TelemetryHub] {device.Name} is overdue");
            _mqtt.SetOverdue(device.Id, true);
            foreach (var hook in hooks)
                _ = _webhooks.Send(hook, last);
        }
        if (due.Count > 0)
            RaiseChanged();
    }

    private void Upkeep()
    {
        var now = _utcNow();
        if (now >= _nextAlive)
        {
            _nextAlive = now.AddMinutes(1);
            _log.NoteAlive(now);
        }
        if (now < _nextUpkeep)
            return;
        _nextUpkeep = now.AddHours(1);
        var settings = _store.Current;
        foreach (string key in _log.Prune(now.AddDays(-settings.KeepDeviceDays), now.AddDays(-settings.KeepInboxDays)))
            _signals.Delete(key);
    }

    // ---- Packets (on the decoders' threads) ----

    private int CopiesNeeded(PacketEvent e)
    {
        if (e.HasValidChecksum)
            return 1;
        var match = PacketMatcher.Match(_store.Current.Devices, e.Protocol, e.Bits);
        // A layout may have a checksum where its protocol has none
        return match.Device == null ? 2 : match.Reading!.HasChecksum ? 1 : match.Device.MinCopies;
    }

    /// <summary>A packet that can be trusted: whose it is, then the log, then those it is passed on to.</summary>
    public void Handle(PacketEvent e, string radio, WatchSegment segment)
    {
        var settings = _store.Current;
        var match = PacketMatcher.Match(settings.Devices, e.Protocol, e.Bits);
        bool byUs = SentByUs(e.StartUtc, e.EndUtc);
        var logged = new LoggedEvent
        {
            Id = e.Id,
            Utc = e.StartUtc,
            WatchId = e.WatchId,
            Protocol = e.Protocol,
            Bits = e.Bits,
            Copies = e.Copies,
            DurationMs = Math.Round((e.EndUtc - e.StartUtc).TotalMilliseconds),
            FrequencyMHz = e.Strongest.FrequencyMHz,
            SignalDbfs = e.Strongest.SignalDbfs,
            SnrDb = e.Strongest.SnrDb,
            Radio = radio,
            Note = byUs ? "Sent by us" : match.Conflict.Count > 0 ? $"Claimed by {string.Join(" and ", match.Conflict.Select(d => d.Name))}" : "",
        };

        if (match.Device == null)
        {
            HandleUnknown(e, logged, settings, segment, known: match.Conflict.Count > 0 || byUs);
            return;
        }

        var device = match.Device;
        var now = new DeviceEvent(e.Id, e.StartUtc, device, match.Reading!.Fields);
        logged = logged with { DeviceId = device.Id, Values = ValuesOf(now.Fields, device.Keep) };
        IReadOnlyList<Webhook> hooks = Array.Empty<Webhook>();
        bool heardAgain = false;
        lock (_gate)
        {
            _loggedNow.Add(e.Id);
            _log.Add(logged);
            if (!byUs)
            {
                hooks = _triggers.OnEvent(now, _latest.GetValueOrDefault(device.Id));
                heardAgain = _overdue.Remove(device.Id);
                if (heardAgain)
                    hooks = hooks.Concat(_triggers.OnOverdue(device, false, e.StartUtc)).ToArray();
                var learner = _learners.TryGetValue(device.Id, out var l) ? l.Learner : new IntervalLearner();
                learner.Heard(e.StartUtc);
                _learners[device.Id] = (learner, e.WatchId);
            }
            _latest[device.Id] = now;
            _latestLogged[device.Id] = logged;
        }
        if (!byUs)
        {
            foreach (var hook in hooks)
                _ = _webhooks.Send(hook, now);
            if (heardAgain)
                _mqtt.SetOverdue(device.Id, false);
            if (device.PublishMqtt)
                _mqtt.Publish(now);
        }
        RaiseChanged();
    }

    private void HandleUnknown(PacketEvent e, LoggedEvent logged, TelemetryHubSettings settings, WatchSegment segment, bool known)
    {
        var sender = PacketMatcher.Guess(e.Protocol, e.Bits);
        if (settings.Ignored.Any(r => Covers(r, sender.Key, e.Protocol, e.Bits, e.WatchId)))
            return;
        var reading = PacketMatcher.Read(e.Protocol, sender.Layout, e.Bits);
        logged = logged with { SenderKey = known ? null : sender.Key, Values = reading == null ? Array.Empty<LoggedValue>() : ValuesOf(reading.Fields, null) };
        lock (_gate)
        {
            _loggedNow.Add(e.Id);
            _log.Add(logged);
            // Neither a packet of ours nor one two devices claim is a new sender
            if (!known && _log.Heard(sender, logged))
                Interlocked.Increment(ref _newSenders);
        }
        if (!known && settings.KeepUnknownSignals && e.Strongest.Burst is { } burst && burst.Channel < segment.Channels.Count)
            _signals.Save(sender.Key, burst, segment.Channels[burst.Channel], settings.MaxSignalsMB);
        RaiseChanged();
    }

    internal static bool Covers(IgnoreRule rule, string senderKey, string protocol, string bits, string watchId) => rule.Scope switch
    {
        IgnoreScope.Sender => rule.SenderKey == senderKey,
        IgnoreScope.Packet => rule.Protocol == protocol && rule.Bits == bits,
        _ => rule.Protocol == protocol && rule.WatchId == watchId,
    };

    public void HandleEnd(PacketEvent e)
    {
        lock (_gate)
        {
            if (!_loggedNow.Remove(e.Id))
                return;
            double duration = Math.Round((e.EndUtc - e.StartUtc).TotalMilliseconds);
            _log.Finish(e.Id, e.Copies, duration, e.Strongest.FrequencyMHz, e.Strongest.SignalDbfs, e.Strongest.SnrDb);
            foreach (var (id, last) in _latestLogged)
            {
                if (last.Id == e.Id)
                {
                    _latestLogged[id] = last with { Copies = e.Copies, DurationMs = duration, FrequencyMHz = e.Strongest.FrequencyMHz, SnrDb = e.Strongest.SnrDb, SignalDbfs = e.Strongest.SignalDbfs };
                    break;
                }
            }
        }
        RaiseChanged();
    }

    /// <summary>
    /// Whether one of our radios was transmitting at the time. Acting on our own transmissions could loop: a button that
    /// calls a webhook that presses the button.
    /// </summary>
    private bool SentByUs(DateTime startUtc, DateTime endUtc)
    {
        var from = startUtc - TimeSpan.FromMilliseconds(200);
        var to = endUtc + TimeSpan.FromMilliseconds(200);
        if (_pipelines.Scheduler.Leases.Any(l => l.Request.Transmit && l.GrantedUtc <= to))
            return true;
        var began = new Dictionary<string, DateTime>();
        foreach (var entry in _pipelines.Scheduler.History)
        {
            if (entry.Priority != RadioPriority.Transmit || entry.RadioId == null)
                continue;
            if (entry.Kind == SchedulerEventKind.Granted)
                began[entry.RadioId] = entry.Utc;
            else if (entry.Kind == SchedulerEventKind.Released && began.Remove(entry.RadioId, out var start) && start <= to && entry.Utc >= from)
                return true;
        }
        return false;
    }

    private static IReadOnlyList<LoggedValue> ValuesOf(IReadOnlyList<FieldReading> fields, IReadOnlyList<string>? keep) => fields
        .Where(f => keep == null || keep.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
        .Select(f => new LoggedValue(f.Name, f.Number, f.Text, f.Unit, f.Value))
        .ToArray();

    // ---- Settings ----

    private void ConfigureMqtt()
    {
        var settings = _store.Current;
        _mqtt.Configure(settings.Mqtt, settings.Devices, IsRunning);
    }

    /// <summary>Changes the settings and applies them at once.</summary>
    public void Update(Func<TelemetryHubSettings, TelemetryHubSettings> change)
    {
        var before = _store.Current;
        var after = _store.Update(change);
        if (!before.Watches.SequenceEqual(after.Watches))
        {
            lock (_gate)
            {
                _replan = true;
                foreach (var gone in before.Watches.Where(w => !after.Watches.Any(a => a.Id == w.Id && a.Enabled)))
                {
                    if (_covered.ContainsKey(gone.Id))
                        Cover(gone.Id, false, "The watch was switched off");
                }
            }
            Wake();
        }
        if (before.KeepUnknownSignals && !after.KeepUnknownSignals)
            _signals.DeleteAll();
        ConfigureMqtt();
        RaiseChanged();
    }

    /// <summary>What is wrong with a device as described, or null when it can be saved.</summary>
    public string? Validate(WatchDevice device)
    {
        if (string.IsNullOrWhiteSpace(device.Name))
            return "Give the device a name.";
        if (device.Identity.Count == 0)
            return "Choose at least one field that tells this device from others.";
        if (PacketMatcher.IsLayoutMissing(device))
            return "The protocol or layout no longer has these fields.";
        if (device.MinCopies is < 1 or > 20)
            return "The number of copies must be from 1 to 20.";
        var same = _store.Current.Devices.FirstOrDefault(d => d.Id != device.Id && d.Protocol == device.Protocol && d.Layout == device.Layout
            && d.Identity.Count == device.Identity.Count
            && d.Identity.All(i => device.Identity.TryGetValue(i.Key, out string? v) && string.Equals(v, i.Value, StringComparison.OrdinalIgnoreCase)));
        return same != null ? $"{same.Name} already has the same identity." : null;
    }

    /// <summary>
    /// Adds or changes a device. Packets that it now claims leave the inbox and become its history.
    /// </summary>
    public void SaveDevice(WatchDevice device)
    {
        _store.Update(s => s with
        {
            Devices = s.Devices.Any(d => d.Id == device.Id)
                ? s.Devices.Select(d => d.Id == device.Id ? device : d).ToArray()
                : s.Devices.Append(device).ToArray(),
        });
        Claim(device);
        ConfigureMqtt();
        RaiseChanged();
    }

    /// <summary>Puts a device at another place in the list, which is the order the page shows them in.</summary>
    public void MoveDevice(string deviceId, int index) => Update(s =>
    {
        var list = s.Devices.ToList();
        if (list.Find(d => d.Id == deviceId) is not { } device)
            return s;
        list.Remove(device);
        list.Insert(Math.Clamp(index, 0, list.Count), device);
        return s with { Devices = list.ToArray() };
    });

    private void Claim(WatchDevice device)
    {
        lock (_gate)
        {
            var before = _log.Senders();
            int claimed = _log.Claim(device.Id, device.Protocol, bits => PacketMatcher.Match(_store.Current.Devices, device.Protocol, bits).Device?.Id == device.Id);
            if (claimed > 0)
                Recompute(device);
            var left = _log.Senders();
            foreach (var gone in before.Where(b => left.All(l => l.Key != b.Key)))
                _signals.Delete(gone.Key);
            Volatile.Write(ref _newSenders, left.Count(s => !s.Seen));
            LoadDevice(device);
        }
    }

    /// <summary>Reads the device's logged packets again with its layout as it is now. Rewrites history: only when asked.</summary>
    public int Recompute(WatchDevice device)
    {
        int changed;
        lock (_gate)
        {
            changed = _log.Recompute(device.Id, e => PacketMatcher.Read(e.Protocol, device.Layout, e.Bits) is { ChecksumValid: true } r ? ValuesOf(r.Fields, device.Keep) : null);
            LoadDevice(device);
        }
        RaiseChanged();
        return changed;
    }

    public void DeleteDevice(string deviceId)
    {
        _store.Update(s => s with { Devices = s.Devices.Where(d => d.Id != deviceId).ToArray() });
        lock (_gate)
        {
            _log.DeleteDevice(deviceId);
            _latest.Remove(deviceId);
            _latestLogged.Remove(deviceId);
            _learners.Remove(deviceId);
            _overdue.Remove(deviceId);
        }
        ConfigureMqtt();
        RaiseChanged();
    }

    /// <summary>Takes up a device's state from the log: its last reading, its interval, and whether it was overdue.</summary>
    private void LoadDevice(WatchDevice device)
    {
        DeviceEvent? last = null;
        lock (_gate)
        {
            var logged = _log.Events(device.Id, limit: 1).FirstOrDefault();
            if (logged == null || PacketMatcher.Read(logged.Protocol, device.Layout, logged.Bits) is not { } reading)
                return;
            last = new DeviceEvent(logged.Id, logged.Utc, device, reading.Fields);
            _latest[device.Id] = last;
            _latestLogged[device.Id] = logged;
            _triggers.Prime(last);

            var learner = new IntervalLearner();
            var times = _log.TimesOf(device.Id, 60).Reverse().ToList();
            if (times.Count > 0)
            {
                var now = _utcNow();
                foreach (var gap in _log.Coverage(times[0], now.AddDays(1), logged.WatchId, gapsOnly: true).Reverse())
                    learner.Gap(gap.FromUtc, gap.ToUtc);
                foreach (var time in times)
                    learner.Heard(time);
                // Known already, so nothing is sent about it
                if (device.Kind == WatchDeviceKind.Sensor && learner.IsOverdue(now))
                    _overdue.Add(device.Id);
                else
                    _overdue.Remove(device.Id);
                _mqtt.SetOverdue(device.Id, _overdue.Contains(device.Id));
            }
            _learners[device.Id] = (learner, logged.WatchId);
        }
        _mqtt.Prime(last);
    }

    // ---- Inbox ----

    /// <summary>Stops an unknown sender's alerts and log entries, and deletes what was kept of it.</summary>
    public void Ignore(InboxSender sender, IgnoreScope scope)
    {
        string watch = _store.Current.Watches.FirstOrDefault(w => w.Id == sender.WatchId)?.ToString() ?? "a removed watch";
        var rule = new IgnoreRule
        {
            Scope = scope,
            Protocol = sender.Protocol,
            SenderKey = scope == IgnoreScope.Sender ? sender.Key : "",
            Bits = scope == IgnoreScope.Packet ? sender.Bits : "",
            WatchId = scope == IgnoreScope.Protocol ? sender.WatchId : "",
            Label = scope switch
            {
                IgnoreScope.Sender when sender.Identity.Count > 0 => $"{sender.Protocol}, {string.Join(", ", sender.Identity.Select(i => $"{i.Key} {i.Value}"))}",
                IgnoreScope.Protocol => $"All unknown {sender.Protocol} on {watch}",
                _ => $"{sender.Protocol} packet {SignalGeneratorHelper.BinaryToHex(sender.Bits)}",
            },
        };
        _store.Update(s => s with { Ignored = s.Ignored.Append(rule).ToArray() });
        lock (_gate)
        {
            var before = _log.Senders();
            if (scope == IgnoreScope.Packet)
                _log.DeleteUnknownPacket(sender.Protocol, sender.Bits);
            else
                _log.DeleteSenders(before.Where(s => Covers(rule, s.Key, s.Protocol, s.Bits, s.WatchId)).Select(s => s.Key).ToList());
            var left = _log.Senders();
            foreach (var gone in before.Where(b => left.All(l => l.Key != b.Key)))
                _signals.Delete(gone.Key);
            Volatile.Write(ref _newSenders, left.Count(s => !s.Seen));
        }
        RaiseChanged();
    }

    /// <summary>Takes a sender out of the inbox without ignoring it: it comes back, as new, when it is heard again. The log keeps its packets.</summary>
    public void RemoveFromInbox(InboxSender sender)
    {
        lock (_gate)
        {
            _log.RemoveSender(sender.Key);
            _signals.Delete(sender.Key);
            Volatile.Write(ref _newSenders, _log.Senders().Count(s => !s.Seen));
        }
        RaiseChanged();
    }

    public void StopIgnoring(string ruleId)
    {
        _store.Update(s => s with { Ignored = s.Ignored.Where(r => r.Id != ruleId).ToArray() });
        RaiseChanged();
    }

    /// <summary>
    /// Devices that an unknown sender may really be: sensors with the same protocol and layout that fell silent before it
    /// appeared. Some sensors pick a new ID when their battery is changed. Only offered: it may be a neighbour's.
    /// </summary>
    public IReadOnlyList<WatchDevice> MayBe(InboxSender sender)
    {
        lock (_gate)
            return _store.Current.Devices.Where(d => d.Kind == WatchDeviceKind.Sensor && d.Protocol == sender.Protocol
                && _latest.TryGetValue(d.Id, out var last) && last.Utc < sender.FirstUtc
                && NewIdentity(d, sender) != null).ToArray();
    }

    private static IReadOnlyDictionary<string, string>? NewIdentity(WatchDevice device, InboxSender sender)
    {
        if (PacketMatcher.Read(sender.Protocol, device.Layout, sender.Bits) is not { ChecksumValid: true } reading)
            return null;
        var identity = new Dictionary<string, string>();
        foreach (string name in device.Identity.Keys)
        {
            if (reading.Field(name) is not { } field)
                return null;
            identity[name] = PacketMatcher.IdentityValue(field);
        }
        return identity;
    }

    /// <summary>The sender is this device with a new ID: it keeps its name, history, webhooks and topics. Returns what is wrong, or null.</summary>
    public string? Rebind(InboxSender sender, string deviceId)
    {
        var device = _store.Current.Devices.FirstOrDefault(d => d.Id == deviceId);
        if (device == null || NewIdentity(device, sender) is not { } identity)
            return "The device's layout does not fit this packet.";
        var changed = device with { Identity = identity };
        if (Validate(changed) is { } problem)
            return problem;
        SaveDevice(changed);
        return null;
    }

    /// <summary>Copies a sender's signal to where the Packet Analyzer can open it. The file's name, or null without one.</summary>
    public string? OpenSignal(InboxSender sender) => _signals.CopyToCaptures(sender.Key, sender.Protocol);

    /// <summary>A Telecommand device as one to listen for. The two are separate afterwards.</summary>
    public static (WatchDevice? Device, string? Error) Import(RemoteDevice file)
    {
        string? protocol = SignalGeneratorHelper.FindPreset(file.PresetId)?.SignatureName;
        if (ProtocolDecoderEngine.FindSignature(protocol) is not { } signature)
            return (null, $"Its protocol ({file.PresetId}) is not one that Telemetry Hub can decode.");
        // Packing and reading back gives the values in the form that packets are compared in
        var resolved = DeviceSignalResolver.Resolve(file, null);
        if (!resolved.Success)
            return (null, resolved.Error);
        string? layout = string.IsNullOrWhiteSpace(file.FieldLayout) ? null : file.FieldLayout;
        var reading = PacketMatcher.Read(signature.Name, layout, resolved.Bits);
        var identity = reading?.Fields
            .Where(f => !string.Equals(f.Name, file.ButtonField, StringComparison.OrdinalIgnoreCase)
                && file.SharedFields.Any(s => string.Equals(s.Key, f.Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.Value)))
            .DistinctBy(f => f.Name)
            .ToDictionary(f => f.Name, PacketMatcher.IdentityValue);
        if (identity is not { Count: > 0 })
            return (null, "It has no shared field, such as an address, to recognize it by.");
        var likely = identity.Where(i => PacketMatcher.LooksLikeIdentity(i.Key)).ToDictionary();
        return (new WatchDevice
        {
            Name = file.Name,
            Protocol = signature.Name,
            Layout = layout,
            Identity = likely.Count > 0 ? likely : identity,
            Keep = string.IsNullOrWhiteSpace(file.ButtonField)
                ? reading!.Fields.Select(f => f.Name).Where(n => !identity.ContainsKey(n)).ToArray()
                : new[] { file.ButtonField },
            Kind = WatchDeviceKind.Remote,
        }, null);
    }

    /// <summary>Calls a webhook now with the device's latest event. The result shows among its calls.</summary>
    public async Task<string> TestWebhookAsync(WatchDevice device, Webhook hook)
    {
        DeviceEvent? last;
        lock (_gate)
            last = _latest.GetValueOrDefault(device.Id);
        if (last == null)
            return "Nothing was heard from this device yet, so there is nothing to send.";
        await _webhooks.Send(hook, last with { Device = device }, isTest: true).ConfigureAwait(false);
        return _webhooks.CallsOf(hook.Id).FirstOrDefault(c => c.IsTest)?.Result ?? "";
    }

    public async ValueTask DisposeAsync()
    {
        _pipelines.Scheduler.Changed -= Wake;
        _pipelines.Scheduler.Registry.Changed -= OnRadiosChanged;
        await StopAsync("RadioSignal was closed", forget: false).ConfigureAwait(false);
        await _mqtt.DisposeAsync().ConfigureAwait(false);
        _webhooks.Dispose();
        _log.Dispose();
    }
}
