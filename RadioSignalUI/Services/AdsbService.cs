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
    TrackPoint[] Trail,
    AdsbLinks Links = AdsbLinks.Es1090,
    double? EstimatedRangeNm = null)
{
    /// <summary>The military address block it is in ("US military"), or null.</summary>
    public string? MilitaryBlock => AddressType == AdsbAddressType.Icao ? AdsbAddressInfo.MilitaryBlock(Key) : null;

    /// <summary>
    /// Squawks 7500 (unlawful interference), 7600 (radio failure) or 7700 (emergency), or declares an emergency in
    /// its own status message.
    /// </summary>
    public bool IsEmergency => Squawk is 7500 or 7600 or 7700 || Emergency is > 0;
}

/// <summary>How reception is going over all receivers, measured over the last second.</summary>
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

/// <summary>One receiver, as the page sees it.</summary>
public sealed record AdsbReceiverView(
    int Id,
    string Radio,
    AdsbLinks Link,
    double SampleRateMHz,
    bool Simulated,
    bool Paused,
    string Status,
    double MessagesPerSecond,
    double? UniquePercent,
    double NoiseFloorDb,
    double ClippedPercent,
    double CorrectedPercent,
    double? MaxRangeNm,
    long DroppedTransfers,
    GainSetting? Gain,
    bool AutoGain,
    string GainStatus,
    IReadOnlyList<GainSetting> Ladder,
    IReadOnlyList<GainTrial> Trials,
    bool CanRecord = false,
    double? RecordingSeconds = null,
    double RecordingTarget = 0,
    string? LastCapture = null,
    bool Waiting = false)
{
    /// <summary>"1090" or "978".</summary>
    public string Band => Link == AdsbLinks.Uat978 ? "978" : "1090";
}

/// <summary>What the radios beyond the first do (the first is always on 1090 MHz).</summary>
public enum AdsbRadioPlan
{
    /// <summary>One radio, on 1090 MHz.</summary>
    One,
    /// <summary>A second radio on 978 MHz UAT: the US light aircraft below 18,000 ft that 1090 never hears.</summary>
    Uat,
    /// <summary>Every radio on 1090 MHz, merged: two antennas (or gains) fill each other's gaps.</summary>
    Diversity,
    /// <summary>One on 978 MHz and every other radio on 1090 MHz.</summary>
    All,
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
/// Runs the ADS-B receivers for the whole server, Listening Post style: the page opens, they start, and the last
/// page to close stops them.
/// <para>
/// Each receiver works the same way:
/// <list type="bullet">
/// <item>It leases a radio from the scheduler at Background priority, so the Oscilloscope or a transmission can
/// borrow it. It resumes when the radio comes back.</item>
/// <item>It feeds that radio's raw IQ to a demodulator for its link: <see cref="ModeSDemodulator"/> on 1090 MHz,
/// <see cref="UatDemodulator"/> on 978 MHz.</item>
/// <item>Its own <see cref="AdsbGainFinder"/> sets the gain on the lease, so the Oscilloscope's gains are left as
/// they were.</item>
/// </list>
/// </para>
/// <para>
/// Every receiver feeds one <see cref="AircraftTracker"/>, through a <see cref="MessageDeduplicator"/> so a
/// transmission two radios heard counts once. <see cref="Plan"/> decides what radios beyond the first do:
/// <list type="bullet">
/// <item>978 MHz UAT, which carries the light aircraft 1090 tools never see.</item>
/// <item>A second 1090 MHz receiver, for antenna diversity. The page shows what each radio adds: the messages only
/// it heard, and the farthest aircraft it heard.</item>
/// </list>
/// </para>
/// <para>
/// It never takes a remote probe, which cannot carry raw IQ. With no radio, or on request, it decodes simulated
/// traffic rendered to IQ on both links.
/// </para>
/// <para>
/// With <see cref="KeepReceiving"/> on it goes on for the log with no page open, from the app's start, on radios of this
/// computer that nothing else needs (<see cref="RadioPriority.Monitor"/>, as Telemetry Hub).
/// </para>
/// </summary>
public sealed class AdsbService : IDisposable
{
    public const double FrequencyMHz = 1090, UatFrequencyMHz = 978;
    private const double BlockSeconds = 0.05;

    private readonly RadioPipeline _radio;
    private readonly RadioPipelines _pipelines;
    private readonly FrequencyInfoService? _info;
    private readonly AdsbGainMemory? _gains;
    private readonly SkyWatchLog? _log;
    private readonly object _gate = new();
    private readonly object _traffic = new();
    private readonly Stopwatch _clock = new();

    private AircraftTracker _tracker = new();
    private MessageDeduplicator _dedup = new();
    private List<Receiver> _receivers = new();
    private CancellationTokenSource? _cts;
    private Task? _ticker;
    private int _viewers;
    private Task _stopping = Task.CompletedTask;
    /// <summary>The start under way or last finished: a stop waits for it, so nothing it took can be left held.</summary>
    private Task _start = Task.CompletedTask;

    public AdsbService(RadioPipeline radio, RadioPipelines pipelines, FrequencyInfoService? info = null, AdsbGainMemory? gains = null,
        SkyWatchLog? log = null)
    {
        _radio = radio;
        _pipelines = pipelines;
        _info = info;
        _gains = gains;
        _log = log;
        _keepReceiving = log?.Setting("background") == 1;
        if (log?.Setting("plan") is { } plan && Enum.IsDefined((AdsbRadioPlan)plan)) _plan = (AdsbRadioPlan)plan;
    }

