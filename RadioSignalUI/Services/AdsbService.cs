using System.Diagnostics;
using RadioSignal;
using RadioSignal.Adsb;
using RadioSignal.Radios;
using RadioSignalUI.Services.FrequencyInfo;

namespace RadioSignalUI.Services;

/// <summary>An aircraft as the page sees it: a copy taken under the service's lock.</summary>
public sealed record AircraftView(
    uint Key,
    string Hex,
    AdsbAddressType AddressType,
    string? Callsign,
    string? Category,
    int? Squawk,
    int? AltitudeFt,
    int? GnssAltitudeFt,
    double? GroundSpeedKt,
    double? TrackDeg,
    double? HeadingDeg,
    int? VerticalRateFpm,
    bool? OnGround,
    int? Emergency,
    bool Alert,
    double? Lat,
    double? Lon,
    double? PositionAgeSeconds,
    double SeenAgoSeconds,
    long Messages,
    double SignalDb,
    bool HasAdsb,
    long Version,
    TrackPoint[] Trail)
{
    /// <summary>
    /// Squawks 7500 (unlawful interference), 7600 (radio failure) or 7700 (emergency), or declares an emergency in
    /// its own status message.
    /// </summary>
    public bool IsEmergency => Squawk is 7500 or 7600 or 7700 || Emergency is > 0;
}

/// <summary>How reception is going, measured over the last second.</summary>
public sealed record AdsbReception(
    double MessagesPerSecond,
    int Aircraft,
    int WithPosition,
    double NoiseFloorDb,
    double ClippedPercent,
    double MeanSignalDb,
    double CorrectedPercent,
    long TotalMessages,
    long DroppedTransfers)
{
    public static readonly AdsbReception None = new(0, 0, 0, double.NegativeInfinity, 0, double.NegativeInfinity, 0, 0, 0);
}

/// <summary>Everything the page draws, taken at one moment.</summary>
public sealed record AdsbSnapshot(
    IReadOnlyList<AircraftView> Aircraft,
    long Version,
    double? ReferenceLat,
    double? ReferenceLon,
    bool ReferenceIsEstimated,
    bool Simulated = false);

/// <summary>
/// Runs the ADS-B receiver for the whole server, Listening Post style: the page opens, it starts, and the last page
/// to close stops it. The work happens on one thread:
/// <list type="number">
/// <item>The radio is leased at 1090 MHz from the scheduler, at Background priority, so the Oscilloscope or a
/// transmission can borrow it and it resumes afterwards.</item>
/// <item>The raw IQ goes to a <see cref="ModeSDemodulator"/>, and its messages go to an
/// <see cref="AircraftTracker"/>.</item>
/// <item>An <see cref="AdsbGainFinder"/> picks the gain from the decode rate.</item>
/// </list>
/// <para>
/// It prefers a radio the Oscilloscope does not use (an RTL-SDR runs at 2.4 MSPS, a HackRF at 4 MSPS). It never
/// takes a remote probe, which cannot carry raw IQ. With no radio, or on request, it decodes simulated traffic that
/// is rendered to IQ, so Sim mode runs the same demodulator and tracker.
/// </para>
/// <para>
/// The gain finder sets the gains on the lease only, so the Oscilloscope's gains are left as they were.
/// </para>
/// </summary>
public sealed class AdsbService : IDisposable
{
    public const double FrequencyMHz = 1090;
    private const double BlockSeconds = 0.05;

    private readonly RadioPipeline _radio;
    private readonly RadioPipelines _pipelines;
    private readonly FrequencyInfoService? _info;
    private readonly object _gate = new();
    private readonly object _traffic = new();
    private readonly Stopwatch _clock = new();

    private AircraftTracker _tracker = new();
    private ModeSDemodulator? _demod;
    private AdsbGainFinder? _gainFinder;
    private RadioPipeline.RawRxLease? _lease;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private int _viewers;
    private long _droppedTransfers;
    private GainSetting? _manualGain;
    private GainSetting? _pendingGain;

