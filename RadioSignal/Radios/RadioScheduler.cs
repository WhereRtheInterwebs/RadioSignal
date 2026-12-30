using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RadioSignal.Radios
{
    /// <summary>
    /// How urgent a use of a radio is. A higher priority can take a radio from a lower one that allows it
    /// (<see cref="RadioRequest.Preemptible"/>).
    /// </summary>
    public enum RadioPriority
    {
        /// <summary>
        /// Unattended watching that only wants a radio nothing else needs: Telemetry Hub, and Sky Watch with no page open. It may hold one for days, so it
        /// gives way to everything, <see cref="Background"/> listening included.
        /// </summary>
        Monitor = -1,

        /// <summary>Listening that can wait: the Listening Post. Pauses for anything else and resumes after.</summary>
        Background = 0,

        /// <summary>A transmission: brief, and never cut once keyed.</summary>
        Transmit = 1,

        /// <summary>Real-time analysis the user is watching: the Oscilloscope, its sweep.</summary>
        Interactive = 2,
    }

    /// <summary>What a tool needs from a radio, for <see cref="RadioScheduler.AcquireAsync"/>.</summary>
    public sealed record RadioRequest
    {
        /// <summary>Who asks, for the user ("Listening Post"), and in pause reasons.</summary>
        public string Owner { get; init; } = "Radio user";

        public RadioPriority Priority { get; init; } = RadioPriority.Interactive;

        /// <summary>May a higher priority take the radio back while this holds it (see <see cref="RadioLease.PreemptRequested"/>)?</summary>
        public bool Preemptible { get; init; }

        /// <summary>Only this radio (a registry id), or null for any that fits.</summary>
        public string? RadioId { get; init; }

        /// <summary>Only radios this accepts (checked again whenever the scheduler looks), or null for any.</summary>
        public Func<RadioHost, bool>? Match { get; init; }

        /// <summary>The frequencies it will tune across, checked against capabilities and the user's pins; null to skip that.</summary>
        public FrequencyRange? Span { get; init; }

        /// <summary>It will transmit (needs a radio and antenna that may).</summary>
        public bool Transmit { get; init; }

        /// <summary>The lowest sample rate that will do, in MSPS (0 for any).</summary>
        public double MinSampleRateMHz { get; init; }
    }

    /// <summary>
    /// A radio handed to one <see cref="RadioRequest"/> by <see cref="RadioScheduler"/>. Dispose it to give the radio
    /// back. When something more urgent needs the radio and the request allowed it, <see cref="PreemptRequested"/>
    /// fires: stop using the radio and dispose the lease (the scheduler doesn't take it by force).
    /// </summary>
    public sealed class RadioLease : IDisposable
    {
        private readonly RadioScheduler _scheduler;
        private readonly CancellationTokenSource _preempt = new();
        private int _disposed;
        private string? _preemptReason;

        internal RadioLease(RadioScheduler scheduler, RadioHost host, RadioRequest request, DateTime grantedUtc)
        {
            _scheduler = scheduler;
            Host = host;
            Request = request;
            GrantedUtc = grantedUtc;
        }

        public RadioHost Host { get; }

        public RadioRequest Request { get; }

        public DateTime GrantedUtc { get; }

        /// <summary>Cancelled when the scheduler wants the radio back for something more urgent.</summary>
        public CancellationToken PreemptRequested => _preempt.Token;

        /// <summary>Why the radio is wanted back ("Transmit needs HackRF One"), or null while it isn't.</summary>
        public string? PreemptReason => Volatile.Read(ref _preemptReason);

        public bool IsReleased => Volatile.Read(ref _disposed) != 0;

        internal bool RequestPreempt(string reason)
        {
            if (Interlocked.CompareExchange(ref _preemptReason, reason, null) != null)
                return false;
            // Noted before the holder hears of it: its callback may give the radio back at once
            Console.WriteLine($"[Scheduler] Asking {this} to give the radio back: {reason}");
            _scheduler.RecordAskedBack(this, reason);
            try { _preempt.Cancel(); }
            catch (Exception ex) { Console.WriteLine($"[Scheduler] A preempt callback of {Request.Owner} failed: {ex.Message}"); }
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            // The token source stays undisposed: holders read PreemptRequested after giving the radio back
            _scheduler.Release(this);
        }

        public override string ToString() => $"{Request.Owner} on {Host.DisplayName}";
    }

    public enum SchedulerEventKind
    {
        /// <summary>A radio was handed to a tool.</summary>
        Granted,

        /// <summary>A tool was asked to give its radio back, for something more urgent or because the user set it aside.</summary>
        AskedBack,

        /// <summary>A tool gave its radio back.</summary>
        Released,

        /// <summary>A tool stopped waiting for a radio.</summary>
        Cancelled,
    }

    /// <summary>One entry of <see cref="RadioScheduler.History"/>.</summary>
    public sealed record SchedulerEvent(DateTime Utc, SchedulerEventKind Kind, string Owner, RadioPriority Priority,
        string? RadioId, string? RadioName, string? Detail);

    /// <summary>A request refused outright: no radio that the request names could ever serve it as configured.</summary>
    public sealed class RadioRequestRejectedException : InvalidOperationException
    {
        public RadioRequestRejectedException(string message) : base(message) { }
    }

    /// <summary>
    /// Hands the registry's radios to the tools that need them, by priority (see docs/multi-radio-architecture.md):
    /// <list type="number">
    /// <item>A request takes an idle radio that fits, and never interrupts anyone while one is free. Among those it
    /// prefers one the user pinned to its band, then one on this computer before a remote probe, then the least capable
    /// that will do (an RTL-SDR before a HackRF), then
    /// the one added first.</item>
    /// <item>Otherwise it asks the lowest-priority holder that allows it (<see cref="RadioRequest.Preemptible"/>) on a
    /// radio that fits to give it back (<see cref="RadioLease.PreemptRequested"/>).</item>
    /// <item>Otherwise it waits, behind higher priorities and earlier requests of its own priority. A radio a waiting
    /// request could use is kept from lower priorities meanwhile.</item>
    /// </list>
    /// Transmissions are never cut and are batched: when one ends and another is waiting for the same radio, the next
    /// goes ahead of a waiting <see cref="RadioPriority.Interactive"/> request until the batch has held the radio for
    /// <see cref="TxBatchBudget"/>. After a transmission, background listening waits <see cref="ResumeDelay"/> before it
    /// gets the radio back, so a quick run of button presses doesn't restart it between each.
    /// </summary>
    public sealed class RadioScheduler : IDisposable
    {
        private sealed class Waiter
        {
            public required RadioRequest Request { get; init; }
            public required long Sequence { get; init; }
            public required TaskCompletionSource<RadioLease> Completion { get; init; }
            public CancellationTokenRegistration Cancellation;
        }

        private sealed class HostState
        {
            public RadioLease? Lease;
            /// <summary>When the current run of back-to-back transmissions began, or null outside one.</summary>
            public DateTime? TxBatchStartedUtc;
            /// <summary>Background requests wait until then after a transmission.</summary>
            public DateTime BackgroundHoldUntilUtc;
        }

        private readonly object _gate = new();
        private readonly RadioRegistry _registry;
        private readonly Func<DateTime> _utcNow;
        private readonly List<Waiter> _waiters = new();
        private readonly Dictionary<string, HostState> _hostStates = new(StringComparer.Ordinal);
        private readonly Timer _timer;
        private long _sequence;
        private bool _disposed;

        public RadioScheduler(RadioRegistry registry, TimeSpan? txBatchBudget = null, TimeSpan? resumeDelay = null,
            Func<DateTime>? utcNow = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            TxBatchBudget = txBatchBudget ?? TimeSpan.FromSeconds(2);
            ResumeDelay = resumeDelay ?? TimeSpan.FromMilliseconds(300);
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _timer = new Timer(_ => Pump(), null, Timeout.Infinite, Timeout.Infinite);
            _registry.Changed += OnRegistryChanged;
        }

        public RadioRegistry Registry => _registry;

        /// <summary>How long back-to-back transmissions may keep a radio from a waiting interactive request.</summary>
        public TimeSpan TxBatchBudget { get; }

        /// <summary>How long background listening waits for the radio after a transmission ends.</summary>
        public TimeSpan ResumeDelay { get; }

        /// <summary>Raised when a lease is granted, released or asked back, or a request starts or stops waiting.</summary>
        public event Action? Changed;

        /// <summary>The leases held now.</summary>
        public IReadOnlyList<RadioLease> Leases
        {
            get { lock (_gate) return _hostStates.Values.Select(s => s.Lease).OfType<RadioLease>().ToList(); }
        }

        /// <summary>The requests waiting now, first in line first.</summary>
        public IReadOnlyList<RadioRequest> Waiting
        {
            get { lock (_gate) return Ordered().Select(w => w.Request).ToList(); }
        }

        /// <summary>The lease held on <paramref name="radioId"/>, or null when it is free.</summary>
        public RadioLease? LeaseOn(string radioId)
        {
            lock (_gate) return _hostStates.TryGetValue(radioId, out var state) ? state.Lease : null;
        }

        /// <summary>
        /// Takes several radios for one job that needs them together (a bandwidth test, a calibration): each request names
        /// its radio (<see cref="RadioRequest.RadioId"/>). They are taken one by one in the order of their ids, the same
        /// order for every such job, so two of them can't each hold what the other waits for. If any wait fails or is
        /// cancelled, what was taken is given back.
        /// </summary>
        public async Task<IReadOnlyList<RadioLease>> AcquireAllAsync(IReadOnlyList<RadioRequest> requests, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(requests);
            if (requests.Any(r => r.RadioId == null))
                throw new ArgumentException("Each request of a job that needs several radios names its radio.", nameof(requests));
            if (requests.Select(r => r.RadioId).Distinct(StringComparer.Ordinal).Count() != requests.Count)
                throw new ArgumentException("A radio is named twice.", nameof(requests));
            var leases = new List<RadioLease>();
            try
            {
                foreach (var request in requests.OrderBy(r => r.RadioId, StringComparer.Ordinal))
                    leases.Add(await AcquireAsync(request, cancellationToken).ConfigureAwait(false));
                // In the order asked
                return requests.Select(r => leases.First(l => l.Host.Id == r.RadioId)).ToList();
            }
            catch
            {
                foreach (var lease in leases)
                    lease.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Asks whoever holds radio <paramref name="radioId"/> to give it back, if their request allowed that (the user
        /// set the radio aside or disabled it). A transmission or an Oscilloscope session keeps it until it ends. True
        /// when a holder was asked.
        /// </summary>
        public bool AskToGiveBack(string radioId, string reason)
        {
            var lease = LeaseOn(radioId);
            if (lease is not { Request.Preemptible: true } || !lease.RequestPreempt(reason))
                return false;
            RaiseChanged();
            return true;
        }

        /// <summary>
        /// The radio <paramref name="request"/> would best go to now, without taking it, so a tool can pick which radio's
        /// pipeline to work on before it asks (<see cref="AcquireAsync"/>) for that radio:
        /// <list type="number">
        /// <item>a free radio that fits, ranked as <see cref="AcquireAsync"/> ranks them, with
        /// <paramref name="tieBreak"/> (lower first) deciding between radios that rank the same;</item>
        /// <item>else the radio whose holder it could preempt;</item>
        /// <item>else the best radio that fits, to wait for.</item>
        /// </list>
        /// Null when no registered radio could serve it at all.
        /// </summary>
        public RadioHost? Place(RadioRequest request, Func<RadioHost, int>? tieBreak = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            var fitting = _registry.Hosts.Where(h => Fits(h, request, out _)).ToList();
            if (fitting.Count == 0)
                return null;
            lock (_gate)
            {
                var ranked = fitting
                    .OrderBy(h => Rank(h, request).Item1)
                    .ThenBy(h => Rank(h, request).Item2)
                    .ThenBy(h => Rank(h, request).Item3)
                    .ThenBy(h => Rank(h, request).Item4)
                    .ThenBy(h => tieBreak?.Invoke(h) ?? 0)
                    .ThenBy(h => h.AddedUtc)
                    .ToList();
                var free = ranked.FirstOrDefault(h => !_hostStates.TryGetValue(h.Id, out var s) || s.Lease == null);
                if (free != null)
                    return free;
                var preemptible = ranked
                    .Select(h => (Host: h, Lease: _hostStates[h.Id].Lease!))
                    .Where(x => x.Lease.Request.Preemptible && x.Lease.Request.Priority < request.Priority)
                    .OrderBy(x => x.Lease.Request.Priority)
                    .Select(x => x.Host)
                    .FirstOrDefault();
                return preemptible ?? ranked[0];
            }
        }

        /// <summary>
        /// Waits for a radio that fits <paramref name="request"/> and hands it over. Throws
        /// <see cref="RadioRequestRejectedException"/> at once when the request names radios (by
        /// <see cref="RadioRequest.RadioId"/> or <see cref="RadioRequest.Match"/>), some are registered, and none of them
        /// could ever serve it (receive only, out of range, pinned elsewhere, disabled).
        /// </summary>
        public Task<RadioLease> AcquireAsync(RadioRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RadioId != null || request.Match != null)
            {
                var named = _registry.Hosts.Where(h => Names(h, request)).ToList();
                if (named.Count > 0 && !named.Any(h => Fits(h, request, out _)))
                {
                    Fits(named[0], request, out string why);
                    throw new RadioRequestRejectedException($"{named[0].DisplayName} can't serve {request.Owner}: {why}.");
                }
            }

            var waiter = new Waiter
            {
                Request = request,
                Sequence = Interlocked.Increment(ref _sequence),
                Completion = new TaskCompletionSource<RadioLease>(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _waiters.Add(waiter);
            }
            if (cancellationToken.CanBeCanceled)
                waiter.Cancellation = cancellationToken.Register(() => CancelWaiter(waiter, cancellationToken));
            Pump();
            RaiseChanged();
            return waiter.Completion.Task;
        }

        private void CancelWaiter(Waiter waiter, CancellationToken token)
        {
            bool removed;
            lock (_gate)
                removed = _waiters.Remove(waiter);
            if (!removed)
                return;
            waiter.Completion.TrySetCanceled(token);
            Record(SchedulerEventKind.Cancelled, waiter.Request, null, "stopped waiting");
            Pump();
            RaiseChanged();
        }

        internal void Release(RadioLease lease)
        {
            Record(SchedulerEventKind.Released, lease.Request, lease.Host, lease.PreemptReason != null ? "gave it back" : null);
            lock (_gate)
            {
                if (_hostStates.TryGetValue(lease.Host.Id, out var state) && ReferenceEquals(state.Lease, lease))
                {
                    state.Lease = null;
                    var now = _utcNow();
                    if (lease.Request.Priority == RadioPriority.Transmit)
                        state.BackgroundHoldUntilUtc = now + ResumeDelay;
                    else
                        state.TxBatchStartedUtc = null;
                }
            }
            Pump();
            RaiseChanged();
        }

        private void OnRegistryChanged() => Pump();

        /// <summary>Hands out every radio it can, asks for radios back where it must, and arms the timer for the rest.</summary>
        private void Pump()
        {
            var granted = new List<(Waiter Waiter, RadioLease Lease)>();
            var preempt = new List<(RadioLease Lease, string Reason)>();
            lock (_gate)
            {
                if (_disposed)
                    return;
                var now = _utcNow();
                var hosts = _registry.Hosts;
                foreach (var id in _hostStates.Keys.Where(id => hosts.All(h => h.Id != id) && _hostStates[id].Lease == null).ToList())
                    _hostStates.Remove(id);

                var reserved = new HashSet<string>(StringComparer.Ordinal);
                DateTime? wakeAt = null;

                // Transmissions continuing a batch go first on their radio, ahead of everything waiting
                foreach (var waiter in Ordered().Where(w => w.Request.Priority == RadioPriority.Transmit).ToList())
                {
                    var host = hosts.FirstOrDefault(h =>
                        !reserved.Contains(h.Id) && Fits(h, waiter.Request, out _) && State(h).Lease == null
                        && State(h).TxBatchStartedUtc is DateTime started && now - started < TxBatchBudget
                        && now <= State(h).BackgroundHoldUntilUtc);
                    if (host != null)
                        Grant(waiter, host, now, granted);
                }

                foreach (var waiter in Ordered().ToList())
                {
                    var request = waiter.Request;
                    var fitting = hosts.Where(h => Fits(h, request, out _)).ToList();
                    var idle = fitting.Where(h => State(h).Lease == null && !reserved.Contains(h.Id)).ToList();
                    if (request.Priority <= RadioPriority.Background)
                    {
                        var held = idle.Where(h => State(h).BackgroundHoldUntilUtc > now).ToList();
                        foreach (var h in held)
                            wakeAt = Earliest(wakeAt, State(h).BackgroundHoldUntilUtc);
                        idle = idle.Except(held).ToList();
                    }

                    var best = idle.OrderBy(h => Rank(h, request)).FirstOrDefault();
                    if (best != null)
                    {
                        Grant(waiter, best, now, granted);
                        continue;
                    }

                    // Nothing free: ask the least urgent holder that allows it on a radio that fits, unless one is
                    // already giving a radio back for this request
                    var holders = fitting.Select(h => State(h).Lease).OfType<RadioLease>().ToList();
                    if (!holders.Any(l => l.PreemptReason != null && l.Request.Priority < request.Priority))
                    {
                        var victim = holders
                            .Where(l => l.Request.Preemptible && l.Request.Priority < request.Priority)
                            .OrderBy(l => l.Request.Priority).ThenByDescending(l => l.GrantedUtc)
                            .FirstOrDefault();
                        if (victim != null)
                            preempt.Add((victim, $"{request.Owner} needs {victim.Host.DisplayName}"));
                    }
                    // Keep what this request could use from anyone less urgent behind it
                    foreach (var h in fitting)
                        reserved.Add(h.Id);
                }

                if (wakeAt is DateTime wake)
                    _timer.Change(Math.Max(1, (long)Math.Ceiling((wake - now).TotalMilliseconds)), Timeout.Infinite);
            }

            foreach (var (waiter, lease) in granted)
            {
                waiter.Cancellation.Dispose();
                Record(SchedulerEventKind.Granted, lease.Request, lease.Host, null);
                if (!waiter.Completion.TrySetResult(lease))
                    lease.Dispose(); // cancelled at the same moment
            }
            bool changed = granted.Count > 0;
            foreach (var (lease, reason) in preempt)
            {
                if (lease.RequestPreempt(reason))
                {
                    changed = true;
                }
            }
            if (changed)
                RaiseChanged();
        }

        private void Grant(Waiter waiter, RadioHost host, DateTime now, List<(Waiter, RadioLease)> granted)
        {
            var state = State(host);
            var lease = new RadioLease(this, host, waiter.Request, now);
            state.Lease = lease;
            if (waiter.Request.Priority == RadioPriority.Transmit)
            {
                bool continuing = state.TxBatchStartedUtc != null && now <= state.BackgroundHoldUntilUtc;
                if (!continuing)
                    state.TxBatchStartedUtc = now;
            }
            else
            {
                state.TxBatchStartedUtc = null;
            }
            _waiters.Remove(waiter);
            granted.Add((waiter, lease));
        }

        private HostState State(RadioHost host)
        {
            if (!_hostStates.TryGetValue(host.Id, out var state))
                _hostStates[host.Id] = state = new HostState();
            return state;
        }

        private IEnumerable<Waiter> Ordered() =>
            _waiters.OrderByDescending(w => w.Request.Priority).ThenBy(w => w.Sequence);

        private static DateTime? Earliest(DateTime? a, DateTime b) => a is DateTime x && x <= b ? x : b;

        /// <summary>
        /// Lower is better: pinned to the band, then a radio on this computer before a remote probe (no link to load,
        /// and the probe may be somewhere else entirely), then the least capable radio that will do, then the oldest.
        /// </summary>
        private static (int, int, int, double, DateTime) Rank(RadioHost host, RadioRequest request)
        {
            bool preferred = request.Span is FrequencyRange span && host.Profile.Fit(span, request.Transmit) == RadioFit.Preferred;
            var caps = host.Capabilities;
            return (preferred ? 0 : 1, host.IsRemote ? 1 : 0, caps.CanTransmit ? 1 : 0, caps.MaxSampleRateMHz, host.AddedUtc);
        }

        private static bool Names(RadioHost host, RadioRequest request) =>
            (request.RadioId == null || host.Id == request.RadioId) && (request.Match == null || request.Match(host));

        /// <summary>Whether <paramref name="host"/> could serve <paramref name="request"/> at all, busy or not.</summary>
        public static bool CanServe(RadioHost host, RadioRequest request, out string why) => Fits(host, request, out why);

        internal static bool Fits(RadioHost host, RadioRequest request, out string why)
        {
            why = "";
            if (!Names(host, request))
            {
                why = "not the radio asked for";
                return false;
            }
            var caps = host.Capabilities;
            var profile = host.Profile;
            if (!profile.Enabled)
            {
                why = "it is disabled";
                return false;
            }
            if (request.Transmit && !caps.CanTransmit)
            {
                why = "it can't transmit";
                return false;
            }
            if (request.MinSampleRateMHz > caps.MaxSampleRateMHz)
            {
                why = $"it samples at most {caps.MaxSampleRateMHz:0.###} MSPS";
                return false;
            }
            if (request.Span is FrequencyRange span)
            {
                var range = request.Transmit ? caps.Transmit!.Value : caps.Receive;
                if (!range.Contains(span))
                {
                    why = $"{span} is outside its {range}";
                    return false;
                }
                if (profile.Fit(span, request.Transmit) == RadioFit.Rejected)
                {
                    why = request.Transmit
                        ? $"its antenna setup doesn't allow transmitting on {span}"
                        : $"it is pinned to other frequencies than {span}";
                    return false;
                }
            }
            return true;
        }

        /// <summary>How many events <see cref="History"/> keeps.</summary>
        public const int HistoryLength = 500;

        private readonly object _historyGate = new();
        private readonly LinkedList<SchedulerEvent> _history = new();

        /// <summary>What happened lately, oldest first: radios handed over, asked back, given back, waits given up.</summary>
        public IReadOnlyList<SchedulerEvent> History
        {
            get { lock (_historyGate) return _history.ToList(); }
        }

        internal void RecordAskedBack(RadioLease lease, string reason) =>
            Record(SchedulerEventKind.AskedBack, lease.Request, lease.Host, reason);

        private void Record(SchedulerEventKind kind, RadioRequest request, RadioHost? host, string? detail)
        {
            var e = new SchedulerEvent(_utcNow(), kind, request.Owner, request.Priority, host?.Id, host?.DisplayName, detail);
            lock (_historyGate)
            {
                _history.AddLast(e);
                while (_history.Count > HistoryLength)
                    _history.RemoveFirst();
            }
        }

        private void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch (Exception ex) { Console.WriteLine($"[Scheduler] A Changed handler failed: {ex.Message}"); }
        }

        public void Dispose()
        {
            List<Waiter> waiters;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                waiters = _waiters.ToList();
                _waiters.Clear();
            }
            _registry.Changed -= OnRegistryChanged;
            _timer.Dispose();
            foreach (var waiter in waiters)
            {
                waiter.Cancellation.Dispose();
                waiter.Completion.TrySetException(new ObjectDisposedException(nameof(RadioScheduler)));
            }
        }
    }
}
