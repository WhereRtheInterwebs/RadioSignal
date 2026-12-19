using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using RadioSignal;
using RadioSignal.ListeningPost;
using RadioSignal.Radios;

namespace RadioSignalUI.Services;

/// <summary>
/// Runs the <see cref="ListeningPostEngine"/> for the whole server: on the radio (leased from
/// <see cref="RadioPipeline"/> for as long as it runs) or on simulated air, and hands its output to the browsers.
/// Pages get one packed <see cref="FrameReady"/> per 50 ms block (spectrum plus each station's waveform peaks);
/// audio sockets get the PCM of the stations they asked for.
/// <para>
/// The engine holds the radio, so nothing else can receive or transmit while it runs. Until radio access goes
/// through a priority service it therefore only runs while a Listening Post page is open
/// (<see cref="AddViewer"/> / <see cref="RemoveViewer"/>).
/// </para>
/// </summary>
public sealed class ListeningPostService : IDisposable
{
    /// <summary>Spectrum points sent to the browser (the engine's bins, reduced by taking the peak of each group).</summary>
    public const int SpectrumPoints = 1024;

    /// <summary>Waveform columns (a minimum and a maximum each) per station per block: 100 a second.</summary>
    public const int PeakColumnsPerBlock = WaveformPeaks.Columns;

    /// <summary>The spectrum is sent as one byte per point: dB = value / 3 − 40.</summary>
    public const float SpectrumByteOffsetDb = 40f, SpectrumByteScale = 3f;

    /// <summary>Air time per block read from the radio: 1,000,000 samples at 20 MSPS.</summary>
    private const double BlockSeconds = 0.05;

    private static int BlockSamplesFor(ListeningPostOptions options) => (int)Math.Round(options.SampleRateMHz * 1e6 * BlockSeconds);

    /// <summary>One browser's audio connection: the stations it listens to and its outgoing frames.</summary>
    public sealed class AudioClient
    {
        private readonly ConcurrentDictionary<int, byte> _wanted = new();