    public AdsbService(RadioPipeline radio, RadioPipelines pipelines, FrequencyInfoService? info = null)
    {
        _radio = radio;
        _pipelines = pipelines;
        _info = info;
    }

    /// <summary>Raised (on any thread) when the running state, source or status changes.</summary>
    public event Action? Changed;

    /// <summary>Raised on the receiver thread about four times a second while it runs, after the traffic changed.</summary>
    public event Action? TrafficUpdated;

    public bool IsRunning => _worker is { IsCompleted: false };

    /// <summary>Decoding simulated traffic rather than a radio.</summary>
    public bool IsSimulated { get; private set; }

    /// <summary>The radio is lent to something more urgent; decoding resumes when it comes back.</summary>
    public bool IsPaused { get; private set; }

    /// <summary>One line on what the receiver is doing (empty when all is well).</summary>
    public string Status { get; private set; } = "";

    /// <summary>The radio (or "Simulated traffic") being decoded.</summary>
    public string SourceLabel { get; private set; } = "";

    /// <summary>The sample rate in use, MSPS.</summary>
    public double SampleRateMHz { get; private set; }

    /// <summary>Reception over the last second.</summary>
    public AdsbReception Reception { get; private set; } = AdsbReception.None;

    /// <summary>Seconds on the receiver clock (the clock aircraft times are on).</summary>
    public double NowSeconds => _clock.Elapsed.TotalSeconds;

    /// <summary>The gain finder chooses the gain (true) or <see cref="SetManualGain"/> fixed it.</summary>
    public bool AutoGain => _manualGain == null;

    /// <summary>The settings this radio offers (empty while simulating or idle).</summary>
    public IReadOnlyList<GainSetting> GainLadder => _gainFinder?.Ladder ?? Array.Empty<GainSetting>();

    /// <summary>The gain in use, or null when there is none to set (simulation).</summary>
    public GainSetting? Gain => _manualGain ?? _gainFinder?.Current;

    /// <summary>What the gain finder is doing, for the page.</summary>
    public string GainStatus => IsSimulated || _gainFinder == null ? "" : _manualGain is { } m ? $"Gain {m} (fixed)" : _gainFinder.Status;

    /// <summary>The gain finder's sweep results, lowest gain first.</summary>
    public IReadOnlyList<GainTrial> GainTrials => _gainFinder?.Trials ?? Array.Empty<GainTrial>();

    public void AddViewer() => Interlocked.Increment(ref _viewers);

    /// <summary>The last page leaving stops the receiver and frees the radio.</summary>
    public void RemoveViewer()
    {
        if (Interlocked.Decrement(ref _viewers) <= 0)
            _ = StopAsync();
    }

    /// <summary>Pages showing the receiver now.</summary>
    public int Viewers => Volatile.Read(ref _viewers);

    /// <summary>Fixes the gain (null hands it back to the gain finder, which starts a fresh sweep).</summary>
    public void SetManualGain(GainSetting? gain)
    {
        _manualGain = gain;
        _pendingGain = gain ?? _gainFinder?.Restart();
        Changed?.Invoke();
    }

    /// <summary>Sets where the receiver is (null lets the tracker estimate it from the traffic).</summary>
    public void SetReference(double? lat, double? lon)
    {
        lock (_traffic) _tracker.SetReference(lat, lon);
    }

    /// <summary>The aircraft and receiver position as they are now.</summary>
    public AdsbSnapshot Snapshot()
    {
        double now = NowSeconds;
        lock (_traffic)
        {
            var list = new List<AircraftView>(_tracker.Aircraft.Count);
            foreach (var a in _tracker.Aircraft)
            {
                list.Add(new AircraftView(a.Key, a.Hex, a.AddressType, a.Callsign, a.Category, a.Squawk, a.AltitudeFt,
                    a.GnssAltitudeFt, a.GroundSpeedKt, a.TrackDeg, a.HeadingDeg, a.VerticalRateFpm, a.OnGround, a.Emergency,
                    a.Alert, a.Lat, a.Lon, a.PositionTime is { } pt ? now - pt : null, now - a.LastSeen, a.Messages,
                    a.SignalDb, a.HasAdsb, a.Version, a.Trail.ToArray()));
            }
            var r = _tracker.Reference;
            return new AdsbSnapshot(list, _tracker.Version, r?.Lat, r?.Lon, _tracker.ReferenceIsEstimated, IsSimulated);
        }
    }