    /// <summary>One radio on one link, and everything it measures.</summary>
    private sealed class Receiver
    {
        public required int Id { get; init; }
        public required AdsbLinks Link { get; init; }
        public bool Simulated { get; init; }
        /// <summary>It has no radio: <see cref="Status"/> says why, and it takes one by itself when it can.</summary>
        public volatile bool Waiting;
        // The radio it is on, set as it takes one (TakeRadioAsync)
        public string Radio = "";
        /// <summary>The radio's id (also while it is being opened), or empty while waiting.</summary>
        public string RadioId = "";
        public double RateMHz, FilterMHz;
        public RadioPipeline? Pipeline;
        /// <summary>A remote probe: it decodes on the phone and sends messages (<see cref="RadioPipeline.AdsbRxLease"/>).</summary>
        public bool Probe;
        /// <summary>While waiting: the radio it could take, and since when that one has been free.</summary>
        public (string RadioId, long SinceMs)? Free;
        /// <summary>The priority the lease was asked for at.</summary>
        public RadioPriority Priority;
        /// <summary>A <see cref="RadioPipeline.RawRxLease"/>, or for a probe an <see cref="RadioPipeline.AdsbRxLease"/>.</summary>
        public RadioPipeline.RxLease? Lease;
        public AdsbGainFinder? Finder;
        public GainSetting? Manual;
        public GainSetting? PendingGain;
        public volatile bool Paused;
        public string Status = "";
        public Task? Worker;
        public ModeSDemodulatorStats? Stats;
        public double MessagesPerSecond, NoiseFloorDb = double.NegativeInfinity, ClippedPercent, CorrectedPercent;
        public double? MaxRangeNm;
        public long DroppedTransfers;
        public long LastMessages, LastSamples, LastClipped, LastCorrected;


        // Raw IQ recording (local radios only): seconds asked for, what is gathered, and the last file saved
        public volatile float RecordWanted;
        public MemoryStream? Recording;
        public long RecordingMessages;
        public volatile string? LastCapture;
        public double RecordedSeconds => Recording is { } m ? m.Length / 2.0 / (RateMHz * 1e6) : 0;
    }

