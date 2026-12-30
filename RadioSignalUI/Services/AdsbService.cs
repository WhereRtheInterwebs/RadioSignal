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
    string? LastCapture = null)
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
/// page to close stops them, unless <see cref="KeepReceiving"/> is on. Then they go on for the log with no page open,
/// from the app's start, on local radios that nothing else needs (<see cref="RadioPriority.Monitor"/>, as Packet Watch).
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
        public required string Radio { get; init; }
        /// <summary>The radio's id, for the remembered gain.</summary>
        public string RadioId { get; init; } = "";
        public required double RateMHz { get; init; }
        public double FilterMHz { get; init; }
        public RadioPipeline? Pipeline { get; init; }
        /// <summary>A remote probe: it decodes on the phone and sends messages (<see cref="RadioPipeline.AdsbRxLease"/>).</summary>
        public bool Probe { get; init; }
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
        public bool Simulated => Pipeline == null;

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
        if (r == null || r.Probe || r.Simulated || r.Recording != null) return false;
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

    /// <summary>Decoding simulated traffic rather than radios.</summary>
    public bool IsSimulated { get; private set; }

    /// <summary>Some receiver has lent its radio to something more urgent.</summary>
    public bool IsPaused => _receivers.Any(r => r.Paused);

    /// <summary>One line on how it is going (empty when all is well).</summary>
    public string Status { get; private set; } = "";

    /// <summary>The radios (or "Simulated traffic") being decoded.</summary>
    public string SourceLabel { get; private set; } = "";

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
                if (several1090 && r.Link == AdsbLinks.Es1090)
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
                    !r.Probe && !r.Simulated, r.RecordWanted > 0 ? r.RecordedSeconds : null, r.RecordWanted, r.LastCapture);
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
    /// <summary>Started with no page open, and some radio the plan calls for was busy.</summary>
    private volatile bool _partial;
    private long _noViewerSince = long.MinValue / 2;
    private CancellationTokenSource _viewerCame = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);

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

    /// <summary>With no page open, everything but Packet Watch comes first.</summary>
    private RadioPriority WantedPriority => RunsInBackground && Viewers == 0
        && Environment.TickCount64 - Volatile.Read(ref _noViewerSince) >= PageGoneMs ? RadioPriority.Monitor : RadioPriority.Background;

    public void AddViewer()
    {
        if (Interlocked.Increment(ref _viewers) == 1)
            // A receiver waiting in line as a background one asks again as the page's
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
        if (!RunsInBackground || !IsRunning || _receivers.Any(r => r.Probe || r.Simulated)) _ = StopForNowAsync();
    }

    /// <summary>Until the app closes: receives with no page open, when <see cref="KeepReceiving"/> says so.</summary>
    public async Task RunBackgroundAsync(CancellationToken token)
    {
        // The first look comes after a wait, so Packet Watch, which runs whether or not this does, picks its radio first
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

    /// <summary>With no page open and <see cref="KeepReceiving"/> on: starts if a radio is free, and again after the radios went away.</summary>
    public async Task SuperviseAsync()
    {
        if (!RunsInBackground || Viewers > 0 || _stoppedByUser) return;
        if (IsRunning)
        {
            if (_receivers.Any(Listening) || _receivers.Any(r => r.Paused)) return;
            await StopForNowAsync();
        }
        await _stopping;
        if (Viewers == 0 && PlaceRadio(AdsbLinks.Es1090, new HashSet<string>(), background: true) != null)
            await StartAsync(simulate: false, background: true);
    }

    private static bool Listening(Receiver r) => !r.Paused && (r.Simulated || r.Worker is { IsCompleted: false });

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
        // What ran in the background left out radios that were busy: a page may have them
        if (IsRunning && _partial) await StopForNowAsync();
        if (!IsRunning) await StartAsync(simulate);
    }

    /// <summary>
    /// Starts receiving: on the radios <see cref="Plan"/> calls for, or on simulated traffic when
    /// <paramref name="simulate"/> is set or no radio here can receive 1090 MHz. Does nothing while already running.
    /// </summary>
    public Task StartAsync(bool simulate = false)
    {
        _stoppedByUser = false;
        return StartAsync(simulate, background: false);
    }

    /// <param name="background">For the log, with no page open: only free radios on this computer, and never simulated traffic.</param>
    private async Task StartAsync(bool simulate, bool background)
    {
        // One start at a time: a page can open while the background one is still taking its radios
        await _startGate.WaitAsync();
        try { await StartCoreAsync(simulate, background); }
        finally { _startGate.Release(); }
    }

    private async Task StartCoreAsync(bool simulate, bool background)
    {
        lock (_gate)
        {
            if (IsRunning) return;
            _cts = new CancellationTokenSource();
        }
        var token = _cts.Token;
        _partial = false;
        _clock.Restart();
        lock (_traffic)
        {
            _tracker = new AircraftTracker();
            _dedup = new MessageDeduplicator();
            if (_info?.Settings.Home is { } home) _tracker.SetReference(home.Latitude, home.Longitude);
        }
        Reception = AdsbReception.None;
        var receivers = new List<Receiver>();
        string note = "";

        if (!simulate)
        {
            Status = "Waiting for the radio…";
            Changed?.Invoke();
            try
            {
                receivers = await OpenRadiosAsync(background, token);
                if (receivers.Count > 0 && Plan is AdsbRadioPlan.Uat or AdsbRadioPlan.All && receivers.All(r => r.Link != AdsbLinks.Uat978))
                    note = "No second radio for 978 MHz UAT: decoding 1090 MHz only.";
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

        bool simulated = receivers.Count == 0;
        if (simulated && background)
        {
            Status = "";
            return;
        }
        if (simulated)
        {
            receivers.Add(new Receiver { Id = 0, Link = AdsbLinks.Es1090, Radio = "Simulated 1090", RateMHz = 2.4 });
            if (Plan != AdsbRadioPlan.One && Plan != AdsbRadioPlan.Diversity)
                receivers.Add(new Receiver { Id = 1, Link = AdsbLinks.Uat978, Radio = "Simulated 978", RateMHz = UatDemodulator.RateFor(2) / 1e6 });
        }

        lock (_gate)
        {
            if (token.IsCancellationRequested)
            {
                // Stopped while the radios were being opened
                foreach (var r in receivers) r.Lease?.Dispose();
                Status = "";
                return;
            }
            _receivers = receivers;
            IsSimulated = simulated;
            SourceLabel = simulated ? "Simulated traffic" : string.Join(" + ", receivers.Select(r => r.Radio).Distinct());
            Status = simulated && !simulate ? "No radio that can receive 1090 MHz here: decoding simulated traffic." : note;
            if (simulated)
            {
                var all = receivers;
                receivers[0].Worker = Task.Factory.StartNew(() => RunSimulated(all, token), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            else
            {
                foreach (var r in receivers)
                {
                    var rx = r;
                    rx.Worker = Task.Factory.StartNew(() => RunRadio(rx, token), CancellationToken.None,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
            }
            _ticker = Task.Run(() => RunTickerAsync(token));
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Leases the radios the plan calls for: the best one for 1090 MHz first, then one for 978 MHz and/or the rest
    /// on 1090 MHz. Each is placed by the scheduler, a free one before interrupting anyone.
    /// </summary>
    private async Task<List<Receiver>> OpenRadiosAsync(bool background, CancellationToken token)
    {
        var receivers = new List<Receiver>();
        try
        {
            await OpenRadiosAsync(receivers, background, token);
            return receivers;
        }
        catch
        {
            // Stopped, or refused, while waiting for the next radio: the ones already taken go back
            foreach (var r in receivers) r.Lease?.Dispose();
            throw;
        }
    }

    private async Task OpenRadiosAsync(List<Receiver> receivers, bool background, CancellationToken token)
    {
        var taken = new HashSet<string>();
        var roles = new List<AdsbLinks> { AdsbLinks.Es1090 };
        if (Plan is AdsbRadioPlan.Uat or AdsbRadioPlan.All) roles.Add(AdsbLinks.Uat978);
        if (Plan is AdsbRadioPlan.Diversity or AdsbRadioPlan.All)
        {
            for (int k = roles.Count; k < AvailableRadios; k++) roles.Add(AdsbLinks.Es1090);
        }

        foreach (var link in roles)
        {
            var host = PlaceRadio(link, taken, background);
            if (host == null)
            {
                _partial |= background && PlaceRadio(link, taken) != null;
                continue;
            }
            var pipeline = _pipelines.For(host);
            if (pipeline == null) continue;
            taken.Add(host.Id);
            // An RTL-SDR at its steady rates; a phone at the lowest rates the decoders take, to spare its CPU
            bool low = host.Kind == RadioKind.RtlSdr || host.IsRemote;
            (double rate, double filter) = link == AdsbLinks.Uat978
                ? (UatDemodulator.RateFor(low ? 2 : 4) / 1e6, low ? 1.75 : 1.75)
                : low ? (2.4, host.IsRemote ? 2.5 : 2.4) : (4.0, 3.5);
            var ladder = AdsbGainFinder.LadderFor(host.HardwareKind);
            var r = new Receiver
            {
                Id = receivers.Count,
                Link = link,
                Radio = host.DisplayName,
                RadioId = host.Id,
                RateMHz = rate,
                FilterMHz = filter,
                Pipeline = pipeline,
                Probe = host.IsRemote,
                Finder = ladder.Count > 0 ? new AdsbGainFinder(ladder) : null,
            };
            // Start where this radio left off: a gain the user fixed stays fixed; one the finder chose is held
            // without a sweep, and checked against its neighbours a minute in
            if (_gains?.Get(host.Id, link) is { } last)
            {
                if (last.Manual) r.Manual = last.Setting;
                else r.Finder?.Resume(last.Setting);
            }
            // It was free a moment ago: in the background, don't stand in line if something else got there first
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (background) patience.CancelAfter(TimeSpan.FromSeconds(5));
            try { r.Lease = await OpenAsync(r, patience.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { _partial = true; }
            if (r.Lease == null) continue;
            receivers.Add(r);
        }
    }

    private async Task<RadioPipeline.RxLease?> OpenAsync(Receiver r, CancellationToken ct)
    {
        r.Priority = WantedPriority;
        var gain = r.Manual ?? r.Finder?.Current;
        double mhz = r.Link == AdsbLinks.Uat978 ? UatFrequencyMHz : FrequencyMHz;
        string owner = r.Link == AdsbLinks.Uat978 ? "ADS-B (UAT)" : "ADS-B";
        if (r.Probe)
            return await r.Pipeline!.OpenAdsbRxAsync(r.Link, mhz, r.RateMHz, r.FilterMHz, gain?.Amp ?? false, gain?.LnaDb, gain?.VgaDb, owner, ct);
        return await r.Pipeline!.OpenRawRxAsync(mhz, r.RateMHz, r.FilterMHz, enableAmp: gain?.Amp ?? false, cancellationToken: ct,
            owner: owner, lnaGainDb: gain?.LnaDb, vgaGainDb: gain?.VgaDb, priority: r.Priority);
    }

    /// <summary>Waits for a receiver's radio again. A page opening meanwhile asks afresh, at the page's priority.</summary>
    private async Task<RadioPipeline.RxLease?> ReopenAsync(Receiver r, CancellationToken token)
    {
        while (true)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, Volatile.Read(ref _viewerCame).Token);
            try { return await OpenAsync(r, wait.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
    }

    /// <summary>
    /// A radio for one link, not yet taken. It must stream raw IQ on this computer and be allowed on the link's
    /// frequency. A free one is preferred to interrupting anyone. The main 1090 receiver prefers a radio the
    /// Oscilloscope does not use.
    /// </summary>
    /// <param name="background">Only a free one on this computer: a phone's battery is not spent with nobody looking.</param>
    private RadioHost? PlaceRadio(AdsbLinks link, HashSet<string> taken, bool background = false)
    {
        string? main = _radio.RadioIdInUse;
        double mhz = link == AdsbLinks.Uat978 ? UatFrequencyMHz : FrequencyMHz;
        var request = new RadioRequest
        {
            Owner = link == AdsbLinks.Uat978 ? "ADS-B (UAT)" : "ADS-B",
            Priority = background ? RadioPriority.Monitor : RadioPriority.Background,
            Preemptible = true,
            Span = FrequencyRange.Around(mhz, 2),
            MinSampleRateMHz = 2.0,
            Match = h => CanDecode(h) && !taken.Contains(h.Id) && (!background || !h.IsRemote && _pipelines.Scheduler.LeaseOn(h.Id) == null),
        };
        return _pipelines.Scheduler.Place(request, h => h.Id == main ? 1 : 0);
    }

    /// <summary>
    /// Stops receiving and frees the radios, in the background too. The aircraft stay on the page until the next start.
    /// </summary>
    public Task StopAsync()
    {
        _stoppedByUser = true;
        return StopForNowAsync();
    }

    private Task StopForNowAsync()
    {
        var stop = StopCoreAsync();
        _stopping = stop;
        return stop;
    }

    private async Task StopCoreAsync()
    {
        List<Task> tasks = new();
        lock (_gate)
        {
            _cts?.Cancel();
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
            foreach (var r in _receivers) r.Lease = null;
            _ticker = null;
        }
        Status = "";
        Changed?.Invoke();
    }

    private void RunRadio(Receiver r, CancellationToken token)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        while (r.Lease is { } lease && !token.IsCancellationRequested)
        {
            bool paused = lease is RadioPipeline.AdsbRxLease decoded ? RunProbeLease(r, decoded, token)
                : RunLease(r, (RadioPipeline.RawRxLease)lease, token);
            if (!paused) break;

            r.Paused = true;
            r.Status = lease.PreemptReason is { } reason ? $"Paused: {reason}. Resumes when the radio is free." : "Waiting for the radio…";
            Changed?.Invoke();
            RadioPipeline.RxLease? next = null;
            try { next = ReopenAsync(r, token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            catch (RadioRequestRejectedException ex) { r.Status = ex.Message; }
            r.Paused = false;
            if (next != null && token.IsCancellationRequested) { next.Dispose(); next = null; }
            lock (_gate) r.Lease = next;
            r.Status = next != null ? "" : token.IsCancellationRequested ? "" : "The radio went away while paused.";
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

    /// <summary>Four times a second: tells the pages. Once a second: expires the quiet, measures each receiver and logs the traffic.</summary>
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
                    // With every radio lent out or gone nothing is heard: the log shows a gap
                    if (_receivers.Any(Listening)) _log?.RecordInBackground(Snapshot(trails: false), DateTime.UtcNow);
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