    /// <summary>
    /// Starts receiving: on a radio, or on simulated traffic when <paramref name="simulate"/> is set or no radio
    /// here can stream 1090 MHz. Does nothing while already running.
    /// </summary>
    public async Task StartAsync(bool simulate = false)
    {
        lock (_gate)
        {
            if (IsRunning) return;
            _cts = new CancellationTokenSource();
        }
        var token = _cts.Token;
        _clock.Restart();
        lock (_traffic)
        {
            _tracker = new AircraftTracker();
            if (_info?.Settings.Home is { } home) _tracker.SetReference(home.Latitude, home.Longitude);
        }
        Reception = AdsbReception.None;
        _gainFinder = null;
        _droppedTransfers = 0;

        RadioPipeline? pipeline = null;
        RadioPipeline.RawRxLease? lease = null;
        double rate = 2.4, filter = 2.5;
        if (!simulate)
        {
            Status = "Waiting for the radio…";
            Changed?.Invoke();
            try
            {
                var host = PlaceRadio();
                pipeline = host != null ? _pipelines.For(host) : null;
                if (host != null && pipeline != null)
                {
                    (rate, filter) = host.Kind == RadioKind.RtlSdr ? (2.4, 2.4) : (4.0, 3.5);
                    var ladder = AdsbGainFinder.LadderFor(host.Kind);
                    _gainFinder = ladder.Count > 0 ? new AdsbGainFinder(ladder) : null;
                    var start = _manualGain ?? _gainFinder?.Current;
                    lease = await OpenAsync(pipeline, rate, filter, start, token);
                }
            }
            catch (OperationCanceledException)
            {
                Status = "";
                Changed?.Invoke();
                return;
            }
            catch (RadioRequestRejectedException ex)
            {
                Status = ex.Message;
                Changed?.Invoke();
                return;
            }
        }

        lock (_gate)
        {
            _lease = lease;
            IsSimulated = lease == null;
            SampleRateMHz = lease != null ? rate : 2.4;
            SourceLabel = lease != null ? pipeline!.RadioName ?? "Radio" : "Simulated traffic";
            Status = lease != null ? "" : simulate ? "" : "No radio that can receive 1090 MHz here: decoding simulated traffic.";
            if (lease == null) _gainFinder = null;
            var p = pipeline;
            _worker = Task.Factory.StartNew(
                () =>
                {
                    if (lease != null) RunRadio(lease, rate, token, ct => OpenAsync(p!, rate, filter, _manualGain ?? _gainFinder?.Current, ct));
                    else RunSimulated(token);
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        Changed?.Invoke();
    }

    private Task _stopping = Task.CompletedTask;

    /// <summary>
    /// Starts receiving unless it already is. A page opening as another closes (a reload) can find the old page's
    /// stop still under way, so that stop is waited out first, and then the receiver starts again for the new page.
    /// </summary>
    public async Task EnsureRunningAsync(bool simulate = false)
    {
        await _stopping;
        if (!IsRunning) await StartAsync(simulate);
    }

    /// <summary>Stops receiving and frees the radio. The aircraft stay on the page until the next start.</summary>
    public Task StopAsync()
    {
        var stop = StopCoreAsync();
        _stopping = stop;
        return stop;
    }

    private async Task StopCoreAsync()
    {
        Task? worker;
        lock (_gate)
        {
            _cts?.Cancel();
            worker = _worker;
            _lease?.Dispose();
        }
        if (worker != null)
        {
            try { await worker.ConfigureAwait(false); } catch { }
        }
        lock (_gate)
        {
            _lease = null;
            _worker = null;
        }
        IsPaused = false;
        Status = "";
        Changed?.Invoke();
    }

    private static Task<RadioPipeline.RawRxLease?> OpenAsync(RadioPipeline pipeline, double rate, double filter, GainSetting? gain, CancellationToken ct)
        => pipeline.OpenRawRxAsync(FrequencyMHz, rate, filter, enableAmp: gain?.Amp ?? false, cancellationToken: ct,
            owner: "ADS-B", lnaGainDb: gain?.LnaDb, vgaGainDb: gain?.VgaDb);

    /// <summary>
    /// The radio to decode on. It must stream raw IQ on this computer (not a probe) and be allowed on 1090 MHz. A
    /// free one is preferred to interrupting anyone, and one the Oscilloscope does not use to the one it does.
    /// </summary>
    private RadioHost? PlaceRadio()
    {
        string? main = _radio.RadioIdInUse;
        var request = new RadioRequest
        {
            Owner = "ADS-B",
            Priority = RadioPriority.Background,
            Preemptible = true,
            Span = FrequencyRange.Around(FrequencyMHz, 2),
            MinSampleRateMHz = 2.4,
            Match = h => !h.IsRemote && h.Kind != RadioKind.Simulated,
        };
        return _pipelines.Scheduler.Place(request, h => h.Id == main ? 1 : 0);
    }

    private void RunRadio(RadioPipeline.RawRxLease first, double rateMHz, CancellationToken token,
        Func<CancellationToken, Task<RadioPipeline.RawRxLease?>> reopen)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        var lease = first;
        while (lease != null && !token.IsCancellationRequested)
        {
            var current = lease;
            bool paused = RunLease(current, rateMHz, token);
            lease = null;
            if (!paused) break;

            IsPaused = true;
            Status = $"Paused: {current.PreemptReason ?? "the radio is needed elsewhere"}. Resumes when the radio is free.";
            Changed?.Invoke();
            try { lease = reopen(token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            catch (RadioRequestRejectedException ex) { Status = ex.Message; }
            IsPaused = false;
            if (lease != null && token.IsCancellationRequested) { lease.Dispose(); lease = null; }
            lock (_gate) _lease = lease;
            if (lease != null) Status = "";
            else if (!token.IsCancellationRequested) Status = "The radio went away while paused.";
            Changed?.Invoke();
        }
    }

    /// <summary>Reads one lease until the session stops, the stream fails, or the radio is wanted back (returns true).</summary>
    private bool RunLease(RadioPipeline.RawRxLease lease, double rateMHz, CancellationToken token)
    {
        double rate = rateMHz * 1e6;
        var demod = NewDemodulator(rate);
        var buffer = new byte[(int)(rate * BlockSeconds) * 2];
        using var wake = lease.PreemptRequested.Register(lease.Dispose);
        try
        {
            var meter = new Meter(this, demod);
            while (!token.IsCancellationRequested && !lease.IsPreempted)
            {
                lease.Stream.Read(buffer);
                long msgs = demod.Stats.Messages, clipped = demod.Stats.ClippedSamples;
                Decode(demod, buffer);
                _droppedTransfers = lease.Stream.DroppedTransfers;

                if (_pendingGain is { } wanted)
                {
                    _pendingGain = null;
                    lease.SetGains(wanted.LnaDb, wanted.VgaDb, wanted.Amp);
                }
                else if (_manualGain == null && _gainFinder != null
                    && _gainFinder.Report(demod.Stats.Messages - msgs, demod.Stats.ClippedSamples - clipped, buffer.Length / 2, BlockSeconds) is { } next)
                {
                    lease.SetGains(next.LnaDb, next.VgaDb, next.Amp);
                    Changed?.Invoke();
                }
                meter.Tick();
            }
        }
        catch (Exception ex) when (lease.IsPreempted && !token.IsCancellationRequested)
        {
            Console.WriteLine($"[ADS-B] Pausing: {lease.PreemptReason} ({ex.Message})");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Console.WriteLine($"[ADS-B] Radio stream ended: {ex.Message}");
            Status = $"The radio stopped: {ex.Message}";
            Changed?.Invoke();
        }
        catch (Exception) { /* stopping */ }
        finally
        {
            lease.Dispose();
        }
        return lease.IsPreempted && !token.IsCancellationRequested;
    }

    /// <summary>
    /// Simulated traffic around the receiver's Home (or a default spot), rendered to 2.4 MSPS IQ and paced to real
    /// time, through the same demodulator and tracker as the radio.
    /// </summary>
    private void RunSimulated(CancellationToken token)
    {
        const double rate = 2.4e6;
        var home = _info?.Settings.Home;
        double lat = home?.Latitude ?? 39.8617, lon = home?.Longitude ?? -104.6731;
        var sim = new AdsbFlightSimulator(rate, lat, lon, aircraft: 25, seed: Environment.TickCount);
        var demod = NewDemodulator(rate);
        var buffer = new byte[(int)(rate * BlockSeconds) * 2];
        var meter = new Meter(this, demod);
        var clock = Stopwatch.StartNew();
        long blocks = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                double ahead = blocks * BlockSeconds - clock.Elapsed.TotalSeconds;
                if (ahead > 0.001) Thread.Sleep(TimeSpan.FromSeconds(ahead));
                else if (ahead < -1) { clock.Restart(); blocks = 0; } // fell far behind: don't race to catch up
                sim.Fill(buffer);
                Decode(demod, buffer);
                blocks++;
                meter.Tick();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ADS-B] Simulation stopped: {ex.Message}");
        }
    }

    private ModeSDemodulator NewDemodulator(double rateHz)
    {
        var demod = new ModeSDemodulator(rateHz) { StartTimeSeconds = NowSeconds };
        AircraftTracker tracker;
        lock (_traffic) tracker = _tracker;
        // Read-only on the receiver thread, which is the only writer, so it needs no lock
        demod.IsKnownAddress = tracker.IsKnownAddress;
        return demod;
    }

    private readonly List<ModeSMessage> _batch = new();

    /// <summary>Demodulates a block and applies its messages to the tracker under the traffic lock.</summary>
    private void Decode(ModeSDemodulator demod, byte[] buffer)
    {
        _batch.Clear();
        demod.Process(buffer, _batch.Add);
        if (_batch.Count == 0) return;
        lock (_traffic)
        {
            foreach (var m in _batch) _tracker.Process(m);
        }
    }

    /// <summary>Every second: expires the quiet, measures reception. Four times a second: tells the page.</summary>
    private sealed class Meter
    {
        private readonly AdsbService _owner;
        private readonly ModeSDemodulator _demod;
        private double _lastSecond, _lastNotify;
        private long _msgs, _corrected, _samples, _clipped;

        public Meter(AdsbService owner, ModeSDemodulator demod)
        {
            _owner = owner;
            _demod = demod;
            _lastSecond = _lastNotify = owner.NowSeconds;
        }

        public void Tick()
        {
            double now = _owner.NowSeconds;
            if (now - _lastSecond >= 1)
            {
                var s = _demod.Stats;
                double dt = now - _lastSecond;
                long msgs = s.Messages - _msgs, corrected = s.Corrected - _corrected;
                long samples = s.Samples - _samples, clipped = s.ClippedSamples - _clipped;
                int count, withPos;
                lock (_owner._traffic)
                {
                    _owner._tracker.Expire(now);
                    count = _owner._tracker.Aircraft.Count;
                    withPos = _owner._tracker.Aircraft.Count(a => a.Lat != null);
                }
                _owner.Reception = new AdsbReception(msgs / dt, count, withPos, s.NoiseFloorDb,
                    samples > 0 ? 100.0 * clipped / samples : 0, s.MeanSignalDb, msgs > 0 ? 100.0 * corrected / msgs : 0,
                    s.Messages, _owner._droppedTransfers);
                _msgs = s.Messages;
                _corrected = s.Corrected;
                _samples = s.Samples;
                _clipped = s.ClippedSamples;
                _lastSecond = now;
            }
            if (now - _lastNotify >= 0.25)
            {
                _lastNotify = now;
                _owner.TrafficUpdated?.Invoke();
            }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        lock (_gate) _lease?.Dispose();
    }
}