    /// <summary>
    /// Records <paramref name="seconds"/> of a receiver's raw IQ (a local radio, not a probe) into the Capture Vault
    /// as a .cs8 with its sidecar. Bursts that decoded, and the ones that didn't, can then be looked at in the
    /// Oscilloscope and Packet Analyzer.
    /// </summary>
    public bool StartRecording(int receiverId, double seconds = 5)
    {
        var r = _receivers.FirstOrDefault(x => x.Id == receiverId);
        if (r == null || r.Probe || r.Simulated || r.Waiting || r.Recording != null) return false;
        r.RecordWanted = (float)Math.Clamp(seconds, 1, 30);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Gathers a block into a recording in progress; saves (off the receiver thread) once it is long enough.</summary>
    private void Record(Receiver r, byte[] block, long messagesInBlock)
    {
        if (r.RecordWanted <= 0) return;
        r.Recording ??= new MemoryStream();
        r.Recording.Write(block);
        r.RecordingMessages += messagesInBlock;
        if (r.RecordedSeconds < r.RecordWanted) return;

        var data = r.Recording;
        long messages = r.RecordingMessages;
        r.Recording = null;
        r.RecordingMessages = 0;
        r.RecordWanted = 0;
        double mhz = r.Link == AdsbLinks.Uat978 ? UatFrequencyMHz : FrequencyMHz;
        string band = r.Link == AdsbLinks.Uat978 ? "978uat" : "1090";
        _ = Task.Run(() =>
        {
            try
            {
                string path = RadioSignal.Capture.CaptureManager.SaveRawIqCapture(data.GetBuffer().AsSpan(0, (int)data.Length), mhz, r.RateMHz,
                    customName: $"skywatch_{band}_{DateTime.Now:yyyyMMdd_HHmmss}",
                    description: $"Sky Watch {mhz:0} MHz on {r.Radio}: {messages} messages decoded in {data.Length / 2.0 / (r.RateMHz * 1e6):0.#} s");
                r.LastCapture = Path.GetFileName(path);
            }
            catch (Exception ex)
            {
                r.Status = $"Recording not saved: {ex.Message}";
            }
            Changed?.Invoke();
        });
    }

    /// <summary>Raised (on any thread) when the running state, sources or status change.</summary>
    public event Action? Changed;

    /// <summary>Raised about four times a second while running, after the traffic changed.</summary>
    public event Action? TrafficUpdated;

    public bool IsRunning => _ticker is { IsCompleted: false };

    /// <summary>A start is under way: opening radios, or waiting for one to come free. <see cref="StopAsync"/> ends it.</summary>
    public bool IsStarting => !_start.IsCompleted;

    /// <summary>Decoding simulated traffic rather than radios.</summary>
    public bool IsSimulated { get; private set; }

    /// <summary>Some receiver has lent its radio to something more urgent.</summary>
    public bool IsPaused => _receivers.Any(r => r.Paused);

    /// <summary>At least one receiver has its radio (or decodes simulated traffic).</summary>
    public bool IsReceiving => IsRunning && _receivers.Any(r => !r.Waiting && !r.Paused);

    /// <summary>One line on how it is going (empty when all is well; what a receiver waits for is on the receiver).</summary>
    public string Status { get; private set; } = "";

    /// <summary>The radios (or "Simulated traffic") being decoded.</summary>
    public string SourceLabel => IsSimulated ? "Simulated traffic"
        : string.Join(" + ", _receivers.Where(r => !r.Waiting).Select(r => r.Radio).Distinct()) is { Length: > 0 } radios ? radios : "Waiting for a radio";

    /// <summary>The first receiver's sample rate, MSPS.</summary>
    public double SampleRateMHz => _receivers.FirstOrDefault()?.RateMHz ?? 0;

    /// <summary>Reception over all receivers, over the last second.</summary>
    public AdsbReception Reception { get; private set; } = AdsbReception.None;

    /// <summary>What the radios beyond the first do. Takes effect at the next start.</summary>
    public AdsbRadioPlan Plan
    {
        get => _plan;
        set
        {
            if (_plan == value) return;
            _plan = value;
            // Receiving with no page open has no browser to remember it
            _log?.SaveSetting("plan", (long)value);
        }
    }

    private AdsbRadioPlan _plan = AdsbRadioPlan.Uat;

    /// <summary>How many radios here could receive (local, not probes): the page offers the plan when there are two or more.</summary>
    public int AvailableRadios => _pipelines.Registry.Hosts.Count(CanDecode);

    /// <summary>A radio here that streams raw IQ, or a probe that decodes ADS-B on the phone.</summary>
    private static bool CanDecode(RadioHost h) =>
        h.Kind != RadioKind.Simulated && (!h.IsRemote || h.Device is IAdsbRadio { SupportsAdsb: true });

    /// <summary>Seconds on the receiver clock (the clock aircraft times are on).</summary>
    public double NowSeconds => _clock.Elapsed.TotalSeconds;

    /// <summary>Pages showing the receivers now.</summary>
    public int Viewers => Volatile.Read(ref _viewers);

    /// <summary>The receivers running, in order (the first is the main 1090 MHz one).</summary>
    public IReadOnlyList<AdsbReceiverView> Receivers
    {
        get
        {
            var list = _receivers;
            bool several1090 = list.Count(r => r.Link == AdsbLinks.Es1090) > 1;
            return list.Select(r =>
            {
                double? unique = null;
                if (several1090 && !r.Waiting && r.Link == AdsbLinks.Es1090)
                {
                    long total, own;
                    lock (_traffic) { total = _dedup.TotalFrom(r.Id); own = _dedup.UniqueFrom(r.Id); }
                    unique = total > 0 ? 100.0 * own / total : null;
                }
                var finder = r.Finder;
                string gainStatus = r.Simulated || finder == null ? "" : r.Manual is { } m ? $"Gain {m} (fixed)" : finder.Status;
                return new AdsbReceiverView(r.Id, r.Radio, r.Link, r.RateMHz, r.Simulated, r.Paused, r.Status, r.MessagesPerSecond,
                    unique, r.NoiseFloorDb, r.ClippedPercent, r.CorrectedPercent, r.MaxRangeNm, r.DroppedTransfers,
                    r.Manual ?? finder?.Current, r.Manual == null, gainStatus,
                    finder?.Ladder ?? Array.Empty<GainSetting>(), finder?.Trials.ToList() ?? (IReadOnlyList<GainTrial>)Array.Empty<GainTrial>(),
                    !r.Probe && !r.Simulated, r.RecordWanted > 0 ? r.RecordedSeconds : null, r.RecordWanted, r.LastCapture, r.Waiting);
            }).ToList();
        }
    }

    // The main receiver's gain, for callers that know of one radio
    public bool AutoGain => _receivers.FirstOrDefault()?.Manual == null;
    public IReadOnlyList<GainSetting> GainLadder => _receivers.FirstOrDefault()?.Finder?.Ladder ?? Array.Empty<GainSetting>();
    public GainSetting? Gain => _receivers.FirstOrDefault() is { } r ? r.Manual ?? r.Finder?.Current : null;
    public string GainStatus => Receivers.FirstOrDefault()?.GainStatus ?? "";
    public IReadOnlyList<GainTrial> GainTrials => Receivers.FirstOrDefault()?.Trials ?? Array.Empty<GainTrial>();

    // ---- with no page open ----

    /// <summary>A page just closed may be reloading: the radios keep their priority this long.</summary>
    public long PageGoneMs { get; init; } = 10_000;
    private bool _keepReceiving;
    private volatile bool _stoppedByUser;
    /// <summary>The run was started with no page open, so it did not fall back to simulated traffic.</summary>
    private volatile bool _unattendedStart;
    private long _noViewerSince = long.MinValue / 2;
    private CancellationTokenSource _viewerCame = new();

    /// <summary>
    /// Go on receiving, and logging, with no page open. Kept with the log, and does nothing while the log is off. The
    /// Stop button still stops everything, until a page or the app is opened again.
    /// </summary>
    public bool KeepReceiving
    {
        get => _keepReceiving;
        set
        {
            _keepReceiving = value;
            if (value) _stoppedByUser = false;
            _log?.SaveSetting("background", value ? 1 : 0);
        }
    }

    private bool RunsInBackground => _keepReceiving && _log is { RetentionDays: > 0 };

    /// <summary>Receiving for the log alone: only on this computer's radios, as a phone's battery is not spent with nobody looking.</summary>
    private bool Unattended => RunsInBackground && Viewers == 0;

    /// <summary>With no page open, everything but Telemetry Hub comes first.</summary>
    private RadioPriority WantedPriority => Unattended && Environment.TickCount64 - Volatile.Read(ref _noViewerSince) >= PageGoneMs
        ? RadioPriority.Monitor : RadioPriority.Background;

    public void AddViewer()
    {
        if (Interlocked.Increment(ref _viewers) == 1)
            // A paused receiver queued as a background one asks again as the page's
            Interlocked.Exchange(ref _viewerCame, new CancellationTokenSource()).Cancel();
    }

    /// <summary>
    /// The last page leaving stops the receivers and frees the radios, unless they are to go on in the background. A
    /// probe or the simulator is never kept going: <see cref="SuperviseAsync"/> starts on local radios instead.
    /// </summary>
    public void RemoveViewer()
    {
        if (Interlocked.Decrement(ref _viewers) > 0) return;
        Volatile.Write(ref _noViewerSince, Environment.TickCount64);
        if (!RunsInBackground || !IsRunning || IsStarting || _receivers.Any(r => r.Simulated || r.Probe && !r.Waiting)) _ = StopForNowAsync();
    }

    /// <summary>Until the app closes: receives with no page open, when <see cref="KeepReceiving"/> says so.</summary>
    public async Task RunBackgroundAsync(CancellationToken token)
    {
        // The first look comes after a wait, so Telemetry Hub, which runs whether or not this does, picks its radio first
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try { await SuperviseAsync(); }
                catch (Exception ex) { Console.WriteLine($"[ADS-B] Receiving in the background: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// With no page open and <see cref="KeepReceiving"/> on, starts unless already running. Once started, the receivers
    /// find and wait for radios by themselves.
    /// </summary>
    public async Task SuperviseAsync()
    {
        if (!Unattended || _stoppedByUser) return;
        await _stopping;
        if (Unattended && !_stoppedByUser && !IsRunning && !IsStarting && HasRadio()) await StartAsync(simulate: false, unattended: true);
    }

    /// <summary>A radio here could receive 1090 MHz, busy or not.</summary>
    private bool HasRadio() => _pipelines.Registry.Hosts.Any(h => RadioScheduler.CanServe(h, RequestFor(AdsbLinks.Es1090), out _));

    /// <summary>Fixes the main receiver's gain (null hands it back to the gain finder).</summary>
    public void SetManualGain(GainSetting? gain) => SetManualGain(_receivers.FirstOrDefault()?.Id ?? 0, gain);

    /// <summary>Fixes one receiver's gain (null hands it back to its gain finder, which sweeps afresh).</summary>
    public void SetManualGain(int receiverId, GainSetting? gain)
    {
        var r = _receivers.FirstOrDefault(x => x.Id == receiverId);
        if (r == null) return;
        r.Manual = gain;
        r.PendingGain = gain ?? r.Finder?.Restart();
        if (gain is { } fixedGain) Remember(r, fixedGain, manual: true);
        Changed?.Invoke();
    }

    /// <summary>Saves a receiver's gain for next time (not for the simulator).</summary>
    private void Remember(Receiver r, GainSetting gain, bool manual)
    {
        if (_gains == null || r.Simulated || r.RadioId.Length == 0) return;
        _gains.Set(r.RadioId, r.Link, gain, manual);
    }

    /// <summary>After the finder moves: once it settles on a setting, that is the one to start at next time.</summary>
    private void FinderMoved(Receiver r)
    {
        if (r.Finder is { Phase: GainFinderPhase.Holding } f) Remember(r, f.Current, manual: false);
        Changed?.Invoke();
    }

    /// <summary>Sets where the receiver is (null lets the tracker estimate it from the traffic).</summary>
    public void SetReference(double? lat, double? lon)
    {
        lock (_traffic) _tracker.SetReference(lat, lon);
    }

    /// <summary>The aircraft and receiver position as they are now.</summary>
    /// <param name="trails">False leaves the trails empty, which spares copying them.</param>
    public AdsbSnapshot Snapshot(bool trails = true)
    {
        double now = NowSeconds;
        lock (_traffic)
        {
            var r = _tracker.Reference;
            // Aircraft with recent positions calibrate signal against distance; those without get a distance from it
            var calibration = new AdsbAddressInfo.RangeCalibration();
            if (r is { } at)
            {
                foreach (var a in _tracker.Aircraft)
                    if (a is { Lat: { } la, Lon: { } lo, PositionTime: { } t, Links: AdsbLinks.Es1090 } && now - t < 20)
                        calibration.Add(a.SignalDb, AdsbGeo.DistanceNm(at.Lat, at.Lon, la, lo));
            }
            var list = new List<AircraftView>(_tracker.Aircraft.Count);
            foreach (var a in _tracker.Aircraft)
            {
                double? estimate = a.Lat == null && a.Links == AdsbLinks.Es1090 ? calibration.DistanceNm(a.SignalDb) : null;
                list.Add(new AircraftView(a.Key, a.Hex, a.AddressType, a.Callsign, a.Category, a.Squawk, a.AltitudeFt,
                    a.GnssAltitudeFt, a.GroundSpeedKt, a.TrackDeg, a.HeadingDeg, a.VerticalRateFpm, a.OnGround, a.Emergency,
                    a.Alert, a.Lat, a.Lon, a.PositionTime is { } pt ? now - pt : null, now - a.LastSeen, a.Messages,
                    a.SignalDb, a.HasAdsb, a.Version, trails ? a.Trail.ToArray() : Array.Empty<TrackPoint>(), a.Links, estimate));
            }
            return new AdsbSnapshot(list, _tracker.Version, r?.Lat, r?.Lon, _tracker.ReferenceIsEstimated, IsSimulated);
        }
    }

    /// <summary>
    /// Starts receiving unless it already is. A page opening as another closes (a reload) can find the old page's
    /// stop still under way, so that stop is waited out first, and then the receivers start again for the new page.
    /// </summary>
    public async Task EnsureRunningAsync(bool simulate = false)
    {
        await _stopping;
        // Left running for the log, and its radios have been unplugged since: the page gets simulated traffic, as ever
        if (IsRunning && _unattendedStart && !IsReceiving && !HasRadio()) await StopForNowAsync();
        if (!IsRunning) await StartAsync(simulate);
    }

    /// <summary>
    /// Starts receiving: on the radios <see cref="Plan"/> calls for, or on simulated traffic when
    /// <paramref name="simulate"/> is set or no radio here can receive 1090 MHz. Does nothing while already running;
    /// while a start is under way, waits for that one.
    /// </summary>
    public Task StartAsync(bool simulate = false)
    {
        _stoppedByUser = false;
        return StartAsync(simulate, unattended: false);
    }

    /// <param name="unattended">For the log, with no page open: never simulated traffic.</param>
    private Task StartAsync(bool simulate, bool unattended)
    {
        lock (_gate)
        {
            if (IsRunning || IsStarting) return _start;
            _unattendedStart = unattended;
            var cts = _cts = new CancellationTokenSource();
            return _start = Task.Run(() => StartCoreAsync(simulate, unattended, cts.Token));
        }
    }

    private async Task StartCoreAsync(bool simulate, bool unattended, CancellationToken token)
    {
        _clock.Restart();
        lock (_traffic)
        {
            _tracker = new AircraftTracker();
            _dedup = new MessageDeduplicator();
            if (_info?.Settings.Home is { } home) _tracker.SetReference(home.Latitude, home.Longitude);
        }
        Reception = AdsbReception.None;

        // Every radio that could do it being busy is something to wait for; there being none is not
        bool simulated = simulate || !unattended && !HasRadio();
        var receivers = simulated ? SimulatedReceivers() : PlannedReceivers();
        lock (_gate)
        {
            if (token.IsCancellationRequested) return;
            _setAside.Clear();
            _receivers = receivers;
            IsSimulated = simulated;
            Status = simulated && !simulate ? "No radio that can receive 1090 MHz here: decoding simulated traffic." : "";
            if (simulated) Launch(receivers[0], () => RunSimulated(receivers, token));
            _ticker = Task.Run(() => RunTickerAsync(token));
        }
        Changed?.Invoke();
        if (simulated) return;

        // One by one, so the first choice of radio goes to the main 1090 MHz receiver. Each runs as soon as it has its
        // radio, and one that finds none goes on looking
        foreach (var r in receivers)
        {
            await TakeRadioAsync(r, atOnce: true, token).ConfigureAwait(false);
            lock (_gate)
            {
                if (token.IsCancellationRequested) return; // the stop gives back what was taken
                Launch(r, () => RunRadio(r, token));
            }
            Changed?.Invoke();
        }
    }

    private static void Launch(Receiver r, Action run) =>
        r.Worker = Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private List<Receiver> SimulatedReceivers()
    {
        var receivers = new List<Receiver> { new() { Id = 0, Link = AdsbLinks.Es1090, Simulated = true, Radio = "Simulated 1090", RateMHz = 2.4 } };
        if (Plan is AdsbRadioPlan.Uat or AdsbRadioPlan.All)
            receivers.Add(new() { Id = 1, Link = AdsbLinks.Uat978, Simulated = true, Radio = "Simulated 978", RateMHz = UatDemodulator.RateFor(2) / 1e6 });
        return receivers;
    }

    /// <summary>What <see cref="Plan"/> calls for, none with a radio yet: the main 1090 MHz receiver, then 978 MHz and/or more on 1090 MHz.</summary>
    private List<Receiver> PlannedReceivers()
    {
        var links = new List<AdsbLinks> { AdsbLinks.Es1090 };
        if (Plan is AdsbRadioPlan.Uat or AdsbRadioPlan.All) links.Add(AdsbLinks.Uat978);
        if (Plan is AdsbRadioPlan.Diversity or AdsbRadioPlan.All)
        {
            for (int k = links.Count, radios = AvailableRadios; k < radios; k++) links.Add(AdsbLinks.Es1090);
        }
        return links.Select((link, i) => new Receiver { Id = i, Link = link, Waiting = true, Status = "Looking for a radio…" }).ToList();
    }

    /// <summary>
    /// How long a radio must have been free before a waiting receiver takes it. The Listening Post gives its radio back
    /// for a moment when it changes bands, and would find it gone.
    /// </summary>
    private static readonly TimeSpan FreeBeforeTaking = TimeSpan.FromSeconds(3);

    /// <summary>How long handing a radio over may take before the receiver goes back to looking for one.</summary>
    private static readonly TimeSpan OpenPatience = TimeSpan.FromSeconds(4);

    /// <summary>How long a radio that failed is left alone.</summary>
    private static readonly TimeSpan SetAsideFor = TimeSpan.FromSeconds(10);

    /// <summary>Radios that failed lately: until when (<see cref="Environment.TickCount64"/>) they are left alone, and what happened.</summary>
    private readonly Dictionary<string, (long UntilMs, string Why)> _setAside = new();

    /// <summary>
    /// Finds a waiting receiver a radio and opens it. Returns false when there is none to be had now, with the reason
    /// in its status. It never queues behind another tool, so whichever radio comes free first will do. Unless
    /// <paramref name="atOnce"/>, only a radio that has been free for <see cref="FreeBeforeTaking"/> is taken.
    /// </summary>
    private async Task<bool> TakeRadioAsync(Receiver r, bool atOnce, CancellationToken token)
    {
        RadioHost host;
        lock (_gate)
        {
            var found = FindRadio(r, out string status);
            r.Status = status;
            if (found == null)
            {
                r.Free = null;
                return false;
            }
            host = found;
            if (!atOnce)
            {
                long now = Environment.TickCount64;
                if (r.Free?.RadioId != host.Id) r.Free = (host.Id, now);
                if (now - r.Free!.Value.SinceMs < FreeBeforeTaking.TotalMilliseconds) return false;
            }
            r.RadioId = host.Id; // no other receiver tries for it meanwhile
        }

        RadioPipeline.RxLease? lease = null;
        string? failed = null;
        try
        {
            if (_pipelines.For(host) is { } pipeline)
            {
                SetUp(r, host, pipeline);
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(token);
                patience.CancelAfter(OpenPatience);
                lease = await OpenAsync(r, patience.Token).ConfigureAwait(false);
            }
            if (lease == null) failed = $"{host.DisplayName} could not be started";
        }
        catch (OperationCanceledException) { /* stopping, or someone else got it first */ }
        catch (Exception ex) { failed = $"{host.DisplayName} could not be started: {ex.Message}"; }

        lock (_gate)
        {
            if (lease != null && !token.IsCancellationRequested)
            {
                r.Lease = lease;
                r.Status = "";
                r.Waiting = false;
                return true;
            }
            lease?.Dispose();
            WaitAgain(r, failed);
            return false;
        }
    }

    /// <summary>Puts a receiver without its radio back to waiting; <paramref name="failed"/> says what went wrong with the radio, if anything did.</summary>
    private void WaitAgain(Receiver r, string? failed)
    {
        lock (_gate)
        {
            if (failed != null) _setAside[r.RadioId] = (Environment.TickCount64 + (long)SetAsideFor.TotalMilliseconds, failed);
            r.Waiting = true;
            r.Paused = false;
            r.Lease = null;
            r.RadioId = "";
            r.Free = null;
            r.Finder = null;
            r.Stats = null;
            r.MessagesPerSecond = r.ClippedPercent = r.CorrectedPercent = 0;
            r.NoiseFloorDb = double.NegativeInfinity;
            r.MaxRangeNm = null;
            r.DroppedTransfers = r.LastMessages = r.LastSamples = r.LastClipped = r.LastCorrected = 0;
            r.RecordWanted = 0;
            r.Recording = null;
            r.RecordingMessages = 0;
        }
    }

    /// <summary>
    /// The best radio <paramref name="r"/> could have now, or null; <paramref name="status"/> says who has the ones it
    /// could use. Left out: radios of the other receivers, ones another tool is already queued for, and ones a receiver
    /// before this one is waiting for too. Call it under the lock.
    /// </summary>
    private RadioHost? FindRadio(Receiver r, out string status)
    {
        var scheduler = _pipelines.Scheduler;
        var request = RequestFor(r.Link);
        var others = _receivers.Where(x => x != r && x.RadioId.Length > 0).Select(x => x.RadioId).ToHashSet();
        var able = _pipelines.Registry.Hosts.Where(h => !others.Contains(h.Id) && RadioScheduler.CanServe(h, request, out _)).ToList();
        if (able.Count == 0)
        {
            status = $"Waiting: no {(others.Count > 0 ? "other " : "")}radio here can receive {(r.Link == AdsbLinks.Uat978 ? UatFrequencyMHz : FrequencyMHz):0} MHz";
            return null;
        }
        long now = Environment.TickCount64;
        var queued = scheduler.Waiting.Where(w => w.Priority >= request.Priority)
            .Concat(_receivers.Where(x => x.Id < r.Id && x.Waiting && x.RadioId.Length == 0).Select(x => RequestFor(x.Link))).ToList();
        var free = able.Where(h => CanTakeNow(h) && !(_setAside.TryGetValue(h.Id, out var aside) && aside.UntilMs > now)
            && !queued.Any(w => RadioScheduler.CanServe(h, w, out _))).ToHashSet();
        if (free.Count > 0)
        {
            string? main = _radio.RadioIdInUse;
            // The main receiver prefers a radio the Oscilloscope does not use
            var best = scheduler.Place(request with { Match = free.Contains }, h => h.Id == main ? 1 : 0);
            status = best == null ? "Waiting for a radio" : $"Starting on {best.DisplayName}";
            return best;
        }
        var held = able.Select(h => (Host: h, Lease: scheduler.LeaseOn(h.Id))).Where(x => x.Lease != null && !CanTakeNow(x.Host))
            .GroupBy(x => x.Lease!.Request.Owner).Select(g => $"{g.Key} has {string.Join(" and ", g.Select(x => x.Host.DisplayName))}").ToList();
        status = able.Select(h => _setAside.TryGetValue(h.Id, out var aside) && aside.UntilMs > now ? aside.Why : null).FirstOrDefault(w => w != null) is { } why
            ? $"Waiting: {why}" : held.Count > 0 ? $"Waiting: {string.Join(", ", held)}" : "Waiting for a radio";
        return null;
    }

    /// <summary>Free now, or held by something that gives way to this (Telemetry Hub, while a page is open).</summary>
    private bool CanTakeNow(RadioHost host) => _pipelines.Scheduler.LeaseOn(host.Id) is not { } lease
        || lease.Request.Preemptible && lease.Request.Priority < WantedPriority;

    /// <summary>The radio it is about to open, and how to run it.</summary>
    private void SetUp(Receiver r, RadioHost host, RadioPipeline pipeline)
    {
        // An RTL-SDR at its steady rates; a phone at the lowest rates the decoders take, to spare its CPU
        bool low = host.Kind == RadioKind.RtlSdr || host.IsRemote;
        (r.RateMHz, r.FilterMHz) = r.Link == AdsbLinks.Uat978
            ? (UatDemodulator.RateFor(low ? 2 : 4) / 1e6, 1.75)
            : low ? (2.4, host.IsRemote ? 2.5 : 2.4) : (4.0, 3.5);
        var ladder = AdsbGainFinder.LadderFor(host.HardwareKind);
        r.Radio = host.DisplayName;
        r.Pipeline = pipeline;
        r.Probe = host.IsRemote;
        r.Finder = ladder.Count > 0 ? new AdsbGainFinder(ladder) : null;
        r.Manual = r.PendingGain = null;
        // Start where this radio left off: a gain the user fixed stays fixed; one the finder chose is held
        // without a sweep, and checked against its neighbours a minute in
        if (_gains?.Get(host.Id, r.Link) is { } last)
        {
            if (last.Manual) r.Manual = last.Setting;
            else r.Finder?.Resume(last.Setting);
        }
    }

    private static string OwnerFor(AdsbLinks link) => link == AdsbLinks.Uat978 ? "ADS-B (UAT)" : "ADS-B";

    private async Task<RadioPipeline.RxLease?> OpenAsync(Receiver r, CancellationToken ct)
    {
        r.Priority = WantedPriority;
        var gain = r.Manual ?? r.Finder?.Current;
        double mhz = r.Link == AdsbLinks.Uat978 ? UatFrequencyMHz : FrequencyMHz;
        string owner = OwnerFor(r.Link);
        if (r.Probe)
            return await r.Pipeline!.OpenAdsbRxAsync(r.Link, mhz, r.RateMHz, r.FilterMHz, gain?.Amp ?? false, gain?.LnaDb, gain?.VgaDb, owner, ct);
        return await r.Pipeline!.OpenRawRxAsync(mhz, r.RateMHz, r.FilterMHz, enableAmp: gain?.Amp ?? false, cancellationToken: ct,
            owner: owner, lnaGainDb: gain?.LnaDb, vgaGainDb: gain?.VgaDb, priority: r.Priority);
    }

    /// <summary>Waits for a paused receiver's radio again. A page opening meanwhile asks afresh, at the page's priority.</summary>
    private async Task<RadioPipeline.RxLease?> ReopenAsync(Receiver r, CancellationToken token)
    {
        while (true)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, Volatile.Read(ref _viewerCame).Token);
            try { return await OpenAsync(r, wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && wait.IsCancellationRequested) { }
        }
    }

    /// <summary>What a link needs of a radio: raw IQ (or a probe that decodes), and being allowed on its frequency.</summary>
    private RadioRequest RequestFor(AdsbLinks link) => new()
    {
        Owner = OwnerFor(link),
        Priority = WantedPriority,
        Preemptible = true,
        Span = FrequencyRange.Around(link == AdsbLinks.Uat978 ? UatFrequencyMHz : FrequencyMHz, 2),
        MinSampleRateMHz = 2.0,
        Match = h => CanDecode(h) && !(h.IsRemote && Unattended),
    };

    /// <summary>Stops receiving (or a start still waiting for a radio) and frees the radios. The aircraft stay on the page until the next start.</summary>
    public Task StopAsync()
    {
        _stoppedByUser = true;
        return StopForNowAsync();
    }

    /// <summary>A stop the user did not ask for: receiving in the background may start again.</summary>
    private Task StopForNowAsync()
    {
        var stop = StopCoreAsync();
        _stopping = stop;
        return stop;
    }

    private async Task StopCoreAsync()
    {
        List<Task> tasks = new();
        Task start;
        CancellationTokenSource? cts;
        lock (_gate) (start, cts) = (_start, _cts);
        cts?.Cancel();
        // A start under way sees that and gives back what it took. Only then is what is running known
        try { await start.ConfigureAwait(false); } catch { }
        lock (_gate)
        {
            foreach (var r in _receivers)
            {
                r.Lease?.Dispose();
                if (r.Worker != null) tasks.Add(r.Worker);
            }
            if (_ticker != null) tasks.Add(_ticker);
        }
        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
        lock (_gate)
        {
            // Another stop of the same run may have finished first, and a new start be under way: leave that alone
            if (!ReferenceEquals(cts, _cts)) return;
            foreach (var r in _receivers) r.Lease = null;
            _receivers = new List<Receiver>();
            _ticker = null;
            Reception = AdsbReception.None;
            Status = "";
        }
        Changed?.Invoke();
    }

    /// <summary>A receiver's thread: runs on its radio while it has one, and looks for one while it doesn't.</summary>
    private void RunRadio(Receiver r, CancellationToken token)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        while (!token.IsCancellationRequested)
        {
            if (r.Lease is not { } lease)
            {
                string before = r.Status;
                bool taken = TakeRadioAsync(r, atOnce: false, token).GetAwaiter().GetResult();
                if (taken || r.Status != before) Changed?.Invoke();
                if (!taken) token.WaitHandle.WaitOne(500);
                continue;
            }

            bool paused = lease is RadioPipeline.AdsbRxLease decoded ? RunProbeLease(r, decoded, token)
                : RunLease(r, (RadioPipeline.RawRxLease)lease, token);
            if (token.IsCancellationRequested) break;
            if (!paused)
            {
                WaitAgain(r, $"{r.Radio} stopped");
                Changed?.Invoke();
                continue;
            }

            r.Paused = true;
            r.Status = lease.PreemptReason is { } reason ? $"Paused: {reason}. Resumes when the radio is free." : "Waiting for the radio…";
            Changed?.Invoke();
            RadioPipeline.RxLease? next = null;
            try { next = ReopenAsync(r, token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Console.WriteLine($"[ADS-B] {r.Radio}: not resumed: {ex.Message}"); }
            lock (_gate)
            {
                if (token.IsCancellationRequested)
                {
                    next?.Dispose();
                    next = null;
                }
                r.Lease = next;
                r.Paused = false;
                r.Status = "";
                // The radio was disabled or unplugged meanwhile: any other will do
                if (next == null) WaitAgain(r, null);
            }
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Reads one lease until the session stops, the stream fails, or the radio is to be asked for again (returns true):
    /// it is wanted back, or a page opened or closed and the priority with it.
    /// </summary>
    private bool RunLease(Receiver r, RadioPipeline.RawRxLease lease, CancellationToken token)
    {
        double rate = r.RateMHz * 1e6;
        var decoder = NewDecoder(r, rate);
        var buffer = new byte[(int)(rate * BlockSeconds) * 2];
        using var wake = lease.PreemptRequested.Register(lease.Dispose);
        bool reprioritize = false;
        try
        {
            while (!token.IsCancellationRequested && !lease.IsPreempted)
            {
                if (r.Priority != WantedPriority)
                {
                    reprioritize = true;
                    break;
                }
                lease.Stream.Read(buffer);
                long msgs = r.Stats!.Messages, clipped = r.Stats.ClippedSamples;
                decoder(buffer);
                r.DroppedTransfers = lease.Stream.DroppedTransfers;
                Record(r, buffer, r.Stats.Messages - msgs);

                if (r.PendingGain is { } wanted)
                {
                    r.PendingGain = null;
                    lease.SetGains(wanted.LnaDb, wanted.VgaDb, wanted.Amp);
                }
                else if (r.Manual == null && r.Finder != null
                    && r.Finder.Report(r.Stats.Messages - msgs, r.Stats.ClippedSamples - clipped, buffer.Length / 2, BlockSeconds) is { } next)
                {
                    lease.SetGains(next.LnaDb, next.VgaDb, next.Amp);
                    FinderMoved(r);
                }
            }
        }
        catch (Exception ex) when (lease.IsPreempted && !token.IsCancellationRequested)
        {
            Console.WriteLine($"[ADS-B] {r.Radio}: pausing: {lease.PreemptReason} ({ex.Message})");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Console.WriteLine($"[ADS-B] {r.Radio}: stream ended: {ex.Message}");
            r.Status = $"The radio stopped: {ex.Message}";
            Changed?.Invoke();
        }
        catch (Exception) { /* stopping */ }
        finally
        {
            lease.Dispose();
        }
        return (lease.IsPreempted || reprioritize) && !token.IsCancellationRequested;
    }

    /// <summary>
    /// A probe's messages, decoded on the phone. The same path as a local radio's, minus the demodulator: the
    /// batch's counts feed the stats and the gain finder, and its times move onto this clock.
    /// </summary>
    private bool RunProbeLease(Receiver r, RadioPipeline.AdsbRxLease lease, CancellationToken token)
    {
        var stats = new ModeSDemodulatorStats();
        r.Stats = stats;
        var list = new List<ModeSMessage>();
        double rate = r.RateMHz * 1e6;
        using var wake = lease.PreemptRequested.Register(lease.Dispose);
        try
        {
            while (!token.IsCancellationRequested && !lease.IsPreempted)
            {
                var batch = lease.Stream.Read();
                batch.MoveToClock(NowSeconds);
                stats.Accumulate(batch);
                r.DroppedTransfers = lease.Stream.DroppedTransfers;
                list.Clear();
                list.AddRange(batch.Messages);
                Deliver(r, list);

                if (r.PendingGain is { } wanted)
                {
                    r.PendingGain = null;
                    lease.SetGains(wanted.LnaDb, wanted.VgaDb, wanted.Amp);
                }
                else if (r.Manual == null && r.Finder != null && batch.Samples > 0
                    && r.Finder.Report(batch.Messages.Count, batch.Clipped, batch.Samples, batch.Samples / rate) is { } next)
                {
                    lease.SetGains(next.LnaDb, next.VgaDb, next.Amp);
                    FinderMoved(r);
                }
            }
        }
        catch (Exception ex) when (lease.IsPreempted && !token.IsCancellationRequested)
        {
            Console.WriteLine($"[ADS-B] {r.Radio}: pausing: {lease.PreemptReason} ({ex.Message})");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Console.WriteLine($"[ADS-B] {r.Radio}: probe stream ended: {ex.Message}");
            r.Status = $"The probe stopped: {ex.Message}";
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
    /// Simulated traffic around Home (or a default spot), with light aircraft on UAT when there is a 978 receiver.
    /// Every link is rendered to IQ in one thread, paced to real time, through the same decoders as the radios.
    /// </summary>
    private void RunSimulated(List<Receiver> receivers, CancellationToken token)
    {
        var home = _info?.Settings.Home;
        double lat = home?.Latitude ?? 39.8617, lon = home?.Longitude ?? -104.6731;
        var es = receivers.First(r => r.Link == AdsbLinks.Es1090);
        var uat = receivers.FirstOrDefault(r => r.Link == AdsbLinks.Uat978);
        var sim = new AdsbFlightSimulator(es.RateMHz * 1e6, lat, lon, aircraft: uat != null ? 30 : 25, seed: Environment.TickCount,
            uatEvery: uat != null ? 6 : 0);
        if (uat != null) sim.UatSampleRateHz = uat.RateMHz * 1e6;
        var esDecode = NewDecoder(es, es.RateMHz * 1e6);
        var uatDecode = uat != null ? NewDecoder(uat, uat.RateMHz * 1e6) : null;
        var esBuffer = new byte[(int)(es.RateMHz * 1e6 * BlockSeconds) * 2];
        var uatBuffer = uat != null ? new byte[(int)(uat.RateMHz * 1e6 * BlockSeconds) * 2] : null;
        var clock = Stopwatch.StartNew();
        long blocks = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                double ahead = blocks * BlockSeconds - clock.Elapsed.TotalSeconds;
                if (ahead > 0.001) Thread.Sleep(TimeSpan.FromSeconds(ahead));
                else if (ahead < -1) { clock.Restart(); blocks = 0; } // fell far behind: don't race to catch up
                sim.Fill(esBuffer);
                esDecode(esBuffer);
                if (uatBuffer != null)
                {
                    sim.FillUat(uatBuffer);
                    uatDecode!(uatBuffer);
                }
                blocks++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ADS-B] Simulation stopped: {ex.Message}");
        }
    }

    /// <summary>A fresh demodulator for the receiver's link, wired to the shared tracker; returns what to call per block.</summary>
    private Action<byte[]> NewDecoder(Receiver r, double rateHz)
    {
        var batch = new List<ModeSMessage>();
        if (r.Link == AdsbLinks.Uat978)
        {
            var uat = new UatDemodulator(rateHz) { StartTimeSeconds = NowSeconds };
            r.Stats = uat.Stats;
            return buffer =>
            {
                batch.Clear();
                uat.Process(buffer, batch.Add);
                Deliver(r, batch);
            };
        }
        var demod = new ModeSDemodulator(rateHz) { StartTimeSeconds = NowSeconds };
        AircraftTracker tracker;
        lock (_traffic) tracker = _tracker;
        // Other receivers add aircraft on their own threads, so the lookup takes the traffic lock. It only runs for
        // candidate replies, which are rare
        demod.IsKnownAddress = address =>
        {
            lock (_traffic) return tracker.IsKnownAddress(address);
        };
        r.Stats = demod.Stats;
        return buffer =>
        {
            batch.Clear();
            demod.Process(buffer, batch.Add);
            Deliver(r, batch);
        };
    }

    /// <summary>Takes a receiver's messages into the tracker: duplicates of another radio's are counted, not applied.</summary>
    private void Deliver(Receiver r, List<ModeSMessage> batch)
    {
        if (batch.Count == 0) return;
        lock (_traffic)
        {
            var reference = _tracker.ReferenceIsEstimated ? null : _tracker.Reference;
            foreach (var m in batch)
            {
                m.Receiver = r.Id;
                if (_dedup.IsDuplicate(m)) continue;
                var a = _tracker.Process(m);
                // The farthest position this receiver delivered
                if (a is { Lat: { } lat, Lon: { } lon } && (m.Cpr != null || m.Position != null) && reference is { } at)
                {
                    double d = AdsbGeo.DistanceNm(at.Lat, at.Lon, lat, lon);
                    if (d > (r.MaxRangeNm ?? 0)) r.MaxRangeNm = d;
                }
            }
        }
    }

    /// <summary>Four times a second: tells the pages. Once a second: expires the quiet and measures each receiver.</summary>
    private async Task RunTickerAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        int tick = 0;
        double last = NowSeconds;
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (++tick % 4 == 0)
                {
                    double now = NowSeconds, dt = Math.Max(now - last, 0.001);
                    last = now;
                    Measure(now, dt);
                    // With no radio nothing is heard: the log shows a gap
                    if (IsReceiving) _log?.RecordInBackground(Snapshot(trails: false), DateTime.UtcNow);
                }
                TrafficUpdated?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Measure(double now, double dt)
    {
        int count, withPos;
        lock (_traffic)
        {
            _tracker.Expire(now);
            count = _tracker.Aircraft.Count;
            withPos = _tracker.Aircraft.Count(a => a.Lat != null);
        }
        double total = 0;
        long dropped = 0;
        foreach (var r in _receivers)
        {
            if (r.Stats is not { } s) continue;
            long msgs = s.Messages - r.LastMessages, samples = s.Samples - r.LastSamples;
            long clipped = s.ClippedSamples - r.LastClipped, corrected = s.Corrected - r.LastCorrected;
            // A new demodulator (after a pause) starts its counts again
            if (msgs < 0 || samples < 0) { msgs = s.Messages; samples = s.Samples; clipped = s.ClippedSamples; corrected = s.Corrected; }
            r.MessagesPerSecond = msgs / dt;
            r.NoiseFloorDb = s.NoiseFloorDb;
            r.ClippedPercent = samples > 0 ? 100.0 * clipped / samples : 0;
            r.CorrectedPercent = msgs > 0 ? 100.0 * corrected / msgs : 0;
            r.LastMessages = s.Messages; r.LastSamples = s.Samples; r.LastClipped = s.ClippedSamples; r.LastCorrected = s.Corrected;
            total += r.MessagesPerSecond;
            dropped += r.DroppedTransfers;
        }
        var main = _receivers.FirstOrDefault();
        Reception = new AdsbReception(total, count, withPos, main?.NoiseFloorDb ?? double.NegativeInfinity, main?.ClippedPercent ?? 0,
            main?.Stats?.MeanSignalDb ?? double.NegativeInfinity, main?.CorrectedPercent ?? 0, _receivers.Sum(r => r.Stats?.Messages ?? 0), dropped);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        lock (_gate)
            foreach (var r in _receivers) r.Lease?.Dispose();
    }
}
