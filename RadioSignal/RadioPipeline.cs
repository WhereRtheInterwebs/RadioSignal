using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RadioSignal.Capture;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignal.Transmit;

namespace RadioSignal
{
    public class RadioPipeline : IDisposable
    {
        public const int NumSamples = 65536;

        #region Properties
        double _centerFrequencyMHz = 315.0;
        public double CenterFrequencyMHz
        {
            get => _centerFrequencyMHz;
            set
            {
                _centerFrequencyMHz = value;
                DsoSettings.CenterFrequencyMHz = value;
                var dev = device;
                if (dev != null && PinRejection(dev, FrequencyRange.Around(value, 0)) is { } why)
                {
                    // The radio stays in its band; a live stream ends on its next frame with this reason
                    Console.WriteLine($"[RadioPipeline] Not tuning: {why}");
                }
                else if (dev != null)
                {
                    try { dev.CarrierFrequencyMHz = Corrected(dev, _centerFrequencyMHz); }
                    catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"[RadioPipeline] Ignored invalid radio setting: {ex.Message}"); }
                    catch (Exception ex) { DisconnectHardware($"Frequency update error: {ex.Message}"); }
                }
            }
        }

        double _sampleRateMHz = 8.0;
        public double SampleRateMHz
        {
            get => _sampleRateMHz;
            set
            {
                _sampleRateMHz = value;
                DsoSettings.SampleRateMHz = value;
                var dev = device;
                if (dev != null)
                {
                    try { dev.SampleFrequencyMHz = _sampleRateMHz; }
                    catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"[RadioPipeline] Ignored invalid radio setting: {ex.Message}"); }
                    catch (Exception ex) { DisconnectHardware($"Sample rate update error: {ex.Message}"); }
                }
            }
        }

        double _filterBandwidthMHz = 1.75;
        public double FilterBandwidthMHz
        {
            get => _filterBandwidthMHz;
            set
            {
                _filterBandwidthMHz = value;
                var dev = device;
                if (dev != null)
                {
                    try { dev.FilterBandwidthMHz = _filterBandwidthMHz; }
                    catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"[RadioPipeline] Ignored invalid radio setting: {ex.Message}"); }
                    catch (Exception ex) { DisconnectHardware($"Bandwidth update error: {ex.Message}"); }
                }
            }
        }

        double _TXVGAGainDb = 10;
        public double TXVGAGainDb
        {
            get => _TXVGAGainDb;
            set
            {
                _TXVGAGainDb = value;
                var dev = device;
                if (dev != null)
                {
                    try { dev.TXVGAGainDb = _TXVGAGainDb; }
                    catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"[RadioPipeline] Ignored invalid radio setting: {ex.Message}"); }
                    catch (Exception ex) { DisconnectHardware($"TX VGA update error: {ex.Message}"); }
                }
            }
        }

        double _LNAGainDb = 40;
        public double LNAGainDb
        {
            get => _LNAGainDb;
            set
            {
                _LNAGainDb = value;
                var dev = device;
                if (dev != null)
                {
                    try { dev.LNAGainDb = _LNAGainDb; }
                    catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"[RadioPipeline] Ignored invalid radio setting: {ex.Message}"); }
                    catch (Exception ex) { DisconnectHardware($"LNA gain update error: {ex.Message}"); }
                }
            }
        }

        double _VGAGainDb = 0;
        public double VGAGainDb
        {
            get => _VGAGainDb;
            set
            {
                _VGAGainDb = value;
                var dev = device;
                if (dev != null)
                {
                    try { dev.VGAGainDb = _VGAGainDb; }
                    catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"[RadioPipeline] Ignored invalid radio setting: {ex.Message}"); }
                    catch (Exception ex) { DisconnectHardware($"VGA gain update error: {ex.Message}"); }
                }
            }
        }

        bool _AMPEnable;

        /// <summary>
        /// RF front-end amplifier. Turning it off always applies to the radio at once. Turning it on only applies to
        /// a stream that is already running (a live toggle): an idle radio keeps the amplifier off, and each stream
        /// sets it explicitly when it starts from its own enableAmp argument (IRadioDevice.StartRx / StartSweepRx /
        /// StartTx), so a stale "on" can never carry into the next RX or TX session.
        /// </summary>
        public bool AMPEnable
        {
            get => _AMPEnable;
            set
            {
                var dev = device;
                if (dev == null)
                {
                    _AMPEnable = value;
                    return;
                }
                if (value && !dev.IsStreaming)
                {
                    // Idle: leave the hardware off; the next stream start applies its own setting
                    _AMPEnable = false;
                    return;
                }
                try
                {
                    dev.AMPEnable = value;
                    _AMPEnable = value;
                }
                catch (Exception ex) { DisconnectHardware($"Amp enable update error: {ex.Message}"); }
            }
        }
        #endregion

        /// <summary>Who gets the radio when (see <see cref="RadioScheduler"/>): every RX, sweep and TX session asks it.</summary>
        public RadioScheduler Scheduler => _scheduler;

        private readonly RadioScheduler _scheduler;

        /// <summary>True when this pipeline made its scheduler itself, and so disposes it.</summary>
        private readonly bool _ownsScheduler;

        // One session at a time while no radio is connected (simulation and replay), as before there was a scheduler
        private readonly SemaphoreSlim _noRadioLock = new(1);

        // Cancelled (and replaced) whenever the radio in use changes, so a wait for the old radio asks again
        private CancellationTokenSource _radioChanged = new();

        private void SignalRadioChanged() => Interlocked.Exchange(ref _radioChanged, new CancellationTokenSource()).Cancel();

        /// <summary>
        /// The pipeline's radio, held for one session: a <see cref="RadioLease"/> from the scheduler, or the no-radio
        /// lock while simulating. Dispose to give it back.
        /// </summary>
        internal sealed class RadioHold : IDisposable
        {
            private readonly RadioLease? _lease;
            private SemaphoreSlim? _fallback;

            internal RadioHold(RadioLease lease) => _lease = lease;

            internal RadioHold(SemaphoreSlim fallback) => _fallback = fallback;

            /// <summary>Cancelled when something more urgent wants the radio and this session allowed that.</summary>
            public CancellationToken PreemptRequested => _lease?.PreemptRequested ?? CancellationToken.None;

            public bool IsPreempted => _lease?.PreemptRequested.IsCancellationRequested == true;

            /// <summary>Why the radio is wanted back, or null.</summary>
            public string? PreemptReason => _lease?.PreemptReason;

            public void Dispose()
            {
                _lease?.Dispose();
                Interlocked.Exchange(ref _fallback, null)?.Release();
            }
        }

        /// <summary>
        /// Waits until the scheduler hands this pipeline's radio to <paramref name="request"/>. While no radio is
        /// connected it takes the no-radio lock instead, so simulated sessions still run one at a time. When the radio
        /// in use changes during the wait, it asks again for the new one.
        /// </summary>
        private async Task<RadioHold> HoldRadioAsync(RadioRequest request, CancellationToken cancellationToken)
        {
            while (true)
            {
                var changed = Volatile.Read(ref _radioChanged).Token;
                var dev = device;
                if (dev == null)
                {
                    await _noRadioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return new RadioHold(_noRadioLock);
                }
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, changed);
                try
                {
                    var lease = await _scheduler.AcquireAsync(request with { Match = h => ReferenceEquals(h.Device, dev) }, wait.Token)
                        .ConfigureAwait(false);
                    if (ReferenceEquals(device, dev))
                        return new RadioHold(lease);
                    lease.Dispose();
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The radio changed while waiting: ask for the one in use now
                }
            }
        }

        private static RadioRequest InteractiveRequest(string owner, FrequencyRange? span = null) =>
            new() { Owner = owner, Priority = RadioPriority.Interactive, Span = span };

        /// <summary>
        /// Why <paramref name="dev"/> may not be tuned across <paramref name="span"/>: the user hard-pinned it to other
        /// bands in the Radio Manager. Null when it may.
        /// </summary>
        private string? PinRejection(IRadioDevice dev, FrequencyRange span)
        {
            var host = _registry.FindByDevice(dev);
            if (host == null)
                return null;
            var hard = host.Profile.Antennas.Where(a => a.Pin == PinMode.Hard).ToList();
            if (hard.Count == 0 || hard.Any(a => a.Covers(span)))
                return null;
            string where = span.LowMHz == span.HighMHz ? $"{span.LowMHz:0.####} MHz is" : $"{span} is";
            return $"{host.DisplayName} is hard-pinned to {FrequencyRange.FormatList(hard.SelectMany(a => a.Ranges))} MHz in the Radio Manager; {where} outside it.";
        }

        /// <summary>Throws <see cref="RadioRequestRejectedException"/> when the radio in use is hard-pinned away from <paramref name="span"/>.</summary>
        private void RequireUnpinned(FrequencyRange span)
        {
            if (device is { } dev && PinRejection(dev, span) is { } why)
                throw new RadioRequestRejectedException(why);
        }

        /// <summary>The connected radio, or a clear error if another thread disconnected it since the caller checked.</summary>
        private IRadioDevice RequireDevice() =>
            device ?? throw new InvalidOperationException("The radio was disconnected.");

        // Volatile: other threads (the live reader, sweep, UI setters) read it while DisconnectHardware clears it.
        // Read it once into a local before using it; the radio itself serializes its calls (IRadioDevice contract).
        private volatile IRadioDevice? device;

        /// <summary>The radio in use (tests).</summary>
        internal IRadioDevice? CurrentDevice => device;

        /// <summary>
        /// How <see cref="TryConnectHardware"/> finds a radio: returns an opened radio, or null when none is
        /// available. Defaults to the first HackRF on local USB.
        /// </summary>
        private readonly Func<IRadioDevice?> _radioOpener;

        /// <summary>Display name of the connected radio, or null when none is connected.</summary>
        public string? RadioName => device?.Name;

        public event Action<string>? HardwareDisconnected;
        public event Action<string>? HardwareConnected;

        public bool IsHardwareConnected => device != null;

        /// <summary>True when the radio in use is a remote probe.</summary>
        public bool IsProbeConnected => device is Remote.RemoteProbeRadio;

        /// <summary>
        /// The radio hardware in use: the device's kind, or for a remote probe the radio plugged into it.
        /// <see cref="RadioSignal.Radios.RadioKind.Other"/> when none is connected.
        /// </summary>
        public RadioSignal.Radios.RadioKind HardwareKind => KindOf(device);

        /// <summary>What the radio in use can do (tuning range, sample rates), or null when none is connected.</summary>
        public RadioSignal.Radios.RadioCapabilities? Capabilities => device?.Capabilities;

        private static RadioSignal.Radios.RadioKind KindOf(IRadioDevice? radio) => radio switch
        {
            Remote.RemoteProbeRadio probe => probe.RemoteRadioKind,
            null => RadioSignal.Radios.RadioKind.Other,
            _ => radio.Kind,
        };

        // The hardware kind of the last radio attached, so an RTL-SDR's default gain applies only on a change of kind
        private RadioSignal.Radios.RadioKind _lastAttachedKind = RadioSignal.Radios.RadioKind.Other;

        /// <summary>The paired phone whose probe is the radio in use, or null.</summary>
        public string? ProbeDeviceInUse => (device as Remote.RemoteProbeRadio)?.DeviceId;

        /// <summary>
        /// Every connected radio of a paired phone, its first radio first: one for most probes, more for a board with a
        /// HackRF and an RTL-SDR (each a radio of its own here).
        /// </summary>
        public IReadOnlyList<Remote.RemoteProbeRadio> ProbeRadiosOf(string deviceId) =>
            _registry.Hosts.Select(h => h.Device).OfType<Remote.RemoteProbeRadio>().Where(p => p.DeviceId == deviceId)
                .OrderBy(p => p.RadioIndex).ToList();

        /// <summary>
        /// A live link of probe <paramref name="deviceId"/> that takes software updates (its first radio's first, with or
        /// without a radio behind it), or null.
        /// </summary>
        public Remote.RemoteProbeRadio? UpdateLinkOf(string deviceId) =>
            ProbeRadiosOf(deviceId).Concat(_probesWithoutRadio.Values.Where(p => p.DeviceId == deviceId))
                .Where(p => p.CanUpdateOverLink).OrderBy(p => p.RadioIndex).FirstOrDefault();

        /// <summary>A live link of probe <paramref name="deviceId"/> its Wi-Fi can be set over, or null.</summary>
        public Remote.RemoteProbeRadio? SetupLinkOf(string deviceId) =>
            ProbeRadiosOf(deviceId).Concat(_probesWithoutRadio.Values.Where(p => p.DeviceId == deviceId))
                .Where(p => p.CanSetUpOverLink).OrderBy(p => p.RadioIndex).FirstOrDefault();

        /// <summary>The live probe link of a paired phone, in use or waiting as <see cref="AvailableProbe"/>; null when it has none.</summary>
        public Remote.RemoteProbeRadio? ProbeLinkOf(string deviceId)
        {
            if (device is Remote.RemoteProbeRadio inUse && inUse.DeviceId == deviceId)
                return inUse;
            return AvailableProbes.Where(p => p.DeviceId == deviceId).OrderBy(p => p.RadioIndex).FirstOrDefault();
        }
        public string HardwareStatusMessage { get; private set; } = "Not initialized";

        public DsoSettings DsoSettings { get; } = new();
        public DsoFrameProcessor FrameProcessor { get; } = new();
        public DsoFrameResult? LatestFrame { get; private set; }
        public DsoFrameResult? LastTriggeredFrame { get; private set; }
        public byte[] LastTriggeredRawBuffer { get; private set; } = Array.Empty<byte>();
        public string LastCaptureSourceLabel { get; private set; } = "None";

        public byte[] RawBuffer { get; private set; } = Array.Empty<byte>();
        private Complex[] iqSamples = Array.Empty<Complex>();
        public RawCaptureRecorder Recorder { get; } = new();
        public double ReplayPlaybackSpeed { get; set; } = 1.0;

        public RadioPipeline(double StartingFreqMHz)
            : this(StartingFreqMHz, new RadioRegistry())
        {
            _ownsRegistry = true;
        }

        /// <summary>
        /// A pipeline that takes its radio from <paramref name="registry"/>: an idle local radio there, or else the first
        /// HackRF on USB that the registry doesn't already hold, which it adds.
        /// </summary>
        public RadioPipeline(double StartingFreqMHz, RadioRegistry registry)
            : this(StartingFreqMHz, registry, null, null, null)
        {
        }

        /// <summary>
        /// A pipeline that takes its radio from <paramref name="registry"/> and asks <paramref name="scheduler"/> (over
        /// the same registry) before every session on it, so other tools' uses of the radio are coordinated with it.
        /// </summary>
        public RadioPipeline(double StartingFreqMHz, RadioRegistry registry, RadioScheduler scheduler)
            : this(StartingFreqMHz, registry, null, scheduler ?? throw new ArgumentNullException(nameof(scheduler)), null)
        {
        }

        /// <summary>
        /// As <see cref="RadioPipeline(double, RadioRegistry, RadioScheduler)"/>, but new radios come from
        /// <paramref name="radioOpener"/> instead of USB (tests pass one that opens none).
        /// </summary>
        public RadioPipeline(double StartingFreqMHz, RadioRegistry registry, RadioScheduler scheduler, Func<IRadioDevice?> radioOpener)
            : this(StartingFreqMHz, registry, radioOpener ?? throw new ArgumentNullException(nameof(radioOpener)),
                scheduler ?? throw new ArgumentNullException(nameof(scheduler)), null)
        {
        }

        /// <summary>
        /// A pipeline whose <see cref="TryConnectHardware"/> opens radios with <paramref name="radioOpener"/> (an opened
        /// radio, or null when none is available) instead of looking for a local HackRF.
        /// </summary>
        public RadioPipeline(double StartingFreqMHz, Func<IRadioDevice?> radioOpener)
            : this(StartingFreqMHz, new RadioRegistry(), radioOpener ?? throw new ArgumentNullException(nameof(radioOpener)), null, null)
        {
            _ownsRegistry = true;
        }

        private RadioPipeline(double StartingFreqMHz, RadioRegistry registry, Func<IRadioDevice?>? radioOpener, RadioScheduler? scheduler,
            string? boundRadioId)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            if (scheduler != null && !ReferenceEquals(scheduler.Registry, registry))
                throw new ArgumentException("The scheduler must hand out radios from the pipeline's registry.", nameof(scheduler));
            _ownsScheduler = scheduler == null;
            _scheduler = scheduler ?? new RadioScheduler(registry);
            _radioOpener = radioOpener ?? (() => HackRfDevice.OpenFirst(
                serial => registry.Contains(RadioRegistry.IdFor(RadioKind.HackRf, serial))));
            _boundRadioId = boundRadioId;
            _centerFrequencyMHz = StartingFreqMHz;
            DsoSettings.CenterFrequencyMHz = StartingFreqMHz;
            TryConnectHardware();
        }

        /// <summary>
        /// A pipeline of its own for <paramref name="host"/>, one radio of the registry that
        /// <paramref name="scheduler"/> hands out: every session on it asks the scheduler first, as on the main
        /// pipeline. It never opens or takes another radio, and disposing it gives the radio back to the registry
        /// without closing it. <see cref="IsHardwareConnected"/> is false when the radio was already taken.
        /// </summary>
        public static RadioPipeline ForRadio(RadioHost host, RadioScheduler scheduler, double startingFreqMHz)
        {
            ArgumentNullException.ThrowIfNull(host);
            ArgumentNullException.ThrowIfNull(scheduler);
            return new RadioPipeline(startingFreqMHz, scheduler.Registry, () => null, scheduler, host.Id);
        }

        // The one radio this pipeline may use (ForRadio), or null for the main pipeline, which takes any local radio
        private readonly string? _boundRadioId;

        /// <summary>The registry id of the one radio this pipeline is for (<see cref="ForRadio"/>), or null for the main pipeline.</summary>
        public string? BoundRadioId => _boundRadioId;

        /// <summary>Every radio this desktop has open; the pipeline's own radio is one of them.</summary>
        public RadioRegistry Registry => _registry;

        private readonly RadioRegistry _registry;

        /// <summary>True when this pipeline made its registry itself, and so disposes it.</summary>
        private readonly bool _ownsRegistry;

        /// <summary>What the pipeline's radio shows as its holder in the registry.</summary>
        internal const string RegistryHolder = "Radio pipeline";

        /// <summary>The registry id of the radio in use, or null when none is.</summary>
        public string? RadioIdInUse => device is { } dev ? _registry.FindByDevice(dev)?.Id : null;

        /// <summary>
        /// Safely attempts to connect or reconnect a radio: an idle local radio already in the registry, or else one
        /// from the opener (by default the first HackRF on USB not yet in the registry). Does not throw if none is
        /// available, enabling offline replay and synthetic testing.
        /// </summary>
        public bool TryConnectHardware()
        {
            if (device != null)
                return true;
            if (_boundRadioId != null)
            {
                var own = _registry.Find(_boundRadioId);
                if (own != null && Usable(own) && Attach(own, removeIfRefused: false))
                    return true;
                HardwareStatusMessage = own == null ? $"{_boundRadioId} is no longer connected" : $"{own.DisplayName} is in use elsewhere";
                return false;
            }
            foreach (var idle in _registry.Hosts.Where(h => h.Kind != RadioKind.Probe && h.IsIdle && Usable(h)))
            {
                if (Attach(idle, removeIfRefused: false))
                    return true;
            }
            IRadioDevice? opened;
            try
            {
                // Opening leaves the RF amplifier (and HackRF antenna port power) off: IRadioDevice contract
                opened = _radioOpener();
            }
            catch (Exception ex)
            {
                HardwareStatusMessage = $"HackRF unavailable ({ex.Message}) — Simulation / Replay Mode active";
                return false;
            }
            if (opened == null)
            {
                HardwareStatusMessage = "No HackRF detected (Simulation / Replay Mode active)";
                return false;
            }
            // One the user disabled joins the registry, listed and idle, but is not taken: no tool may use it
            var host = _registry.Add(opened);
            if (!Usable(host))
            {
                HardwareStatusMessage = $"{host.DisplayName} is disabled — Simulation / Replay Mode active";
                Console.WriteLine($"[RadioPipeline] {host.DisplayName} is disabled: not using it");
                return false;
            }
            return ConnectRadio(opened);
        }

        /// <summary>
        /// A probe whose phone has dialed in (<see cref="AcceptProbeAsync"/>) but that isn't the pipeline's radio,
        /// because another radio is in use or the user disconnected the probe. <see cref="UseAvailableProbe"/> switches
        /// to it. When several phones are waiting, the one that connected last. Null when no phone is waiting.
        /// </summary>
        public Remote.RemoteProbeRadio? AvailableProbe => AvailableProbes.LastOrDefault();

        /// <summary>Every probe that is connected but isn't the pipeline's radio, oldest link first.</summary>
        public IReadOnlyList<Remote.RemoteProbeRadio> AvailableProbes =>
            _registry.Hosts.Where(h => h.IsIdle).Select(h => h.Device).OfType<Remote.RemoteProbeRadio>().ToList();

        /// <summary>
        /// Whether a phone that dials in becomes the radio at once (when no radio, or another probe, is in use). Turned
        /// off when the user disconnects a probe, so a phone reconnecting doesn't take it back; on again with
        /// <see cref="UseAvailableProbe"/>.
        /// </summary>
        public bool AutoUseProbe { get; set; } = true;

        /// <summary>Raised when <see cref="AvailableProbe"/> changes.</summary>
        public event Action? ProbeAvailabilityChanged;

        /// <summary>Raised when a probe link is through its handshake, whichever side dialed, before it's served (its <see cref="Remote.RemoteProbeRadio.About"/> is known).</summary>
        public event Action<Remote.RemoteProbeRadio>? ProbeLinkStarted;

        /// <summary>
        /// Serves one probe link a phone opened to this desktop (<see cref="Remote.ProbeUplink"/>) and returns when it
        /// ends: completes the handshake, then makes the probe the radio (see <see cref="AutoUseProbe"/>) or holds it as
        /// <see cref="AvailableProbe"/>. A newer link from a phone replaces an older one, which is what a phone that
        /// lost its connection and redialed looks like. The pipeline owns <paramref name="socket"/> from here. Never
        /// throws for a failed link.
        /// </summary>
        public async Task AcceptProbeAsync(System.Net.WebSockets.WebSocket socket, string remoteEndPoint, CancellationToken cancellationToken = default,
            string? deviceId = null)
        {
            Remote.RemoteProbeRadio probe;
            try
            {
                probe = await Task.Run(() => Remote.RemoteProbeRadio.Accept(socket, remoteEndPoint), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                Console.WriteLine($"[RadioPipeline] Probe link from {remoteEndPoint} refused: {ex.Message}");
                return;
            }
            probe.DeviceId = deviceId;
            Console.WriteLine($"[RadioPipeline] Probe {probe.Name} dialed in from {remoteEndPoint}");
            await ServeProbeAsync(probe, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Serves one probe link that's already through its handshake, whichever side dialed, and returns when it ends:
        /// adds the probe to the registry, then makes it the radio (see <see cref="AutoUseProbe"/>) or holds it as one
        /// of the <see cref="AvailableProbes"/>. A newer link from the same phone replaces an older one. The pipeline
        /// owns <paramref name="probe"/> from here; cancelling closes it. With <paramref name="takeOver"/> (the user
        /// asked for this probe) it becomes the radio whatever is in use.
        /// </summary>
        public async Task ServeProbeAsync(Remote.RemoteProbeRadio probe, CancellationToken cancellationToken = default, bool takeOver = false)
        {
            ArgumentNullException.ThrowIfNull(probe);
            try { ProbeLinkStarted?.Invoke(probe); }
            catch (Exception ex) { Console.WriteLine($"[RadioPipeline] ProbeLinkStarted: {ex.Message}"); }

            // The probe's radio can be unplugged, or one plugged in, while the link stays up: the link then moves between
            // the registry (a radio for the tools) and the radio-less links (the probe online, nothing to use)
            var changed = new SemaphoreSlim(0);
            void OnRadioChanged()
            {
                try { changed.Release(); } catch (ObjectDisposedException) { }
            }
            probe.RadioChanged += OnRadioChanged;
            bool inRegistry = false, radioless = false;
            bool first = true, wasInUse = false;
            try
            {
                while (true)
                {
                    if (probe.HasRadio)
                    {
                        EnterRegistry(probe, first ? takeOver : wasInUse);
                        inRegistry = true;
                    }
                    else
                    {
                        EnterRadioless(probe);
                        radioless = true;
                    }
                    first = false;

                    var change = changed.WaitAsync(cancellationToken);
                    var done = await Task.WhenAny(probe.Closed, change).ConfigureAwait(false);
                    if (done != change || cancellationToken.IsCancellationRequested || probe.Closed.IsCompleted)
                        break;

                    wasInUse = ReferenceEquals(device, probe);
                    if (inRegistry)
                    {
                        LeaveRegistry(probe, probe.HasRadio ? "the probe's radio changed" : "the probe's radio was unplugged");
                        inRegistry = false;
                    }
                    if (radioless)
                    {
                        LeaveRadioless(probe);
                        radioless = false;
                    }
                    Console.WriteLine($"[RadioPipeline] Probe {probe.DeviceId ?? probe.RemoteEndPoint}: {(probe.HasRadio ? $"now serves {probe.Name}" : "its radio was unplugged; the link stays up")}");
                }
            }
            catch (OperationCanceledException)
            {
                // The desktop is shutting down
            }
            finally
            {
                probe.RadioChanged -= OnRadioChanged;
                if (inRegistry)
                    LeaveRegistry(probe, "the probe link closed");
                if (radioless)
                    LeaveRadioless(probe);
                probe.Dispose();
            }
        }

        /// <summary>Adds a probe link that has a radio to the registry, and makes it the radio when it should be.</summary>
        private void EnterRegistry(Remote.RemoteProbeRadio probe, bool takeOver)
        {
            // The same radio's link from while it had no radio (a redial): this one replaces it
            if (_probesWithoutRadio.TryGetValue(RadiolessKey(probe), out var stale) && !ReferenceEquals(stale, probe))
            {
                try { stale.Dispose(); } catch { }
            }

            var host = _registry.Add(probe, out var displaced);
            // The phone's older link: close it, unless it is still the radio in use (switching below, or its link
            // closing, disconnects it then)
            bool replacesRadioInUse = displaced != null && ReferenceEquals(displaced.Device, device);
            if (displaced != null && !replacesRadioInUse)
            {
                try { displaced.Device.Dispose(); } catch { }
            }
            ProbeAvailabilityChanged?.Invoke();
            // Several phones can be connected at once, each a radio of its own: a phone only becomes this pipeline's
            // radio when asked, when it is the same phone redialing, or when there is no radio at all. One the user
            // disabled (Radio Manager) is never taken on its own.
            if (takeOver || (host.Profile.Enabled && (replacesRadioInUse || (AutoUseProbe && !SimulatorChosen && device == null))))
                UseProbe(probe);
        }

        /// <summary>Takes a probe link out of the registry, leaving the link up; the radio in use falls back first.</summary>
        private void LeaveRegistry(Remote.RemoteProbeRadio probe, string reason)
        {
            // Out of the registry first, so letting go of it below can't close the link (the link closing is what
            // ends it otherwise)
            bool left = _registry.Detach(probe);
            if (ReferenceEquals(device, probe))
            {
                // Only this one: the same phone's newer link may be taking over right now
                DisconnectHardware(reason, probe);
                // A newer link that arrived since the detach above found no older link to replace and a radio still in
                // use, so it was left waiting: it takes over here
                if (probe.DeviceId != null && _registry.Hosts.FirstOrDefault(h => h.Device is Remote.RemoteProbeRadio newer
                        && newer.DeviceId == probe.DeviceId && newer.RadioIndex == probe.RadioIndex) is { Profile.Enabled: true } host)
                    Attach(host, removeIfRefused: false);
            }
            if (left)
                ProbeAvailabilityChanged?.Invoke();
        }

        /// <summary>Links of probes with no radio plugged in behind them: the probe online, but no radio for any tool.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Remote.RemoteProbeRadio> _probesWithoutRadio = new();

        /// <summary>Which of which probe's links: the phone (or the address, for a link that didn't say) and the radio's number.</summary>
        private static string RadiolessKey(Remote.RemoteProbeRadio probe) =>
            $"{probe.DeviceId ?? $"@{probe.RemoteEndPoint}"}#{probe.RadioIndex}";

        /// <summary>Holds a probe link with no radio plugged in behind it: online, never a radio.</summary>
        private void EnterRadioless(Remote.RemoteProbeRadio probe)
        {
            string key = RadiolessKey(probe);
            if (_probesWithoutRadio.TryGetValue(key, out var older) && !ReferenceEquals(older, probe))
            {
                try { older.Dispose(); } catch { } // the probe redialed: the older link is stale
            }
            // Likewise an older link of the same radio still in the registry
            if (probe.DeviceId != null)
            {
                foreach (var host in _registry.Hosts)
                {
                    if (host.Device is Remote.RemoteProbeRadio other && !ReferenceEquals(other, probe) &&
                        other.DeviceId == probe.DeviceId && other.RadioIndex == probe.RadioIndex)
                    {
                        try { other.Dispose(); } catch { }
                    }
                }
            }
            _probesWithoutRadio[key] = probe;
            Console.WriteLine($"[RadioPipeline] Probe {probe.DeviceId ?? probe.RemoteEndPoint} is connected with no radio plugged in");
            ProbeAvailabilityChanged?.Invoke();
        }

        private void LeaveRadioless(Remote.RemoteProbeRadio probe)
        {
            if (_probesWithoutRadio.TryRemove(new KeyValuePair<string, Remote.RemoteProbeRadio>(RadiolessKey(probe), probe)))
                ProbeAvailabilityChanged?.Invoke();
        }

        /// <summary>
        /// A link of phone <paramref name="deviceId"/>'s probe with no radio plugged in behind it (its first such link),
        /// or null.
        /// </summary>
        public Remote.RemoteProbeRadio? ProbeWithoutRadio(string deviceId) =>
            _probesWithoutRadio.Values.Where(p => p.DeviceId == deviceId).OrderBy(p => p.RadioIndex).FirstOrDefault();

        /// <summary>
        /// Makes <see cref="AvailableProbe"/> the pipeline's radio, replacing the current one, and turns
        /// <see cref="AutoUseProbe"/> back on. Returns false when no probe is waiting or connecting it failed.
        /// </summary>
        public bool UseAvailableProbe()
        {
            var probe = AvailableProbe;
            if (probe == null)
                return false;
            AutoUseProbe = true;
            return UseProbe(probe);
        }

        /// <summary>
        /// Makes the waiting probe of phone <paramref name="deviceId"/> the pipeline's radio, replacing the current one,
        /// and turns <see cref="AutoUseProbe"/> back on. False when that phone has no waiting probe or connecting failed.
        /// </summary>
        public bool UseProbe(string deviceId)
        {
            // A probe with several radios: its first one, unless only another is waiting
            var probe = AvailableProbes.Where(p => p.DeviceId == deviceId).OrderBy(p => p.RadioIndex).FirstOrDefault();
            if (probe == null)
                return false;
            AutoUseProbe = true;
            return UseProbe(probe);
        }

        private bool UseProbe(Remote.RemoteProbeRadio probe)
        {
            if (device == probe)
                return true;
            // A probe whose link closed meanwhile has left the registry: don't bring it back
            var host = _registry.FindByDevice(probe);
            if (host == null || !host.IsIdle)
                return false;
            if (device != null)
                Disconnect($"switching to {probe.Name}", onlyIf: null, letGo: true);
            bool connected = Attach(host, removeIfRefused: false);
            ProbeAvailabilityChanged?.Invoke();
            return connected;
        }

        /// <summary>
        /// Makes <paramref name="radio"/> (already open) the pipeline's radio and applies the current tuning and gains
        /// to it. It joins the <see cref="Registry"/> if it isn't there yet, which owns it from here and disposes it on
        /// disconnect. Returns false when another radio is already connected (disposing a radio that wasn't
        /// registered) or applying the settings fails (disposing the radio).
        /// </summary>
        public bool ConnectRadio(IRadioDevice radio)
        {
            ArgumentNullException.ThrowIfNull(radio);
            bool registered = _registry.FindByDevice(radio) != null;
            if (device != null)
            {
                if (!registered)
                {
                    try { radio.Dispose(); } catch { }
                }
                return false;
            }
            var host = _registry.Add(radio);
            return Attach(host, removeIfRefused: !registered);
        }

        /// <summary>
        /// Takes <paramref name="host"/>'s radio for the pipeline and applies the current tuning and gains to it.
        /// When another radio got there first, gives it back, removing (and disposing) it with
        /// <paramref name="removeIfRefused"/>. A radio whose settings fail is disconnected and removed.
        /// </summary>
        private bool Attach(RadioHost host, bool removeIfRefused)
        {
            var radio = host.Device;
            if (!host.TryAcquire(RegistryHolder))
                return false;
            if (Interlocked.CompareExchange(ref device, radio, null) != null)
            {
                host.Release();
                if (removeIfRefused)
                    _registry.Remove(radio);
                return false;
            }
            try
            {
                _AMPEnable = false;
                Console.WriteLine($"[RadioPipeline] Opened {radio.Description}");
                var kind = KindOf(radio);
                if (kind == RadioSignal.Radios.RadioKind.RtlSdr && _lastAttachedKind != RadioSignal.Radios.RadioKind.RtlSdr)
                {
                    // An RTL-SDR's tuner gain is LNA + VGA in one table: start it at 0 dB, not the HackRF's 40 dB LNA
                    _LNAGainDb = 0;
                    _VGAGainDb = 0;
                }
                _lastAttachedKind = kind;
                CenterFrequencyMHz = _centerFrequencyMHz;
                TXVGAGainDb = _TXVGAGainDb;
                LNAGainDb = _LNAGainDb;
                VGAGainDb = _VGAGainDb;
                SampleRateMHz = _sampleRateMHz;
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref device, null, radio) == radio)
                {
                    host.Release();
                    if (!_registry.Remove(radio))
                    {
                        try { radio.Dispose(); } catch { }
                    }
                }
                HardwareStatusMessage = $"{radio.Name} unavailable ({ex.Message}) — Simulation / Replay Mode active";
                return false;
            }
            // A failed setting above disconnects the radio itself (the setters catch and call DisconnectHardware)
            if (device != radio)
                return false;
            SimulatorChosen = false;
            SignalRadioChanged();
            HardwareStatusMessage = $"{host.DisplayName} Connected";
            HardwareConnected?.Invoke(HardwareStatusMessage);
            TxOutputChanged?.Invoke();
            return true;
        }

        /// <summary>
        /// The frequency error of the radio in use, in ppm, from its profile (learned on FM broadcast, measured by
        /// calibration or typed in), or 0 when it has none. Every tuning of the radio is corrected by it, so callers
        /// always speak in true frequencies.
        /// </summary>
        public double CorrectionPpm => device is { } dev ? CorrectionPpmOf(dev) : 0;

        private double CorrectionPpmOf(IRadioDevice dev) =>
            _registry.FindByDevice(dev)?.Profile.Correction is { Ppm: var ppm } && double.IsFinite(ppm) ? ppm : 0;

        /// <summary>Where to tune <paramref name="dev"/> so that it really is on <paramref name="frequencyMHz"/>.</summary>
        private double Corrected(IRadioDevice dev, double frequencyMHz) =>
            ListeningPost.TuningErrorEstimator.CorrectedTuningMHz(frequencyMHz, CorrectionPpmOf(dev));

        /// <summary>
        /// Puts this pipeline's tuning, sample rate, filter and gains back on its radio, after something that took the
        /// radio through the scheduler (a calibration) left it set otherwise. The amplifier stays off.
        /// </summary>
        public void ReapplyTuning()
        {
            var hw = device;
            if (hw == null)
                return;
            try
            {
                hw.AMPEnable = false;
                hw.SampleFrequencyMHz = _sampleRateMHz;
                hw.FilterBandwidthMHz = _filterBandwidthMHz; // after the sample rate, which may reset it
                hw.CarrierFrequencyMHz = Corrected(hw, _centerFrequencyMHz);
                hw.LNAGainDb = _LNAGainDb;
                hw.VGAGainDb = _VGAGainDb;
                hw.TXVGAGainDb = _TXVGAGainDb;
            }
            catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"[RadioPipeline] Ignored invalid radio setting: {ex.Message}"); }
            catch (Exception ex) { DisconnectHardware($"Restoring settings failed: {ex.Message}"); }
            _AMPEnable = false;
        }

        /// <summary>A radio the user hasn't set aside or disabled.</summary>
        private static bool Usable(RadioHost host) => host.Profile.Enabled;

        /// <summary>
        /// Stops using the radio without closing it: it stays open in the registry, idle, for the scheduler to hand to
        /// another tool (or to no one, when the user set it aside). The pipeline falls back to simulation and replay.
        /// </summary>
        public void DetachRadio(string reason)
        {
            var dev = Interlocked.Exchange(ref device, null);
            if (dev == null)
                return;
            SignalRadioChanged();
            if (dev == _probeRecordingRadio)
                EndProbeRecording("the probe was set aside. What it recorded stays on the phone and uploads later");
            try { dev.AMPEnable = false; } catch { }
            _AMPEnable = false;
            var host = _registry.FindByDevice(dev);
            host?.Release();
            HardwareStatusMessage = $"{host?.DisplayName ?? dev.Name} set aside ({reason}) — Simulation / Replay Mode active";
            Console.WriteLine($"[RadioPipeline] {HardwareStatusMessage}");
            HardwareDisconnected?.Invoke(HardwareStatusMessage);
            TxOutputChanged?.Invoke();
        }

        /// <summary>
        /// True while the user has this pipeline in simulator mode (<see cref="EnterSimulator"/>), as opposed to having no
        /// radio to use. Nothing takes a radio by itself then: not a transmission, nor a probe dialing in. Any radio
        /// becoming this pipeline's ends it.
        /// </summary>
        public bool SimulatorChosen { get; private set; }

        /// <summary>The radio that was in use when the user chose simulator mode, to go back to.</summary>
        public string? RadioIdBeforeSimulator { get; private set; }

        /// <summary>
        /// Simulator mode, by the user's choice: lets go of the radio, which stays open and free for the other tools.
        /// Does nothing when no radio is in use.
        /// </summary>
        public void EnterSimulator()
        {
            if (RadioIdInUse is not { } id)
                return;
            RadioIdBeforeSimulator = id;
            SimulatorChosen = true; // before the radio goes, so nothing takes one in between
            DetachRadio("simulator mode chosen");
        }

        /// <summary>
        /// Safely disconnects and disposes the radio in use (removing it from the registry), engaging simulation mode
        /// in the GUI. Invoked when a hardware glitch/stall is detected or when disconnected manually.
        /// </summary>
        public void DisconnectHardware(string reason = "Hardware glitch detected") => Disconnect(reason, onlyIf: null, letGo: false);

        /// <summary>
        /// A stream on <paramref name="streamRadio"/> failed: disconnects it, but only if it is still the radio in use.
        /// A stream left over from a radio this pipeline switched away from must not take the new one down.
        /// </summary>
        private void DisconnectHardware(string reason, IRadioDevice? streamRadio) =>
            Disconnect(reason, streamRadio, letGo: false);

        /// <summary>
        /// The core of <see cref="DisconnectHardware(string)"/>. With <paramref name="onlyIf"/>, only that radio is
        /// disconnected (nothing happens when another is in use). With <paramref name="letGo"/> (switching to another
        /// radio), a probe whose link is up is only let go: its streams end, and it stays a radio for the other tools.
        /// </summary>
        private void Disconnect(string reason, IRadioDevice? onlyIf, bool letGo)
        {
            // Several threads can get here at once (a stalled reader, a failed setting, the UI). Take the device
            // atomically so exactly one of them disposes it and the others see null from then on.
            var dev = onlyIf == null ? Interlocked.Exchange(ref device, null)
                : ReferenceEquals(Interlocked.CompareExchange(ref device, null, onlyIf), onlyIf) ? onlyIf : null;
            if (onlyIf != null && dev == null)
            {
                Console.WriteLine($"[RadioPipeline] A stream on {onlyIf.Name} ended ({reason}); it isn't the radio in use any more");
                return;
            }
            if (dev != null)
                SignalRadioChanged();
            if (dev != null && dev == _probeRecordingRadio)
                EndProbeRecording("the link to the probe closed. What it recorded stays on the phone and uploads later");
            string name = dev?.Name ?? "HackRF";
            if (dev != null)
            {
                name = _registry.FindByDevice(dev)?.DisplayName ?? name;
                if (letGo && dev is Remote.RemoteProbeRadio other && !other.Closed.IsCompleted)
                {
                    // Another radio becomes the main one: this probe stays connected and listed, free for any tool
                    // Its streams end first, so a tool given it next isn't caught by that
                    other.EndStreams($"{reason}: the main radio changed");
                    _registry.FindByDevice(dev)?.Release();
                }
                else if (dev is Remote.RemoteProbeRadio probe && KeepsProbeLink(probe))
                {
                    // The probe ended the stream itself (its radio stopped, or was unplugged): the link is fine. It
                    // stays up and the radio stays listed, free for the next session; closing it would only make the
                    // probe redial, and take the radio off every tool meanwhile.
                    _registry.FindByDevice(dev)?.Release();
                    if (_boundRadioId == null && probe.HasRadio)
                        ReattachProbeSoon(probe);
                }
                // Removing it disposes it. A probe link replaced by the phone's newer one has already left the
                // registry: dispose that one here.
                else if (!_registry.Remove(dev))
                {
                    try
                    {
                        dev.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RadioPipeline] Exception while disposing {dev.Name}: {ex.Message}");
                    }
                }
                // A radio on this computer was the main one: closing it ended its streams, now it comes back as a
                // radio for the other tools
                if (letGo && dev is HackRfDevice or RtlSdrDevice)
                    ReopenLocalRadioSoon(dev);
            }

            HardwareStatusMessage = $"{name} disconnected ({reason}) — Simulation / Replay Mode active";
            Console.WriteLine($"[RadioPipeline] {HardwareStatusMessage}");
            HardwareDisconnected?.Invoke(HardwareStatusMessage);
            TxOutputChanged?.Invoke();
        }

        /// <summary>
        /// A probe link to keep when its radio is let go: it is up, and the probe itself said why the stream ended (its
        /// radio stopped or was unplugged). A link that just went quiet is closed as before, so the probe redials.
        /// </summary>
        private static bool KeepsProbeLink(Remote.RemoteProbeRadio probe) =>
            !probe.Closed.IsCompleted && (!probe.HasRadio || probe.ProbeEndedStreamRecently);

        /// <summary>
        /// Opens again the radio on this computer that the main pipeline closed to switch to another (<paramref name="closed"/>,
        /// by its serial: no other), and lists it for the other tools. Closing is what ends every stream that ran on it;
        /// the short wait lets the driver let go of it first.
        /// </summary>
        private void ReopenLocalRadioSoon(IRadioDevice closed)
        {
            string? hackrf = (closed as HackRfDevice)?.SerialNumber;
            string? rtl = (closed as RtlSdrDevice)?.Identity;
            string name = closed.Name;
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * (attempt + 1))).ConfigureAwait(false);
                    try
                    {
                        IRadioDevice? reopened = null;
                        if (hackrf != null && !_registry.Contains(RadioRegistry.IdFor(RadioKind.HackRf, hackrf)))
                            reopened = HackRfDevice.OpenAll(serial => serial != hackrf).FirstOrDefault();
                        else if (rtl != null && !_registry.Contains(RadioRegistry.IdFor(RadioKind.RtlSdr, rtl)))
                            reopened = RtlSdrDevice.OpenFirst(id => id != rtl);
                        else
                            return; // back already (a scan found it)
                        if (reopened != null)
                        {
                            _registry.Add(reopened);
                            Console.WriteLine($"[RadioPipeline] {name} is a radio for the other tools again");
                            return;
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        return; // the desktop is shutting down
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RadioPipeline] Reopening {name}: {ex.Message}");
                    }
                }
                Console.WriteLine($"[RadioPipeline] {name} didn't open again: scan for it in the Radio Manager");
            });
        }

        /// <summary>
        /// The main radio was a probe whose stream the probe ended, link still up: take it back shortly, as its redial
        /// used to, unless something else became the radio, the user set it aside, or a tool has it.
        /// </summary>
        private void ReattachProbeSoon(Remote.RemoteProbeRadio probe)
        {
            if (!AutoUseProbe)
                return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                try
                {
                    if (device == null && AutoUseProbe && !SimulatorChosen && probe.HasRadio && !probe.Closed.IsCompleted &&
                        _registry.FindByDevice(probe) is { IsIdle: true, Profile.Enabled: true })
                        UseProbe(probe);
                }
                catch (ObjectDisposedException)
                {
                    // The desktop is shutting down
                }
            });
        }

        #region Set Functions
        public Task<RadioPipeline> SetFrequencyAsync(double frequencyMHz)
        {
            CenterFrequencyMHz = frequencyMHz;
            return Task.FromResult(this);
        }

        public Task<RadioPipeline> SetSampleRateAsync(double sampleRateMHz)
        {
            SampleRateMHz = sampleRateMHz;
            return Task.FromResult(this);
        }

        public RadioPipeline SetTXVGAGainDb(double gainDb)
        {
            TXVGAGainDb = gainDb;
            return this;
        }

        public RadioPipeline SetLNAGainDb(double gainDb)
        {
            LNAGainDb = gainDb;
            return this;
        }

        public RadioPipeline SetVGAGainDb(double gainDb)
        {
            VGAGainDb = gainDb;
            return this;
        }
        #endregion

        #region DSO Capture, Freeze & Replay Engine
        /// <summary>
        /// Loads any raw I/Q buffer into the oscilloscope memory and runs it through the full DSP + Decoder pipeline.
        /// </summary>
        public DsoFrameResult LoadAndProcessRawBuffer(byte[] rawIqBytes, string sourceLabel, DsoSettings? settingsOverride = null)
        {
            RawBuffer = rawIqBytes;
            LastCaptureSourceLabel = sourceLabel;
            var settings = settingsOverride ?? DsoSettings;
            LatestFrame = FrameProcessor.ProcessFrame(RawBuffer, settings, sourceLabel);
            if (LatestFrame.Slicer.Triggered || LatestFrame.Analysis.DecodedPackets.Count > 0)
            {
                LastTriggeredFrame = LatestFrame;
                LastTriggeredRawBuffer = (byte[])RawBuffer.Clone();
            }
            return LatestFrame;
        }

        /// <summary>
        /// Restores the last triggered burst into RawBuffer and re-processes it.
        /// </summary>
        public DsoFrameResult? RestoreLastTriggeredBurst()
        {
            if (LastTriggeredRawBuffer.Length == 0)
                return null;
            return LoadAndProcessRawBuffer((byte[])LastTriggeredRawBuffer.Clone(), "Triggered Burst Snapshot");
        }

        /// <summary>
        /// Re-runs the currently frozen/captured RawBuffer through the DSP + Slicer + Decoder pipeline
        /// using the latest filter, decimation, and trigger settings (without needing a new RF transmission!).
        /// </summary>
        public DsoFrameResult? ReprocessFrozenBuffer()
        {
            if (RawBuffer == null || RawBuffer.Length == 0)
                return null;

            double currentOffsetMs = LatestFrame?.CaptureOffsetMs ?? 0.0;
            LatestFrame = FrameProcessor.ProcessFrame(
                RawBuffer,
                DsoSettings,
                $"{LastCaptureSourceLabel} (Replayed)",
                captureDecimatedIq: false,
                captureOffsetMs: currentOffsetMs);
            return LatestFrame;
        }

        /// <summary>
        /// Seeks directly to [startTimeMs .. startTimeMs + windowDurationMs] in a .cs8 / .iq capture file,
        /// loads the slice into RawBuffer, and processes it through the full DSO + Protocol Decoder pipeline.
        /// </summary>
        public DsoFrameResult? ReadAndProcessFileSlice(
            string filePath,
            double startTimeMs,
            double windowDurationMs = 200.0)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return null;

            byte[] sliceBytes = CaptureManager.ReadRawIqSlice(
                filePath,
                startTimeMs,
                windowDurationMs,
                CenterFrequencyMHz,
                SampleRateMHz,
                out var meta,
                out double actualStartMs,
                out _);

            if (sliceBytes.Length == 0)
                return null;

            double fileSampleRateMHz = meta.SampleRateMHz > 0 ? meta.SampleRateMHz : SampleRateMHz;
            double fileCenterFreqMHz = meta.CenterFrequencyMHz > 0 ? meta.CenterFrequencyMHz : CenterFrequencyMHz;

            DsoSettings.CenterFrequencyMHz = fileCenterFreqMHz;
            DsoSettings.SampleRateMHz = fileSampleRateMHz;
            if (fileSampleRateMHz <= 1.0 && DsoSettings.DecimationFactor > 4)
            {
                DsoSettings.DecimationFactor = 1;
            }

            var sliceSettings = FileDsoSettings(fileCenterFreqMHz, fileSampleRateMHz);

            RawBuffer = sliceBytes;
            string baseName = Path.GetFileName(filePath);
            LastCaptureSourceLabel = $"Scrub: {baseName} @ {actualStartMs:F1} ms";

            var frame = FrameProcessor.ProcessFrame(
                sliceBytes,
                sliceSettings,
                LastCaptureSourceLabel,
                captureDecimatedIq: false,
                captureOffsetMs: actualStartMs);
            frame.RawIqBytes = sliceBytes; // read fresh from the file and never modified
            LatestFrame = frame;

            if (frame.Slicer.Triggered || frame.Analysis.DecodedPackets.Count > 0)
            {
                LastTriggeredFrame = frame;
                LastTriggeredRawBuffer = sliceBytes;
            }

            return frame;
        }

        /// <summary>
        /// Injects a synthetic RF burst (e.g. CAME, Princeton, Nice FLO, EV1527, or 2-FSK Manchester/NRZ) with realistic carrier offset and AWGN noise,
        /// running it directly through the full oscilloscope DSP and decoder pipeline.
        /// </summary>
        public DsoFrameResult InjectSyntheticBurst(
            IEnumerable<int> alternatingTimingsUs,
            string label,
            double carrierOffsetKHz = 20.0,
            double noiseStdDev = 2.5,
            int repeats = 3,
            bool isFsk = false,
            double fskDeviationKHz = 30.0,
            bool invertFsk = false,
            double leadInMs = 0.0,
            double leadOutMs = 0.0)
        {
            var timingsArr = alternatingTimingsUs.ToArray();
            var rawBytes = isFsk
                ? CaptureManager.SynthesizeFskRawIqBurst(
                    timingsArr,
                    sampleRateMHz: DsoSettings.SampleRateMHz,
                    carrierOffsetKHz: carrierOffsetKHz,
                    fskDeviationKHz: fskDeviationKHz,
                    invertFsk: invertFsk,
                    signalAmplitude: 95.0,
                    noiseStdDev: noiseStdDev,
                    repeats: repeats,
                    leadInMs: leadInMs,
                    leadOutMs: leadOutMs)
                : CaptureManager.SynthesizeRawIqBurst(
                    timingsArr,
                    sampleRateMHz: DsoSettings.SampleRateMHz,
                    carrierOffsetKHz: carrierOffsetKHz,
                    signalAmplitude: 95.0,
                    noiseStdDev: noiseStdDev,
                    repeats: repeats,
                    leadInMs: leadInMs,
                    leadOutMs: leadOutMs);

            var syntheticSettings = CloneDsoSettings(DsoSettings.SampleRateMHz, DsoSettings.DecimationFactor);

            return LoadAndProcessRawBuffer(rawBytes, $"Synthetic: {label}", syntheticSettings);
        }

        /// <summary>
        /// Copy of the live DSO settings at a given sample rate, for buffers not captured at the current rate.
        /// </summary>
        private DsoSettings CloneDsoSettings(double sampleRateMHz, int decimationFactor)
        {
            var settings = DsoSettings.Clone();
            settings.SampleRateMHz = sampleRateMHz;
            settings.DecimationFactor = decimationFactor;
            settings.CaptureDecodedPacketRawWindow = false;
            settings.RemoveDcOffset = true; // synthetic and loopback buffers are raw radio samples
            settings.PrefilteredBandwidthKHz = null;
            return settings;
        }

        /// <summary>
        /// Copy of the live DSO settings for a capture file recorded at its own centre frequency and sample rate.
        /// Files at or below 1 MSPS are already narrowband, so they are not decimated further.
        /// </summary>
        private DsoSettings FileDsoSettings(double fileCenterFreqMHz, double fileSampleRateMHz)
        {
            var settings = DsoSettings.Clone();
            settings.CenterFrequencyMHz = fileCenterFreqMHz;
            settings.SampleRateMHz = fileSampleRateMHz;
            settings.DecimationFactor = fileSampleRateMHz <= 1.0 ? 1 : Math.Clamp(DsoSettings.DecimationFactor, 1, 500);
            return settings;
        }

        #region Live RX engine
        /// <summary>Frames the live reader may queue ahead of the consumer (~1 s at 8 MSPS) before the oldest is dropped.</summary>
        private const int LiveFrameQueueCapacity = 16;

        /// <summary>No frame from the HackRF for this long means its USB stream has stalled.</summary>
        private const int LiveStallTimeoutMs = 2500;

        // The live reader has its own processor so offline work on FrameProcessor (DVR scrubbing, reprocessing,
        // burst stitching) never shares DSP state with it. One live stream at a time (the scheduler).
        private readonly DsoFrameProcessor _liveFrameProcessor = new();
        private ChannelReader<DsoFrameResult>? _liveFrames;
        private ILiveRxSource? _liveSource;
        private long _liveOverruns;
        private long _liveFramesDropped;

        /// <summary>True while <see cref="StreamDsoFramesAsync"/> is running (hardware or simulated).</summary>
        public bool IsLiveStreaming => _liveFrames != null;

        /// <summary>
        /// Frames already received and waiting for the consumer. Above zero the consumer is behind, so it can skip
        /// rendering the frame in hand and catch up instead.
        /// </summary>
        public int PendingLiveFrameCount
        {
            get
            {
                var reader = _liveFrames;
                return reader is { CanCount: true } ? reader.Count : 0;
            }
        }

        /// <summary>
        /// HackRF receive overruns during the current stream: USB transfers (256 KB, ~16 ms at 8 MSPS) dropped
        /// because the receive ring was full (frames were not read fast enough). Samples already queued are kept.
        /// </summary>
        public long LiveSampleOverruns => Interlocked.Read(ref _liveOverruns);

        /// <summary>Frames dropped during the current stream because the consumer fell more than ~1 s behind.</summary>
        public long LiveFramesDropped => Interlocked.Read(ref _liveFramesDropped);

        /// <summary>How full the HackRF receive ring is (0..1); NaN when not streaming from hardware.</summary>
        public double LiveRxRingFill => _liveSource?.RingFill ?? double.NaN;

        /// <summary>Test hook: replaces the HackRF as the live RX sample source.</summary>
        internal Func<ILiveRxSource>? RxSourceFactory { get; set; }

        /// <summary>
        /// Streams frames from HackRF hardware (or falls back to synthetic frames if in Simulation mode)
        /// and yields fully processed DsoFrameResults with Auto / Normal / Single trigger support.
        /// A dedicated reader thread reads and processes every frame (and records it), so the radio is drained at
        /// full rate however long the consumer takes per frame. Each frame owns its raw buffer (<see cref="DsoFrameResult.RawIqBytes"/>);
        /// frames that follow lost samples are flagged with <see cref="DsoFrameResult.SamplesDroppedBefore"/>.
        /// </summary>
        public async IAsyncEnumerable<DsoFrameResult> StreamDsoFramesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken,
            int samplesPerFrame = 1_000_000,
            bool enableAmp = false)
        {
            RadioHold? hold = null;
            bool simulated = false;
            bool readerStalled = false;
            Task? producer = null;
            ILiveRxSource? source = null;
            using var producerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                var tuned = FrequencyRange.Around(_centerFrequencyMHz, 0);
                RequireUnpinned(tuned);
                hold = await HoldRadioAsync(InteractiveRequest("Oscilloscope", tuned), cancellationToken);

                int byteLen = samplesPerFrame * 2;
                if (RxSourceFactory == null && device is IChannelizingRadio)
                {
                    // The radio delivers the channel at 1/M of the sample rate: a frame of 1/M the samples covers the
                    // same air time
                    byteLen = Math.Max(16_384, (int)((long)samplesPerFrame * 2 / Math.Max(1, DsoSettings.DecimationFactor))) & ~1;
                }
                var channel = Channel.CreateBounded<DsoFrameResult>(
                    new BoundedChannelOptions(LiveFrameQueueCapacity)
                    {
                        FullMode = BoundedChannelFullMode.DropOldest,
                        SingleReader = true,
                        SingleWriter = true
                    },
                    _ => Interlocked.Increment(ref _liveFramesDropped));
                Interlocked.Exchange(ref _liveOverruns, 0);
                Interlocked.Exchange(ref _liveFramesDropped, 0);

                // The radio this stream runs on: its failure disconnects only that one, should another be in use by then
                var liveRadio = device;
                if (RxSourceFactory != null || device != null)
                {
                    try
                    {
                        source = RxSourceFactory != null ? RxSourceFactory() : await StartHardwareRxAsync(enableAmp);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RadioPipeline] HackRF RX setup failed: {ex.Message}");
                        DisconnectHardware($"Streaming setup failed: {ex.Message}");
                    }
                    if (source == null)
                        yield break;

                    _liveSource = source;
                    var rxSource = source;
                    producer = Task.Factory.StartNew(
                        () => RunLiveRxReader(rxSource, byteLen, channel.Writer, producerCts.Token),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default);
                }
                else
                {
                    // Hardware not connected: simulate periodic RF bursts so live streaming can still be tested.
                    // Loopback transmissions take over the simulated air while they are radiating.
                    simulated = true;
                    TxLoopback.HasConsumer = true;
                    producer = Task.Run(() => RunSimulatedRxAsync(byteLen, channel.Writer, producerCts.Token));
                }
                _liveFrames = channel.Reader;

                long lastSequence = 0;
                while (true)
                {
                    var (frame, error, cancelled) = await ReceiveLiveFrameAsync(
                        channel.Reader, simulated ? Timeout.Infinite : LiveStallTimeoutMs, cancellationToken);
                    if (cancelled)
                        break;
                    if (error != null)
                    {
                        readerStalled = error is TimeoutException;
                        Console.WriteLine($"[RadioPipeline] {(simulated ? "Simulated" : RadioName ?? "Radio")} stream read failure: {error.Message}");
                        if (!simulated)
                            DisconnectHardware(error.Message, liveRadio);
                        break;
                    }
                    if (frame == null)
                        break; // reader finished

                    // A gap in the sequence means the queue dropped frames while the consumer was behind
                    if (lastSequence != 0 && frame.Sequence != lastSequence + 1)
                        frame.SamplesDroppedBefore = true;
                    lastSequence = frame.Sequence;
                    // Retuned out of a hard-pinned band while streaming: stop rather than keep showing the old band
                    if (!simulated)
                        RequireUnpinned(FrequencyRange.Around(DsoSettings.CenterFrequencyMHz, 0));

                    RawBuffer = frame.RawIqBytes;
                    LastCaptureSourceLabel = frame.SourceLabel;

                    // In Normal or Single trigger mode, only update display when a valid burst triggers
                    if (!simulated && DsoSettings.TriggerMode is TriggerMode.Normal or TriggerMode.Single && !frame.Slicer.Triggered)
                        continue;

                    LatestFrame = frame;
                    yield return frame;

                    // Single trigger automatically stops and freezes after locking onto a burst!
                    if (DsoSettings.TriggerMode == TriggerMode.Single && frame.Slicer.Triggered)
                        break;

                    // Let the consumer's context run queued work (UI events) even when frames are already waiting
                    await Task.Yield();
                }
            }
            finally
            {
                _liveFrames = null;
                producerCts.Cancel();
                // The reader leaves within one frame time once cancelled, so the stream is not disposed under a
                // read in progress. A stalled HackRF read never returns: don't wait for that one.
                if (producer != null && !readerStalled)
                    await Task.WhenAny(producer, Task.Delay(LiveStallTimeoutMs));
                _hopFollowActive = false;
                if (simulated)
                {
                    TxLoopback.HasConsumer = false;
                    _loopbackCarry = null;
                }
                if (source != null)
                {
                    _liveSource = null;
                    try { source.Dispose(); } catch { }
                }

                // CRITICAL HARDWARE SAFETY: Always disable front-end RF amplifier immediately
                // after RX streaming stops to protect the amplifier and prevent thermal burnout.
                var hw = device;
                if (hw != null)
                {
                    try { hw.AMPEnable = false; } catch { }
                }
                _AMPEnable = false;
                hold?.Dispose();
            }
        }

        private async Task<ILiveRxSource?> StartHardwareRxAsync(bool enableAmp)
        {
            var dev = device;
            if (dev == null)
                return null;

            await WaitFinishStreaming();
            // StartRx sets the amplifier to exactly enableAmp as the stream starts
            var stream = dev.StartRx(enableAmp);
            _AMPEnable = enableAmp;
            return new RadioRxSource(stream);
        }

        /// <summary>
        /// What the Listening Post asks the scheduler for: background listening across the band, which pauses for
        /// anything more urgent.
        /// </summary>
        private static RadioRequest ListeningRequest(double centerFrequencyMHz, double bandwidthMHz, string owner = "Listening Post",
            RadioPriority priority = RadioPriority.Background) => new()
        {
            Owner = owner,
            Priority = priority,
            Preemptible = true,
            Span = FrequencyRange.Around(centerFrequencyMHz, bandwidthMHz),
        };

        /// <summary>
        /// Takes the radio for a consumer that reads the raw wideband stream itself (Listening Post): tunes it to
        /// <paramref name="centerFrequencyMHz"/> at <paramref name="sampleRateMHz"/> with the current gains and starts
        /// receiving. Waits for the scheduler to hand the radio over: this is background listening, so anything more
        /// urgent goes first, and the lease's <see cref="RawRxLease.PreemptRequested"/> fires when something more urgent
        /// wants the radio back. Returns null when there is no radio that can deliver a raw stream (none connected, or
        /// a remote probe, which sends one filtered channel). Throws <see cref="RadioRequestRejectedException"/> when
        /// the user's configuration of the radio rules the band out. Dispose the lease to stop: the amplifier goes
        /// off, the radio returns to this pipeline's own tuning and gains, and the next consumer gets it.
        /// <para>
        /// <paramref name="owner"/> is the name the scheduler and Radio Manager show for the holder.
        /// <paramref name="lnaGainDb"/> and <paramref name="vgaGainDb"/> start the stream at the consumer's own gains
        /// instead of this pipeline's, and <see cref="RawRxLease.SetGains"/> changes them live. That way a consumer
        /// that tunes its own gain (the ADS-B gain finder) never moves the gains the Oscilloscope uses.
        /// <paramref name="priority"/> is how readily the radio is given up: unattended watching asks at
        /// <see cref="RadioPriority.Monitor"/>.
        /// </para>
        /// </summary>
        public async Task<RawRxLease?> OpenRawRxAsync(double centerFrequencyMHz, double sampleRateMHz, double filterBandwidthMHz,
            bool enableAmp = false, CancellationToken cancellationToken = default,
            string owner = "Listening Post", double? lnaGainDb = null, double? vgaGainDb = null,
            RadioPriority priority = RadioPriority.Background)
        {
            var hold = await HoldRadioAsync(ListeningRequest(centerFrequencyMHz, filterBandwidthMHz, owner, priority), cancellationToken);
            RawRxLease? lease = null;
            try
            {
                var hw = device;
                if (hw == null || hw is IChannelizingRadio)
                    return null;
                try
                {
                    await WaitFinishStreaming();
                    hw.SampleFrequencyMHz = sampleRateMHz;
                    hw.FilterBandwidthMHz = filterBandwidthMHz; // after the sample rate, which may reset it
                    hw.CarrierFrequencyMHz = Corrected(hw, centerFrequencyMHz);
                    hw.LNAGainDb = lnaGainDb ?? _LNAGainDb;
                    hw.VGAGainDb = vgaGainDb ?? _VGAGainDb;
                    // StartRx sets the amplifier to exactly enableAmp as the stream starts
                    var stream = hw.StartRx(enableAmp);
                    _AMPEnable = enableAmp;
                    lease = new RawRxLease(this, stream, hold, hw);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[RadioPipeline] Raw RX setup failed: {ex.Message}");
                    DisconnectHardware($"Streaming setup failed: {ex.Message}");
                }
                return lease;
            }
            finally
            {
                if (lease == null)
                    EndRawRx(hold);
            }
        }

        /// <summary>True when the radio can pack a whole band (a remote probe new enough): see <see cref="OpenPackedRxAsync"/>.</summary>
        public bool CanPackBand => device is IPackingRadio { SupportsPacking: true };

        /// <summary>
        /// Takes the radio for a consumer of a packed band (Listening Post on a remote probe): tunes it as
        /// <see cref="OpenRawRxAsync"/> does and starts receiving packed, split by an FFT of <paramref name="fftSize"/>
        /// bins. Background listening that can be preempted, as with <see cref="OpenRawRxAsync"/>. Returns null when the
        /// radio cannot pack (<see cref="CanPackBand"/>). Dispose the lease to stop.
        /// </summary>
        public async Task<PackedRxLease?> OpenPackedRxAsync(double centerFrequencyMHz, double sampleRateMHz, double filterBandwidthMHz,
            int fftSize, bool enableAmp = false, CancellationToken cancellationToken = default,
            string owner = "Listening Post", double? lnaGainDb = null, double? vgaGainDb = null,
            RadioPriority priority = RadioPriority.Background)
        {
            var hold = await HoldRadioAsync(ListeningRequest(centerFrequencyMHz, filterBandwidthMHz, owner, priority), cancellationToken);
            PackedRxLease? lease = null;
            try
            {
                var hw = device;
                if (hw is not IPackingRadio { SupportsPacking: true } packing)
                    return null;
                try
                {
                    await WaitFinishStreaming();
                    hw.SampleFrequencyMHz = sampleRateMHz;
                    hw.FilterBandwidthMHz = filterBandwidthMHz; // after the sample rate, which may reset it
                    hw.CarrierFrequencyMHz = Corrected(hw, centerFrequencyMHz);
                    hw.LNAGainDb = lnaGainDb ?? _LNAGainDb;
                    hw.VGAGainDb = vgaGainDb ?? _VGAGainDb;
                    var stream = packing.StartPackedRx(fftSize, enableAmp);
                    _AMPEnable = enableAmp;
                    lease = new PackedRxLease(this, stream, hold, hw);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[RadioPipeline] Packed RX setup failed: {ex.Message}");
                    DisconnectHardware($"Streaming setup failed: {ex.Message}");
                }
                return lease;
            }
            finally
            {
                if (lease == null)
                    EndRawRx(hold);
            }
        }

        /// <summary>True when the radio decodes ADS-B itself (a remote probe new enough): see <see cref="OpenAdsbRxAsync"/>.</summary>
        public bool CanDecodeAdsb => device is RadioSignal.Adsb.IAdsbRadio { SupportsAdsb: true };

        /// <summary>
        /// Takes the radio for ADS-B decoded on the radio itself (a remote probe): tunes it as <see cref="OpenRawRxAsync"/>
        /// does and starts decoding <paramref name="link"/> there, so only messages cross the link. Background and
        /// preemptible like the raw stream. Returns null when the radio can't (<see cref="CanDecodeAdsb"/>).
        /// </summary>
        public async Task<AdsbRxLease?> OpenAdsbRxAsync(RadioSignal.Adsb.AdsbLinks link, double centerFrequencyMHz, double sampleRateMHz,
            double filterBandwidthMHz, bool enableAmp, double? lnaGainDb, double? vgaGainDb, string owner, CancellationToken cancellationToken = default)
        {
            var hold = await HoldRadioAsync(ListeningRequest(centerFrequencyMHz, filterBandwidthMHz, owner), cancellationToken);
            AdsbRxLease? lease = null;
            try
            {
                var hw = device;
                if (hw is not RadioSignal.Adsb.IAdsbRadio { SupportsAdsb: true } decoding)
                    return null;
                try
                {
                    await WaitFinishStreaming();
                    hw.SampleFrequencyMHz = sampleRateMHz;
                    hw.FilterBandwidthMHz = filterBandwidthMHz;
                    hw.CarrierFrequencyMHz = Corrected(hw, centerFrequencyMHz);
                    hw.LNAGainDb = lnaGainDb ?? _LNAGainDb;
                    hw.VGAGainDb = vgaGainDb ?? _VGAGainDb;
                    var stream = decoding.StartAdsbRx(link, enableAmp);
                    _AMPEnable = enableAmp;
                    lease = new AdsbRxLease(this, stream, hold, hw);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[RadioPipeline] ADS-B RX setup failed: {ex.Message}");
                    DisconnectHardware($"Streaming setup failed: {ex.Message}");
                }
                return lease;
            }
            finally
            {
                if (lease == null)
                    EndRawRx(hold);
            }
        }

        /// <summary>The radio, held for ADS-B decoded on it (see <see cref="OpenAdsbRxAsync"/>).</summary>
        public sealed class AdsbRxLease : RxLease
        {
            internal AdsbRxLease(RadioPipeline owner, RadioSignal.Adsb.IAdsbStream stream, RadioHold hold, IRadioDevice device)
                : base(owner, hold, device) => Stream = stream;

            public RadioSignal.Adsb.IAdsbStream Stream { get; }

            private protected override void DisposeStream() => Stream.Dispose();
        }

        /// <summary>
        /// The radio, held by one consumer of a raw or packed stream (<see cref="OpenRawRxAsync"/>,
        /// <see cref="OpenPackedRxAsync"/>). When something more urgent needs the radio, <see cref="PreemptRequested"/>
        /// fires: stop reading and dispose the lease, then ask for the radio again to resume.
        /// </summary>
        public abstract class RxLease : IDisposable
        {
            private readonly RadioPipeline _owner;
            private readonly RadioHold _hold;
            private readonly IRadioDevice _radio;
            private readonly object _gainGate = new();
            private int _disposed;

            private protected RxLease(RadioPipeline owner, RadioHold hold, IRadioDevice radio)
            {
                _owner = owner;
                _hold = hold;
                _radio = radio;
            }

            /// <summary>Cancelled when something more urgent wants the radio back.</summary>
            public CancellationToken PreemptRequested => _hold.PreemptRequested;

            public bool IsPreempted => _hold.IsPreempted;

            /// <summary>Why the radio is wanted back ("Transmit needs HackRF One"), or null while it isn't.</summary>
            public string? PreemptReason => _hold.PreemptReason;

            /// <summary>
            /// Sets the radio's gains for this stream only, live. They are not written to the pipeline, which puts its
            /// own back when the lease ends. Returns false if the radio refused, or the lease has ended: the radio may
            /// be someone else's by then.
            /// </summary>
            public bool SetGains(double lnaGainDb, double vgaGainDb, bool amp)
            {
                lock (_gainGate)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return false;
                    try
                    {
                        _radio.LNAGainDb = lnaGainDb;
                        _radio.VGAGainDb = vgaGainDb;
                        _radio.AMPEnable = amp;
                        _owner._AMPEnable = amp;
                        return true;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RadioPipeline] Lease gain change refused: {ex.Message}");
                        return false;
                    }
                }
            }

            private protected abstract void DisposeStream();

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                try { DisposeStream(); } catch { }
                // Not while a gain is being set, which would land on the radio's next user
                lock (_gainGate)
                    _owner.EndRawRx(_hold);
            }
        }

        /// <summary>The radio, held for one packed-band consumer (see <see cref="OpenPackedRxAsync"/>).</summary>
        public sealed class PackedRxLease : RxLease
        {
            internal PackedRxLease(RadioPipeline owner, IPackedRxStream stream, RadioHold hold, IRadioDevice device)
                : base(owner, hold, device) => Stream = stream;

            public IPackedRxStream Stream { get; }

            private protected override void DisposeStream() => Stream.Dispose();
        }

        /// <summary>Amplifier off, the radio back on this pipeline's tuning, and the radio released.</summary>
        private void EndRawRx(RadioHold hold)
        {
            var hw = device;
            if (hw != null)
            {
                try { hw.AMPEnable = false; } catch { }
                try
                {
                    // A lease may have run on its own gains (OpenRawRxAsync, RawRxLease.SetGains)
                    hw.LNAGainDb = _LNAGainDb;
                    hw.VGAGainDb = _VGAGainDb;
                }
                catch { }
                try
                {
                    hw.SampleFrequencyMHz = _sampleRateMHz;
                    hw.FilterBandwidthMHz = _filterBandwidthMHz;
                    hw.CarrierFrequencyMHz = Corrected(hw, _centerFrequencyMHz);
                }
                catch { }
            }
            _AMPEnable = false;
            hold.Dispose();
        }

        /// <summary>
        /// The radio, held for one raw-stream consumer (see <see cref="OpenRawRxAsync"/>). Nothing else can receive or
        /// transmit on it until it is disposed.
        /// </summary>
        public sealed class RawRxLease : RxLease
        {
            private readonly IRadioDevice _device;
            private readonly RadioPipeline _pipeline;

            internal RawRxLease(RadioPipeline owner, IRadioRxStream stream, RadioHold hold, IRadioDevice device)
                : base(owner, hold, device)
            {
                Stream = stream;
                _device = device;
                _pipeline = owner;
            }

            /// <summary>The running stream of interleaved signed 8-bit I/Q.</summary>
            public IRadioRxStream Stream { get; }

            /// <summary>The kind of radio streaming (the gain finder picks its gain ladder by it).</summary>
            public RadioSignal.Radios.RadioKind Kind => _device.Kind;

            /// <summary>
            /// Retunes the running stream to <paramref name="centerFrequencyMHz"/> (corrected for the radio's frequency
            /// error, as when it was opened) with a filter of <paramref name="filterBandwidthMHz"/>, live: the stream
            /// keeps running at its sample rate. The pipeline's own tuning comes back when the lease ends. Returns
            /// false if the radio refused (it is left where it was).
            /// </summary>
            public bool Retune(double centerFrequencyMHz, double filterBandwidthMHz)
            {
                try
                {
                    _device.FilterBandwidthMHz = filterBandwidthMHz;
                    _device.CarrierFrequencyMHz = _pipeline.Corrected(_device, centerFrequencyMHz);
                    return true;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[RadioPipeline] Lease retune refused: {ex.Message}");
                    return false;
                }
            }

            private protected override void DisposeStream() => Stream.Dispose();
        }

        /// <summary>
        /// Waits for the next frame from the reader. A frame, or the reader's error (a stall past
        /// <paramref name="stallTimeoutMs"/> counts as one), or cancellation, or (all null) the reader finishing.
        /// </summary>
        private static async Task<(DsoFrameResult? Frame, Exception? Error, bool Cancelled)> ReceiveLiveFrameAsync(
            ChannelReader<DsoFrameResult> reader,
            int stallTimeoutMs,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
                return (null, null, true);
            if (reader.TryRead(out var ready))
                return (ready, null, false);

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (stallTimeoutMs != Timeout.Infinite)
                waitCts.CancelAfter(stallTimeoutMs);
            try
            {
                return (await reader.ReadAsync(waitCts.Token).ConfigureAwait(false), null, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (null, null, true);
            }
            catch (OperationCanceledException)
            {
                return (null, new TimeoutException("HackRF read stalled (hardware glitch / USB lockup)"), false);
            }
            catch (ChannelClosedException ex)
            {
                return (null, ex.InnerException, false);
            }
        }

        /// <summary>
        /// Reader thread: reads frames back to back, processes and records each one, and queues it for the consumer.
        /// Never waits on the consumer, so a slow UI cannot back samples up into the HackRF ring.
        /// </summary>
        private void RunLiveRxReader(ILiveRxSource source, int byteLen, ChannelWriter<DsoFrameResult> writer, CancellationToken ct)
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
            long sequence = 0;
            long unloggedOverruns = 0;
            var overrunLogClock = Stopwatch.StartNew();

            // A channelizing radio's stream (remote probe): samples are a pre-filtered channel, not the raw band
            var channelized = source.Channelized;
            var channelRadio = channelized != null ? device as IChannelizingRadio : null;

            // Hopper follow: one clock for the scheduler's waits and the stream's transfer times (Stopwatch ticks ↔ UTC)
            var log = source.TransferLog;
            long ticks0 = Stopwatch.GetTimestamp();
            var utc0 = DateTime.UtcNow;
            double utcTicksPerTick = TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency;
            DateTime UtcOfTicks(long t) => utc0.AddTicks((long)Math.Round((t - ticks0) * utcTicksPerTick));
            long TicksOfUtc(DateTime u) => ticks0 + (long)Math.Round((u - utc0).Ticks / utcTicksPerTick);
            DateTime UtcNow() => UtcOfTicks(Stopwatch.GetTimestamp());
            long ringPos = 0; // bytes read from the source so far
            CancellationTokenSource? followCts = null;
            Task? followTask = null;
            void StopFollowing()
            {
                followCts?.Cancel();
                try { followTask?.Wait(500); } catch { }
                followCts?.Dispose();
                followCts = null;
                followTask = null;
                _hopFollowActive = false;
            }

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // Overruns since the previous read discarded the samples that would have come before this frame
                    int overruns = source.TakeOverruns();
                    if (overruns > 0)
                    {
                        Interlocked.Add(ref _liveOverruns, overruns);
                        unloggedOverruns += overruns;
                    }
                    // At most one log line a second: a reader that cannot keep up drops transfers every frame
                    if (unloggedOverruns > 0 && overrunLogClock.ElapsedMilliseconds >= 1000)
                    {
                        Console.WriteLine($"[RadioPipeline] HackRF RX overrun: {unloggedOverruns} USB transfer(s) of 256 KB dropped in the last {overrunLogClock.Elapsed.TotalSeconds:F1} s (reader fell behind)");
                        unloggedOverruns = 0;
                        overrunLogClock.Restart();
                    }

                    if (channelized != null)
                    {
                        // A channelizing radio (remote probe) filters on its side: send it the channel the user has
                        // tuned now, so the next samples come from it
                        if (channelRadio != null)
                            PushChannel(channelRadio);

                        // Already a filtered channel at its own rate, read at full precision (its noise floor is far
                        // below one 8-bit step). The 8-bit copy is only what frames keep as bytes (snapshots, recordings,
                        // packet windows), as filtered recordings always have.
                        var samples = new ComplexF[byteLen / 2];
                        channelized.ReadSamples(samples); // blocks until full
                        var channelReadUtc = DateTime.UtcNow;
                        if (ct.IsCancellationRequested)
                            break;
                        var cs8 = GC.AllocateUninitializedArray<byte>(byteLen);
                        ComplexF.ConvertToHackRfBytes(samples, cs8);

                        var channelSettings = DsoSettings.Clone();
                        if (channelized.LastReadChannel is { } channelInfo)
                            channelSettings = ChannelizedLiveSettings(channelSettings, channelInfo);
                        // The wideband spectrum is the one the radio computed over its full rate
                        var channelFrame = ProcessLiveFrame(cs8, $"Live {device?.Name ?? "probe"}", channelSettings,
                            observeHoppers: false, channelReadUtc, floatSamples: samples);
                        if (channelized.LatestSpectrum is { } spectrum)
                            channelFrame.WidebandSpectrum = SpectrumChart(spectrum);
                        channelFrame.Sequence = ++sequence;
                        channelFrame.SamplesDroppedBefore = overruns > 0;
                        writer.TryWrite(channelFrame);
                        continue;
                    }

                    // A fresh buffer per frame: frames own their samples, so nothing downstream ever sees them change
                    var buffer = GC.AllocateUninitializedArray<byte>(byteLen);
                    source.Read(buffer); // blocks until the whole buffer is filled
                    var readUtc = DateTime.UtcNow;
                    long bufferPos = ringPos;
                    ringPos += buffer.Length;
                    if (ct.IsCancellationRequested)
                        break;

                    var settings = DsoSettings.Clone();
                    settings.RemoveDcOffset = true; // off-air samples, whatever file was viewed last
                    settings.PrefilteredBandwidthKHz = null;
                    var rawRetune = source.Retune ?? (device is { } dev ? c => dev.CarrierFrequencyMHz = Corrected(dev, c) : null);
                    // Following a hopper never leaves a hard-pinned band: the follower stops at the first hop outside it
                    Action<double>? retune = rawRetune == null ? null : c =>
                    {
                        RequireUnpinned(FrequencyRange.Around(c, 0));
                        rawRetune(c);
                    };
                    bool follow = log != null && log.HasMarks && retune != null && HopFollowReady(settings.SampleRateMHz);
                    if (!follow)
                    {
                        if (followTask != null)
                            StopFollowing();
                        var frame = ProcessLiveFrame(buffer, "Live HackRF", settings, observeHoppers: true, readUtc);
                        frame.Sequence = ++sequence;
                        frame.SamplesDroppedBefore = overruns > 0;
                        writer.TryWrite(frame);
                        continue;
                    }

                    if (followTask == null)
                    {
                        HopFollow.Begin(settings.CenterFrequencyMHz);
                        followCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var token = followCts.Token;
                        followTask = Task.Factory.StartNew(() => RunHopFollowScheduler(UtcNow, retune!, token),
                            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        _hopFollowActive = true;
                    }

                    // Cut the buffer at the retunes and hop starts; each piece is its own frame with its own tuning
                    double bytesPerSecond = settings.SampleRateMHz * 2e6;
                    var pieces = HopFollow.Split(HopTracker, bufferPos / 2, buffer.Length / 2, settings.SampleRateMHz,
                        s => UtcOfTicks(log!.TicksOfRingPosition(2 * s, bytesPerSecond)),
                        u => log!.RingPositionAtTicks(TicksOfUtc(u), bytesPerSecond) / 2);
                    bool first = true;
                    foreach (var piece in pieces)
                    {
                        var raw = buffer.AsSpan(2 * piece.OffsetSamples, 2 * piece.LengthSamples).ToArray();
                        var frame = ProcessLiveFrame(raw, "Live HackRF (following hopper)", HopFollowSettings(settings, piece),
                            observeHoppers: true, readUtc, piece.EndUtc, piece.SkippedSamplesBefore);
                        frame.Sequence = ++sequence;
                        frame.SamplesDroppedBefore = (first && overruns > 0) || piece.SkippedSamplesBefore > 0;
                        frame.TuningChangedBefore = piece.TuningChanged;
                        frame.FollowingHopper = true;
                        frame.FollowChannelMHz = piece.ChannelMHz;
                        writer.TryWrite(frame);
                        first = false;
                    }
                }
                writer.TryComplete();
            }
            catch (Exception ex)
            {
                writer.TryComplete(ex);
            }
            finally
            {
                StopFollowing();
            }
        }

        /// <summary>Simulated air (no HackRF): synthetic bursts, or loopback TX while it is radiating.</summary>
        private async Task RunSimulatedRxAsync(int byteLen, ChannelWriter<DsoFrameResult> writer, CancellationToken ct)
        {
            var rng = new Random();
            int frameCounter = 0;
            long sequence = 0;
            bool simFollowing = false;
            var simEpoch = DateTime.UtcNow.AddSeconds(-1);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    byte[] raw;
                    string label;
                    DsoSettings settings;
                    bool onLiveAir = true;
                    if (TxLoopback.IsActive || TxLoopback.HasPending || _loopbackCarry != null)
                    {
                        raw = await ReadLoopbackFrameAsync(byteLen, ct);
                        label = "Loopback TX";
                        onLiveAir = Math.Abs(DsoSettings.SampleRateMHz - TxSampleRateMHz) <= 1e-9;
                        settings = onLiveAir ? DsoSettings.Clone() : CloneDsoSettings(TxSampleRateMHz, LoopbackDecimationFactor());
                        settings.RemoveDcOffset = true;
                        settings.PrefilteredBandwidthKHz = null;
                    }
                    else
                    {
                        await Task.Delay(75, ct);
                        frameCounter++;
                        settings = DsoSettings.Clone();
                        settings.RemoveDcOffset = true;
                        settings.PrefilteredBandwidthKHz = null;

                        if (settings.DemodulationMode == DemodulationMode.FmFsk)
                        {
                            var timings = (frameCounter % 2 == 0)
                                ? Timings.GenerateManchesterTimings(0xA5C30F, 24).ToArray()
                                : Timings.GenerateCameTimings(0xBB8).ToArray();
                            label = $"Simulated ({((frameCounter % 2 == 0) ? "2-FSK Manchester 0xA5C30F" : "2-FSK CAME 0xBB8")})";
                            raw = CaptureManager.SynthesizeFskRawIqBurst(
                                timings,
                                sampleRateMHz: settings.SampleRateMHz,
                                carrierOffsetKHz: 15.0,
                                fskDeviationKHz: 30.0,
                                signalAmplitude: 92.0,
                                noiseStdDev: 2.5 + rng.NextDouble(),
                                repeats: 3);
                        }
                        else
                        {
                            var timings = (frameCounter % 2 == 0)
                                ? Timings.GenerateCameTimings(0xBB8).ToArray()
                                : Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();
                            label = $"Simulated ({((frameCounter % 2 == 0) ? "CAME 0xBB8" : "Princeton 0xCC24C1")})";
                            raw = CaptureManager.SynthesizeRawIqBurst(
                                timings,
                                sampleRateMHz: settings.SampleRateMHz,
                                carrierOffsetKHz: 15.0,
                                signalAmplitude: 92.0,
                                noiseStdDev: 2.5 + rng.NextDouble(),
                                repeats: 3);
                        }
                    }

                    // The simulated 915 MHz hopper and probe are on the air in tuned mode too (same clock as the simulated sweep)
                    var endUtc = DateTime.UtcNow;

                    // Following the hopper: the simulated radio retunes instantly, so each hop's piece is simply received in
                    // the window that covers it (stream positions count samples from a fixed epoch; frames have gaps between)
                    if (onLiveAir && HopFollowReady(settings.SampleRateMHz))
                    {
                        if (!simFollowing)
                        {
                            HopFollow.Begin(settings.CenterFrequencyMHz);
                            simFollowing = true;
                            _hopFollowActive = true;
                        }
                        double fs = settings.SampleRateMHz * 1e6;
                        int samples = raw.Length / 2;
                        long PosOf(DateTime u) => (long)Math.Round((u - simEpoch).TotalSeconds * fs);
                        DateTime TimeOf(long s) => simEpoch.AddTicks((long)Math.Round(s / fs * TimeSpan.TicksPerSecond));
                        var pieces = HopFollow.Split(HopTracker, PosOf(endUtc) - samples, samples, settings.SampleRateMHz, TimeOf, PosOf,
                            instantRetune: true);
                        foreach (var piece in pieces)
                        {
                            var slice = raw.AsSpan(2 * piece.OffsetSamples, 2 * piece.LengthSamples).ToArray();
                            SweepSignalSimulator.AddToLiveFrame(slice, piece.CenterMHz, settings.SampleRateMHz, piece.EndUtc);
                            var pieceFrame = ProcessLiveFrame(slice, $"{label} (following hopper)", HopFollowSettings(settings, piece),
                                observeHoppers: true, piece.EndUtc, piece.EndUtc, piece.SkippedSamplesBefore);
                            pieceFrame.Sequence = ++sequence;
                            pieceFrame.TuningChangedBefore = piece.TuningChanged;
                            pieceFrame.FollowingHopper = true;
                            pieceFrame.FollowChannelMHz = piece.ChannelMHz;
                            writer.TryWrite(pieceFrame);
                        }
                        continue;
                    }
                    if (simFollowing)
                    {
                        simFollowing = false;
                        _hopFollowActive = false;
                    }

                    if (onLiveAir)
                        SweepSignalSimulator.AddToLiveFrame(raw, settings.CenterFrequencyMHz, settings.SampleRateMHz, endUtc);
                    var frame = ProcessLiveFrame(raw, label, settings, observeHoppers: onLiveAir, endUtc);
                    frame.Sequence = ++sequence;
                    writer.TryWrite(frame);
                }
                writer.TryComplete();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                writer.TryComplete();
            }
            catch (Exception ex)
            {
                writer.TryComplete(ex);
            }
        }

        /// <summary>Runs on the reader: DSP, hopper tracking, recording and trigger capture for one live frame.</summary>
        private DsoFrameResult ProcessLiveFrame(byte[] raw, string label, DsoSettings settings, bool observeHoppers, DateTime endUtc,
            DateTime? sampleEndUtc = null, long skippedSamples = 0, ComplexF[]? floatSamples = null)
        {
            bool recordDecimated = Recorder.IsRecording && Recorder.Mode == CaptureRecordingMode.FilteredChannel;
            _liveFrameProcessor.DraftSignatureOverride = FrameProcessor.DraftSignatureOverride;
            // Float samples (a probe's 16-bit channel) are processed at full precision; raw holds their 8-bit copy
            var frame = floatSamples != null
                ? _liveFrameProcessor.ProcessFrame(floatSamples, raw, settings, label, captureDecimatedIq: recordDecimated)
                : _liveFrameProcessor.ProcessFrame(raw, settings, label, captureDecimatedIq: recordDecimated);
            frame.RawIqBytes = raw;
            frame.Settings = settings;

            if (observeHoppers)
                frame.SampleEndUtc = ObserveLiveHoppers(raw, settings, endUtc, sampleEndUtc, skippedSamples) ?? sampleEndUtc;

            if (Recorder.IsRecording)
            {
                if (Recorder.Mode == CaptureRecordingMode.FullRaw)
                    Recorder.WriteChunk(raw);
                else if (Recorder.Mode == CaptureRecordingMode.FilteredChannel && frame.DecimatedIqBytes.Length > 0)
                    Recorder.WriteChunk(frame.DecimatedIqBytes);
            }

            if (frame.Slicer.Triggered || frame.Analysis.DecodedPackets.Count > 0)
            {
                LastTriggeredFrame = frame;
                LastTriggeredRawBuffer = raw; // frames never modify their buffer, so no copy is needed
            }
            return frame;
        }

        /// <summary>
        /// Sends the user's current channel (offset, bandwidth, decimation) to a channelizing radio. The radio skips
        /// repeats, so this is cheap per frame. A refused value keeps the previous channel; a broken link shows up as
        /// a failed read right after.
        /// </summary>
        private void PushChannel(IChannelizingRadio radio)
        {
            var s = DsoSettings;
            try
            {
                radio.SetChannel(s.FrequencyOffsetKHz * 1000.0, s.ChannelBandwidthKHz * 1000.0, s.DecimationFactor);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or NotSupportedException)
            {
                Console.WriteLine($"[RadioPipeline] Channel not applied by {RadioName}: {ex.Message}");
            }
            catch (IOException)
            {
                // The link is down: the read that follows reports it and disconnects the radio
            }
        }

        /// <summary>
        /// Processing settings for a block that is already a filtered channel: its own centre and rate, no further
        /// shift or decimation, and filtered to the bandwidth it was filtered to (as a channelized snapshot file is
        /// viewed, see <see cref="CaptureSnapshot.ChannelizedTuning"/>). DC is not removed: at the channel centre it
        /// is signal, and the radio removed its own DC spike before filtering.
        /// </summary>
        internal static DsoSettings ChannelizedLiveSettings(DsoSettings settings, ChannelInfo channel)
        {
            var s = settings.Clone();
            s.CenterFrequencyMHz = channel.CenterMHz;
            s.SampleRateMHz = channel.SampleRateMHz;
            s.FrequencyOffsetKHz = 0.0;
            s.AutoDecimation = false;
            s.DecimationFactor = 1;
            s.EnableNarrowbandFirFilter = true;
            s.ChannelBandwidthKHz = channel.BandwidthKHz;
            s.PrefilteredBandwidthKHz = channel.BandwidthKHz;
            s.RemoveDcOffset = false;
            return s;
        }

        /// <summary>A radio-computed wideband spectrum as the chart points the frame processor would have produced.</summary>
        internal static ChartData[] SpectrumChart(WidebandSpectrum spectrum)
        {
            int n = spectrum.PowerDb.Length;
            var points = new ChartData[n];
            double binMHz = spectrum.SampleRateMHz / n;
            int half = n / 2;
            for (int i = 0; i < n; i++)
            {
                points[i] = new ChartData
                {
                    x = Math.Round(spectrum.CenterMHz + (i - half) * binMHz, 4),
                    y = spectrum.PowerDb[i],
                    z = spectrum.PeakDb[i],
                };
            }
            return points;
        }

        /// <summary>A live raw I/Q sample source: the radio's RX stream, or a test fake.</summary>
        internal interface ILiveRxSource : IDisposable
        {
            /// <summary>Blocks until <paramref name="buffer"/> is completely filled with the next samples.</summary>
            void Read(byte[] buffer);

            /// <summary>Ring-buffer overruns (samples discarded) since the previous call.</summary>
            int TakeOverruns();

            /// <summary>Fraction of the receive ring holding unread samples (0..1), or NaN when unknown.</summary>
            double RingFill { get; }

            /// <summary>Arrival times of the transfers (null when the source cannot tell): needed to follow a hopper.</summary>
            RxTransferLog? TransferLog => null;

            /// <summary>Retunes the receiver while it streams (null when the source cannot).</summary>
            Action<double>? Retune => null;

            /// <summary>The stream when it delivers a pre-filtered channel (a channelizing radio), else null.</summary>
            IChannelizedRxStream? Channelized => null;
        }

        /// <summary>
        /// Adapts a radio's <see cref="IRadioRxStream"/> to the live reader. A HackRF stream drops a whole USB
        /// transfer (256 KB, ~16 ms at 8 MSPS) when its ring is full and counts each one, so overruns are exact and
        /// cheap to read.
        /// </summary>
        private sealed class RadioRxSource : ILiveRxSource
        {
            private readonly IRadioRxStream _stream;
            private long _reportedDrops;

            public RadioRxSource(IRadioRxStream stream) => _stream = stream;

            public void Read(byte[] buffer) => _stream.Read(buffer);

            public int TakeOverruns()
            {
                long drops = _stream.DroppedTransfers;
                int fresh = (int)Math.Min(int.MaxValue, drops - _reportedDrops);
                _reportedDrops = drops;
                return fresh;
            }

            public double RingFill => _stream.RingFill;

            public RxTransferLog? TransferLog => _stream.TransferLog;

            public IChannelizedRxStream? Channelized => _stream as IChannelizedRxStream;

            public void Dispose() => _stream.Dispose();
        }
        #endregion

        private byte[]? _loopbackCarry;
        private int _loopbackCarryOffset;

        /// <summary>
        /// Assembles one frame of loopback air time for the simulated RX stream, waiting for the virtual
        /// radio to radiate it. Once the transmission ends the rest of the frame is left silent.
        /// </summary>
        private async Task<byte[]> ReadLoopbackFrameAsync(int frameBytes, CancellationToken cancellationToken)
        {
            var frame = new byte[frameBytes];
            int filled = 0;
            var sw = Stopwatch.StartNew();
            while (filled < frameBytes)
            {
                if (_loopbackCarry == null)
                {
                    if (TxLoopback.TryRead(out var block))
                    {
                        _loopbackCarry = block;
                        _loopbackCarryOffset = 0;
                    }
                    else if (!TxLoopback.IsActive || sw.ElapsedMilliseconds > 500)
                    {
                        break;
                    }
                    else
                    {
                        await Task.Delay(5, cancellationToken);
                        continue;
                    }
                }

                int take = Math.Min(frameBytes - filled, _loopbackCarry.Length - _loopbackCarryOffset);
                Buffer.BlockCopy(_loopbackCarry, _loopbackCarryOffset, frame, filled, take);
                filled += take;
                _loopbackCarryOffset += take;
                if (_loopbackCarryOffset >= _loopbackCarry.Length)
                    _loopbackCarry = null;
            }
            return frame;
        }

        private volatile bool _sweepResetRequested;

        /// <summary>
        /// Clears the running sweep's max-hold trace (used for peak detection) on its next display update.
        /// </summary>
        public void RequestSweepMaxHoldReset() => _sweepResetRequested = true;

        private string? _sweepHopExportPath;

        /// <summary>
        /// Asks the running sweep to save its recent hop-analysis burst events (~20 s) as CSV on its next display update.
        /// Returns the file path that will be written.
        /// </summary>
        public string RequestSweepHopEventExport()
        {
            string path = Path.Combine(CaptureManager.DefaultCaptureDirectory, $"hop_events_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            Interlocked.Exchange(ref _sweepHopExportPath, path);
            return path;
        }

        /// <summary>
        /// Learn frequency hoppers during sweeps (shown on the waterfall). Off by default since it costs CPU;
        /// takes effect on the running sweep's next display update. Always false while a remote probe is the radio
        /// (<see cref="HopperFeaturesAvailable"/>); the choice is kept and comes back with a local radio.
        /// </summary>
        public bool SweepHopDetection
        {
            get => _sweepHopDetection && HopperFeaturesAvailable;
            set => _sweepHopDetection = value;
        }
        private volatile bool _sweepHopDetection;

        /// <summary>
        /// Hopper detection, tracking and follow are local-radio features. Following needs the raw band, sample-exact
        /// air times and retunes timed to ~1 ms, none of which a probe link gives the desktop, so with a probe they are
        /// off and the UI hides them.
        /// </summary>
        public bool HopperFeaturesAvailable => !IsProbeConnected;

        /// <summary>
        /// Follows the hoppers the sweep learned after it stops: while tuned, live frames re-sync its clock
        /// (see <see cref="HopTracker"/>). Fed only while <see cref="SweepHopDetection"/> is on.
        /// </summary>
        public HopTracker HopTracker { get; } = new();

        private DateTime? ObserveLiveHoppers(byte[] rawBuffer, DsoSettings settings, DateTime endUtc, DateTime? sampleEndUtc, long skippedSamples)
        {
            if (!SweepHopDetection || !HopTracker.HasModel)
                return null;
            try { return HopTracker.ObserveLive(rawBuffer, settings.CenterFrequencyMHz, settings.SampleRateMHz, endUtc, sampleEndUtc, skippedSamples); }
            catch (Exception ex) { Console.WriteLine($"[RadioPipeline] Hop tracking failed: {ex.Message}"); return null; }
        }

        #region Hopper follow (retune with the tracked hopper)
        private volatile bool _hopFollowEnabled;
        private volatile bool _hopFollowActive;
        private volatile string _hopFollowProblem = "";

        /// <summary>
        /// Focus on the tracked hopper instead of avoiding it: while live streaming, the radio retunes between receive windows
        /// so every hop lands in view (the hopper may be wider than one window), and each hop's frame has the DSP channel
        /// filter on the hopper's channel, so the decoder, burst capture and a filtered-channel recording follow it.
        /// Needs hopper detection with a learned hopper (sweep first). Takes effect on the next received buffer.
        /// </summary>
        public bool HopFollowEnabled
        {
            get => _hopFollowEnabled && HopperFeaturesAvailable;
            set => _hopFollowEnabled = value;
        }

        /// <summary>The live stream is following the hopper right now (enabled, locked, and a window plan exists).</summary>
        public bool HopFollowActive => _hopFollowActive;

        /// <summary>Why following is enabled but not active (empty when it is active or off).</summary>
        public string HopFollowProblem => _hopFollowProblem;

        /// <summary>The window plan, retune counts and samples skipped while following.</summary>
        public HopFollowController HopFollow { get; } = new();

        /// <summary>Should this buffer be followed? Updates the window plan and the reason when not.</summary>
        private bool HopFollowReady(double sampleRateMHz)
        {
            if (!HopFollowEnabled)
            {
                _hopFollowProblem = "";
                return false;
            }
            string problem = "";
            if (!SweepHopDetection || !HopTracker.HasModel)
                problem = "No hopper learned: sweep with hopper detection on first.";
            else if (HopFollow.UpdatePlan(HopTracker.Focus, sampleRateMHz) == null)
                problem = $"The hopper's channels need more receive windows than {sampleRateMHz:0.##} MSPS allows: raise the sample rate.";
            _hopFollowProblem = problem;
            return problem.Length == 0;
        }

        /// <summary>Settings for one followed piece: its own centre, and the channel filter on the hopper's channel when known.</summary>
        private DsoSettings HopFollowSettings(DsoSettings frameSettings, HopFollowController.Piece piece)
        {
            var s = frameSettings.Clone();
            s.CenterFrequencyMHz = piece.CenterMHz;
            if (piece.ChannelMHz is double f)
            {
                s.FrequencyOffsetKHz = Math.Round((f - piece.CenterMHz) * 1000.0, 3);
                s.EnableNarrowbandFirFilter = true;
                if (HopTracker.Focus is { } focus)
                    s.ChannelBandwidthKHz = Math.Clamp(Math.Round(focus.BandwidthKHz * 1.3), 25.0, Math.Max(25.0, 0.9 * focus.SpacingMHz * 1000.0));
            }
            return s;
        }

        /// <summary>
        /// Retunes the radio ahead of each hop that falls outside the current window. Runs on its own thread while a hardware
        /// stream follows the hopper; waits are timed to ~1 ms (raised Windows timer resolution, then a short spin).
        /// </summary>
        private void RunHopFollowScheduler(Func<DateTime> utcNow, Action<double> retune, CancellationToken ct)
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.Highest; } catch { }
            bool raised = OperatingSystem.IsWindows() && TimeBeginPeriod(1) == 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var now = utcNow();
                    var next = HopFollow.NextRetune(HopTracker, now, out var recheck);
                    if (next == null)
                    {
                        WaitUntil(utcNow, recheck < now.AddMilliseconds(50) ? recheck : now.AddMilliseconds(50), ct);
                        continue;
                    }
                    var (at, center) = next.Value;
                    // Far ahead: come back closer to the time, with a fresher clock
                    if ((at - now).TotalMilliseconds > 30.0)
                    {
                        WaitUntil(utcNow, at.AddMilliseconds(-20), ct);
                        continue;
                    }
                    WaitUntil(utcNow, at, ct);
                    if (ct.IsCancellationRequested)
                        break;
                    var issued = utcNow();
                    try
                    {
                        retune(center);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RadioPipeline] Hopper follow retune failed: {ex.Message}");
                        break;
                    }
                    var done = utcNow();
                    _centerFrequencyMHz = center;
                    DsoSettings.CenterFrequencyMHz = center;
                    HopFollow.OnRetuned(issued, done, center);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RadioPipeline] Hopper follow scheduler stopped: {ex.Message}");
            }
            finally
            {
                if (raised)
                    TimeEndPeriod(1);
            }
        }

        /// <summary>Sleeps (1 ms steps) then spins until <paramref name="untilUtc"/>.</summary>
        private static void WaitUntil(Func<DateTime> utcNow, DateTime untilUtc, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                double left = (untilUtc - utcNow()).TotalMilliseconds;
                if (left <= 0)
                    return;
                if (left > 2.5)
                    Thread.Sleep(Math.Min(20, (int)(left - 2.0)));
                else
                    Thread.SpinWait(200);
            }
        }

        [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint milliseconds);

        [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint milliseconds);
        #endregion

        private void HandleSweepRequests(SweepSpectrumAssembler assembler) =>
            HandleSweepRequests(assembler.Hops!, assembler.ResetMaxHold);

        /// <summary>Applies the UI's sweep requests (hopper detection on/off, max-hold reset, hop event export) to a running sweep.</summary>
        private void HandleSweepRequests(SweepHopAnalysis hops, Action resetMaxHold)
        {
            hops.DetectionEnabled = SweepHopDetection;
            if (_sweepResetRequested)
            {
                _sweepResetRequested = false;
                resetMaxHold();
            }
            var exportPath = Interlocked.Exchange(ref _sweepHopExportPath, null);
            if (exportPath != null)
            {
                try { hops.ExportEventsCsv(exportPath); }
                catch (Exception ex) { Console.WriteLine($"[RadioPipeline] Hop event export failed: {ex.Message}"); }
            }
        }

        /// <summary>
        /// The sweep on a remote probe: the phone runs the firmware sweep and assembles the passes (the raw blocks would
        /// be ~105 Mbit/s); this side builds the burst waterfall from the events each update carries and lists the
        /// probe's peak candidates. Hopper detection stays off (<see cref="HopperFeaturesAvailable"/>).
        /// </summary>
        private async IAsyncEnumerable<SweepFrame> StreamProbeSweepAsync(
            Remote.RemoteProbeRadio probe,
            double startMHz,
            double stopMHz,
            int fftSize,
            bool enableAmp,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await WaitFinishStreaming();
            var stream = StartProbeSweep(probe, startMHz, stopMHz, fftSize, enableAmp);
            if (stream == null)
                yield break;

            var (start, stop) = SweepSpectrumAssembler.NormalizeRange(startMHz, stopMHz);
            int fft = SweepSpectrumAssembler.NormalizeFftSize(fftSize);
            if (stream.Range is { } range)
                (start, stop, fft) = range;
            var hops = new SweepHopAnalysis(SweepSpectrumAssembler.SweepSampleRateMHz * 1000.0 / fft) { Background = true };
            void ResetMaxHold()
            {
                hops.Reset();
                // The probe owns the max-hold trace and duty cycles; don't hold up the frames for its answer
                _ = Task.Run(() =>
                {
                    try { probe.ResetProbeSweepMaxHold(); }
                    catch (Exception ex) { Console.WriteLine($"[RadioPipeline] Probe max-hold reset failed: {ex.Message}"); }
                });
            }

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    Remote.ProbeSweepUpdate? update;
                    try
                    {
                        update = await Task.Run(() => stream.Take(cancellationToken)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        // The probe's radio failed or the link was lost: as with a local sweep, the radio is gone
                        Console.WriteLine($"[RadioPipeline] Probe sweep failure: {ex.Message}");
                        DisconnectHardware(ex.Message, probe);
                        yield break;
                    }
                    if (update == null)
                        yield break;

                    foreach (var (pass, time, events) in update.Passes)
                        hops.AddPass(pass, time, events);
                    // After the passes: a reset clears them too (the probe assembled them before it heard of the reset)
                    HandleSweepRequests(hops, ResetMaxHold);
                    var hopping = hops.Refresh(DateTime.UtcNow);
                    var frame = new SweepFrame
                    {
                        Spectrum = update.Spectrum,
                        Peaks = SweepHopAnalysis.SelectPeaks(update.Candidates, hopping, update.NoiseFloorDb),
                        PeakCandidates = update.Candidates,
                        Hopping = hopping,
                        StartMHz = update.StartMHz,
                        StopMHz = update.StopMHz,
                        BinWidthKHz = update.BinWidthKHz,
                        PassCount = update.PassCount,
                        PassesPerSecond = update.PassesPerSecond,
                        NoiseFloorDb = update.NoiseFloorDb,
                        SourceLabel = $"Probe Sweep ({probe.Name})"
                    };
                    if (SweepHopDetection)
                        HopTracker.LearnFromSweep(frame.Hopping);
                    yield return frame;
                }
            }
            finally
            {
                // Stops the sweep on the probe (a request round trip): off the caller's thread
                await Task.Run(stream.Dispose).ConfigureAwait(false);
            }
        }

        /// <summary>Starts the sweep on the probe; null (logged) when it can't. A failing link disconnects the probe.</summary>
        private Remote.RemoteProbeRadio.ProbeSweepStream? StartProbeSweep(Remote.RemoteProbeRadio probe, double startMHz, double stopMHz, int fftSize, bool enableAmp)
        {
            try
            {
                probe.LNAGainDb = _LNAGainDb;
                probe.VGAGainDb = _VGAGainDb;
                // The probe sets the amplifier to exactly enableAmp as the sweep starts
                var stream = probe.StartProbeSweep(startMHz, stopMHz, fftSize, enableAmp);
                _AMPEnable = enableAmp;
                return stream;
            }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentOutOfRangeException or InvalidOperationException)
            {
                Console.WriteLine($"[RadioPipeline] The probe can't sweep: {ex.Message}");
                return null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RadioPipeline] Probe sweep setup failed: {ex.Message}");
                DisconnectHardware($"Sweep setup failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Runs the HackRF firmware frequency sweep (hackrf_sweep style) across [startMHz, stopMHz] continuously
        /// and yields a stitched full-span spectrum roughly every <paramref name="frameIntervalMs"/>.
        /// Each frame is the max of every pass completed since the previous frame, so short bursts are not lost
        /// between UI updates. Sweep mode owns the radio: it cannot run alongside live RX streaming.
        /// </summary>
        public async IAsyncEnumerable<SweepFrame> StreamSweepAsync(
            double startMHz,
            double stopMHz,
            int fftSize,
            [EnumeratorCancellation] CancellationToken cancellationToken,
            bool enableAmp = false,
            int frameIntervalMs = 66)
        {
            var assembler = new SweepSpectrumAssembler(startMHz, stopMHz, fftSize) { BackgroundHopAnalysis = true };
            _sweepResetRequested = false;
            var emitTimer = Stopwatch.StartNew();
            RadioHold? hold = null;
            try
            {
                var swept = new FrequencyRange(Math.Min(startMHz, stopMHz), Math.Max(startMHz, stopMHz));
                RequireUnpinned(swept);
                hold = await HoldRadioAsync(InteractiveRequest("Oscilloscope sweep", swept), cancellationToken);

                var hw = device;
                if (hw is Remote.RemoteProbeRadio { SupportsProbeSweep: true } probe)
                {
                    await foreach (var frame in StreamProbeSweepAsync(probe, startMHz, stopMHz, fftSize, enableAmp, cancellationToken))
                        yield return frame;
                    yield break;
                }
                if (hw is { SupportsSweep: false })
                {
                    // A connected radio without a sweep mode (e.g. a probe app from before probe sweep): say so rather than simulate
                    Console.WriteLine($"[RadioPipeline] {hw.Name} has no frequency sweep mode.");
                    yield break;
                }
                if (hw != null)
                {
                    IRadioRxStream? rxStream = null;
                    try
                    {
                        await WaitFinishStreaming();
                        hw.SampleFrequencyMHz = SweepSpectrumAssembler.SweepSampleRateMHz;
                        hw.FilterBandwidthMHz = 15.0;
                        hw.LNAGainDb = _LNAGainDb;
                        hw.VGAGainDb = _VGAGainDb;

                        // One block (8192 samples) per tuning, interleaved style, as hackrf_sweep does
                        var sweep = new HackRfSweepConfig(
                            new[] { (assembler.StartMHz, assembler.StopMHz) },
                            BytesPerTuning: SweepSpectrumAssembler.BytesPerBlock,
                            StepMHz: SweepSpectrumAssembler.TuneStepMHz,
                            OffsetMHz: SweepSpectrumAssembler.TuneOffsetMHz,
                            Interleaved: true);
                        // StartSweepRx sets the amplifier to exactly enableAmp as the sweep starts
                        rxStream = hw.StartSweepRx(sweep, enableAmp);
                        _AMPEnable = enableAmp;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[RadioPipeline] HackRF sweep setup failed: {ex.Message}");
                        DisconnectHardware($"Sweep setup failed: {ex.Message}");
                    }

                    if (rxStream != null)
                    {
                        // 16 firmware blocks = one 256 KiB libhackrf USB transfer
                        var buffer = new byte[SweepSpectrumAssembler.BytesPerBlock * 16];
                        try
                        {
                            while (!cancellationToken.IsCancellationRequested)
                            {
                                Exception? readException = null;
                                var readTask = Task.Run(() =>
                                {
                                    try
                                    {
                                        rxStream.Read(buffer);
                                        assembler.ProcessBuffer(buffer, DateTime.UtcNow);
                                        return true;
                                    }
                                    catch (Exception ex)
                                    {
                                        readException = ex;
                                        return false;
                                    }
                                });

                                try
                                {
                                    var timeoutTask = Task.Delay(2500, cancellationToken);
                                    // ~150 reads/s at 20 MSPS: stay off the UI sync context between frames
                                    var completedTask = await Task.WhenAny(readTask, timeoutTask).ConfigureAwait(false);
                                    if (completedTask != readTask)
                                    {
                                        if (cancellationToken.IsCancellationRequested)
                                            break;
                                        readException ??= new TimeoutException("HackRF sweep read stalled (hardware glitch / USB lockup)");
                                    }
                                    else if (!await readTask.ConfigureAwait(false))
                                    {
                                        readException ??= new IOException("HackRF sweep read failed");
                                    }
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }

                                if (readException != null)
                                {
                                    Console.WriteLine($"[RadioPipeline] HackRF sweep read failure: {readException.Message}");
                                    DisconnectHardware(readException.Message, hw);
                                    break;
                                }

                                if (emitTimer.ElapsedMilliseconds < frameIntervalMs)
                                    continue;

                                HandleSweepRequests(assembler);

                                var frame = assembler.TakeFrame("Live HackRF Sweep");
                                if (frame == null)
                                    continue;
                                if (SweepHopDetection)
                                    HopTracker.LearnFromSweep(frame.Hopping);

                                emitTimer.Restart();
                                yield return frame;
                            }
                        }
                        finally
                        {
                            try { rxStream.Dispose(); } catch { }
                        }
                    }
                }
                else
                {
                    // Hardware not connected: feed synthetic firmware blocks through the same assembler
                    var simulator = new SweepSignalSimulator();
                    var tunings = simulator.TuningOrder(assembler.StartMHz, assembler.StopMHz).ToArray();
                    // Simulated time advances one nominal block period per block, like the real firmware, so hop timing
                    // (dwell, sequence) is realistic. It catches up with the wall clock each batch and skips ahead if it falls behind.
                    var simClock = DateTime.UtcNow;
                    int tuningIndex = 0;
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        await Task.Run(() =>
                        {
                            var wallNow = DateTime.UtcNow;
                            if ((wallNow - simClock).TotalMilliseconds > 250)
                                simClock = wallNow.AddMilliseconds(-SweepSpectrumAssembler.NominalBlockMs);
                            int blocks = Math.Clamp((int)((wallNow - simClock).TotalMilliseconds / SweepSpectrumAssembler.NominalBlockMs), 1, 200);
                            for (int b = 0; b < blocks; b++)
                            {
                                simClock = simClock.AddMilliseconds(SweepSpectrumAssembler.NominalBlockMs);
                                var tuning = tunings[tuningIndex];
                                tuningIndex = (tuningIndex + 1) % tunings.Length;
                                assembler.ProcessBlock(simulator.GenerateBlock(tuning, simClock), simClock);
                            }
                        }, cancellationToken);

                        HandleSweepRequests(assembler);

                        var frame = assembler.TakeFrame("Simulated Sweep");
                        if (frame != null)
                        {
                            if (SweepHopDetection)
                                HopTracker.LearnFromSweep(frame.Hopping);
                            yield return frame;
                        }

                        await Task.Delay(frameIntervalMs, cancellationToken);
                    }
                }
            }
            finally
            {
                // CRITICAL HARDWARE SAFETY: Always disable the RF amplifier when the sweep stops,
                // and put the radio back on the normal RX tuning so live streaming resumes cleanly.
                var hw = device;
                if (hw != null)
                {
                    try { hw.AMPEnable = false; } catch { }
                    try
                    {
                        hw.SampleFrequencyMHz = _sampleRateMHz;
                        hw.CarrierFrequencyMHz = Corrected(hw, _centerFrequencyMHz);
                    }
                    catch { }
                }
                _AMPEnable = false;
                hold?.Dispose();
            }
        }

        public async Task<string> StartRecordingAsync(CaptureRecordingMode mode, string? customName = null)
        {
            // A probe's samples here are its channel, not the band: a full-rate file would be the channel mislabeled
            if (mode == CaptureRecordingMode.FullRaw && device is Remote.RemoteProbeRadio)
                throw new InvalidOperationException("With a probe, full-rate recordings are made on the phone (StartProbeRecordingAsync).");
            if (_probeRecording != null)
                throw new InvalidOperationException("A recording is already running on the probe.");
            bool channel = mode == CaptureRecordingMode.FilteredChannel;
            double targetRate = channel
                ? SampleRateMHz / Math.Clamp(DsoSettings.DecimationFactor, 1, 500)
                : SampleRateMHz;

            // Filtered channel files hold the channel already shifted to 0 Hz, so they are centred on the tuned frequency
            // and open with that channel's settings. Following a hopper, every hop is shifted to 0 Hz (de-hopped) and no
            // one frequency describes the file, so it keeps the window centre.
            double fileCenterMHz = channel && !HopFollowEnabled
                ? Math.Round(CenterFrequencyMHz + DsoSettings.FrequencyOffsetKHz / 1000.0, 6)
                : CenterFrequencyMHz;
            CaptureDsoSettings? tuning = channel
                ? CaptureSnapshot.ChannelizedTuning(DsoSettings, targetRate)
                : null;

            string filePath = CaptureManager.GenerateCaptureFilePath(
                fileCenterMHz,
                targetRate,
                customName,
                extension: ".cs8");

            await Recorder.StartRecordingAsync(filePath, mode, fileCenterMHz, targetRate, tuning: tuning);
            return filePath;
        }

        // ---- Full-rate recording on a probe -----------------------------------------------------------------------------
        //
        // The probe link carries only the channel, so a full-rate recording with a probe in use is made on the phone,
        // staged in its outbox, and uploaded into Captures once the desktop stops streaming from it (ProbeOutbox).

        /// <summary>A full-rate recording running on the probe.</summary>
        public sealed record ProbeRecordingInfo(string Id, string Name, DateTime StartedUtc, double CenterFrequencyMHz, double SampleRateMHz);

        private ProbeRecordingInfo? _probeRecording;
        private Remote.RemoteProbeRadio? _probeRecordingRadio;
        private Timer? _probeRecordingPoll;

        /// <summary>The radio is a probe that records full-rate captures into its outbox.</summary>
        public bool CanRecordOnProbe => device is Remote.RemoteProbeRadio { SupportsOutbox: true };

        public ProbeRecordingInfo? ProbeRecording => _probeRecording;

        public bool IsRecordingOnProbe => _probeRecording != null;

        /// <summary>The probe's last report on its recording (polled every second): bytes, bytes dropped, and its room.</summary>
        public (long Bytes, long Dropped, long Room)? ProbeRecordingProgress { get; private set; }

        /// <summary>Raised when the probe recording ended without the desktop stopping it (the phone's cap, the link): why.</summary>
        public event Action<string>? ProbeRecordingEnded;

        /// <summary>Raised with the capture's path when a recording from a phone's outbox has been filed in Captures.</summary>
        public event Action<string>? ProbeCaptureArrived;

        /// <summary>Called by the upload endpoint when a phone's recording has been filed.</summary>
        public void NotifyProbeCaptureArrived(string capturePath) => ProbeCaptureArrived?.Invoke(capturePath);

        /// <summary>
        /// Starts a full-rate recording on the probe in use. Throws <see cref="InvalidOperationException"/> when the
        /// radio isn't such a probe or a recording is running, and <see cref="IOException"/> when the probe refuses
        /// (its outbox is full).
        /// </summary>
        public Task<ProbeRecordingInfo> StartProbeRecordingAsync(string? customName = null) => Task.Run(() =>
        {
            if (device is not Remote.RemoteProbeRadio { SupportsOutbox: true } probe)
                throw new InvalidOperationException("The radio in use isn't a probe that records full-rate captures.");
            if (_probeRecording != null || Recorder.IsRecording)
                throw new InvalidOperationException("A recording is already running.");
            string id = probe.StartOutboxRecording(customName ?? "");
            var info = new ProbeRecordingInfo(id, customName ?? "", DateTime.UtcNow, CenterFrequencyMHz, SampleRateMHz);
            _probeRecordingRadio = probe;
            probe.OutboxRecordingEnded += OnProbeEndedRecording;
            _probeRecording = info;
            ProbeRecordingProgress = (0, 0, 0);
            _probeRecordingPoll = new Timer(_ => PollProbeRecording(), null, 1000, 1000);
            return info;
        });

        /// <summary>Stops the probe recording: staged on the phone for upload, or deleted with <paramref name="discard"/>. Returns (bytes, dropped).</summary>
        public Task<(long Bytes, long Dropped)> StopProbeRecordingAsync(bool discard = false) => Task.Run(() =>
        {
            var probe = _probeRecordingRadio;
            EndProbeRecording(reason: null);
            return probe?.StopOutboxRecording(discard) ?? (0L, 0L);
        });

        private void PollProbeRecording()
        {
            try
            {
                if (_probeRecordingRadio?.OutboxRecordingStatus() is { } status)
                    ProbeRecordingProgress = status;
            }
            catch (Exception)
            {
                // The link is going: DisconnectHardware ends the recording
            }
        }

        private void OnProbeEndedRecording(string reason) => EndProbeRecording(reason);

        /// <summary>Forgets the probe recording; with a reason (not stopped by the desktop), raises <see cref="ProbeRecordingEnded"/>.</summary>
        private void EndProbeRecording(string? reason)
        {
            var probe = Interlocked.Exchange(ref _probeRecordingRadio, null);
            if (probe == null)
                return;
            probe.OutboxRecordingEnded -= OnProbeEndedRecording;
            _probeRecordingPoll?.Dispose();
            _probeRecordingPoll = null;
            _probeRecording = null;
            if (reason != null)
                ProbeRecordingEnded?.Invoke(reason);
        }

        public Task<CaptureMetadata> StopRecordingAsync()
        {
            return Recorder.StopRecordingAsync();
        }

        public Task CancelAndDiscardRecordingAsync()
        {
            return Recorder.CancelAndDiscardAsync();
        }

        /// <summary>
        /// Reads a saved .cs8 raw I/Q file sequentially in frames and streams them through the DSO FrameProcessor,
        /// pacing playback in simulated real-time (or accelerated) for offline oscilloscope inspection and protocol decoding.
        /// Supports starting from any arbitrary millisecond offset for seamless play/pause/scrubbing.
        /// </summary>
        public async IAsyncEnumerable<DsoFrameResult> StreamFileReplayAsync(
            string filePath,
            [EnumeratorCancellation] CancellationToken cancellationToken,
            double playbackSpeed = 1.0,
            int samplesPerFrame = 1_000_000,
            double startOffsetMs = 0.0,
            double windowDurationMs = 200.0)
        {
            if (!File.Exists(filePath))
                yield break;

            var meta = CaptureManager.TryLoadMetadata(filePath);
            double fileSampleRateMHz = meta?.SampleRateMHz ?? SampleRateMHz;
            double fileCenterFreqMHz = meta?.CenterFrequencyMHz ?? CenterFrequencyMHz;
            double samplesPerMs = fileSampleRateMHz * 1000.0;

            double targetWindowSec = Math.Clamp(windowDurationMs, 10.0, 500.0) / 1000.0;

            // Target ~windowDurationMs of RF data per frame for smooth paced playback unless custom frame size requested
            int effectiveSamples = (samplesPerFrame <= 0 || samplesPerFrame == 1_000_000)
                ? Math.Clamp((int)Math.Round(fileSampleRateMHz * 1_000_000 * targetWindowSec), 4096, 1_000_000)
                : samplesPerFrame;

            int byteLen = effectiveSamples * 2;

            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            long startSample = 0;
            if (startOffsetMs > 0 && samplesPerMs > 0)
            {
                startSample = (long)Math.Round(startOffsetMs * samplesPerMs);
                long startByteOffset = startSample * 2L;
                if (startByteOffset < fs.Length)
                {
                    fs.Seek(startByteOffset, SeekOrigin.Begin);
                }
                else
                {
                    startSample = 0;
                }
            }

            if (playbackSpeed > 0)
            {
                ReplayPlaybackSpeed = playbackSpeed;
            }

            DsoSettings.CenterFrequencyMHz = fileCenterFreqMHz;
            DsoSettings.SampleRateMHz = fileSampleRateMHz;
            if (fileSampleRateMHz <= 1.0 && DsoSettings.DecimationFactor > 4)
            {
                DsoSettings.DecimationFactor = 1;
            }

            long currentSampleOffset = startSample;
            int frameNumber = 0;
            string baseName = Path.GetFileName(filePath);

            while (!cancellationToken.IsCancellationRequested)
            {
                // A fresh buffer per frame: each frame owns its samples (see DsoFrameResult.RawIqBytes)
                byte[] frameBuffer = GC.AllocateUninitializedArray<byte>(byteLen);
                int totalRead = 0;
                while (totalRead < byteLen)
                {
                    int bytesRead = await fs.ReadAsync(frameBuffer.AsMemory(totalRead, byteLen - totalRead), cancellationToken);
                    if (bytesRead <= 0) break;
                    totalRead += bytesRead;
                }

                totalRead &= ~1;
                if (totalRead == 0) break; // End of file reached

                frameNumber++;
                double currentOffsetMs = samplesPerMs > 0 ? Math.Round(currentSampleOffset / samplesPerMs, 2) : 0.0;
                currentSampleOffset += (totalRead / 2);

                byte[] chunk = totalRead == byteLen ? frameBuffer : frameBuffer[..totalRead];
                RawBuffer = chunk;
                LastCaptureSourceLabel = $"Replay: {baseName} @ {currentOffsetMs:F0} ms";

                // Dynamically read live DsoSettings filter/trigger tweaks while keeping file RF freq & rate
                var replaySettings = FileDsoSettings(fileCenterFreqMHz, fileSampleRateMHz);

                var frame = FrameProcessor.ProcessFrame(
                    chunk,
                    replaySettings,
                    LastCaptureSourceLabel,
                    captureDecimatedIq: false,
                    captureOffsetMs: currentOffsetMs);
                frame.RawIqBytes = chunk;
                frame.Sequence = frameNumber;
                LatestFrame = frame;

                if (frame.Slicer.Triggered || frame.Analysis.DecodedPackets.Count > 0)
                {
                    LastTriggeredFrame = frame;
                    LastTriggeredRawBuffer = chunk;
                }

                yield return frame;

                double activeSpeed = playbackSpeed <= 0 ? 0 : Math.Max(0.05, ReplayPlaybackSpeed);
                double actualFrameDurationMs = (totalRead / 2.0) / Math.Max(1.0, samplesPerMs);
                int delayMs = activeSpeed <= 0 ? 0 : Math.Max(5, (int)(actualFrameDurationMs / activeSpeed));
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken);
                }
            }
        }
        #endregion

        #region Transmit
        /// <summary>Every TX path (hardware, file, loopback) runs at this rate.</summary>
        public const double TxSampleRateMHz = 8.0;

        // Serialises software-only transmissions without contending with RX streaming for the hardware lock
        private readonly SemaphoreSlim _virtualTxLock = new(1);
        private bool _txUseHardware = true;
        private bool _txRecordFile;

        /// <summary>
        /// Transmit on the HackRF when one is connected. False, or no HackRF, sends TX into the oscilloscope
        /// (loopback) instead. The pipeline is a singleton, so every page shares this setting.
        /// </summary>
        public bool TxUseHardware
        {
            get => _txUseHardware;
            set
            {
                if (_txUseHardware == value) return;
                _txUseHardware = value;
                TxOutputChanged?.Invoke();
            }
        }

        /// <summary>Also record exactly what is transmitted to a .cs8 file in the capture library.</summary>
        public bool TxRecordFile
        {
            get => _txRecordFile;
            set
            {
                if (_txRecordFile == value) return;
                _txRecordFile = value;
                TxOutputChanged?.Invoke();
            }
        }

        /// <summary>Raised when TxUseHardware / TxRecordFile change or the HackRF connects or disconnects.</summary>
        public event Action? TxOutputChanged;

        /// <summary>True when transmissions currently go into the oscilloscope rather than over RF.</summary>
        public bool TxIsLoopback => !(_txUseHardware && device is { SupportsTransmit: true });

        /// <summary>Raised after every transmit session, successful or not, once output files are closed.</summary>
        public event Action<TxSessionResult>? TransmissionCompleted;

        public TxSessionResult? LastTxSession { get; private set; }

        public TxLoopbackBus TxLoopback { get; } = new();
        public double TxLoopbackOffsetKHz { get; set; } = 20.0;
        public double TxLoopbackNoiseStdDev { get; set; } = 2.5;

        /// <summary>Folder for .cs8 TX recordings; null uses the capture library folder.</summary>
        public string? TxCaptureDirectory { get; set; }

        /// <summary>Test hook: replaces sink selection for every transmission.</summary>
        internal Func<TxSessionInfo, ITxSink>? TxSinkFactory { get; set; }

        /// <summary>The output a transmission would use right now, given the hardware state.</summary>
        public TxOutputMode ResolveTxOutputMode() => (_txUseHardware && device is { SupportsTransmit: true })
            ? (_txRecordFile ? TxOutputMode.HackRfWithFileTap : TxOutputMode.HackRf)
            : (_txRecordFile ? TxOutputMode.LoopbackWithFileTap : TxOutputMode.Loopback);

        public static byte[] GenerateTxBuffer(
            int[] timings,
            double sampleRate,
            bool isFsk,
            double fskDeviationKHz,
            int interBurstGapMs,
            out long totalDurationUs,
            bool invertFsk = false) =>
            TxModulator.GenerateTxBuffer(timings, sampleRate, isFsk, fskDeviationKHz, interBurstGapMs, out totalDurationUs, invertFsk);

        public Task<RadioPipeline> TransmitCode(IEnumerable<int> timings, double? FrequencyMHz = null, bool isFsk = false, double fskDeviationKHz = 30.0, bool invertFsk = false, int repeats = 10, int interBurstGapMs = 0, bool enableAmp = false) =>
            TransmitCode(timings.ToArray(), FrequencyMHz, isFsk, fskDeviationKHz, invertFsk, repeats, interBurstGapMs, enableAmp);

        public Task<RadioPipeline> TransmitCode(int[] timings, double? FrequencyMHz = null, bool isFsk = false, double fskDeviationKHz = 30.0, bool invertFsk = false, int repeats = 10, int interBurstGapMs = 0, bool enableAmp = false)
        {
            var step = new TxSequenceStep
            {
                StepType = TxSequenceStepType.Signal,
                TimingsUs = timings,
                IsFsk = isFsk,
                FskDeviationKHz = fskDeviationKHz,
                InvertFsk = invertFsk,
                Repeats = repeats,
                InterBurstGapMs = interBurstGapMs,
                FrequencyMHz = FrequencyMHz
            };
            return TransmitSequenceInternal(new[] { step }, defaultFrequencyMHz: FrequencyMHz, enableAmp: enableAmp);
        }

        /// <summary>
        /// Replays a raw interleaved int8 I/Q buffer (8 MSPS) unmodified, tuned to <paramref name="frequencyMHz"/>.
        /// Tuning to the capture's original centre frequency puts every tone exactly where it was recorded.
        /// </summary>
        public Task<RadioPipeline> TransmitRawIq(byte[] iq, double frequencyMHz, int repeats = 1, bool enableAmp = false, string? label = null)
        {
            var step = new TxSequenceStep
            {
                StepType = TxSequenceStepType.Signal,
                RawIqBytes = iq,
                Repeats = repeats,
                FrequencyMHz = frequencyMHz,
                Label = label
            };
            return TransmitSequenceInternal(new[] { step }, defaultFrequencyMHz: frequencyMHz, enableAmp: enableAmp);
        }

        public Task<RadioPipeline> TransmitSequence(
            IEnumerable<TxSequenceStep> steps,
            double? defaultFrequencyMHz = null,
            bool enableAmp = false,
            Action<int, TxSequenceStep>? onStepStarting = null,
            CancellationToken cancellationToken = default,
            bool loopUntilCancelled = false) =>
            TransmitSequenceInternal(
                steps as IReadOnlyList<TxSequenceStep> ?? (steps != null ? steps.ToList() : Array.Empty<TxSequenceStep>()),
                defaultFrequencyMHz, enableAmp, onStepStarting, cancellationToken, loopUntilCancelled);

        private ITxSink CreateTxSink(TxOutputMode mode) => mode switch
        {
            TxOutputMode.HackRf => new RadioTxSink(RequireDevice(), f => CenterFrequencyMHz = f),
            TxOutputMode.HackRfWithFileTap => new TeeTxSink(new RadioTxSink(RequireDevice(), f => CenterFrequencyMHz = f), TxCaptureDirectory, TxSampleRateMHz),
            _ => new LoopbackTxSink(TxLoopback, TxLoopbackOffsetKHz, TxLoopbackNoiseStdDev,
                recordToFile: mode == TxOutputMode.LoopbackWithFileTap, recordDirectory: TxCaptureDirectory)
        };

        /// <summary>
        /// Returns a copy of <paramref name="iq"/> followed by <paramref name="gapMs"/> of zero samples, matching the
        /// trailing gap TxModulator appends to timing-based bursts. The input is left untouched (callers cache it).
        /// </summary>
        internal static byte[] AppendSilence(byte[] iq, int gapMs, double sampleRate)
        {
            if (gapMs <= 0) return iq;

            long gapSamples = (long)(gapMs / 1000.0 * sampleRate);
            var padded = new byte[iq.Length + gapSamples * 2];
            Buffer.BlockCopy(iq, 0, padded, 0, iq.Length);
            return padded;
        }

        private static string DescribeTxSteps(IReadOnlyList<TxSequenceStep> steps, bool loopUntilCancelled)
        {
            var parts = steps.Select((s, i) => s.StepType == TxSequenceStepType.Delay
                ? $"pause {s.DelayMs} ms"
                : $"{(!string.IsNullOrWhiteSpace(s.Label) ? s.Label : $"step {i + 1}")} x{Math.Clamp(s.Repeats, 1, 500)}{(s.IsFsk ? " 2-FSK" : "")}");
            return $"{(loopUntilCancelled ? "loop" : "sequence")}: {string.Join(", ", parts)}";
        }

        private async Task<RadioPipeline> TransmitSequenceInternal(
            IReadOnlyList<TxSequenceStep> steps,
            double? defaultFrequencyMHz = null,
            bool enableAmp = false,
            Action<int, TxSequenceStep>? onStepStarting = null,
            CancellationToken cancellationToken = default,
            bool loopUntilCancelled = false)
        {
            if (steps == null || steps.Count == 0)
                return this;

            var validSteps = steps.Where(s =>
                (s.StepType == TxSequenceStepType.Signal && s.HasSignalData) ||
                (s.StepType == TxSequenceStepType.Delay && s.DelayMs > 0)
            ).ToList();

            if (validSteps.Count == 0)
                return this;

            // Without a HackRF the transmission falls back to loopback rather than failing. In simulator mode it goes there
            // on purpose (the UI says Loopback): it must not take a radio and go on the air
            if (TxSinkFactory == null && _txUseHardware && device == null && !SimulatorChosen)
                TryConnectHardware();
            var mode = ResolveTxOutputMode();

            double targetFreq = validSteps.FirstOrDefault(s => s.StepType == TxSequenceStepType.Signal && s.FrequencyMHz.HasValue)?.FrequencyMHz
                ?? defaultFrequencyMHz
                ?? CenterFrequencyMHz;

            // The main radio busy (the Oscilloscope, the Listening Post) and another free that may transmit here: send it
            // there instead, so nothing waits or pauses for it
            if (TxRouter != null && TxSinkFactory == null && _txUseHardware && _boundRadioId == null)
            {
                var route = new RadioRequest
                {
                    Owner = "Transmit",
                    Priority = RadioPriority.Transmit,
                    Transmit = true,
                    Span = FrequencyRange.Around(targetFreq, 0.025),
                };
                if (TxRouter(route) is { } other && !ReferenceEquals(other, this))
                {
                    other.TXVGAGainDb = _TXVGAGainDb;
                    other.TxUseHardware = true;
                    other.TxRecordFile = TxRecordFile;
                    other.TxMixing = TxMixing;
                    Console.WriteLine($"[TX] {RadioName ?? "The main radio"} is busy: transmitting on {other.RadioName} ({other.RadioIdInUse})");
                    await other.TransmitSequenceInternal(validSteps, defaultFrequencyMHz, enableAmp, onStepStarting, cancellationToken,
                        loopUntilCancelled).ConfigureAwait(false);
                    return this;
                }
            }

            const double sampleRate = TxSampleRateMHz * 1_000_000.0;
            var sessionInfo = new TxSessionInfo(targetFreq, TxSampleRateMHz, _TXVGAGainDb, enableAmp, DescribeTxSteps(validSteps, loopUntilCancelled));
            ITxSink sink = TxSinkFactory?.Invoke(sessionInfo) ?? CreateTxSink(mode);
            if (TxSinkFactory != null)
                mode = sink.UsesHardware ? TxOutputMode.HackRf : TxOutputMode.Loopback;
            bool usesHardware = sink.UsesHardware;
            // A loop may be stopped between passes when something more urgent needs the radio; a single sequence is never cut
            var txRequest = new RadioRequest
            {
                Owner = "Transmit",
                Priority = RadioPriority.Transmit,
                Preemptible = loopUntilCancelled,
                Transmit = true,
                Span = FrequencyRange.Around(targetFreq, 0.025),
            };
            RadioHold? hold = null;
            bool LoopPreempted() => hold?.IsPreempted == true;

            // While it waits for the radio, a transmission that could be mixed says so: whichever gets the radio first
            // takes the others it can carry along (TxMixer)
            PendingTx? mine = null;
            if (usesHardware && TxMixing && TxSinkFactory == null
                && TxMixer.IsMixable(validSteps, loopUntilCancelled, targetFreq, out double mixFrequency))
            {
                mine = new PendingTx(validSteps, mixFrequency, enableAmp, DescribeTxSteps(validSteps, false));
                lock (_pendingTx)
                    _pendingTx.Add(mine);
            }
            List<PendingTx> joined = new();

            bool lockTaken = false;
            bool hardwareConfigured = false;
            double prevSampleRateMHz = SampleRateMHz;
            double prevFilterBandwidthMHz = FilterBandwidthMHz;
            Exception? error = null;
            try
            {
                if (usesHardware)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, mine?.Claimed ?? CancellationToken.None);
                    try
                    {
                        hold = await HoldRadioAsync(txRequest, wait.Token);
                    }
                    catch (OperationCanceledException) when (mine is { IsClaimed: true } && !cancellationToken.IsCancellationRequested)
                    {
                        // Another transmission took this one along in its mix
                    }
                    if (mine is { IsClaimed: true })
                    {
                        hold?.Dispose();
                        hold = null;
                        Console.WriteLine($"[TX] Sent in a mix: {mine.Description}");
                        await mine.Done.ConfigureAwait(false);
                        return this;
                    }
                    if (mine != null)
                    {
                        lock (_pendingTx)
                            _pendingTx.Remove(mine);
                        // This one has the radio: carry along whatever else waits and fits, all sent at once
                        if (TakeMix(mine, sampleRate) is { } mixed)
                        {
                            joined = mixed.Joined;
                            targetFreq = mixed.CenterMHz;
                            validSteps = new List<TxSequenceStep> { mixed.Step };
                            sessionInfo = new TxSessionInfo(targetFreq, TxSampleRateMHz, _TXVGAGainDb, enableAmp,
                                $"mix of {joined.Count + 1}: {string.Join(" + ", new[] { mine }.Concat(joined).Select(p => p.Description))}");
                            onStepStarting = null;
                            Console.WriteLine($"[TX] Mixing {joined.Count + 1} transmissions around {targetFreq:F3} MHz " +
                                $"({string.Join(", ", new[] { mine }.Concat(joined).Select(p => $"{p.FrequencyMHz:F3}"))} MHz), each {20 * Math.Log10(joined.Count + 1):0.#} dB down");
                        }
                    }
                }
                else
                {
                    await _virtualTxLock.WaitAsync(cancellationToken);
                }
                lockTaken = true;

                if (usesHardware)
                {
                    prevSampleRateMHz = SampleRateMHz;
                    prevFilterBandwidthMHz = FilterBandwidthMHz;
                    hardwareConfigured = true;

                    if (Math.Abs(CenterFrequencyMHz - targetFreq) > 0.0005) CenterFrequencyMHz = targetFreq;
                    if (Math.Abs(SampleRateMHz - TxSampleRateMHz) > 1e-9) SampleRateMHz = TxSampleRateMHz;
                    if (Math.Abs(FilterBandwidthMHz - 1.75) > 1e-9) FilterBandwidthMHz = 1.75;
                    // The amplifier stays off until the transmission actually starts: the radio's TX stream applies
                    // sessionInfo.EnableAmp at that moment (first write, after the ring is primed)
                    AMPEnable = false;
                }

                // Pre-generate all signal step buffers BEFORE starting TX stream.
                // Doing expensive trigonometric FSK / OOK generation while HackRF is actively streaming
                // starves the native USB transfer thread and causes immediate buffer underrun.
                var prebuiltSteps = new (byte[]? Buffer, double BurstMs, int SafeRepeats)[validSteps.Count];
                for (int i = 0; i < validSteps.Count; i++)
                {
                    var s = validSteps[i];
                    if (s.StepType == TxSequenceStepType.Signal && s.RawIqBytes is { Length: > 0 } rawIq)
                    {
                        byte[] buf = AppendSilence(rawIq, s.InterBurstGapMs, sampleRate);
                        prebuiltSteps[i] = (buf, buf.Length / 2 / sampleRate * 1000.0, Math.Clamp(s.Repeats, 1, 500));
                    }
                    else if (s.StepType == TxSequenceStepType.Signal && s.TimingsUs != null && s.TimingsUs.Length > 0)
                    {
                        // Repeats play the same buffer back-to-back: keep one sync gap between frames, not two
                        int[] stepTimings = s.Repeats > 1 ? TxModulator.TrimTrailingGapForRepeat(s.TimingsUs) : s.TimingsUs;
                        byte[] buf = TxModulator.GenerateTxBuffer(
                            stepTimings,
                            sampleRate,
                            s.IsFsk,
                            s.FskDeviationKHz,
                            s.InterBurstGapMs,
                            out long totalDurationUs,
                            invertFsk: s.InvertFsk);
                        prebuiltSteps[i] = (buf, totalDurationUs / 1000.0, Math.Clamp(s.Repeats, 1, 500));
                    }
                }

                if (usesHardware)
                {
                    await WaitFinishStreaming();
                    await Task.Delay(30, cancellationToken);
                }

                sink.Open(sessionInfo);
                Console.WriteLine($"[TX {sink.Name}] Transmitting {(loopUntilCancelled ? "continuous loop" : "sequence")} ({validSteps.Count} steps) @ {targetFreq:F3} MHz | TX VGA Gain: {_TXVGAGainDb:F0} dB | RF Front-End Amp (+14dB): {(enableAmp ? "ENGAGED" : "BYPASSED (Safe)")}");

                const int PrimeBytes = 3 * 1024 * 1024;    // 3 MB initial prime (~196 ms @ 8 MSPS)
                // Maximum queue depth: 4 MB on a local HackRF, deeper on a radio across a network (a probe)
                long HighWaterBytes = sink.QueueHighWaterBytes;
                long LowWaterBytes = HighWaterBytes - 1024 * 1024;
                const int ChunkSize = 256 * 1024;

                // Cancellation stops feeding new signal but never aborts the stream: returns false so the
                // caller can fall through to the graceful drain below instead of throwing past it.
                bool SafeStreamWrite(byte[] buffer, int offset, int count)
                {
                    int sent = 0;
                    while (sent < count)
                    {
                        if (cancellationToken.IsCancellationRequested) return false;
                        while (sink.QueuedBytes > HighWaterBytes)
                        {
                            Thread.Sleep(4);
                            if (cancellationToken.IsCancellationRequested) return false;
                        }
                        int toWrite = Math.Min(ChunkSize, count - sent);
                        sink.Write(buffer, offset + sent, toWrite);
                        sent += toWrite;
                    }
                    return true;
                }

                bool SafeStreamWriteSilence(long bytes)
                {
                    if (bytes % 2 != 0) bytes++;
                    byte[] zeroChunk = new byte[65536];
                    long remaining = bytes;
                    while (remaining > 0)
                    {
                        int toWrite = (int)Math.Min(remaining, zeroChunk.Length);
                        if (!SafeStreamWrite(zeroChunk, 0, toWrite)) return false;
                        remaining -= toWrite;
                    }
                    return true;
                }

                // Carrier frequency per step; delays inherit the frequency of the signal before them
                var stepFreqs = new double[validSteps.Count];
                double runningFreq = targetFreq;
                for (int i = 0; i < validSteps.Count; i++)
                {
                    var s = validSteps[i];
                    if (s.StepType == TxSequenceStepType.Signal && s.FrequencyMHz.HasValue)
                        runningFreq = s.FrequencyMHz.Value;
                    stepFreqs[i] = runningFreq;
                }
                bool multiFrequency = stepFreqs.Any(f => Math.Abs(f - targetFreq) > 0.001);

                byte[] primeStaging = new byte[PrimeBytes];
                int primeStaged = 0;

                if (multiFrequency)
                {
                    // Samples sit in the ring ~200 ms ahead of the air, so retuning on the fly would move
                    // queued bursts onto the wrong carrier. Drain each frequency segment to silence first.
                    // A 1 MB silence lead-in starts each segment with headroom, like the prime buffer does: after
                    // a drain the stream restarts empty, and a short burst alone would leave the ring dry at the
                    // first scheduling hiccup.
                    var leadIn = new byte[1024 * 1024];
                    sink.Write(leadIn, 0, leadIn.Length);
                    double currentFreq = targetFreq;

                    do
                    {
                        for (int stepIdx = 0; stepIdx < validSteps.Count && !cancellationToken.IsCancellationRequested; stepIdx++)
                        {
                            var s = validSteps[stepIdx];
                            if (Math.Abs(stepFreqs[stepIdx] - currentFreq) > 0.001)
                            {
                                await sink.DrainToSilenceAsync();
                                if (cancellationToken.IsCancellationRequested) break;
                                currentFreq = stepFreqs[stepIdx];
                                sink.Retune(currentFreq);
                                sink.Write(leadIn, 0, leadIn.Length); // one write, so the clock restarts with all of it queued
                            }

                            onStepStarting?.Invoke(stepIdx, s);

                            if (s.StepType == TxSequenceStepType.Signal && prebuiltSteps[stepIdx].Buffer != null)
                            {
                                var (buf, _, safeRepeats) = prebuiltSteps[stepIdx];
                                for (int r = 0; r < safeRepeats; r++)
                                {
                                    if (!SafeStreamWrite(buf!, 0, buf!.Length)) break;
                                }
                            }
                            else if (s.StepType == TxSequenceStepType.Delay && s.DelayMs > 0)
                            {
                                long delayBytes = (long)(s.DelayMs / 1000.0 * sampleRate) * 2;
                                SafeStreamWriteSilence(delayBytes);
                            }
                        }
                    }
                    while (loopUntilCancelled && !cancellationToken.IsCancellationRequested && !LoopPreempted());
                }
                else if (loopUntilCancelled)
                {
                    // For continuous streaming, pre-fill primeStaging by repeating the sequence
                    int fillStep = 0;
                    while (primeStaged < PrimeBytes)
                    {
                        var s = validSteps[fillStep];
                        if (s.StepType == TxSequenceStepType.Signal && prebuiltSteps[fillStep].Buffer != null)
                        {
                            var (buf, _, safeRepeats) = prebuiltSteps[fillStep];
                            for (int r = 0; r < safeRepeats && primeStaged < PrimeBytes; r++)
                            {
                                int take = Math.Min(buf!.Length, PrimeBytes - primeStaged);
                                Buffer.BlockCopy(buf, 0, primeStaging, primeStaged, take);
                                primeStaged += take;
                            }
                        }
                        else if (s.StepType == TxSequenceStepType.Delay && s.DelayMs > 0)
                        {
                            long delayBytes = (long)(s.DelayMs / 1000.0 * sampleRate) * 2;
                            int take = (int)Math.Min(delayBytes, PrimeBytes - primeStaged);
                            primeStaged += take;
                        }
                        fillStep = (fillStep + 1) % validSteps.Count;
                    }

                    // First write starts TX stream safely with 3 MB primed
                    sink.Write(primeStaging, 0, PrimeBytes);
                    onStepStarting?.Invoke(0, validSteps[0]);

                    int currentStepIdx = 0;
                    while (!cancellationToken.IsCancellationRequested && !(currentStepIdx == 0 && LoopPreempted()))
                    {
                        // Keep the queue topped up to just under its high water mark (3 MB of 4 on a local HackRF)
                        while (sink.QueuedBytes < LowWaterBytes && !cancellationToken.IsCancellationRequested)
                        {
                            var step = validSteps[currentStepIdx];
                            onStepStarting?.Invoke(currentStepIdx, step);

                            if (step.StepType == TxSequenceStepType.Signal && prebuiltSteps[currentStepIdx].Buffer != null)
                            {
                                var (txBuf, _, safeRepeats) = prebuiltSteps[currentStepIdx];
                                for (int r = 0; r < safeRepeats; r++)
                                {
                                    if (!SafeStreamWrite(txBuf!, 0, txBuf!.Length)) break;
                                }
                            }
                            else if (step.StepType == TxSequenceStepType.Delay && step.DelayMs > 0)
                            {
                                long delayBytes = (long)(step.DelayMs / 1000.0 * sampleRate) * 2;
                                SafeStreamWriteSilence(delayBytes);
                            }

                            currentStepIdx = (currentStepIdx + 1) % validSteps.Count;
                            if (currentStepIdx == 0 && LoopPreempted())
                                break;
                        }

                        // Not cancellable: the loop condition observes the release within 10 ms
                        await Task.Delay(10, CancellationToken.None);
                    }
                }
                else
                {
                    // Non-continuous burst sequence
                    int stepIdx = 0;
                    for (; stepIdx < validSteps.Count; stepIdx++)
                    {
                        var s = validSteps[stepIdx];
                        if (s.StepType == TxSequenceStepType.Signal && prebuiltSteps[stepIdx].Buffer != null)
                        {
                            var (buf, _, safeRepeats) = prebuiltSteps[stepIdx];
                            long neededBytes = (long)buf!.Length * safeRepeats;
                            if (primeStaged + neededBytes <= PrimeBytes)
                            {
                                for (int r = 0; r < safeRepeats; r++)
                                {
                                    Buffer.BlockCopy(buf, 0, primeStaging, primeStaged, buf.Length);
                                    primeStaged += buf.Length;
                                }
                                onStepStarting?.Invoke(stepIdx, s);
                            }
                            else
                            {
                                break;
                            }
                        }
                        else if (s.StepType == TxSequenceStepType.Delay && s.DelayMs > 0)
                        {
                            long delayBytes = (long)(s.DelayMs / 1000.0 * sampleRate) * 2;
                            if (primeStaged + delayBytes <= PrimeBytes)
                            {
                                primeStaged += (int)delayBytes;
                                onStepStarting?.Invoke(stepIdx, s);
                            }
                            else
                            {
                                break;
                            }
                        }
                    }

                    // First write starts TX with full prime buffer (3 MB).
                    // Unused space is zero-filled silence cushion.
                    sink.Write(primeStaging, 0, PrimeBytes);

                    // If there are remaining steps beyond the initial prime buffer, stream them
                    for (; stepIdx < validSteps.Count; stepIdx++)
                    {
                        if (cancellationToken.IsCancellationRequested) break;
                        var s = validSteps[stepIdx];
                        onStepStarting?.Invoke(stepIdx, s);

                        if (s.StepType == TxSequenceStepType.Signal && prebuiltSteps[stepIdx].Buffer != null)
                        {
                            var (buf, _, safeRepeats) = prebuiltSteps[stepIdx];
                            for (int r = 0; r < safeRepeats; r++)
                            {
                                if (!SafeStreamWrite(buf!, 0, buf!.Length)) break;
                            }
                        }
                        else if (s.StepType == TxSequenceStepType.Delay && s.DelayMs > 0)
                        {
                            long delayBytes = (long)(s.DelayMs / 1000.0 * sampleRate) * 2;
                            SafeStreamWriteSilence(delayBytes);
                        }
                    }

                    // No fixed air-time wait here: the back-pressured writes above keep at most ~250 ms
                    // queued, and the drain below waits for the ring to empty. Waiting for the whole
                    // sequence's air time after the last write left the ring starved for seconds.
                }

                // Graceful stop, on completion and on cancellation alike: append a silence cushion and
                // let the ring drain before disposing. Calling hackrf_stop_tx with signal still queued
                // leaves old libhackrf unable to restart TX ("HackRF is not streaming data!").
                await sink.DrainToSilenceAsync();

                await Task.Delay(40, CancellationToken.None);
                cancellationToken.ThrowIfCancellationRequested();
                Console.WriteLine(LoopPreempted()
                    ? $"[TX {sink.Name}] Loop stopped after a full pass: {hold!.PreemptReason}. {sink.Stats.Summarize()}"
                    : $"[TX {sink.Name}] Transmission complete ({validSteps.Count} steps). {sink.Stats.Summarize()}");
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine($"[TX {sink.Name}] Transmission cancelled. {sink.Stats.Summarize()}");
                throw;
            }
            catch (Exception ex)
            {
                error = ex;
                Console.WriteLine($"[TX {sink.Name}] Transmission error: {ex.Message}");
                throw;
            }
            finally
            {
                try { await sink.DisposeAsync(); }
                catch (Exception ex) { Console.WriteLine($"[TX {sink.Name}] Error closing output: {ex.Message}"); }

                if (usesHardware)
                {
                    // CRITICAL HARDWARE SAFETY: Always disable front-end RF amplifier after transmission
                    var hw = device;
                    if (hw != null && enableAmp)
                    {
                        try
                        {
                            Thread.Sleep(20);
                            hw.AMPEnable = false;
                        }
                        catch { }
                    }
                    _AMPEnable = false;

                    hw = device;
                    if (hw != null)
                    {
                        try { hw.AMPEnable = false; } catch { }
                    }

                    // TX forces 8 MSPS / 1.75 MHz; hand the shared pipeline back the way RX left it
                    if (hardwareConfigured)
                    {
                        if (Math.Abs(SampleRateMHz - prevSampleRateMHz) > 1e-9) SampleRateMHz = prevSampleRateMHz;
                        if (Math.Abs(FilterBandwidthMHz - prevFilterBandwidthMHz) > 1e-9) FilterBandwidthMHz = prevFilterBandwidthMHz;
                    }
                }

                if (lockTaken)
                {
                    if (hold != null)
                        hold.Dispose();
                    else
                        _virtualTxLock.Release();
                }

                if (lockTaken)
                    CompleteTxSession(sink, mode, targetFreq, validSteps, cancellationToken.IsCancellationRequested, error);

                // A transmission given up before it got the radio no longer waits to be mixed
                if (mine != null)
                {
                    lock (_pendingTx)
                        _pendingTx.Remove(mine);
                }
                // The ones carried along end as this one did
                foreach (var partner in joined)
                {
                    if (error != null)
                        partner.Fail(error);
                    else if (cancellationToken.IsCancellationRequested)
                        partner.Cancel();
                    else
                        partner.Complete();
                }
            }

            return this;
        }

        /// <summary>
        /// Where a transmission on this (main) pipeline should go instead, or null to send it here: set by
        /// <see cref="RadioPipelines"/> to another free radio's pipeline while this one's radio is busy.
        /// </summary>
        public Func<RadioRequest, RadioPipeline?>? TxRouter { get; set; }

        /// <summary>Raises <see cref="TransmissionCompleted"/> here for a transmission routed to another radio's pipeline.</summary>
        internal void ForwardTransmissionCompleted(TxSessionResult result)
        {
            try { TransmissionCompleted?.Invoke(result); }
            catch (Exception ex) { Console.WriteLine($"[RadioPipeline] A TransmissionCompleted handler failed: {ex.Message}"); }
        }

        /// <summary>
        /// Mix compatible transmissions waiting for this radio into one (on by default). Off, each waits its turn and goes
        /// out alone.
        /// </summary>
        public bool TxMixing { get; set; } = true;

        /// <summary>Most transmissions one mix carries.</summary>
        public const int MaxMixParts = 8;

        /// <summary>A transmission waiting for the radio that another may carry along in its mix.</summary>
        private sealed class PendingTx
        {
            private readonly CancellationTokenSource _claimed = new();
            private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public PendingTx(IReadOnlyList<TxSequenceStep> steps, double frequencyMHz, bool enableAmp, string description)
            {
                Steps = steps;
                FrequencyMHz = frequencyMHz;
                EnableAmp = enableAmp;
                Description = description;
            }

            public IReadOnlyList<TxSequenceStep> Steps { get; }
            public double FrequencyMHz { get; }
            public bool EnableAmp { get; }
            public string Description { get; }

            /// <summary>Cancelled when another transmission takes this one along: its own wait for the radio ends.</summary>
            public CancellationToken Claimed => _claimed.Token;

            public bool IsClaimed => _claimed.IsCancellationRequested;

            /// <summary>Ends when the mix carrying it has gone out (or failed, or was cancelled).</summary>
            public Task Done => _done.Task;

            public void Claim() => _claimed.Cancel();
            public void Complete() => _done.TrySetResult();
            public void Fail(Exception error) => _done.TrySetException(error);
            public void Cancel() => _done.TrySetCanceled();
        }

        // Transmissions waiting for this radio that could be mixed
        private readonly List<PendingTx> _pendingTx = new();

        private sealed record MixResult(TxSequenceStep Step, double CenterMHz, List<PendingTx> Joined);

        /// <summary>
        /// For <paramref name="leader"/>, which has the radio: the waiting transmissions it can carry along (same amplifier
        /// setting, all carriers within <see cref="TxMixer.MaxSpreadHz"/>, each short enough to render), rendered and mixed
        /// into one step around their common centre. The ones taken are claimed (their waits end), so they don't go out
        /// again. Null when none fits, or nothing renders.
        /// </summary>
        private MixResult? TakeMix(PendingTx leader, double sampleRateHz)
        {
            List<PendingTx> candidates;
            lock (_pendingTx)
            {
                candidates = new List<PendingTx>();
                double low = leader.FrequencyMHz, high = leader.FrequencyMHz;
                foreach (var p in _pendingTx)
                {
                    if (p.IsClaimed || p.EnableAmp != leader.EnableAmp || candidates.Count >= MaxMixParts - 1)
                        continue;
                    double newLow = Math.Min(low, p.FrequencyMHz), newHigh = Math.Max(high, p.FrequencyMHz);
                    if ((newHigh - newLow) * 1e6 > TxMixer.MaxSpreadHz(sampleRateHz))
                        continue;
                    low = newLow;
                    high = newHigh;
                    candidates.Add(p);
                }
            }
            if (candidates.Count == 0)
                return null;
            if (TxMixer.Render(leader.Steps, sampleRateHz) is not { } leaderIq)
                return null;

            // Rendering takes a moment: only those still waiting afterwards are taken
            var rendered = candidates.Select(p => (Pending: p, Iq: TxMixer.Render(p.Steps, sampleRateHz))).Where(x => x.Iq != null).ToList();
            var joined = new List<(PendingTx Pending, byte[] Iq)>();
            lock (_pendingTx)
            {
                foreach (var (p, iq) in rendered)
                {
                    if (!_pendingTx.Remove(p))
                        continue; // gave up waiting meanwhile
                    p.Claim();
                    joined.Add((p, iq!));
                }
            }
            if (joined.Count == 0)
                return null;
            double center = TxMixer.CenterMHz(new[] { leader.FrequencyMHz }.Concat(joined.Select(j => j.Pending.FrequencyMHz)));
            var parts = new List<(byte[] Iq, double OffsetHz)> { (leaderIq, (leader.FrequencyMHz - center) * 1e6) };
            parts.AddRange(joined.Select(j => (j.Iq, (j.Pending.FrequencyMHz - center) * 1e6)));
            var step = new TxSequenceStep
            {
                StepType = TxSequenceStepType.Signal,
                RawIqBytes = TxMixer.Mix(parts, sampleRateHz),
                Repeats = 1,
                FrequencyMHz = center,
                Label = $"mix of {parts.Count}",
            };
            return new MixResult(step, center, joined.Select(j => j.Pending).ToList());
        }

        private void CompleteTxSession(ITxSink sink, TxOutputMode mode, double frequencyMHz, IReadOnlyList<TxSequenceStep> steps, bool cancelled, Exception? error)
        {
            var result = new TxSessionResult
            {
                SinkName = sink.Name,
                Mode = mode,
                CenterFrequencyMHz = frequencyMHz,
                FilePaths = sink.OutputFiles.ToArray(),
                Stats = sink.Stats,
                Cancelled = cancelled,
                Error = error
            };

            // Not streaming live: show the whole loopback session in the oscilloscope, as received through the channel model
            if (sink is LoopbackTxSink loopback && !TxLoopback.HasConsumer)
            {
                try
                {
                    byte[] iq = loopback.CapturedIq;
                    if (iq.Length > 0)
                    {
                        string labels = string.Join(", ", steps
                            .Where(s => s.StepType == TxSequenceStepType.Signal)
                            .Select((s, i) => !string.IsNullOrWhiteSpace(s.Label) ? s.Label : $"Step {i + 1}")
                            .Distinct()
                            .Take(3));
                        LoadAndProcessRawBuffer(iq, $"Loopback TX ({labels})", CloneDsoSettings(TxSampleRateMHz, LoopbackDecimationFactor()));
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[TX Loopback] DSP error: {ex.Message}");
                }
            }

            LastTxSession = result;
            try { TransmissionCompleted?.Invoke(result); }
            catch (Exception ex) { Console.WriteLine($"[TX] TransmissionCompleted handler error: {ex.Message}"); }
        }

        private int LoopbackDecimationFactor() => DsoSettings.DecimationFactor > 1 ? DsoSettings.DecimationFactor : 16;
        #endregion

        #region Legacy Pipeline Compatibility
        public async Task<RadioPipeline> ReceiveCode()
        {
            if (device == null && !TryConnectHardware())
            {
                Console.WriteLine("No HackRF connected.");
                return this;
            }

            RadioHold? hold = null;
            try
            {
                hold = await HoldRadioAsync(InteractiveRequest("Console receive"), CancellationToken.None);

                SampleRateMHz = 8;
                FilterBandwidthMHz = 1.75;
                _AMPEnable = false;

                using var rxStream = RequireDevice().StartRx(enableAmp: false);
                byte[] buffer = new byte[500_000 * 2];

                while (!Console.KeyAvailable)
                {
                    rxStream.Read(buffer); // blocks until the buffer is full

                    var frame = FrameProcessor.ProcessFrame(buffer, DsoSettings, "Console RX");
                    foreach (var pkt in frame.Analysis.DecodedPackets)
                    {
                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine($"[{pkt.ProtocolName}] Hex: {pkt.Hex} | Bin: {pkt.Binary} | T0={pkt.MeasuredTeShortUs}us T1={pkt.MeasuredTeLongUs}us");
                        Console.ResetColor();
                    }
                }
            }
            catch (Exception ex)
            {
                DisconnectHardware($"ReceiveCode error: {ex.Message}");
            }
            finally
            {
                // CRITICAL HARDWARE SAFETY: Always disable front-end RF amplifier immediately
                // after RX streaming stops to protect the amplifier and prevent thermal burnout.
                var hw = device;
                if (hw != null)
                {
                    try { hw.AMPEnable = false; } catch { }
                }
                _AMPEnable = false;
                hold?.Dispose();
            }
            return this;
        }

        public async IAsyncEnumerable<byte[]> GetRawIqStreamAsync([EnumeratorCancellation] CancellationToken cancellationToken, long buffer_size = 1_000_000)
        {
            if (device == null && !TryConnectHardware())
                yield break;

            RadioHold? hold = null;
            try
            {
                hold = await HoldRadioAsync(InteractiveRequest("Raw IQ stream"), cancellationToken);

                long bufferSize = buffer_size * 2;
                RawBuffer = new byte[bufferSize];
                await WaitFinishStreaming();
                IRadioRxStream? rxStream = null;
                IRadioDevice? rawRadio = null;
                try
                {
                    rxStream = (rawRadio = RequireDevice()).StartRx(enableAmp: false);
                    _AMPEnable = false;
                }
                catch (Exception ex)
                {
                    DisconnectHardware($"Raw stream setup error: {ex.Message}");
                }

                if (rxStream != null)
                {
                    try
                    {
                        while (!cancellationToken.IsCancellationRequested)
                        {
                            bool readSuccess = false;
                            try
                            {
                                var stream = rxStream;
                                var target = RawBuffer;
                                await Task.Run(() => stream.Read(target), cancellationToken);
                                readSuccess = true;
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                            catch (Exception ex)
                            {
                                DisconnectHardware($"Raw stream error: {ex.Message}", rawRadio);
                                break;
                            }

                            if (!readSuccess) break;
                            ConvertToIQ();
                            yield return RawBuffer;
                        }
                    }
                    finally
                    {
                        try { rxStream.Dispose(); } catch { }
                    }
                }
            }
            finally
            {
                // CRITICAL HARDWARE SAFETY: Always disable front-end RF amplifier immediately
                // after RX streaming stops to protect the amplifier and prevent thermal burnout.
                var hw = device;
                if (hw != null)
                {
                    try { hw.AMPEnable = false; } catch { }
                }
                _AMPEnable = false;
                hold?.Dispose();
            }
        }

        private Complex[] ConvertToIQ()
        {
            iqSamples = new Complex[RawBuffer.Length / 2];
            for (int i = 0; i < iqSamples.Length; i++)
                iqSamples[i] = new Complex((sbyte)RawBuffer[2 * i], (sbyte)RawBuffer[2 * i + 1]);
            foreach (var pipeline in signalPipelines.Values)
                pipeline.NeedsUpdate = true;
            return iqSamples;
        }

        private readonly Dictionary<int, SignalPipeline> signalPipelines = new();
        public SignalPipeline UseSignal(int Signal)
        {
            if (!signalPipelines.ContainsKey(Signal))
                signalPipelines.Add(Signal, new SignalPipeline(this));
            if (signalPipelines[Signal].NeedsUpdate)
            {
                signalPipelines[Signal].IqSamples = (Complex[])iqSamples.Clone();
                signalPipelines[Signal].ResetSampleRate();
                signalPipelines[Signal].NeedsUpdate = false;
            }
            return signalPipelines[Signal];
        }

        public SignalPipeline GenerateBasebandTone(double amplitude)
        {
            var signalPipeline = new SignalPipeline(this);
            for (int n = 0; n < NumSamples; n++)
                signalPipeline.IqSamples[n] = new Complex(amplitude, 0);
            return signalPipeline;
        }

        public SignalPipeline GenerateRfTone(double targetRfFrequencyMHz, double amplitude)
        {
            var signalPipeline = new SignalPipeline(this);
            double basebandFrequencyHz = targetRfFrequencyMHz * 1e6 - CenterFrequencyMHz * 1e6;
            double angularFrequencyPerSample = 2.0 * Math.PI * basebandFrequencyHz / (SampleRateMHz * 1e6);

            for (int n = 0; n < NumSamples; n++)
            {
                double phase = angularFrequencyPerSample * n;
                signalPipeline.IqSamples[n] = new Complex(amplitude * Math.Cos(phase), amplitude * Math.Sin(phase));
            }
            return signalPipeline;
        }
        #endregion

        async Task WaitFinishStreaming()
        {
            try
            {
                using var cts = new CancellationTokenSource(1500);
                while (device is { } dev && dev.IsStreaming)
                {
                    await Task.Delay(25, cts.Token);
                }
            }
            catch
            {
                // Timeout or device disconnected while waiting for stream stop
            }
            await Task.Delay(50); // Allow libusb native transfer structures to fully settle
        }

        public void Dispose()
        {
            if (Recorder.IsRecording)
            {
                try { Recorder.CancelAndDiscardAsync().GetAwaiter().GetResult(); } catch { }
            }
            try
            {
                if (Interlocked.Exchange(ref device, null) is { } dev)
                {
                    SignalRadioChanged();
                    if (_boundRadioId != null)
                    {
                        // A pipeline for one radio only borrowed it: hand it back to the registry, still open
                        try { dev.AMPEnable = false; } catch { }
                        _registry.FindByDevice(dev)?.Release();
                    }
                    else if (!_registry.Remove(dev))
                    {
                        dev.Dispose();
                    }
                }
            }
            catch { }
            if (_ownsScheduler)
                _scheduler.Dispose();
            if (_ownsRegistry)
                _registry.Dispose();
        }
    }
}