        internal AudioClient()
        {
            // About a second of frames for a handful of stations; a stalled socket loses the oldest
            Frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });
        }

        internal Channel<byte[]> Frames { get; }

        /// <summary>Frames to send: a little-endian int32 station frequency in kHz, then 16-bit stereo PCM (left, right) at 48 kHz.</summary>
        public ChannelReader<byte[]> Reader => Frames.Reader;

        public void Listen(int frequencyKHz) => _wanted[frequencyKHz] = 1;

        public void Mute(int frequencyKHz) => _wanted.TryRemove(frequencyKHz, out _);

        internal bool Wants(int frequencyKHz) => _wanted.ContainsKey(frequencyKHz);

        internal bool WantsAny => !_wanted.IsEmpty;
    }

    // The main pipeline (the Oscilloscope's and transmissions' radio) and every other radio's own
    private readonly RadioPipeline _radio;
    private readonly RadioSignal.Radios.RadioPipelines _pipelines;

    // The pipeline of the radio the current session listens on; the main one while idle
    private RadioPipeline? _listening;

    /// <summary>The pipeline of the radio the Listening Post uses now, or the main one while it isn't listening.</summary>
    // A radio's own pipeline is disposed when the radio is released (made the main radio, disabled, unplugged), so
    // one left here without its radio falls back to the main pipeline: else the page would say no radio is connected.
    public RadioPipeline Radio => _listening is { IsHardwareConnected: true } listening ? listening : _radio;

    /// <summary>
    /// One radio's share of a band split over several (<see cref="CoveragePlanner"/>): its pipeline, lease and engine,
    /// which finds and plays exactly its channels.
    /// </summary>
    private sealed class Segment
    {
        public required RadioPipeline Pipeline { get; init; }

        /// <summary>Its engine and plan: both replaced, on the segment's own thread, when it is moved (<see cref="MoveSegment"/>).</summary>
        public required ListeningPostEngine Engine { get; set; }
        public required CoverageSegment Plan { get; set; }
        public required string RadioName { get; init; }

        /// <summary>How much of the radio's sample rate is clean, for placing it again when it is moved.</summary>
        public double UsableFraction { get; init; } = 0.8;
        public RadioPipeline.RawRxLease? Lease { get; set; }

        /// <summary>The correction the radio was tuned with for this run, in ppm.</summary>
        public double AppliedPpm { get; set; }

        /// <summary>Where the user moved it to, waiting for its thread to retune; and what ends the engine's run for that.</summary>
        public CoverageSegment? PendingMove;
        public CancellationTokenSource? MoveWake;

        /// <summary>True when its radio takes the whole band (the band's own options): it is not moved along it.</summary>
        public bool IsWhole { get; init; }

        public string RadioId => Plan.RadioId;

        /// <summary>Ends this segment alone (linked to the band's run).</summary>
        public CancellationTokenSource Cts { get; set; } = new();

        /// <summary>Its thread, and whether it has ended.</summary>
        public Task? Runner { get; set; }
        public volatile bool Done;

        /// <summary>Taken off the band on purpose (its radio given back or moved), not ended by its stream.</summary>
        public volatile bool Removed;
    }

    /// <summary>The segment whose engine drives the page's frames, while the band runs on segments.</summary>
    private Segment? _lead;

    /// <summary>The run's end while the band runs on segments: when it is stopped, or its last segment's stream ends.</summary>
    private TaskCompletionSource? _segmentsDone;

    /// <summary>The band's run while it runs on segments, for segments added to it.</summary>
    private CancellationToken _segmentToken;

    /// <summary>One change to the band's segments at a time.</summary>
    private readonly SemaphoreSlim _reconcile = new(1, 1);

    /// <summary>Segments being opened: the run doesn't end while one is coming.</summary>
    private int _segmentsComing;

    // The segments while a band is split over several radios; empty when one radio (or simulation, or a capture) has it
    private IReadOnlyList<Segment> _segments = Array.Empty<Segment>();

    /// <summary>How the band is split over radios while it is (null when one radio takes it whole), for the page's ruler.</summary>
    public IReadOnlyList<(FrequencyRange Covers, string RadioName, bool Paused)>? Coverage =>
        _segments.Count == 0 ? null : _segments.Select(s => (s.Plan.Covers, s.RadioName, s.Lease == null)).ToList();

    /// <summary>The stretches of the band no radio was found for, while it is split.</summary>
    public IReadOnlyList<FrequencyRange> CoverageGaps { get; private set; } = Array.Empty<FrequencyRange>();

    /// <summary>Every station found, in frequency order, from the one engine or from every segment's.</summary>
    public IReadOnlyList<ListeningPostEngine.Station> Stations
    {
        get
        {
            var segments = _segments;
            if (segments.Count == 0)
                return Engine?.Stations ?? Array.Empty<ListeningPostEngine.Station>();
            return segments.SelectMany(s => s.Engine.Stations).OrderBy(s => s.FrequencyMHz).ToList();
        }
    }

    // ---- The band's radios ----
    // A band listens on the radios given to it, and only those: one taken when it starts with none, more added by the
    // user (ListeningPostHub moves them between bands). One that takes the whole band listens alone and the others
    // stand by; else the band is split over all of them. A radio belongs to one band at a time.

    /// <summary>Guards every band's radio list, so two bands starting at once never take the same radio.</summary>
    private static readonly object RadioGate = new();

    private List<string> _radioIds = new();

    /// <summary>The radio listening to the whole band in the run in progress; null while split, simulated or stopped.</summary>
    private string? _wholeRadioId;

    /// <summary>The radio that last took the whole band: the one picked again while it still can.</summary>
    private string? _lastWholeRadioId;

    /// <summary>The radios given to this band, by id, in the order given.</summary>
    public IReadOnlyList<string> RadioIds
    {
        get { lock (RadioGate) return _radioIds.ToList(); }
    }

    /// <summary>True when <paramref name="radioId"/> is one of this band's radios.</summary>
    public bool HasRadio(string radioId)
    {
        lock (RadioGate) return _radioIds.Contains(radioId);
    }

    /// <summary>The other bands open beside this one, whose radios it never takes (set by <see cref="ListeningPostHub"/>).</summary>
    internal Func<IEnumerable<ListeningPostService>>? Peers { get; set; }

    /// <summary>Each radio's gains, shared by every band (set by <see cref="ListeningPostHub"/>).</summary>
    public ListeningPostRadioGains Gains { get; internal set; } = new();

    /// <summary>Which band has radio <paramref name="radioId"/> other than this one, or null.</summary>
    public ListeningPostService? BandWith(string radioId) =>
        Peers?.Invoke().FirstOrDefault(p => p != this && p.HasRadio(radioId));

    /// <summary>What a radio of the band is doing.</summary>
    public enum BandRadioRole
    {
        /// <summary>The band isn't listening.</summary>
        Idle,
        /// <summary>Waiting for the scheduler to hand it over.</summary>
        Waiting,
        /// <summary>Listening to the whole band.</summary>
        Whole,
        /// <summary>Listening to its own stretch of a split band.</summary>
        Part,
        /// <summary>Given to the band but not listening: another radio has the whole band, or no channel is left for it.</summary>
        Spare,
    }

    /// <summary>A radio of the band, for the page's radio bar.</summary>
    public sealed record BandRadio(string Id, string Name, RadioKind Kind, BandRadioRole Role, FrequencyRange? Covers, bool Paused, double UsableMHz);

    /// <summary>How much of a band a radio hears at once, in MHz: its clean span at the rate it is used at.</summary>
    public static double UsableMHz(RadioHost? host) =>
        host == null ? 0 : BandwidthTest.TestRateMHz(host) * host.Capabilities.UsableBandwidthFraction;

    /// <summary>The band's radios and what each is doing.</summary>
    public IReadOnlyList<BandRadio> Radios
    {
        get
        {
            var segments = _segments;
            bool running = IsRunning && !_simulated && Playback == null;
            var list = new List<BandRadio>();
            foreach (string id in RadioIds)
            {
                var host = _pipelines.Registry.Find(id);
                string name = host?.DisplayName ?? "Radio not connected";
                var kind = host?.HardwareKind ?? RadioKind.Other;
                if (running && segments.FirstOrDefault(s => s.Plan.RadioId == id) is { } segment)
                    list.Add(new BandRadio(id, name, kind, segment.IsWhole ? BandRadioRole.Whole : BandRadioRole.Part, segment.Plan.Covers, segment.Lease == null,
                        UsableMHz(host)));
                else if (running && _wholeRadioId == id)
                    list.Add(new BandRadio(id, name, kind, BandRadioRole.Whole, ListeningPostHub.SpanOf(Band.Options), IsPaused, UsableMHz(host)));
                else
                    list.Add(new BandRadio(id, name, kind, IsStarting ? BandRadioRole.Waiting : running ? BandRadioRole.Spare : BandRadioRole.Idle, null, false, UsableMHz(host)));
            }
            return list;
        }
    }

    /// <summary>The request a radio must fit to listen to some of the band: its channels' span, in the background.</summary>
    private static RadioRequest ServeRequest(ListeningPostOptions options)
    {
        var channels = ListeningPostEngine.ChannelList(options);
        double half = options.ChannelBandwidthKHz / 2000.0;
        return new RadioRequest
        {
            Owner = "Listening Post",
            Priority = RadioPriority.Background,
            Preemptible = true,
            Span = channels.Count > 0 ? new FrequencyRange(channels[0] - half, channels[^1] + half) : null,
        };
    }

    /// <summary>The request a radio must fit to take the whole band alone. A probe only when it can pack the band.</summary>
    private static RadioRequest WholeRequest(ListeningPostOptions options) => new()
    {
        Owner = "Listening Post",
        Priority = RadioPriority.Background,
        Preemptible = true,
        Span = FrequencyRange.Around(options.CenterFrequencyMHz, options.FilterBandwidthMHz),
        MinSampleRateMHz = options.SampleRateMHz,
        Match = h => !h.IsRemote || h.Capabilities.CanPackBand,
    };

    private static bool TakesWhole(RadioHost host, ListeningPostOptions options) =>
        RadioScheduler.CanServe(host, WholeRequest(options), out _);

    /// <summary>
    /// Why <paramref name="host"/> can't listen to <paramref name="band"/>, or null when it can: alone when it is
    /// wide enough, else on a stretch of it (a radio on this computer: a probe's link can't carry a stretch).
    /// </summary>
    public static string? WhyNotFor(RadioHost host, ListeningPostBand band)
    {
        if (TakesWhole(host, band.Options))
            return null;
        if (host.IsRemote)
            return host.Capabilities.CanPackBand ? $"it can't take all of {band.Name}" : "this probe app can't pack a band: update it on the phone";
        return RadioScheduler.CanServe(host, ServeRequest(band.Options), out string why) ? null : why;
    }

    /// <summary>
    /// The radios to start on: those given that can still listen to the band (the others are let go), or one taken
    /// now when none is: one that takes the whole band, by the scheduler, else the widest free one here. Null when
    /// every radio that could is in another band; empty when there is none at all (simulated air then).
    /// </summary>
    private List<RadioHost>? ResolveRadios(ListeningPostBand band)
    {
        var registry = _pipelines.Registry;
        lock (RadioGate)
        {
            var kept = _radioIds.Select(registry.Find).OfType<RadioHost>().Where(h => WhyNotFor(h, band) == null).ToList();
            if (kept.Count != _radioIds.Count)
            {
                var dropped = _radioIds.Except(kept.Select(h => h.Id)).ToList();
                Console.WriteLine($"[ListeningPost] {band.Name} lets go of {string.Join(", ", dropped)}: gone or can't listen there");
            }
            _radioIds = kept.Select(h => h.Id).ToList();
            if (kept.Count > 0)
                return kept;
            if (_noRadio)
                return new List<RadioHost>();

            var candidates = registry.Hosts.Where(h => WhyNotFor(h, band) == null).ToList();
            var free = candidates.Where(h => BandWith(h.Id) == null).ToList();
            if (free.Count == 0)
                return candidates.Count > 0 ? null : new List<RadioHost>();
            string? main = _radio.RadioIdInUse;
            var pick = _pipelines.Scheduler.Place(WholeRequest(band.Options) with { Match = h => free.Contains(h) && (!h.IsRemote || h.Capabilities.CanPackBand) },
                           h => h.Id == main ? 1 : 0)
                ?? free.Where(h => !h.IsRemote)
                    .OrderBy(h => _pipelines.Scheduler.LeaseOn(h.Id) == null ? 0 : 1)
                    .ThenByDescending(h => BandwidthTest.TestRateMHz(h) * h.Capabilities.UsableBandwidthFraction)
                    .FirstOrDefault();
            if (pick == null)
                return new List<RadioHost>();
            _radioIds.Add(pick.Id);
            Console.WriteLine($"[ListeningPost] {band.Name} takes {pick.DisplayName}");
            return new List<RadioHost> { pick };
        }
    }

    /// <summary>
    /// Gives the band these radios. While it listens, radios join and leave live and the others carry on where they
    /// are tuned. Given none, the band stays open but stops listening until it is given one; a band with none that
    /// is given one starts listening on it (where it was dropped, with <paramref name="place"/>).
    /// </summary>
    public async Task SetRadiosAsync(IReadOnlyList<string> radioIds, (string RadioId, double LowMHz)? place = null)
    {
        ArgumentNullException.ThrowIfNull(radioIds);
        var ids = radioIds.Distinct().ToList();
        lock (RadioGate)
        {
            _radioIds = ids;
            _noRadio = ids.Count == 0;
        }
        Changed?.Invoke();
        if (Playback != null)
            return;
        if (ids.Count == 0)
        {
            // Its last radio taken: the band stays open, listening to nothing, until a radio is given it
            if (IsRunning || IsStarting)
                await StopCoreAsync(keepRecordings: false);
            Status = NoRadioStatus;
            Changed?.Invoke();
            return;
        }
        if (!(IsRunning || IsStarting) || _simulated)
        {
            // A band with no radio (or on simulated air) given one: it listens on it, from where it was dropped
            _startPlace = place;
            if (_simulated)
                await StopCoreAsync(keepRecordings: false);
            _ = Task.Run(async () =>
            {
                try { await StartAsync(simulate: false); }
                catch (Exception ex) { Console.WriteLine($"[ListeningPost] {Band.Name} could not start: {ex.Message}"); }
            });
            return;
        }
        // Running on segments: radios join and leave live, the others carry on where they are
        if (IsRunning && _packedLease == null && _segmentsDone is { Task.IsCompleted: false })
        {
            await ReconcileAsync(place);
            return;
        }
        // A probe packing the band, or a start still waiting: started again on the radios as they now are
        if (IsStarting || _wholeRadioId is { } whole && !ids.Contains(whole))
            await RestartAsync();
    }

    /// <summary>What a band whose last radio was taken says: how to give it one.</summary>
    public const string NoRadioStatus = "No radio: drag one here from another band, or add one with + Radio.";

    /// <summary>True when the band was left with no radio on purpose: it then takes none by itself when it starts.</summary>
    private bool _noRadio;

    /// <summary>Where the radio that starts the band was dropped on it, for the start to tune it there.</summary>
    private (string RadioId, double LowMHz)? _startPlace;

    /// <summary>
    /// Moves radio <paramref name="radioId"/>'s stretch of the band so its lower edge is near <paramref name="lowMHz"/>,
    /// retuning it live (see <see cref="MoveSegment"/>). False when it isn't listening to a stretch here.
    /// </summary>
    public bool MoveRadio(string radioId, double lowMHz)
    {
        var segments = _segments.ToList();
        int index = segments.FindIndex(s => s.RadioId == radioId);
        return index >= 0 && MoveSegment(index, lowMHz);
    }

    /// <summary>
    /// Stops and starts listening again (on the radios as they now are), keeping recordings going. The start isn't
    /// awaited: it may wait for a radio. Recordings of stations no radio hears afterwards end.
    /// </summary>
    private async Task RestartAsync()
    {
        await StopCoreAsync(keepRecordings: true);
        _ = Task.Run(async () =>
        {
            try { await StartAsync(simulate: false); }
            catch (Exception ex) { Console.WriteLine($"[ListeningPost] {Band.Name} could not start again: {ex.Message}"); }
            var segments = _segments;
            foreach (int khz in _recordings.Keys.ToList())
            {
                double mhz = khz / 1000.0;
                bool heard = IsRunning && (segments.Count == 0 || segments.Any(s => s.Plan.Covers.Contains(mhz)));
                if (!heard)
                    StopRecording(khz);
            }
        });
    }

    /// <summary>Radio <paramref name="radioId"/>'s gains while it listens here.</summary>
    public ListeningPostGain GainOf(string radioId) =>
        Gains.Get(radioId, _pipelines.Registry.Find(radioId)?.HardwareKind ?? RadioKind.HackRf);

    /// <summary>Sets radio <paramref name="radioId"/>'s gains, live on its stream when it is listening here.</summary>
    public void SetGain(string radioId, ListeningPostGain gain)
    {
        var kind = _pipelines.Registry.Find(radioId)?.HardwareKind ?? RadioKind.HackRf;
        gain = gain.For(kind);
        Gains.Set(radioId, gain);
        lock (_gate)
        {
            foreach (var segment in _segments.Where(s => s.Plan.RadioId == radioId))
                segment.Lease?.SetGains(gain.LnaDb, gain.VgaDb, gain.Amp);
            if (_wholeRadioId == radioId)
            {
                _lease?.SetGains(gain.LnaDb, gain.VgaDb, gain.Amp);
                if (_packedLease != null && _listening != null)
                    ApplyGains(_listening, gain);
            }
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// A probe that packs the band takes its gains from its pipeline (its own, used by nothing else meanwhile): the
    /// packed stream has no gains of its own.
    /// </summary>
    private static void ApplyGains(RadioPipeline pipeline, ListeningPostGain gain)
    {
        pipeline.LNAGainDb = gain.LnaDb;
        pipeline.VGAGainDb = gain.VgaDb;
        pipeline.AMPEnable = gain.Amp;
    }

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<AudioClient, byte> _audioClients = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private RadioPipeline.RawRxLease? _lease;
    private RadioPipeline.PackedRxLease? _packedLease;
    private int _viewers;
    private long _sequence;
    private double _simulatedLoad;
    private bool _simulated;

    // The frame being packed for the current block (engine thread only)
    private readonly MemoryStream _frame = new();
    private byte[] _spectrumBytes = Array.Empty<byte>();
    private int _frameStations;

    public ListeningPostService(RadioSignal.Radios.RadioPipelines pipelines)
        : this(pipelines, recoverRecordings: true)
    {
    }

    /// <param name="recoverRecordings">Complete recordings in the Audio Library cut off by a crash (tests leave it alone).</param>
    public ListeningPostService(RadioSignal.Radios.RadioPipelines pipelines, bool recoverRecordings)
    {
        _pipelines = pipelines;
        _radio = pipelines.Primary;
        _recorder = Task.Factory.StartNew(RunRecorder, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        // Recordings cut off by a crash or a kill are completed in the background
        if (recoverRecordings)
            _recorderQueue.Writer.TryWrite(() =>
        {
            int recovered = AudioLibrary.RecoverInterrupted(AudioLibrary.DefaultDirectory);
            if (recovered > 0)
            {
                Console.WriteLine($"[ListeningPost] Completed {recovered} recording(s) that were cut off.");
                Changed?.Invoke();
            }
        });
    }

    public ListeningPostEngine? Engine { get; private set; }

    /// <summary>
    /// The single correction earlier versions learned for "the radio", before each radio kept its own. Read once to
    /// seed the radio it most likely belonged to (<see cref="SeedCorrectionFromOldFile"/>).
    /// </summary>
    private readonly TuningCorrection _oldCorrection = new();
    private bool _seeded;

    /// <summary>True while the samples come from simulated air, not the radio.</summary>
    public bool IsSimulated => _simulated;

    /// <summary>The correction the radio was tuned with for the run in progress (or the last one), in ppm.</summary>
    public double AppliedTuningPpm { get; private set; }

    /// <summary>The frequency correction of the radio the Listening Post uses, from its profile, or null when unknown.</summary>
    public RadioSignal.Radios.FrequencyCorrection? RadioCorrection =>
        Radio.RadioIdInUse is { } id ? _pipelines.Registry.Find(id)?.Profile.Correction : null;

    /// <summary>
    /// Gives the radio the correction the single-radio desktop learned, when it is the only radio on this computer and
    /// has none of its own yet: that value can only have been measured on it.
    /// </summary>
    private void SeedCorrectionFromOldFile(RadioPipeline pipeline)
    {
        if (_seeded)
            return;
        _seeded = true;
        var registry = _pipelines.Registry;
        if (_oldCorrection.LearnedUtc is not { } learned || pipeline.RadioIdInUse is not { } id || registry.Find(id) is not { } host)
            return;
        if (host.IsRemote || host.Profile.Correction != null || registry.Hosts.Count(h => !h.IsRemote) != 1)
            return;
        registry.UpdateProfile(host.Profile with
        {
            Correction = new RadioSignal.Radios.FrequencyCorrection(_oldCorrection.Ppm, RadioSignal.Radios.CorrectionSource.FmBroadcast, learned),
        });
        Console.WriteLine($"[ListeningPost] {host.DisplayName} takes the correction learned before: {_oldCorrection.Ppm:+0.0;-0.0} ppm");
    }

    /// <summary>
    /// While FM broadcast plays from the radio: every 5 s (the first after 3 s, once the stations' offsets have
    /// settled), the stations' common offset is measured and the radio's correction moved to take it out. Kept on the
    /// radio's profile, so every tool tunes that radio right from then on.
    /// </summary>
    private void LearnTuningFrom(ListeningPostEngine engine, RadioPipeline pipeline, Func<double>? applied = null)
    {
        int blocks = 0;
        engine.BlockProcessed += () =>
        {
            if (++blocks < 60 || (blocks - 60) % 100 != 0)
                return;
            if (pipeline.RadioIdInUse is not { } id || IsPaused)
                return;
            if (TuningErrorEstimator.EstimatePpm(engine.Stations) is double residual)
            {
                double measured = (applied?.Invoke() ?? AppliedTuningPpm) + residual;
                var before = _pipelines.Registry.Find(id)?.Profile.Correction;
                var after = _pipelines.Registry.LearnCorrection(id, measured, RadioSignal.Radios.CorrectionSource.FmBroadcast);
                if (after != null && !ReferenceEquals(before, after))
                {
                    Console.WriteLine($"[ListeningPost] Radio frequency error {measured:+0.0;-0.0} ppm measured on FM stations; correction now {after.Ppm:+0.0;-0.0} ppm");
                    Changed?.Invoke();
                }
            }
        };
    }

    /// <summary>The band listened to, or to be listened to on the next start. Shared by every page.</summary>
    public ListeningPostBand Band { get; private set; } = ListeningPostBand.FmBroadcast;

    /// <summary>
    /// Moves to another band. While running it stops and starts again on the same source (radio or simulated air);
    /// recordings in progress finish first.
    /// </summary>
    public async Task SetBandAsync(ListeningPostBand band)
    {
        ArgumentNullException.ThrowIfNull(band);
        if (band == Band)
            return;
        // A capture being played is closed: the band chosen is the one to listen to live
        if (Playback != null)
        {
            await StopAsync();
            Band = band;
            Changed?.Invoke();
            return;
        }
        bool wasRunning = IsRunning, wasSimulated = _simulated;
        if (wasRunning)
            await StopAsync();
        Band = band;
        Changed?.Invoke();
        if (wasRunning)
            await StartAsync(wasSimulated);
    }

    public bool IsRunning => _worker is { IsCompleted: false };

    /// <summary>Where the samples come from, for display: the radio's name or "Simulated air".</summary>
    public string SourceLabel { get; private set; } = "";

    /// <summary>What the service is doing or why it stopped, for display. Empty while all is well.</summary>
    public string Status { get; private set; } = "";

    /// <summary>Processing time as a fraction of air time: above 1.0 the engine cannot keep up.</summary>
    public double Load => _simulated || Playback != null ? Volatile.Read(ref _simulatedLoad) : Engine?.Load ?? 0;

    public long DroppedTransfers => Engine?.DroppedTransfers ?? 0;

    /// <summary>The starred stations, shared by every page.</summary>
    public StationFavorites Favorites { get; } = new();

    /// <summary>Stars or unstars a station for every page.</summary>
    public void ToggleFavorite(int frequencyKHz)
    {
        Favorites.Toggle(frequencyKHz);
        Changed?.Invoke();
    }

    /// <summary>The noise remover's setting for each frequency, shared by every page and noted in recordings.</summary>
    public StationNoiseSettings Noise { get; } = new();

    /// <summary>The engine the noise remover's Auto setting picks for each station, from its RDS.</summary>
    public NoiseAutoEngine NoiseAuto { get; } = new();

    /// <summary>A frequency's noise remover setting in the band listened to.</summary>
    public NoiseSetting GetNoise(int frequencyKHz) => Noise.Get(frequencyKHz, Band.Id);

    /// <summary>Sets a frequency's noise remover (in the band listened to) for every page, and from now on in what is recorded of it.</summary>
    public void SetNoise(int frequencyKHz, NoiseSetting setting)
    {
        Noise.Set(frequencyKHz, setting, Band.Id);
        Changed?.Invoke();
    }

    /// <summary>
    /// What Auto picks for a frequency and why: from RDS on FM broadcast; Voice on the other bands, which carry
    /// speech (towers, ships, walkie-talkies) and no RDS.
    /// </summary>
    public (string Engine, string Reason) NoiseAutoFor(int frequencyKHz) =>
        Band.IsBroadcast ? NoiseAuto.For(frequencyKHz) : (NoiseSetting.Voice, $"{Band.Name} is a voice band");

    /// <summary>The engine a frequency's noise remover uses now: its own, or the one Auto picked.</summary>
    public string NoiseEngine(int frequencyKHz)
    {
        var setting = GetNoise(frequencyKHz);
        return setting.Engine == NoiseSetting.Auto ? NoiseAutoFor(frequencyKHz).Engine : setting.Engine;
    }

    /// <summary>Raised (on any thread) when the running state, the status or the station list changes.</summary>
    public event Action? Changed;

    /// <summary>
    /// Raised on the engine thread once per block with the packed frame for <c>listeningPost.frame</c>: a version byte
    /// (2), uint16 point count and the spectrum bytes, then uint16 station count and per station uint32 kHz, a flags
    /// byte (bit 0 on the air, bit 1 stereo), a byte column count and that many columns of four signed bytes: left
    /// (min, max), then right (min, max).
    /// </summary>
    public event Action<byte[]>? FrameReady;

    public void AddViewer() => Interlocked.Increment(ref _viewers);

    /// <summary>The last page leaving stops the engine and frees the radio, unless something is being recorded.</summary>
    public void RemoveViewer()
    {
        if (Interlocked.Decrement(ref _viewers) <= 0 && _recordings.IsEmpty)
            _ = StopAsync();
    }

    public AudioClient AddAudioClient()
    {
        var client = new AudioClient();
        _audioClients[client] = 1;
        return client;
    }

    public void RemoveAudioClient(AudioClient client)
    {
        _audioClients.TryRemove(client, out _);
        client.Frames.Writer.TryComplete();
    }

    /// <summary>
    /// Also sends this band's stations to a browser connection another band's session made, so one connection plays
    /// every band open on the page (<see cref="ListeningPostHub"/>). Frequencies don't repeat across open bands.
    /// </summary>
    public void AttachAudioClient(AudioClient client) => _audioClients[client] = 1;

    /// <summary>Stops sending to <paramref name="client"/> without closing it (its own session closes it).</summary>
    public void DetachAudioClient(AudioClient client) => _audioClients.TryRemove(client, out _);

    /// <summary>
    /// Starts listening: on the radio, or on simulated air when <paramref name="simulate"/> is set or no radio can
    /// deliver a raw stream. Does nothing while already running.
    /// </summary>
    public async Task StartAsync(bool simulate)
    {
        // Live listening ends a capture being played
        if (Playback != null)
            await StopAsync();
        await StartCoreAsync(simulate, null);
    }

    private async Task StartCoreAsync(bool simulate, CapturePlayback? playback)
    {
        CancellationToken token;
        lock (_gate)
        {
            // A start still waiting for its radios counts as running: a second one would take a new token, and
            // stopping would then cancel only that one, leaving the first holding its radios with nothing playing
            if (IsRunning || IsStarting)
                return;
            IsStarting = true;
            _cts = new CancellationTokenSource();
            token = _cts.Token;
        }
        try
        {
            await StartRunningAsync(simulate, playback, token);
        }
        finally
        {
            IsStarting = false;
            Changed?.Invoke();
        }
    }

    /// <summary>True while a start waits for its radios (<see cref="IsRunning"/> once they stream).</summary>
    public bool IsStarting { get; private set; }

    private async Task StartRunningAsync(bool simulate, CapturePlayback? playback, CancellationToken token)
    {
        var band = Band;
        var options = band.Options;
        _sequence = 0;
        ResetFrame();

        RadioPipeline.RawRxLease? lease = null;
        RadioPipeline.PackedRxLease? packedLease = null;
        // The true centre: the pipeline tunes the radio for its own frequency error (its profile's correction)
        double tuneMHz = options.CenterFrequencyMHz;
        var pipeline = _radio;
        var gain = ListeningPostGain.Default;
        _listening = null;
        _wholeRadioId = null;
        SetLead(null);
        _segmentsDone = null;
        _segments = Array.Empty<Segment>();
        CoverageGaps = Array.Empty<FrequencyRange>();
        if (!simulate && playback == null)
        {
            Status = "Waiting for the radio…";
            Changed?.Invoke();
            try
            {
                var radios = ResolveRadios(band);
                if (radios == null)
                {
                    Status = "Every radio that can listen here is on another band: add one with + Radio.";
                    Changed?.Invoke();
                    return;
                }
                if (radios.Count == 0 && _noRadio)
                {
                    Status = NoRadioStatus;
                    Changed?.Invoke();
                    return;
                }
                var startPlace = _startPlace;
                _startPlace = null;
                // One of the band's radios takes it whole (the one that had it before, if it still does); the others stand by
                var whole = radios.FirstOrDefault(h => h.Id == _lastWholeRadioId && TakesWhole(h, options))
                    ?? radios.FirstOrDefault(h => TakesWhole(h, options));
                // Every radio here runs as a segment of its own, the one that takes the band whole too, so radios can
                // come and go while the others carry on (ReconcileAsync). Only a probe, which packs the band, runs alone.
                if (whole is { IsRemote: false })
                {
                    _lastWholeRadioId = whole.Id;
                    await StartSegmentsAsync(options, WholePlan(whole, options), token);
                    return;
                }
                if (whole == null && radios.Count > 0)
                {
                    // None is wide enough: the band is split over them
                    var plan = CoveragePlanner.Plan(options, radios.Where(h => !h.IsRemote)
                        .Select(h => new CoverageRadio(h.Id, h.DisplayName, BandwidthTest.TestRateMHz(h), h.Capabilities.UsableBandwidthFraction))
                        .ToList());
                    // One radio dropped on the band: tuned where it was dropped
                    if (startPlace is { } at && plan.Segments is [{ } single] && single.RadioId == at.RadioId
                        && radios.FirstOrDefault(h => h.Id == at.RadioId) is { } dropped
                        && CoveragePlanner.PlaceAt(options, dropped.Id, dropped.DisplayName, BandwidthTest.TestRateMHz(dropped),
                            dropped.Capabilities.UsableBandwidthFraction, at.LowMHz, Array.Empty<double>()) is { } placed)
                        plan = new CoveragePlan(new[] { placed }, CoveragePlanner.Gaps(options, new[] { placed.Options }));
                    await StartSegmentsAsync(options, plan, token);
                    return;
                }
                if (whole != null)
                {
                    pipeline = _pipelines.For(whole) ?? _radio;
                    _wholeRadioId = _lastWholeRadioId = whole.Id;
                    gain = GainOf(whole.Id);
                    if (pipeline != _radio)
                        Console.WriteLine($"[ListeningPost] {band.Name} on {whole.DisplayName}, leaving {(_radio.RadioName ?? "the main radio")} to the other tools");
                }
                // No radio at all: the main pipeline finds none and simulated air plays
                _listening = pipeline;
                SeedCorrectionFromOldFile(pipeline);
                AppliedTuningPpm = pipeline.CorrectionPpm;
                // A remote probe can't send the band, so it packs it: only the stations found cross the network
                // (the baseband filter just clears the band's edge channels, ±9.9 MHz for FM broadcast)
                if (pipeline.CanPackBand)
                {
                    packedLease = await pipeline.OpenPackedRxAsync(tuneMHz, options.SampleRateMHz, options.FilterBandwidthMHz,
                        options.FftSize, enableAmp: gain.Amp, cancellationToken: token);
                    if (packedLease != null)
                        ApplyGains(pipeline, gain);
                }
                else
                {
                    lease = await pipeline.OpenRawRxAsync(tuneMHz, options.SampleRateMHz, options.FilterBandwidthMHz,
                        enableAmp: gain.Amp, cancellationToken: token, lnaGainDb: gain.LnaDb, vgaGainDb: gain.VgaDb);
                }
            }
            catch (OperationCanceledException)
            {
                Status = "";
                Changed?.Invoke();
                return;
            }
            catch (RadioSignal.Radios.RadioRequestRejectedException ex)
            {
                // The user's configuration of the radio rules this band out (pinned elsewhere, disabled)
                Status = ex.Message;
                Changed?.Invoke();
                return;
            }
        }

        // A probe new enough demodulates the stations itself and sends their audio: a hundredth of the link
        var engine = new ListeningPostEngine(options)
        {
            PackedInput = packedLease != null,
            PackedAudio = packedLease?.Stream.SupportsAudio == true,
        };
        engine.StationFound += station =>
        {
            if (RecordAll)
                StartRecording(KHz(station));
            Changed?.Invoke();
        };
        engine.SpectrumUpdated += () => PackSpectrum(engine);
        engine.AudioReady += OnAudio;
        engine.BlockProcessed += FinishFrame;
        if ((lease != null || packedLease != null) && band.IsBroadcast)
            LearnTuningFrom(engine, pipeline);
        Engine = engine;
        string? wholeId = _wholeRadioId;

        lock (_gate)
        {
            _lease = lease;
            _packedLease = packedLease;
            _simulated = lease == null && packedLease == null && playback == null;
            if (_simulated || playback != null)
                _wholeRadioId = null;
            _linkBytes = 0;
            _linkClock.Restart();
            LinkMbps = 0;
            SourceLabel = playback != null ? playback.Name : !_simulated ? RadioLabel(pipeline) : "Simulated air";
            Status = !_simulated ? "" : simulate ? "Preparing simulated air…" : "No radio available: preparing simulated air…";
            _worker = Task.Factory.StartNew(
                () =>
                {
                    if (playback != null)
                        RunCapture(engine, playback, token);
                    else if (packedLease != null)
                        RunPacked(engine, packedLease, token, async ct =>
                        {
                            // Resumed at the radio's gains as they are now
                            var g = wholeId != null ? GainOf(wholeId) : gain;
                            var reopened = await pipeline.OpenPackedRxAsync(tuneMHz, options.SampleRateMHz,
                                options.FilterBandwidthMHz, options.FftSize, enableAmp: g.Amp, cancellationToken: ct);
                            if (reopened != null)
                                ApplyGains(pipeline, g);
                            return reopened;
                        });
                    else if (lease != null)
                        RunRadio(engine, lease, token, ct =>
                        {
                            var g = wholeId != null ? GainOf(wholeId) : gain;
                            return pipeline.OpenRawRxAsync(tuneMHz, options.SampleRateMHz, options.FilterBandwidthMHz,
                                enableAmp: g.Amp, cancellationToken: ct, lnaGainDb: g.LnaDb, vgaGainDb: g.VgaDb);
                        });
                    else
                        RunSimulated(engine, token);
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        Changed?.Invoke();
    }

    /// <summary>True while listening through a remote probe that packs the band (only the stations cross the network).</summary>
    public bool IsPacked => _packedLease != null;

    /// <summary>What the probe link carries while the band is packed, in Mbit/s (measured over the last second or so).</summary>
    public double LinkMbps { get; private set; }

    /// <summary>The probe's own report while the band is packed: whether the phone and its link keep up. Null from an older probe.</summary>
    public RadioSignal.Remote.ProbePumpStatus? ProbePump => _packedLease?.Stream.PumpStatus;

    private readonly Stopwatch _linkClock = new();
    private long _linkBytes;

    /// <summary>A packed band from a remote probe: the engine searches the probe's spectrum and asks it for each station it finds.</summary>
    private void RunPacked(ListeningPostEngine engine, RadioPipeline.PackedRxLease first, CancellationToken token,
        Func<CancellationToken, Task<RadioPipeline.PackedRxLease?>> reopen)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        var lease = first;
        while (lease != null)
        {
            var current = lease;
            void MeasureLink()
            {
                double seconds = _linkClock.Elapsed.TotalSeconds;
                if (seconds < 1.0)
                    return;
                long bytes = current.Stream.BytesReceived;
                LinkMbps = (bytes - _linkBytes) * 8 / seconds / 1e6;
                _linkBytes = bytes;
                _linkClock.Restart();
            }

            engine.BlockProcessed += MeasureLink;
            bool paused;
            try
            {
                paused = RunLeased(current, "probe", token, t => engine.RunPacked(current.Stream, t));
            }
            finally
            {
                engine.BlockProcessed -= MeasureLink;
            }
            lease = paused ? Resume(current.PreemptReason, reopen, token) : null;
            if (lease != null)
            {
                lock (_gate)
                {
                    _packedLease = lease;
                    _linkBytes = 0;
                    _linkClock.Restart();
                }
            }
        }
    }

    /// <summary>
    /// True while the Listening Post has given its radio to something more urgent (a transmission, the Oscilloscope)
    /// and waits to resume. The stations found, recordings and settings stay as they were.
    /// </summary>
    public bool IsPaused { get; private set; }

    /// <summary>
    /// Runs <paramref name="run"/> on the stream of <paramref name="lease"/> until the session stops, the stream fails,
    /// or the scheduler wants the radio back. In that last case it closes the stream (which wakes the blocked reader)
    /// and returns true, so the caller can pause and resume.
    /// </summary>
    private bool RunLeased(RadioPipeline.RxLease lease, string what, CancellationToken token, Action<CancellationToken> run,
        RadioPipeline? pipeline = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lease.PreemptRequested);
        // Closing the stream is what wakes a reader blocked on the radio
        using var wake = lease.PreemptRequested.Register(lease.Dispose);
        try
        {
            run(linked.Token);
            if (!lease.IsPreempted)
                Status = "";
        }
        catch (Exception ex) when (lease.IsPreempted && !token.IsCancellationRequested)
        {
            // The stream was closed under the reader to give the radio up
            Console.WriteLine($"[ListeningPost] Pausing: {lease.PreemptReason} ({ex.Message})");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ListeningPost] {what} stream ended: {ex.Message}");
            Status = $"The {what} stopped: {ex.Message}";
            if (!token.IsCancellationRequested)
                (pipeline ?? Radio).DisconnectHardware(ex.Message);
        }
        finally
        {
            lease.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_lease, lease))
                    _lease = null;
                if (ReferenceEquals(_packedLease, lease))
                    _packedLease = null;
            }
            Changed?.Invoke();
        }
        return lease.IsPreempted && !token.IsCancellationRequested;
    }

    /// <summary>
    /// Waits, paused, until the scheduler gives the radio back, then reopens the band the same way. Null when the
    /// session stopped meanwhile or the radio can no longer serve it.
    /// </summary>
    private T? Resume<T>(string? reason, Func<CancellationToken, Task<T?>> reopen, CancellationToken token) where T : RadioPipeline.RxLease
    {
        IsPaused = true;
        Status = $"Paused: {reason ?? "the radio is needed elsewhere"}. Resumes when the radio is free.";
        Changed?.Invoke();
        T? lease = null;
        try
        {
            lease = reopen(token).GetAwaiter().GetResult();
            // Reopened with the radio's correction as it is now (it may have been learned meanwhile)
            AppliedTuningPpm = Radio.CorrectionPpm;
            Status = lease != null ? "" : "The radio went away while paused.";
            if (lease != null)
                Console.WriteLine("[ListeningPost] Resumed");
        }
        catch (OperationCanceledException)
        {
            Status = "";
        }
        catch (RadioSignal.Radios.RadioRequestRejectedException ex)
        {
            Status = ex.Message;
        }
        finally
        {
            IsPaused = false;
            Changed?.Invoke();
        }
        if (lease != null && token.IsCancellationRequested)
        {
            // Stopped just as the radio came back
            lease.Dispose();
            return null;
        }
        return lease;
    }

    /// <summary>
    /// Listens to the band split over several radios (<paramref name="plan"/>): each segment opens its radio through
    /// its own pipeline and runs its own engine on exactly its channels. The first segment drives the frames the page
    /// gets, and the spectrum is taken from each segment where its channels are. A segment whose radio can't be had
    /// adds to the gaps. Each pauses and resumes on its own when something more urgent takes its radio.
    /// </summary>
    private async Task StartSegmentsAsync(ListeningPostOptions options, CoveragePlan plan, CancellationToken token)
    {
        var started = new List<Segment>();
        try
        {
            foreach (var part in plan.Segments)
            {
                if (await OpenSegmentAsync(part, ReferenceEquals(part.Options, options), token) is { } segment)
                    started.Add(segment);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or RadioRequestRejectedException)
        {
            foreach (var s in started)
                s.Lease?.Dispose();
            Status = ex is OperationCanceledException ? "" : ex.Message;
            Changed?.Invoke();
            return;
        }
        if (started.Count == 0)
        {
            Status = "No radio could be had for any part of the band.";
            Changed?.Invoke();
            return;
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _segmentsDone = done;
            _segmentToken = token;
            _segments = started;
            _lease = null;
            _packedLease = null;
            _simulated = false;
            _linkBytes = 0;
            _linkClock.Restart();
            LinkMbps = 0;
            Status = "";
            _worker = done.Task;
        }
        foreach (var s in started)
            HookSegmentEngine(s, s.Engine, lead: false);
        SetLead(started[0]);
        SegmentsChanged();
        Console.WriteLine($"[ListeningPost] {Band.Name} on {started.Count} radio(s): " +
            string.Join(", ", started.Select(s => $"{s.RadioName} {s.Plan.Covers}")) + (CoverageGaps.Count > 0 ? $"; not covered: {string.Join(", ", CoverageGaps)}" : ""));
        foreach (var s in started)
            Launch(s, token);
        Changed?.Invoke();
    }

    /// <summary>The plan for a radio that takes the whole band: one segment, on the band's own options.</summary>
    private static CoveragePlan WholePlan(RadioHost host, ListeningPostOptions options) =>
        new(new[] { new CoverageSegment(host.Id, host.DisplayName, ListeningPostHub.SpanOf(options), options) }, Array.Empty<FrequencyRange>());

    /// <summary>Opens <paramref name="part"/>'s radio at its gains: the segment, not yet running, or null when the radio can't be had.</summary>
    private async Task<Segment?> OpenSegmentAsync(CoverageSegment part, bool whole, CancellationToken token)
    {
        var host = _pipelines.Registry.Find(part.RadioId);
        var pipeline = host != null ? _pipelines.For(host) : null;
        if (pipeline == null)
            return null;
        if (whole)
            SeedCorrectionFromOldFile(pipeline);
        var gain = GainOf(part.RadioId);
        var lease = await pipeline.OpenRawRxAsync(part.Options.CenterFrequencyMHz, part.Options.SampleRateMHz,
            part.Options.FilterBandwidthMHz, enableAmp: gain.Amp, cancellationToken: token, lnaGainDb: gain.LnaDb, vgaGainDb: gain.VgaDb);
        if (lease == null)
            return null;
        return new Segment
        {
            Pipeline = pipeline,
            Engine = new ListeningPostEngine(part.Options),
            Plan = part,
            RadioName = host!.DisplayName,
            UsableFraction = host.Capabilities.UsableBandwidthFraction,
            Lease = lease,
            AppliedPpm = pipeline.CorrectionPpm,
            IsWhole = whole,
        };
    }

    /// <summary>Starts a segment's thread, ended by the band's run or by the segment's own removal.</summary>
    private void Launch(Segment segment, CancellationToken bandToken)
    {
        segment.Cts = CancellationTokenSource.CreateLinkedTokenSource(bandToken);
        var token = segment.Cts.Token;
        segment.Runner = Task.Factory.StartNew(() =>
        {
            try { RunSegment(segment, token); }
            catch (Exception ex) { Console.WriteLine($"[ListeningPost] {segment.RadioName}: {ex.Message}"); }
            finally { OnSegmentEnded(segment, bandToken); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// A segment's thread ended. Stopping keeps the segments (their stations stay listed) and ends the run once all are
    /// done. A stream that ended by itself takes its segment off the band; the run ends with the last one.
    /// </summary>
    private void OnSegmentEnded(Segment segment, CancellationToken bandToken)
    {
        segment.Done = true;
        TaskCompletionSource? done;
        lock (_gate)
        {
            done = _segmentsDone;
            if (!bandToken.IsCancellationRequested && !segment.Removed)
            {
                segment.Removed = true;
                _segments = _segments.Where(s => s != segment).ToList();
            }
        }
        if (!bandToken.IsCancellationRequested && segment == _lead)
            SetLead(_segments.FirstOrDefault());
        if (!bandToken.IsCancellationRequested)
            SegmentsChanged();
        bool over = bandToken.IsCancellationRequested
            ? _segments.All(s => s.Done)
            : _segments.Count == 0 && Volatile.Read(ref _segmentsComing) == 0;
        if (over)
            done?.TrySetResult();
        Changed?.Invoke();
    }

    /// <summary>Makes <paramref name="segment"/>'s engine drive the page's frames (none when null).</summary>
    private void SetLead(Segment? segment)
    {
        lock (_gate)
        {
            if (_lead is { } old)
            {
                old.Engine.SpectrumUpdated -= PackCompositeSpectrum;
                old.Engine.BlockProcessed -= FinishFrame;
            }
            _lead = segment;
            if (segment != null)
            {
                segment.Engine.SpectrumUpdated += PackCompositeSpectrum;
                segment.Engine.BlockProcessed += FinishFrame;
                Engine = segment.Engine;
                _listening = segment.Pipeline;
                AppliedTuningPpm = segment.AppliedPpm;
            }
        }
    }

    /// <summary>The gaps and the source label after the band's segments changed.</summary>
    private void SegmentsChanged()
    {
        var segments = _segments;
        CoverageGaps = segments.Count == 0 ? new[] { ListeningPostHub.SpanOf(Band.Options) }
            : CoveragePlanner.Gaps(Band.Options, segments.Select(s => s.Plan.Options));
        SourceLabel = segments.Count == 0 ? "no radio" : string.Join(" + ", segments.Select(s => s.RadioName));
    }

    /// <summary>
    /// Brings the band's segments in line with its radios while it runs, without stopping it: a segment for each
    /// radio added (its radio tuned where <paramref name="place"/> says, else to the first stretch no radio has),
    /// the segments of radios given back closed, and every other radio left exactly where it is. A radio that takes
    /// the whole band has it alone, the others standing by. A radio for which no channel is left stands by.
    /// </summary>
    private async Task ReconcileAsync((string RadioId, double LowMHz)? place)
    {
        await _reconcile.WaitAsync();
        Interlocked.Increment(ref _segmentsComing);
        try
        {
            var token = _segmentToken;
            if (token.IsCancellationRequested || _segmentsDone is not { Task.IsCompleted: false })
                return;
            var band = Band;
            var options = band.Options;
            var hosts = RadioIds.Select(_pipelines.Registry.Find).OfType<RadioHost>()
                .Where(h => !h.IsRemote && WhyNotFor(h, band) == null).ToList();
            var current = _segments;
            var currentWhole = current.FirstOrDefault(s => s.IsWhole);
            var whole = hosts.FirstOrDefault(h => h.Id == currentWhole?.RadioId)
                ?? hosts.FirstOrDefault(h => TakesWhole(h, options));

            var remove = new List<Segment>();
            var add = new List<(CoverageSegment Part, bool Whole)>();
            if (whole != null)
            {
                // The wide radio has the band alone
                remove.AddRange(current.Where(s => !(s.IsWhole && s.RadioId == whole.Id)));
                if (currentWhole?.RadioId != whole.Id)
                    add.Add((WholePlan(whole, options).Segments[0], true));
                _lastWholeRadioId = whole.Id;
            }
            else
            {
                var keep = current.Where(s => !s.IsWhole && hosts.Any(h => h.Id == s.RadioId)).ToList();
                remove.AddRange(current.Except(keep));
                var taken = keep.SelectMany(s => ListeningPostEngine.ChannelList(s.Plan.Options)).ToList();
                // The radio placed by the user first, then the others into what is left, the widest first
                var adding = hosts.Where(h => keep.All(s => s.RadioId != h.Id))
                    .OrderBy(h => h.Id == place?.RadioId ? 0 : 1)
                    .ThenByDescending(h => BandwidthTest.TestRateMHz(h) * h.Capabilities.UsableBandwidthFraction);
                foreach (var host in adding)
                {
                    double? low = host.Id == place?.RadioId ? place.Value.LowMHz
                        : CoveragePlanner.Gaps(options, keep.Select(s => s.Plan.Options).Concat(add.Select(a => a.Part.Options)))
                            .Select(g => (double?)g.LowMHz).FirstOrDefault();
                    if (low == null)
                        continue; // the band is covered: it stands by
                    var part = CoveragePlanner.PlaceAt(options, host.Id, host.DisplayName, BandwidthTest.TestRateMHz(host),
                        host.Capabilities.UsableBandwidthFraction, low.Value, taken);
                    if (part == null)
                        continue;
                    add.Add((part, false));
                    taken.AddRange(ListeningPostEngine.ChannelList(part.Options));
                }
            }

            // Radios let go first, so another band waiting for one gets it at once
            foreach (var segment in remove)
                await RemoveSegmentAsync(segment);
            foreach (var (part, isWhole) in add)
            {
                Segment? segment;
                try { segment = await OpenSegmentAsync(part, isWhole, token); }
                catch (Exception ex) when (ex is OperationCanceledException or RadioRequestRejectedException)
                {
                    if (ex is RadioRequestRejectedException)
                        Status = ex.Message;
                    continue;
                }
                if (segment == null)
                    continue;
                if (token.IsCancellationRequested)
                {
                    segment.Lease?.Dispose();
                    break;
                }
                HookSegmentEngine(segment, segment.Engine, lead: false);
                lock (_gate)
                    _segments = _segments.Append(segment).ToList();
                if (_lead == null || _lead.Removed)
                    SetLead(segment);
                Launch(segment, token);
                Console.WriteLine($"[ListeningPost] {band.Name}: {segment.RadioName} joins on {part.Covers}");
            }
            SegmentsChanged();
        }
        finally
        {
            Interlocked.Decrement(ref _segmentsComing);
            _reconcile.Release();
            // Every radio was taken away and none came: the run is over
            if (_segments.Count == 0 && !_segmentToken.IsCancellationRequested)
                _segmentsDone?.TrySetResult();
            Changed?.Invoke();
        }
    }

    /// <summary>Takes a segment off the running band: its thread stops, its radio is let go, its stations' recordings end.</summary>
    private async Task RemoveSegmentAsync(Segment segment)
    {
        lock (_gate)
        {
            segment.Removed = true;
            _segments = _segments.Where(s => s != segment).ToList();
        }
        if (segment == _lead)
            SetLead(_segments.FirstOrDefault());
        try { segment.Cts.Cancel(); } catch (ObjectDisposedException) { }
        segment.Lease?.Dispose();
        if (segment.Runner is { } runner)
        {
            try { await runner.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
        foreach (var station in segment.Engine.Stations)
        {
            int khz = KHz(station);
            if (!_segments.Any(s => s.Engine.Stations.Any(o => KHz(o) == khz)))
                StopRecording(khz);
        }
        Console.WriteLine($"[ListeningPost] {Band.Name}: {segment.RadioName} leaves");
    }

    /// <summary>One segment's radio, block by block, pausing and resuming on its own as <see cref="RunRadio"/> does.</summary>
    private void RunSegment(Segment segment, CancellationToken token)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        while (segment.Lease is { } current)
        {
            bool paused = RunLeased(current, segment.RadioName, token, t => RunMovable(segment, current, t), segment.Pipeline);
            segment.Lease = null;
            Changed?.Invoke();
            if (!paused)
                break;
            // Resumes where it was last moved to
            var o = segment.Engine.Options;
            var gain = GainOf(segment.Plan.RadioId);
            segment.Lease = Resume(current.PreemptReason, ct => segment.Pipeline.OpenRawRxAsync(o.CenterFrequencyMHz, o.SampleRateMHz,
                o.FilterBandwidthMHz, enableAmp: gain.Amp, cancellationToken: ct, lnaGainDb: gain.LnaDb, vgaGainDb: gain.VgaDb), token);
            segment.AppliedPpm = segment.Pipeline.CorrectionPpm;
        }
    }

    /// <summary>
    /// The segment's engine on its stream until <paramref name="token"/> ends it. A move (<see cref="MoveSegment"/>)
    /// ends just the engine's run: the radio is retuned live, a new engine takes the new channels, and the same stream
    /// carries on, so the other radios never stop.
    /// </summary>
    private void RunMovable(Segment segment, RadioPipeline.RawRxLease lease, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
            Volatile.Write(ref segment.MoveWake, wake);
            // A move asked for just before the wake was there to cancel
            if (Volatile.Read(ref segment.PendingMove) != null)
                wake.Cancel();
            var engine = segment.Engine;
            engine.Run(lease.Stream, wake.Token, BlockSamplesFor(engine.Options));
            Volatile.Write(ref segment.MoveWake, null);
            if (token.IsCancellationRequested || Interlocked.Exchange(ref segment.PendingMove, null) is not { } move)
                return;
            ApplyMove(segment, lease, move);
        }
    }

    /// <summary>Retunes the segment's radio for <paramref name="move"/> and gives it a new engine for its channels.</summary>
    private void ApplyMove(Segment segment, RadioPipeline.RawRxLease lease, CoverageSegment move)
    {
        if (!lease.Retune(move.Options.CenterFrequencyMHz, move.Options.FilterBandwidthMHz))
        {
            Status = $"{segment.RadioName} could not be retuned there.";
            Changed?.Invoke();
            return;
        }
        var old = segment.Engine;
        bool lead = segment == _lead;
        if (lead)
        {
            old.SpectrumUpdated -= PackCompositeSpectrum;
            old.BlockProcessed -= FinishFrame;
        }
        var engine = new ListeningPostEngine(move.Options);
        HookSegmentEngine(segment, engine, lead);
        lock (_gate)
        {
            segment.Engine = engine;
            segment.Plan = move;
            if (lead)
                Engine = engine;
            CoverageGaps = CoveragePlanner.Gaps(Band.Options, _segments.Select(s => s.Plan.Options));
        }
        // The stations it no longer hears: their recordings end
        var kept = new HashSet<int>(engine.Stations.Select(KHz));
        foreach (var station in old.Stations)
        {
            int khz = KHz(station);
            if (!kept.Contains(khz) && !_segments.Any(s => s != segment && s.Engine.Stations.Any(o => KHz(o) == khz)))
                StopRecording(khz);
        }
        Status = "";
        Console.WriteLine($"[ListeningPost] {segment.RadioName} moved to {move.Covers}");
        Changed?.Invoke();
    }

    /// <summary>Hooks a segment's engine up as the first engines are: found stations, audio, tuning, and (the lead) the frames.</summary>
    private void HookSegmentEngine(Segment segment, ListeningPostEngine engine, bool lead)
    {
        engine.StationFound += station =>
        {
            if (RecordAll)
                StartRecording(KHz(station));
            Changed?.Invoke();
        };
        engine.AudioReady += OnAudio;
        if (Band.IsBroadcast)
            LearnTuningFrom(engine, segment.Pipeline, () => segment.AppliedPpm);
        if (lead)
        {
            engine.SpectrumUpdated += PackCompositeSpectrum;
            engine.BlockProcessed += FinishFrame;
        }
    }

    /// <summary>
    /// Moves segment <paramref name="index"/> of the split band (as <see cref="Coverage"/> lists them) so its lower
    /// edge is near <paramref name="lowMHz"/>: the channels from there that fit its radio, less those another radio
    /// has. Its radio is retuned live; the other radios carry on. False when it can't be moved there (paused, or no
    /// channel left for it) or it is already there.
    /// </summary>
    public bool MoveSegment(int index, double lowMHz)
    {
        lock (_gate)
        {
            var segments = _segments;
            if ((uint)index >= (uint)segments.Count || !double.IsFinite(lowMHz))
                return false;
            var segment = segments[index];
            if (segment.Lease == null || segment.IsWhole)
                return false;
            var o = segment.Plan.Options;
            var taken = segments.Where(s => s != segment).SelectMany(s => ListeningPostEngine.ChannelList(s.Plan.Options));
            var move = CoveragePlanner.PlaceAt(Band.Options, segment.Plan.RadioId, segment.RadioName, o.SampleRateMHz,
                segment.UsableFraction, lowMHz, taken);
            if (move == null || move.Covers == segment.Plan.Covers)
                return false;
            Volatile.Write(ref segment.PendingMove, move);
            try { Volatile.Read(ref segment.MoveWake)?.Cancel(); } catch (ObjectDisposedException) { }
            return true;
        }
    }

    /// <summary>What the user calls the radio of <paramref name="pipeline"/>.</summary>
    private string RadioLabel(RadioPipeline pipeline) =>
        pipeline.RadioIdInUse is { } id && _pipelines.Registry.Find(id) is { } host ? host.DisplayName : pipeline.RadioName ?? "Radio";

    /// <summary>What the user calls the radio the Listening Post uses (or would use next).</summary>
    public string RadioDisplayName => RadioLabel(Radio);

    public Task StopAsync() => StopCoreAsync(keepRecordings: false);

    /// <summary>Stops listening; <paramref name="keepRecordings"/> leaves recordings open for a start that follows at once.</summary>
    private async Task StopCoreAsync(bool keepRecordings)
    {
        Task? worker;
        lock (_gate)
        {
            _cts?.Cancel();
            worker = _worker;
            // Closing the stream is what wakes a reader blocked on the radio
            _lease?.Dispose();
            foreach (var segment in _segments)
                segment.Lease?.Dispose();
            _packedLease?.Dispose();
            _packedLease = null;
            _lease = null;
        }
        if (worker != null)
        {
            try { await worker.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            if (!keepRecordings)
                StopAllRecordings();
        }
        // Idle again: the page shows the main radio
        _listening = null;
        _wholeRadioId = null;
        // A capture being played is closed, and the band listened to before it comes back
        var playback = Playback;
        if (playback != null)
        {
            playback.OverviewCts.Cancel();
            Playback = null;
            // Its channels are not the live band's: they are not left listed as stopped stations
            Engine = null;
            _segments = Array.Empty<Segment>();
            CoverageGaps = Array.Empty<FrequencyRange>();
            if (_liveBand != null)
                Band = _liveBand;
            _liveBand = null;
        }
        Changed?.Invoke();
    }

    // ---- Playing a recorded capture ----

    /// <summary>The recorded capture played in place of the radio, while one is open. Null while listening live.</summary>
    public CapturePlayback? Playback { get; private set; }

    /// <summary>The band listened to before the capture was opened, brought back when it is closed.</summary>
    private ListeningPostBand? _liveBand;

    /// <summary>The last capture's overview, kept so that reopening it (on another modulation) does not build it again.</summary>
    private (string Path, DateTime Written, CaptureSpectrogram Overview)? _overviewCache;

    /// <summary>
    /// Plays a recorded capture (interleaved signed 8-bit I/Q) in place of the radio, which is let go. Its sidecar
    /// must give its centre frequency and sample rate. <paramref name="modulation"/> null guesses it. Starts at
    /// <paramref name="startSeconds"/>, paused when <paramref name="paused"/>. Returns why it could not be opened, or null.
    /// </summary>
    public async Task<string?> OpenCaptureAsync(string path, ListeningPostModulation? modulation = null, double startSeconds = 0, bool paused = false)
    {
        if (!File.Exists(path))
            return "The capture is not there any more.";
        var metadata = RadioSignal.Capture.CaptureManager.TryLoadMetadata(path);
        if (metadata == null || metadata.SampleRateMHz <= 0)
            return "The capture has no sidecar giving its frequency and sample rate.";
        long totalSamples = new FileInfo(path).Length / 2;
        if (totalSamples < metadata.SampleRateMHz * 1e6 * 0.01)
            return "The capture is too short to listen to.";

        CaptureBand.Result choice;
        try
        {
            choice = CaptureBand.For(metadata.CenterFrequencyMHz, metadata.SampleRateMHz,
                metadata.Tuning != null ? metadata.TunedFrequencyMHz : null, modulation,
                metadata.Tuning?.DemodulationMode ?? RadioSignal.Dsp.DemodulationMode.Auto);
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }

        var previous = Playback;
        await StopAsync();
        // Closing the previous capture brought back the live band: that is the one to come back to
        _liveBand = Band;
        var playback = new CapturePlayback(path, metadata, totalSamples, choice) { Paused = paused, Loop = previous?.Loop ?? false };
        playback.Seek(startSeconds);
        Playback = playback;
        Band = choice.Band;
        await StartCoreAsync(simulate: false, playback);
        BuildOverview(playback);
        return null;
    }

    /// <summary>
    /// Plays the open capture again on another modulation, from where it is. It plays even if it was paused: the
    /// channels are found afresh, so nothing would show until it did.
    /// </summary>
    public async Task<string?> SetCaptureModulationAsync(ListeningPostModulation modulation)
    {
        if (Playback is not { } playback || playback.BandChoice.Modulation == modulation)
            return null;
        double from = playback.PositionSamples >= playback.TotalSamples - 1 ? 0 : playback.PositionSeconds;
        return await OpenCaptureAsync(playback.Path, modulation, from);
    }

    public void SetCapturePaused(bool paused)
    {
        if (Playback is not { } playback)
            return;
        // Play at the end starts again from the beginning
        if (!paused && playback.PositionSamples >= playback.TotalSamples - 1)
            playback.Seek(0);
        playback.Paused = paused;
        Changed?.Invoke();
    }

    public void SeekCapture(double seconds)
    {
        Playback?.Seek(seconds);
        Changed?.Invoke();
    }

    public void SetCaptureLoop(bool loop)
    {
        if (Playback is { } playback)
            playback.Loop = loop;
        Changed?.Invoke();
    }

    private void BuildOverview(CapturePlayback playback)
    {
        DateTime written = File.GetLastWriteTimeUtc(playback.Path);
        if (_overviewCache is { } cached && cached.Path == playback.Path && cached.Written == written)
        {
            playback.Overview = cached.Overview;
            playback.OverviewProgress = 1;
            Changed?.Invoke();
            return;
        }
        var token = playback.OverviewCts.Token;
        var progress = new Progress<double>(share =>
        {
            playback.OverviewProgress = share;
            Changed?.Invoke();
        });
        _ = Task.Run(async () =>
        {
            try
            {
                var overview = await CaptureSpectrogram.BuildAsync(playback.Path, progress: progress, cancellationToken: token);
                playback.Overview = overview;
                playback.OverviewProgress = 1;
                _overviewCache = (playback.Path, written, overview);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                playback.OverviewError = ex.Message;
            }
            Changed?.Invoke();
        });
    }

    /// <summary>
    /// The capture, block by block at the pace it was received: seeks are made between blocks, nothing is read while
    /// paused, and at the end it pauses (or starts again, looping). The engine is the same as on the radio.
    /// </summary>
    private void RunCapture(ListeningPostEngine engine, CapturePlayback playback, CancellationToken token)
    {
        try
        {
            using var handle = File.OpenHandle(playback.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int blockSamples = BlockSamplesFor(engine.Options);
            var buffer = new byte[blockSamples * 2];
            double rateHz = engine.Options.SampleRateMHz * 1e6;
            long position = Interlocked.Exchange(ref playback.SeekTo, -1) is long first and >= 0 ? first : 0;
            var clock = Stopwatch.StartNew();
            double due = 0;
            bool wasPaused = false;
            Volatile.Write(ref _simulatedLoad, 0);

            while (!token.IsCancellationRequested)
            {
                if (Interlocked.Exchange(ref playback.SeekTo, -1) is long seek and >= 0)
                {
                    position = seek;
                    clock.Restart();
                    due = 0;
                }
                if (playback.Paused)
                {
                    wasPaused = true;
                    Thread.Sleep(15);
                    continue;
                }
                if (wasPaused)
                {
                    wasPaused = false;
                    clock.Restart();
                    due = 0;
                }

                double ahead = due - clock.Elapsed.TotalSeconds;
                if (ahead > 0.001)
                    Thread.Sleep(TimeSpan.FromSeconds(Math.Min(ahead, 0.05)));
                else if (ahead < -0.5)
                {
                    clock.Restart();
                    due = 0;
                }
                if (due - clock.Elapsed.TotalSeconds > 0.001)
                    continue; // woken early, or to look for a seek or a pause

                int read = RandomAccess.Read(handle, buffer, position * 2) & ~1;
                if (read < 2)
                {
                    if (playback.Loop && position > 0)
                    {
                        position = 0;
                        continue;
                    }
                    playback.Paused = true;
                    Interlocked.Exchange(ref playback.PositionSamples, playback.TotalSamples);
                    Changed?.Invoke();
                    continue;
                }

                long started = Stopwatch.GetTimestamp();
                engine.ProcessBlock(buffer.AsSpan(0, read));
                double blockSeconds = read / 2 / rateHz;
                double load = Stopwatch.GetElapsedTime(started).TotalSeconds / blockSeconds;
                Volatile.Write(ref _simulatedLoad, _simulatedLoad == 0 ? load : _simulatedLoad + (load - _simulatedLoad) * 0.1);
                position += read / 2;
                due += blockSeconds;
                // A seek asked for meanwhile keeps the position it set
                if (Interlocked.Read(ref playback.SeekTo) < 0)
                    Interlocked.Exchange(ref playback.PositionSamples, position);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ListeningPost] Capture playback stopped: {ex}");
            Status = $"Playback stopped: {ex.Message}";
        }
        finally
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// The band from the radio, block by block. When something more urgent takes the radio it pauses, keeping every
    /// station, and resumes on the same tuning once the radio is free again.
    /// </summary>
    private void RunRadio(ListeningPostEngine engine, RadioPipeline.RawRxLease first, CancellationToken token,
        Func<CancellationToken, Task<RadioPipeline.RawRxLease?>> reopen)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        var lease = first;
        while (lease != null)
        {
            var current = lease;
            bool paused = RunLeased(current, "radio", token, t => engine.Run(current.Stream, t, BlockSamplesFor(engine.Options)));
            lease = paused ? Resume(current.PreemptReason, reopen, token) : null;
            if (lease != null)
            {
                lock (_gate)
                    _lease = lease;
            }
        }
    }

    /// <summary>
    /// Ten stations, each holding one note (the stereo ones a different note in each ear) and most of them sending
    /// RDS, looped from 1.664 s of pre-computed air and
    /// paced to real time.
    /// </summary>
    private void RunSimulated(ListeningPostEngine engine, CancellationToken token)
    {
        try
        {
            (double MHz, double Amplitude, double ToneHz, double? RightHz, string? Call, int Type, string Name, string Text)[] plan =
            {
                (88.5, 14, 262, 392, "KSIM", 22, "SIM 88.5", "Simulated air - middle C"),
                (90.7, 8, 294, 440, "KDEE", 15, "CLASSIC", "Tone Poem in D"),
                (93.3, 22, 330, null, "KEEE", 5, "ROCK 933", "The Carriers - Eternal E"),
                (94.9, 6, 349, null, null, 0, "", ""),
                (97.1, 26, 392, 587, "KGEE", 9, "G 97.1", "Top 40 tones, one note at a time"),
                (99.5, 10, 440, null, "WAAA", 1, "NEWS 995", "Concert pitch on the hour, every hour"),
                (101.1, 18, 494, 740, "WBBB", 14, "JAZZ 101", "B natural, live from the synthesizer"),
                (103.7, 5, 523, 784, null, 0, "", ""),
                (105.3, 12, 587, null, "WDDD", 10, "COUNTRY", "High D and the Deviations"),
                (107.9, 9, 659, null, null, 0, "", ""),
            };
            double rateHz = engine.Options.SampleRateMHz * 1e6;
            // The loop is 19 RDS groups (1976 bits at 1187.5 bit/s): 1.664 s, a whole number of samples and of
            // 57 kHz cycles. Carriers are multiples of 100 kHz and each tone is moved to the nearest frequency with a
            // whole number of cycles in the loop, so it repeats without a seam.
            const int blocks = 32;
            int blockSamples = (int)Math.Round(rateHz * 1976 / 1187.5 / blocks);
            double loopSeconds = blocks * blockSamples / rateHz;
            var air = engine.Options.Modulation != ListeningPostModulation.WidebandFm
                ? VoiceAir(engine.Options, loopSeconds)
                : new FmBandSynthesizer(rateHz, plan.Select(s => new FmBandSynthesizer.Station(
                    (s.MHz - engine.Options.CenterFrequencyMHz) * 1e6, s.Amplitude, Math.Round(s.ToneHz * loopSeconds) / loopSeconds,
                    RdsChips: s.Call == null ? null : RadioSignal.Dsp.RdsEncoder.Chips(
                        RadioSignal.Dsp.RdsEncoder.StationBits(ProgramIdOf(s.Call), s.Type, s.Name, s.Text)),
                    RightToneHz: s.RightHz is double right ? Math.Round(right * loopSeconds) / loopSeconds : null)));
            var loop = new byte[blocks][];
            for (int b = 0; b < blocks && !token.IsCancellationRequested; b++)
            {
                loop[b] = new byte[blockSamples * 2];
                air.Fill(loop[b]);
            }
            if (token.IsCancellationRequested)
                return;
            Status = "";
            Changed?.Invoke();

            double blockSeconds = blockSamples / rateHz;
            var clock = Stopwatch.StartNew();
            long played = 0;
            while (!token.IsCancellationRequested)
            {
                double due = played * blockSeconds;
                double ahead = due - clock.Elapsed.TotalSeconds;
                if (ahead > 0.001)
                    Thread.Sleep(TimeSpan.FromSeconds(ahead));
                else if (ahead < -0.5)
                {
                    // Fell far behind (a debugger pause, a busy machine): start the clock again rather than race
                    clock.Restart();
                    played = 0;
                }

                long started = Stopwatch.GetTimestamp();
                engine.ProcessBlock(loop[played % blocks]);
                double load = Stopwatch.GetElapsedTime(started).TotalSeconds / blockSeconds;
                Volatile.Write(ref _simulatedLoad, _simulatedLoad == 0 ? load : _simulatedLoad + (load - _simulatedLoad) * 0.1);
                played++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ListeningPost] Simulated air stopped: {ex}");
            Status = $"Stopped: {ex.Message}";
        }
        finally
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Simulated air for a voice band: eight channels spread across it, each holding one note in the band's own
    /// modulation (AM 70% deep, or FM at 60% of the band's deviation), at a spread of strengths.
    /// </summary>
    private static FmBandSynthesizer VoiceAir(ListeningPostOptions options, double loopSeconds)
    {
        double rateHz = options.SampleRateMHz * 1e6;
        double reachHz = rateHz / 2 - options.ChannelBandwidthKHz * 1e3;
        var channels = ListeningPostEngine.ChannelList(options)
            .Where(mhz => Math.Abs(mhz - options.CenterFrequencyMHz) * 1e6 < reachHz).ToArray();
        double[] tones = { 262, 294, 330, 349, 392, 440, 494, 523 };
        double[] amplitudes = { 14, 8, 20, 6, 24, 10, 16, 5 };
        var stations = new List<FmBandSynthesizer.Station>();
        double syllableHz = Math.Max(1, Math.Round(2.0 * loopSeconds)) / loopSeconds;
        for (int k = 0; k < tones.Length && channels.Length > 0; k++)
        {
            // Not quite evenly spaced, so neighbours on a tight raster still turn up now and then
            double mhz = channels[Math.Min(channels.Length - 1, (int)((k + 0.37) * channels.Length / tones.Length))];
            double tone = Math.Round(tones[k] * loopSeconds) / loopSeconds;
            double offsetHz = (mhz - options.CenterFrequencyMHz) * 1e6;
            stations.Add(ListeningPostEngine.ModulationAt(options, mhz) switch
            {
                ListeningPostModulation.Am => new FmBandSynthesizer.Station(offsetHz, amplitudes[k], tone, AmDepth: 0.7),
                // A tone on single sideband is a carrier that far above (USB) or below (LSB) the dial frequency. It
                // swells and fades about twice a second, as speech does: the SSB squelch listens for power coming
                // and going, and a tone that never stops is taken for interference. The note is an octave up, clear of
                // the 300 Hz nearest the dial that a real transmitter leaves empty (a station is placed by that edge).
                ListeningPostModulation.Usb => new FmBandSynthesizer.Station(offsetHz + 2 * tone, amplitudes[k], syllableHz, AmDepth: 1.0),
                ListeningPostModulation.Lsb => new FmBandSynthesizer.Station(offsetHz - 2 * tone, amplitudes[k], syllableHz, AmDepth: 1.0),
                _ => new FmBandSynthesizer.Station(offsetHz, amplitudes[k], tone, options.DeviationKHz * 1e3 * 0.6),
            });
        }
        return new FmBandSynthesizer(rateHz, stations);
    }

    /// <summary>The RBDS programme identification that carries four call letters starting with K or W.</summary>
    private static ushort ProgramIdOf(string call) =>
        (ushort)((call[0] == 'W' ? 0x54A8 : 0x1000) + (call[1] - 'A') * 676 + (call[2] - 'A') * 26 + (call[3] - 'A'));

    // ---- Frame packing (engine thread) ----

    private void ResetFrame()
    {
        _frame.SetLength(0);
        _frameStations = 0;
    }

    /// <summary>What the band's display spans (<see cref="ListeningPostHub.ViewOf(ListeningPostOptions)"/>).</summary>
    public FrequencyRange View => ListeningPostHub.ViewOf(Band.Options);

    /// <summary>One engine's spectrum over the band's display (<see cref="View"/>): the peak of the bins under each point.</summary>
    private void PackSpectrum(ListeningPostEngine engine)
    {
        var db = engine.SpectrumDb;
        if (_spectrumBytes.Length != SpectrumPoints)
            _spectrumBytes = new byte[SpectrumPoints];
        var view = View;
        double step = view.WidthMHz / SpectrumPoints;
        for (int p = 0; p < SpectrumPoints; p++)
        {
            double from = view.LowMHz + p * step;
            float peak = PeakOf(engine, db, from, from + step);
            _spectrumBytes[p] = float.IsNegativeInfinity(peak) ? (byte)0 : (byte)Math.Clamp((peak + SpectrumByteOffsetDb) * SpectrumByteScale, 0f, 255f);
        }
    }

    /// <summary>The highest of <paramref name="engine"/>'s bins between two frequencies (at least the one nearest).</summary>
    private static float PeakOf(ListeningPostEngine engine, float[] db, double fromMHz, double toMHz)
    {
        var o = engine.Options;
        double low = o.CenterFrequencyMHz - o.SampleRateMHz / 2;
        int k0 = (int)Math.Floor((fromMHz - low) / o.SampleRateMHz * db.Length);
        int k1 = (int)Math.Ceiling((toMHz - low) / o.SampleRateMHz * db.Length);
        float peak = float.NegativeInfinity;
        for (int k = Math.Max(0, k0); k < Math.Min(db.Length, Math.Max(k1, k0 + 1)); k++)
            peak = MathF.Max(peak, db[k]);
        return peak;
    }

    private void OnAudio(ListeningPostEngine.Station station, ReadOnlySpan<float> audio, ReadOnlySpan<float> right)
    {
        int khz = KHz(station);
        // Auto noise removal follows what an FM broadcast station says it is sending; a page shows the engine it picked
        if (Band.IsBroadcast && station.Active && NoiseAuto.Update(khz, station.Rds.Music, station.Rds.ProgramType, station.Rds.ProgramTypeName,
                audio.Length / (double)StationRecording.SampleRateHz) && GetNoise(khz).Engine == NoiseSetting.Auto)
            Changed?.Invoke();
        Record(station, khz, audio, right);

        // A station the probe demodulates sends its audio only while a page listens to it or it is recorded: coding
        // the rest would cost the phone for nothing (it sends their waveforms anyway). Applies from the next block.
        station.AudioWanted = _recordings.ContainsKey(khz) || WantedByAClient(khz);

        // Waveform peaks for the page, per channel so a stereo station can be drawn (and metered) as two. From the
        // probe's demodulator when it demodulates the station (its audio may not be coming at all), else from the audio.
        Span<byte> entry = stackalloc byte[6 + 4 * PeakColumnsPerBlock];
        BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)khz);
        entry[4] = (byte)((station.Active ? 1 : 0) | (station.Stereo ? 2 : 0));
        entry[5] = PeakColumnsPerBlock;
        if (station.ProbePeaks is { Length: WaveformPeaks.Bytes } probePeaks)
            probePeaks.CopyTo(entry.Slice(6));
        else
            WaveformPeaks.Compute(audio, right, entry.Slice(6));
        // Several engines add to the frame while the band is split over radios
        lock (_frame)
        {
            _frame.Write(entry);
            _frameStations++;
        }

        // PCM for the browsers listening to this station, after a header: the kHz, then for broadcast FM the noise
        // measured in the multiplex, the stereo width and the de-emphasis (NaN, 0, 0 otherwise), from which the
        // Music noise remover knows the hiss at every frequency (noiseRemover.js)
        byte[]? pcm = null;
        foreach (var client in _audioClients.Keys)
        {
            if (!client.Wants(khz))
                continue;
            if (pcm == null)
            {
                pcm = new byte[AudioHeaderBytes + 4 * audio.Length];
                BinaryPrimitives.WriteInt32LittleEndian(pcm, khz);
                bool measured = Band.IsBroadcast && station.Active && !double.IsNaN(station.NoiseDensity);
                BinaryPrimitives.WriteSingleLittleEndian(pcm.AsSpan(4), measured ? (float)station.NoiseDensity : float.NaN);
                BinaryPrimitives.WriteSingleLittleEndian(pcm.AsSpan(8), station.Stereo ? (float)station.StereoWidth : 0f);
                BinaryPrimitives.WriteSingleLittleEndian(pcm.AsSpan(12), (float)station.DeemphasisSeconds);
                var samples = pcm.AsSpan(AudioHeaderBytes);
                for (int i = 0; i < audio.Length; i++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(samples.Slice(4 * i), (short)Math.Clamp(audio[i] * 32767f, -32767f, 32767f));
                    BinaryPrimitives.WriteInt16LittleEndian(samples.Slice(2 + 4 * i), (short)Math.Clamp(right[i] * 32767f, -32767f, 32767f));
                }
            }
            client.Frames.Writer.TryWrite(pcm);
        }
    }

    /// <summary>An audio packet's header: kHz (int32), noise density, stereo width, de-emphasis seconds (float32 each).</summary>
    private const int AudioHeaderBytes = 16;

    /// <summary>True while some page plays <paramref name="khz"/>.</summary>
    private bool WantedByAClient(int khz)
    {
        foreach (var client in _audioClients.Keys)
        {
            if (client.Wants(khz))
                return true;
        }
        return false;
    }

    private void FinishFrame()
    {
        var handler = FrameReady;
        byte[]? payload = null;
        lock (_frame)
        {
            if (handler != null && _spectrumBytes.Length == SpectrumPoints)
            {
                payload = new byte[1 + 2 + SpectrumPoints + 2 + (int)_frame.Length];
                payload[0] = 2;
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(1), SpectrumPoints);
                _spectrumBytes.CopyTo(payload, 3);
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(3 + SpectrumPoints), (ushort)_frameStations);
                _frame.GetBuffer().AsSpan(0, (int)_frame.Length).CopyTo(payload.AsSpan(5 + SpectrumPoints));
                _sequence++;
            }
            ResetFrame();
        }
        if (payload != null)
            handler!(payload);
    }

    /// <summary>
    /// The band's spectrum while it is split over radios: each point taken from the one segment whose channels it lies
    /// among (or nearest), read from that segment's own engine. Nothing is averaged or matched across radios; the page
    /// labels which radio each stretch is from. Points no segment reaches stay at the floor.
    /// </summary>
    private void PackCompositeSpectrum()
    {
        var segments = _segments;
        var band = Band.Options;
        if (segments.Count == 0)
            return;
        if (segments is [{ IsWhole: true } only])
        {
            PackSpectrum(only.Engine);
            return;
        }
        if (_spectrumBytes.Length != SpectrumPoints)
            _spectrumBytes = new byte[SpectrumPoints];
        var view = View;
        double low = view.LowMHz;
        double step = view.WidthMHz / SpectrumPoints;
        for (int p = 0; p < SpectrumPoints; p++)
        {
            double from = low + p * step, to = from + step, mid = from + step / 2;
            Segment? owner = null;
            double nearest = double.MaxValue;
            foreach (var s in segments)
            {
                double distance = s.Plan.Covers.Contains(mid) ? 0 : Math.Min(Math.Abs(mid - s.Plan.Covers.LowMHz), Math.Abs(mid - s.Plan.Covers.HighMHz));
                // Beyond a segment's own channels it is used only up to half a channel spacing: its filter edge is no signal
                if (distance < nearest && distance <= band.ChannelSpacingKHz / 2000.0)
                {
                    nearest = distance;
                    owner = s;
                }
            }
            float peak = owner != null ? PeakOf(owner.Engine, owner.Engine.SpectrumDb, from, to) : float.NegativeInfinity;
            _spectrumBytes[p] = float.IsNegativeInfinity(peak) ? (byte)0 : (byte)Math.Clamp((peak + SpectrumByteOffsetDb) * SpectrumByteScale, 0f, 255f);
        }
    }

    // ---- Recording to the Audio Library ----

    private readonly ConcurrentDictionary<int, StationRecording> _recordings = new();
    // Encoding and file writes run on one thread of their own, in the order queued, so the engine never waits on
    // a disk. Enough room for about a minute of every station before anything would be refused.
    private readonly Channel<Action> _recorderQueue = Channel.CreateBounded<Action>(new BoundedChannelOptions(100_000) { SingleReader = true });
    private readonly Task _recorder;
    private long _recorderOverflows;
    private volatile bool _recordAll;

    /// <summary>Where recordings go.</summary>
    public string AudioLibraryDirectory => AudioLibrary.DefaultDirectory;

    public int RecordingCount => _recordings.Count;

    /// <summary>Blocks of audio lost because the recorder fell too far behind (a stalled disk). 0 in normal use.</summary>
    public long RecorderOverflows => Interlocked.Read(ref _recorderOverflows);

    public bool IsRecording(int frequencyKHz) => _recordings.ContainsKey(frequencyKHz);

    /// <summary>Seconds recorded so far for a station, or null when it is not being recorded.</summary>
    public double? RecordingSeconds(int frequencyKHz) => _recordings.TryGetValue(frequencyKHz, out var recording) ? recording.Seconds : null;

    /// <summary>
    /// Records every station: those found already and each new one as it is found. Turning it off stops every
    /// recording.
    /// </summary>
    public bool RecordAll
    {
        get => _recordAll;
        set
        {
            _recordAll = value;
            if (value)
            {
                foreach (var station in Stations)
                    StartRecording(KHz(station));
            }
            else
            {
                StopAllRecordings();
            }
            Changed?.Invoke();
        }
    }

    /// <summary>Starts recording a station to a new MP3 in the Audio Library. False when it is unknown or already recording.</summary>
    public bool StartRecording(int frequencyKHz)
    {
        var station = Stations.FirstOrDefault(s => KHz(s) == frequencyKHz);
        if (station == null || !IsRunning || _recordings.ContainsKey(frequencyKHz))
            return false;
        try
        {
            // Off a capture, the recording is dated when the capture heard it, not when it is played
            DateTime? startedUtc = Playback is { } playback ? playback.StartedUtc + TimeSpan.FromSeconds(playback.PositionSeconds) : null;
            var recording = new StationRecording(AudioLibraryDirectory, station.FrequencyMHz, SourceLabel, Snapshot(station), startedUtc, modulation: Band.Mode == "SSB" ? CaptureBand.ModeName(ListeningPostEngine.ModulationAt(Band.Options, station.FrequencyMHz)) : Band.Mode);
            if (!_recordings.TryAdd(frequencyKHz, recording))
            {
                recording.Finish();
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException)
        {
            Console.WriteLine($"[ListeningPost] Could not start recording {ListeningPostBand.FormatMHz(station.FrequencyMHz)} MHz: {ex.Message}");
            Status = $"Could not record: {ex.Message}";
            return false;
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Ends a station's recording; the file is completed once the audio already queued is written.</summary>
    public void StopRecording(int frequencyKHz)
    {
        if (_recordings.TryRemove(frequencyKHz, out var recording))
            _recorderQueue.Writer.TryWrite(() => { recording.Finish(); Changed?.Invoke(); });
        Changed?.Invoke();
    }

    private void StopAllRecordings()
    {
        foreach (int khz in _recordings.Keys)
        {
            if (_recordings.TryRemove(khz, out var recording))
                _recorderQueue.Writer.TryWrite(() => { recording.Finish(); Changed?.Invoke(); });
        }
    }

    /// <summary>Seconds recorded so far into the library file <paramref name="fileName"/>, or null when it is not being recorded now.</summary>
    public double? ActiveRecordingSeconds(string fileName)
    {
        foreach (var recording in _recordings.Values)
        {
            if (string.Equals(Path.GetFileName(recording.AudioPath), fileName, StringComparison.OrdinalIgnoreCase))
                return recording.Seconds;
        }
        return null;
    }

    /// <summary>The library file each station being recorded now writes to (bare file name), by its frequency in kHz.</summary>
    public IReadOnlyDictionary<int, string> ActiveRecordingFiles() =>
        _recordings.ToDictionary(p => p.Key, p => Path.GetFileName(p.Value.AudioPath));

    /// <summary>Deletes a finished recording from the library. False for one still being recorded or not there.</summary>
    public bool DeleteRecording(string fileName)
    {
        if (ActiveRecordingSeconds(fileName) != null)
            return false;
        bool deleted;
        try
        {
            deleted = AudioLibrary.Delete(AudioLibraryDirectory, fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[ListeningPost] Could not delete {fileName}: {ex.Message}");
            return false;
        }
        Changed?.Invoke();
        return deleted;
    }

    /// <summary>
    /// Renames a finished recording and its sidecars. Returns the new MP3 file name, or the reason it could not be
    /// renamed.
    /// </summary>
    public (string? FileName, string? Error) RenameRecording(string fileName, string newName)
    {
        if (ActiveRecordingSeconds(fileName) != null)
            return (null, "It is still being recorded.");
        string target = newName.Trim();
        if (!target.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            target += ".mp3";
        if (ActiveRecordingSeconds(target) != null)
            return (null, "That name belongs to a recording running now.");
        try
        {
            string renamed = AudioLibrary.Rename(AudioLibraryDirectory, fileName, newName);
            Changed?.Invoke();
            return (renamed, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.WriteLine($"[ListeningPost] Could not rename {fileName}: {ex.Message}");
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// Cuts a stretch of a recording (finished or still running) into a new recording in the library. Returns the
    /// clip's file name, or the reason it could not be made.
    /// </summary>
    public (string? FileName, string? Error) CutRecording(string fileName, double startSeconds, double endSeconds)
    {
        try
        {
            string clip = AudioLibrary.Cut(AudioLibraryDirectory, fileName, startSeconds, endSeconds);
            Changed?.Invoke();
            return (clip, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or InvalidDataException)
        {
            Console.WriteLine($"[ListeningPost] Could not cut {fileName}: {ex.Message}");
            return (null, ex.Message);
        }
    }

    /// <summary>Marks a moment of a recording in its event log. A recording still running gets it through its recorder.</summary>
    public bool AddBookmark(string fileName, double seconds, string? label)
    {
        foreach (var recording in _recordings.Values)
        {
            if (string.Equals(Path.GetFileName(recording.AudioPath), fileName, StringComparison.OrdinalIgnoreCase))
                return _recorderQueue.Writer.TryWrite(() => recording.AddEvent(seconds, "bookmark", label));
        }
        var sidecar = AudioLibrary.ReadSidecar(AudioLibraryDirectory, fileName);
        if (sidecar == null)
            return false;
        try
        {
            AudioLibrary.AppendEvent(AudioLibraryDirectory, sidecar,
                new RecordingEvent { T = Math.Round(seconds, 2), Utc = DateTime.UtcNow, Event = "bookmark", Value = label });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[ListeningPost] Could not bookmark {fileName}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Sets how the Audio Library player removes noise from a recording, in place of what was noted while it was
    /// recorded; null goes back to that. Kept in the recording's sidecar (its audio is never changed). A recording
    /// still running gets it through its recorder, which owns its sidecar until it finishes.
    /// </summary>
    public bool SetPlaybackNoise(string fileName, NoiseSetting? setting)
    {
        setting = setting?.Normalized();
        foreach (var recording in _recordings.Values)
        {
            if (string.Equals(Path.GetFileName(recording.AudioPath), fileName, StringComparison.OrdinalIgnoreCase))
                return _recorderQueue.Writer.TryWrite(() => recording.SetPlaybackNoise(setting));
        }
        try
        {
            return AudioLibrary.SetPlaybackNoise(AudioLibraryDirectory, fileName, setting);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[ListeningPost] Could not save the noise setting of {fileName}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Takes a bookmark out of a finished recording's event log (the log of one still running is left alone).</summary>
    public bool RemoveBookmark(string fileName, double seconds)
    {
        if (ActiveRecordingSeconds(fileName) != null || AudioLibrary.ReadSidecar(AudioLibraryDirectory, fileName) is not { } sidecar)
            return false;
        try
        {
            return AudioLibrary.RemoveBookmark(AudioLibraryDirectory, sidecar, seconds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[ListeningPost] Could not remove a bookmark from {fileName}: {ex.Message}");
            return false;
        }
    }

    private static int KHz(ListeningPostEngine.Station station) => (int)Math.Round(station.FrequencyMHz * 1000);

    private StationSnapshot Snapshot(ListeningPostEngine.Station station)
    {
        int khz = KHz(station);
        return new(
            // What is kept uses the confirmed name and text: the name only once it is whole and holding still (a station
            // scrolling text through it gives no usable name), the text only once it has repeated. The page shows the live ones.
            station.Rds.StableName, station.Rds.CallSign, station.Rds.ProgramId, station.Rds.ProgramTypeName,
            station.Rds.StableRadioText, station.Stereo, station.Active, station.SnrDb, RdsOf(station.Rds),
            // The noise remover as it is set for what is heard: the recording keeps the audio as received
            GetNoise(khz).EventValue(NoiseEngine(khz)),
            FmNoiseOf(station));
    }

    /// <summary>Broadcast FM's noise as measured in the station's multiplex, while it is on the air; null otherwise.</summary>
    private FmNoiseReading? FmNoiseOf(ListeningPostEngine.Station station) =>
        Band.IsBroadcast && station.Active && station.NoiseDensity > 0
            ? new FmNoiseReading(station.NoiseDensity, station.Stereo ? station.StereoWidth : 0, station.DeemphasisSeconds)
            : null;

    private static StationRds RdsOf(RadioSignal.Dsp.RdsDecoder rds) => new(
        rds.TrafficProgram, rds.TrafficAnnouncement, rds.Music, rds.DecoderInfo,
        rds.AlternativeFrequencies, rds.ExtendedCountryCode, rds.ProgramTypeLabel, rds.LongName,
        rds.RadioTextPlus, rds.RadioTextPlusItem,
        rds.ClockTime, rds.ClockOffset, rds.ClockCount,
        rds.NameFrame, rds.NameFrameCount,
        rds.Synced, rds.BlockErrorRate,
        string.Join(", ", rds.OpenDataApplications.OrderBy(p => p.Key).Select(p =>
            $"{p.Key:X4}{(RadioSignal.Dsp.RdsDecoder.OpenDataApplicationName(p.Key) is { } name ? " " + name : "")} in {p.Value}")));

    /// <summary>Engine thread: hands this block of a recorded station to the recorder thread.</summary>
    private void Record(ListeningPostEngine.Station station, int khz, ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        if (!_recordings.TryGetValue(khz, out var recording))
            return;
        var snapshot = Snapshot(station);
        int count = left.Length;

        // The RDS groups received since the last block, raw, to be kept beside the audio
        RadioSignal.Dsp.RdsGroup[]? groups = null;
        int groupCount = 0;
        long total = station.Rds.RawGroupCount;
        if (recording.RdsCursor < 0)
            recording.RdsCursor = total; // what came before the recording started is not its own
        if (total > recording.RdsCursor)
        {
            groups = System.Buffers.ArrayPool<RadioSignal.Dsp.RdsGroup>.Shared.Rent((int)Math.Min(256, total - recording.RdsCursor));
            groupCount = station.Rds.CopyRawGroups(recording.RdsCursor, groups);
            recording.RdsCursor = total;
        }
        // Off the air nothing is written: the recording holds the station's audio, not the gaps
        float[]? l = null, r = null;
        if (snapshot.OnAir && count > 0)
        {
            l = System.Buffers.ArrayPool<float>.Shared.Rent(count);
            r = System.Buffers.ArrayPool<float>.Shared.Rent(count);
            left.CopyTo(l);
            right.CopyTo(r);
        }
        bool queued = _recorderQueue.Writer.TryWrite(() =>
        {
            recording.Observe(snapshot);
            if (l != null)
            {
                recording.Write(l.AsSpan(0, count), r.AsSpan(0, count));
                System.Buffers.ArrayPool<float>.Shared.Return(l);
                System.Buffers.ArrayPool<float>.Shared.Return(r!);
            }
            if (groups != null)
            {
                recording.WriteRds(groups.AsSpan(0, groupCount));
                System.Buffers.ArrayPool<RadioSignal.Dsp.RdsGroup>.Shared.Return(groups);
            }
        });
        if (!queued)
            Interlocked.Increment(ref _recorderOverflows);
    }

    private void RunRecorder()
    {
        var reader = _recorderQueue.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var work))
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ListeningPost] Recorder: {ex.Message}");
                }
            }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _lease?.Dispose();
        foreach (var segment in _segments)
            segment.Lease?.Dispose();
        _packedLease?.Dispose();
        // Complete the recordings in progress before the process goes
        StopAllRecordings();
        Noise.Flush();
        _recorderQueue.Writer.TryComplete();
        try { _recorder.Wait(TimeSpan.FromSeconds(5)); } catch { }
    }
}
