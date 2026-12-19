using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Dsp;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    /// <summary>
    /// A radio on a remote probe (a phone with the HackRF), driven over the probe link: a WebSocket the phone opened
    /// to this desktop (<see cref="Accept"/>), or TCP to the phone's LAN listener (<see cref="Connect"/>). To the
    /// pipeline it is an <see cref="IRadioDevice"/> like a local HackRF, and an <see cref="IChannelizingRadio"/>: it
    /// receives only the channel the probe filters on the phone, plus the probe's wideband spectrum, so the network
    /// carries the channel rate rather than the full sample rate. It transmits on the probe's radio
    /// (<see cref="StartTx"/>, when the probe app supports it: <see cref="SupportsTransmit"/>), with the samples
    /// deflated and buffered on the phone. The frequency sweep runs and is assembled on the phone
    /// (<see cref="StartProbeSweep"/>, when <see cref="SupportsProbeSweep"/>); the raw firmware sweep
    /// (<see cref="SupportsSweep"/>) can't cross the link.
    /// <para>
    /// Setters wait for the probe's answer (a few ms on a LAN) so failures surface as they do for a local radio:
    /// a value the radio refuses throws <see cref="ArgumentOutOfRangeException"/>, anything else, including a lost
    /// connection, throws <see cref="IOException"/>.
    /// </para>
    /// </summary>
    public sealed class RemoteProbeRadio : IRadioDevice, IChannelizingRadio, IPackingRadio, RadioSignal.Adsb.IAdsbRadio
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

        private readonly ProbeConnection _connection;
        private readonly ConcurrentDictionary<uint, TaskCompletionSource<(ProbeStatus, string)>> _pending = new();
        private readonly Thread _reader;
        private readonly object _rxGate = new();
        private RemoteRxStream? _rx;
        private RemotePackedStream? _packed;
        private volatile RemoteTxStream? _tx;
        private ProbeSweepStream? _sweep;
        private RemoteAdsbStream? _adsb;
        private uint _nextId;
        private double _sampleRateMHz = 10.0;
        private (double OffsetHz, double BandwidthHz, int Decimation)? _channelSent;
        private volatile Exception? _failure;
        private volatile bool _disposed;

        /// <summary>The probe's answers about an update over this link (<see cref="ProbeUpdateClient"/>), for the one update at a time.</summary>
        private readonly System.Threading.Channels.Channel<(ProbeMessageType Type, byte[] Body)> _updateInbox =
            System.Threading.Channels.Channel.CreateUnbounded<(ProbeMessageType, byte[])>(new() { SingleReader = true });

        private readonly SemaphoreSlim _updateGate = new(1, 1);

        private readonly SemaphoreSlim _setupGate = new(1, 1);
        private volatile TaskCompletionSource<byte[]>? _setupReply;
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private RemoteProbeRadio(ProbeConnection connection, string remoteName, string remoteDescription, bool sweep, bool transmit)
        {
            _connection = connection;
            Name = $"{remoteName} (probe)";
            Description = $"{remoteDescription} via probe {connection.RemoteEndPoint}";
            SupportsSweep = sweep;
            SupportsTransmit = transmit;
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "Probe link reader" };
            _reader.Start();
        }

        /// <summary>
        /// Dials a probe's LAN listener (<see cref="ProbeServer"/>) and completes the handshake. Throws
        /// <see cref="IOException"/> (or a <see cref="SocketException"/>) when the probe cannot be reached or does not
        /// speak this protocol version.
        /// </summary>
        public static RemoteProbeRadio Connect(string host, int port = ProbeProtocol.DefaultPort, TimeSpan? timeout = null)
        {
            var limit = timeout ?? TimeSpan.FromSeconds(5);
            var socket = OpenSocket(host, port, limit);
            return Handshake(new ProbeConnection(socket), $"{host}:{port}", limit);
        }

        /// <summary>
        /// Dials a paired phone's LAN listener (<see cref="ProbeServer"/> with an identity): the paired LAN handshake
        /// (<see cref="ProbeLanSecurity"/>), then the probe handshake over the encrypted link. <see cref="DeviceId"/>
        /// says which phone answered. Throws <see cref="ProbeLanException"/> when the pairing check fails (the phone
        /// isn't paired with this desktop, or the keys differ), <see cref="IOException"/> or
        /// <see cref="SocketException"/> when nothing usable answers.
        /// </summary>
        /// <param name="serverId">This desktop's id (<see cref="ProbeDeviceRegistry.ServerId"/>).</param>
        /// <param name="lanKeyFor">A paired phone's LAN key by device id, or null for one this desktop doesn't know.</param>
        /// <param name="serverName">This desktop's name, which an unpaired phone shows when it offers to pair.</param>
        public static RemoteProbeRadio ConnectLan(string host, int port, string serverId, Func<string, string?> lanKeyFor, TimeSpan? timeout = null,
            string serverName = "")
        {
            var limit = timeout ?? TimeSpan.FromSeconds(5);
            var (link, deviceId) = DialLan(host, port, serverId, lanKeyFor, limit, serverName, ProbeMessageType.LanHello);
            var radio = Handshake(new ProbeConnection(link), $"{host}:{port}", limit);
            radio.DeviceId = deviceId;
            return radio;
        }

        /// <summary>The paired LAN handshake on a new connection, bounded by <paramref name="limit"/>: the sealed link and who answered.</summary>
        internal static (IProbeFrameLink Link, string DeviceId) DialLan(string host, int port, string serverId, Func<string, string?> lanKeyFor,
            TimeSpan limit, string serverName, ProbeMessageType helloType)
        {
            string who = $"{host}:{port}";
            var raw = new SocketFrameLink(OpenSocket(host, port, limit));
            int outcome = 0; // 0 = waiting, 1 = done, 2 = timed out (the timer closed the connection)
            IProbeFrameLink link;
            string deviceId;
            using (new Timer(_ =>
            {
                if (Interlocked.CompareExchange(ref outcome, 2, 0) == 0)
                    raw.Dispose();
            }, null, limit, Timeout.InfiniteTimeSpan))
            {
                try
                {
                    (link, deviceId, _) = ProbeLanSecurity.Dial(raw, serverId, serverName, lanKeyFor, helloType);
                    if (Interlocked.CompareExchange(ref outcome, 1, 0) != 0)
                        throw new ObjectDisposedException(nameof(SocketFrameLink));
                }
                catch (Exception ex)
                {
                    raw.Dispose();
                    if (ex is ProbeLanException)
                        throw;
                    if (Volatile.Read(ref outcome) == 2)
                        throw new IOException($"No answer from a probe at {who} within {limit.TotalSeconds:0} s.", ex);
                    if (ex is EndOfStreamException or SocketException or ObjectDisposedException)
                        throw new IOException(helloType == ProbeMessageType.LanUpdateHello
                            ? $"{who} closed the connection: it doesn't take updates over the LAN. A phone updates through its app store or APK; a Linux probe older than LAN updates needs the current build once (flash the new probe image, or run install-pi.sh)."
                            : $"{who} closed the connection during the LAN handshake (an older probe app, or not a probe).", ex);
                    throw;
                }
            }
            return (link, deviceId);
        }

        internal static Socket OpenSocket(string host, int port, TimeSpan limit)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                using var cts = new CancellationTokenSource(limit);
                socket.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
                return socket;
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw new IOException($"No answer from a probe at {host}:{port} within {limit.TotalSeconds:0} s.");
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        /// <summary>The paired phone on the other end (set for LAN links and for phones that dialed in), or null.</summary>
        public string? DeviceId { get; internal set; }

        public RadioSignal.Radios.RadioKind Kind => RadioSignal.Radios.RadioKind.Probe;

        /// <summary>
        /// Which of the probe's radios this link carries (0 = the first): a probe with a HackRF and an RTL-SDR runs a link
        /// for each, and each is a radio of its own here.
        /// </summary>
        public int RadioIndex { get; private init; }

        /// <summary>How many radios (links) the probe serves (1 for a probe too old to say).</summary>
        public int RadioCount { get; private init; } = 1;

        /// <summary>What the probe said it is in its hello (platform, version, what it can do); null for a probe too old to say.</summary>
        public ProbeAbout? About { get; private init; }

        /// <summary>
        /// The probe takes software updates over this link (it said so in its hello), and the link is up: however it
        /// runs, so a probe behind NAT that dials in updates as well as one the desktop dials.
        /// </summary>
        public bool CanUpdateOverLink => About is { CanUpdate: true } && _failure == null && !_disposed;

        /// <summary>The probe's Wi-Fi can be set over this link (it said so in its hello), and the link is up.</summary>
        public bool CanSetUpOverLink => About is { CanConfigureWifi: true } && _failure == null && !_disposed;

        /// <summary>
        /// Sends one setup frame over this link and returns the probe's answer: the exchange a
        /// <see cref="ProbeSetupClient"/> runs on, as Bluetooth setup does. One at a time. Throws
        /// <see cref="ProbeSetupException"/> when the link fails or the probe doesn't answer in time.
        /// </summary>
        public async Task<byte[]> SetupExchangeAsync(byte[] frame, CancellationToken cancellationToken)
        {
            if (!CanSetUpOverLink)
                throw new ProbeSetupException(About is { CanConfigureWifi: true } ? "The probe's link is closed." : "This probe's Wi-Fi can't be set over its link.");
            await _setupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                _setupReply = reply;
                try
                {
                    _connection.Send(ProbeMessageType.SetupRequest, null, frame);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or WebSocketException)
                {
                    throw new ProbeSetupException($"The probe link was lost: {ex.Message}");
                }
                if (_failure != null || _disposed)
                    reply.TrySetException(new IOException("The probe link closed."));
                // A Wi-Fi scan takes up to 15 s on the probe
                return await reply.Task.WaitAsync(TimeSpan.FromSeconds(40), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new ProbeSetupException("The probe didn't answer over its link.");
            }
            catch (IOException ex)
            {
                throw new ProbeSetupException(ex.Message);
            }
            finally
            {
                _setupReply = null;
                _setupGate.Release();
            }
        }

        /// <summary>Lends this link to one update conversation at a time (<see cref="ProbeUpdateClient"/>).</summary>
        internal T UseUpdateChannel<T>(Func<IProbeUpdateChannel, T> use)
        {
            if (!CanUpdateOverLink)
                throw new IOException(About is { CanUpdate: true } ? "The probe's link is closed." : "This probe doesn't take updates over its link.");
            if (!_updateGate.Wait(TimeSpan.FromSeconds(10)))
                throw new IOException("Another update is talking to this probe.");
            try
            {
                // Answers to a conversation that was given up on
                while (_updateInbox.Reader.TryRead(out _)) { }
                return use(new LinkUpdateChannel(this));
            }
            finally
            {
                _updateGate.Release();
            }
        }

        private sealed class LinkUpdateChannel(RemoteProbeRadio owner) : IProbeUpdateChannel
        {
            public void Send(ProbeMessageType type, ReadOnlySpan<byte> body)
            {
                try
                {
                    owner._connection.Send(type, null, body);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException or WebSocketException)
                {
                    throw new IOException($"The probe link was lost: {ex.Message}", ex);
                }
            }

            public (ProbeMessageType Type, byte[] Body) Receive(TimeSpan limit, CancellationToken cancellationToken)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(limit);
                try
                {
                    return owner._updateInbox.Reader.ReadAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException($"The probe didn't answer within {limit.TotalSeconds:0} s.");
                }
                catch (System.Threading.Channels.ChannelClosedException ex)
                {
                    throw new IOException($"The probe link was lost: {ex.InnerException?.Message ?? ex.Message}", ex);
                }
            }
        }

        /// <summary>
        /// False while no radio is plugged in behind this link: it only shows the probe online (battery, updates), and
        /// isn't a radio for any tool. Changes while the link stays up (<see cref="RadioChanged"/>) when the probe's
        /// radio is unplugged or one is plugged in.
        /// </summary>
        public bool HasRadio { get; private set; } = true;

        /// <summary>
        /// Raised on the link's reader thread when the probe says its radio changed behind this link (unplugged, or one
        /// plugged in): <see cref="HasRadio"/>, <see cref="Name"/> and the capabilities are the new radio's, and any
        /// stream on the old one has ended.
        /// </summary>
        public event Action? RadioChanged;

        private long _probeEndedStreamAt; // Stopwatch ticks; 0: never

        /// <summary>
        /// True for a little while after the probe itself ended a stream: its radio stopped, was unplugged or changed.
        /// The probe answered, so the link is fine: closing it for that stream's error would only make the probe redial.
        /// </summary>
        public bool ProbeEndedStreamRecently
        {
            get
            {
                long at = Interlocked.Read(ref _probeEndedStreamAt);
                return at != 0 && Stopwatch.GetElapsedTime(at) < TimeSpan.FromSeconds(15);
            }
        }

        /// <summary>
        /// Ends this desktop's streams on the probe's radio (their readers get an <see cref="IOException"/> and stop
        /// them as usual), leaving the link up: the main pipeline switched to another radio.
        /// </summary>
        public void EndStreams(string reason)
        {
            var gone = new IOException(reason);
            _rx?.End(gone);
            _packed?.End(gone);
            _adsb?.End(gone);
            _sweep?.End(gone);
            _tx?.Fail(gone);
        }

        private void NoteProbeEndedStream() => Interlocked.Exchange(ref _probeEndedStreamAt, Stopwatch.GetTimestamp());

        /// <summary>The paired phone for the first radio (as before); the phone and the radio's number for the others.</summary>
        string? IRadioDevice.Serial => DeviceId == null ? null : RadioIndex == 0 ? DeviceId : $"{DeviceId}#{RadioIndex + 1}";

        /// <summary>The radio plugged into the probe: HackRF for probes too old to say.</summary>
        public RadioSignal.Radios.RadioKind RemoteRadioKind { get; private set; } = RadioSignal.Radios.RadioKind.HackRf;

        /// <summary>What the probe said its radio can do, or null for a probe too old to say (then a HackRF is assumed).</summary>
        internal RadioSignal.Radios.RadioCapabilities? RemoteCapabilities { get; private set; }

        /// <summary>
        /// The probe radio's tuning range and sample rates (a HackRF's for an older probe), with what the link itself
        /// can carry: channelizing, packing, and transmit and sweep only when the probe offers them over the link.
        /// </summary>
        public RadioSignal.Radios.RadioCapabilities Capabilities
        {
            get
            {
                var radio = RemoteCapabilities ?? RadioSignal.Radios.RadioCapabilities.HackRf;
                return radio with
                {
                    Transmit = SupportsTransmit ? radio.Transmit : null,
                    CanSweep = SupportsSweep,
                    IsChannelizing = true,
                    CanPackBand = SupportsPacking,
                };
            }
        }

        /// <summary>
        /// Takes a WebSocket a probe opened to the desktop (<see cref="ProbeUplink"/>; the desktop accepted it at
        /// <see cref="ProbeProtocol.StreamPath"/>) and completes the handshake. The radio owns the socket from here.
        /// Throws <see cref="IOException"/> when the other end is not a probe speaking this protocol version.
        /// </summary>
        public static RemoteProbeRadio Accept(WebSocket socket, string remoteEndPoint, TimeSpan? timeout = null) =>
            Handshake(new ProbeConnection(socket, remoteEndPoint), remoteEndPoint, timeout ?? TimeSpan.FromSeconds(10));

        /// <summary>Sends the hello and reads the probe's; disposes the connection on any failure.</summary>
        private static RemoteProbeRadio Handshake(ProbeConnection connection, string who, TimeSpan limit)
        {
            // 0 = waiting, 1 = answered, 2 = timed out (the timer closed the connection, ending the blocked Receive)
            int outcome = 0;
            using var timer = new Timer(_ =>
            {
                if (Interlocked.CompareExchange(ref outcome, 2, 0) == 0)
                    connection.Dispose();
            }, null, limit, Timeout.InfiniteTimeSpan);
            try
            {
                connection.Send(ProbeMessageType.ClientHello, w =>
                {
                    w.Write(ProbeProtocol.Magic);
                    w.Write(ProbeProtocol.Version);
                });
                var (type, body) = connection.Receive();
                if (Interlocked.CompareExchange(ref outcome, 1, 0) != 0)
                    throw new ObjectDisposedException(nameof(ProbeConnection));
                var span = (ReadOnlySpan<byte>)body;
                if (type != ProbeMessageType.ServerHello || span.Length < 6 || BinaryPrimitives.ReadUInt32LittleEndian(span) != ProbeProtocol.Magic)
                    throw new IOException($"{who} is not a RadioSignal probe.");
                ushort version = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4));
                if (version != ProbeProtocol.Version)
                    throw new IOException($"The probe speaks protocol version {version}; this desktop speaks {ProbeProtocol.Version}. Update the older side.");
                span = span.Slice(6);
                string name = ProbeProtocol.ReadString(ref span);
                string description = ProbeProtocol.ReadString(ref span);
                bool sweep = span[0] != 0;
                bool outbox = span.Length > 2 && span[2] != 0; // older probes send no outbox flag
                bool packing = span.Length > 3 && span[3] != 0; // nor a packing flag
                // The legacy transmit flag (span[1]) is always 0; probes that transmit over the link say so here
                bool transmit = span.Length > 4 && span[4] != 0;
                // Likewise the legacy sweep flag (span[0]); probes that sweep and assemble on the phone say so here
                bool probeSweep = span.Length > 5 && span[5] != 0;
                bool adsb = span.Length > 6 && span[6] != 0;
                bool packedAudio = span.Length > 7 && span[7] != 0;
                // Newer probes say which radio they have; older ones all have a HackRF
                var radio = span.Length > 8 ? ProbeProtocol.ReadRadioCapabilities(span.Slice(8)) : null;
                // Probes with several radios say which this link carries; older ones have one
                int at = 8 + ProbeProtocol.RadioCapabilitiesBytes;
                bool counted = radio != null && span.Length >= at + 2 && span[at + 1] >= 1 && span[at] < span[at + 1];
                // "Of 0": no radio is plugged in behind this link; then how many links the probe has (absent: 1)
                bool none = radio != null && span.Length >= at + 2 && span[at + 1] == 0;
                int links = none && span.Length >= at + 3 && span[at + 2] > span[at] ? span[at + 2] : 1;
                int radioIndex = counted || none && span[at] < links ? span[at] : 0;
                int radioCount = counted ? span[at + 1] : none ? links : 1;
                // What the probe is, after the radio count (and the link count, with no radio)
                var about = counted || none ? ProbeProtocol.ReadAbout(span.Slice(Math.Min(span.Length, at + (none ? 3 : 2)))) : null;
                return new RemoteProbeRadio(connection, name, description, sweep, transmit)
                {
                    SupportsOutbox = outbox,
                    SupportsPacking = packing,
                    SupportsProbeSweep = probeSweep,
                    SupportsAdsb = adsb,
                    SupportsPackedAudio = packedAudio,
                    RemoteRadioKind = radio?.Kind ?? RadioSignal.Radios.RadioKind.HackRf,
                    RemoteCapabilities = radio?.Capabilities,
                    RadioIndex = radioIndex,
                    RadioCount = radioCount,
                    HasRadio = !none,
                    About = about,
                };
            }
            catch (Exception ex)
            {
                connection.Dispose();
                if (Volatile.Read(ref outcome) == 2)
                    throw new IOException($"No answer from a probe at {who} within {limit.TotalSeconds:0} s.", ex);
                if (ex is EndOfStreamException or SocketException)
                    throw new IOException($"{who} closed the connection during the probe handshake.", ex);
                throw;
            }
        }

        /// <summary>
        /// The probe's radio changed behind this link (<see cref="ProbeMessageType.RadioChanged"/>): take on the new
        /// radio, end the streams that ran on the old one, and raise <see cref="RadioChanged"/> off the reader thread
        /// (whoever handles it may make requests over this link, whose answers this thread reads).
        /// </summary>
        private void AcceptRadioChanged(byte[] body)
        {
            try
            {
                var span = (ReadOnlySpan<byte>)body;
                string name = ProbeProtocol.ReadString(ref span);
                string description = ProbeProtocol.ReadString(ref span);
                if (span.Length < 2 + ProbeProtocol.RadioCapabilitiesBytes + 3)
                    return;
                bool transmit = span[0] != 0, sweep = span[1] != 0;
                var radio = ProbeProtocol.ReadRadioCapabilities(span.Slice(2));
                bool hasRadio = span[2 + ProbeProtocol.RadioCapabilitiesBytes + 2] != 0;
                Name = $"{name} (probe)";
                Description = $"{description} via probe {_connection.RemoteEndPoint}";
                SupportsTransmit = transmit;
                SupportsProbeSweep = sweep;
                if (radio is { } r)
                {
                    RemoteRadioKind = r.Kind;
                    RemoteCapabilities = r.Capabilities;
                }
                HasRadio = hasRadio;
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
            {
                return; // malformed: keep the radio as it was
            }
            NoteProbeEndedStream();
            var gone = new IOException(HasRadio ? "The probe's radio changed." : "The probe's radio was unplugged.");
            _rx?.End(gone);
            _packed?.End(gone);
            _adsb?.End(gone);
            _sweep?.End(gone);
            _tx?.Fail(gone);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { RadioChanged?.Invoke(); }
                catch (Exception ex) { Console.WriteLine($"[Probe] Radio change: {ex.Message}"); }
            });
        }

        /// <summary>Completes when the link ends: lost, closed by the probe, or this radio disposed.</summary>
        public Task Closed => _closed.Task;

        /// <summary>The probe's address as this desktop sees it.</summary>
        public string RemoteEndPoint => _connection.RemoteEndPoint;

        /// <summary>Bytes this desktop has sent over the link, framing included (TX samples are most of it).</summary>
        internal long LinkBytesSent => _connection.BytesSent;

        public string Name { get; private set; }

        public string Description { get; private set; }

        public bool SupportsSweep { get; }

        public bool SupportsTransmit { get; private set; }

        public double CarrierFrequencyMHz
        {
            set
            {
                Call(ProbeOp.SetCarrierMHz, value);
                Volatile.Write(ref _tunedMHz, value);
            }
        }

        private double _tunedMHz = double.NaN;

        public double? TunedFrequencyMHz { get { double f = Volatile.Read(ref _tunedMHz); return double.IsNaN(f) ? null : f; } }

        public double SampleFrequencyMHz
        {
            get => Volatile.Read(ref _sampleRateMHz);
            set
            {
                Call(ProbeOp.SetSampleRateMHz, value);
                Volatile.Write(ref _sampleRateMHz, value);
            }
        }

        public double FilterBandwidthMHz { set => Call(ProbeOp.SetFilterBandwidthMHz, value); }

        public double LNAGainDb { set => Call(ProbeOp.SetLnaDb, value); }

        public double VGAGainDb { set => Call(ProbeOp.SetVgaDb, value); }

        public double TXVGAGainDb { set => Call(ProbeOp.SetTxVgaDb, value); }

        public bool AMPEnable { set => Call(ProbeOp.SetAmp, c: value ? 1 : 0); }

        public bool IsStreaming => StreamBusy;

        /// <summary>Some stream holds the probe's radio (RX, packed RX, a sweep or a transmission): one at a time.</summary>
        private bool StreamBusy =>
            _rx is { Ended: false } || _packed is { Ended: false } || _sweep is { Ended: false } || _adsb is { Ended: false } || _tx != null;

        /// <summary>The probe decodes ADS-B on the phone (<see cref="StartAdsbRx"/>); false for an older probe app.</summary>
        public bool SupportsAdsb { get; private init; }

        /// <summary>Decodes 1090 MHz or 978 MHz UAT on the phone at the tuning already set, and streams the messages.</summary>
        public RadioSignal.Adsb.IAdsbStream StartAdsbRx(RadioSignal.Adsb.AdsbLinks link, bool enableAmp)
        {
            if (!SupportsAdsb)
                throw new NotSupportedException("This probe can't decode ADS-B: update the probe app.");
            RemoteAdsbStream stream;
            lock (_rxGate)
            {
                if (StreamBusy)
                    throw new InvalidOperationException("The probe is already streaming; stop the current stream first.");
                stream = new RemoteAdsbStream(this);
                _adsb = stream;
            }
            try
            {
                Call(ProbeOp.StartAdsbRx, c: (int)link | (enableAmp ? ProbeOpFlags.AdsbAmpFlag : 0));
            }
            catch
            {
                lock (_rxGate)
                {
                    if (_adsb == stream)
                        _adsb = null;
                }
                throw;
            }
            return stream;
        }

        /// <summary>Called by an ADS-B stream being disposed: stops it on the probe (best effort).</summary>
        private void StopAdsb(RemoteAdsbStream stream)
        {
            lock (_rxGate)
            {
                if (_adsb != stream)
                    return;
                _adsb = null;
            }
            if (_failure == null && !_disposed)
            {
                try { Call(ProbeOp.StopRx); } catch { }
            }
        }

        /// <summary>
        /// Batches of decoded messages from the probe, queued as they arrive. When the reader falls more than
        /// <see cref="CapacityBatches"/> behind, new batches are dropped and counted.
        /// </summary>
        private sealed class RemoteAdsbStream : RadioSignal.Adsb.IAdsbStream
        {
            /// <summary>~10 s of 50 ms batches.</summary>
            private const int CapacityBatches = 200;

            private readonly RemoteProbeRadio _owner;
            private readonly object _gate = new();
            private readonly Queue<RadioSignal.Adsb.AdsbBatch> _batches = new();
            private long _remoteDrops, _localDrops;
            private Exception? _endReason;
            private bool _disposed;

            public RemoteAdsbStream(RemoteProbeRadio owner) => _owner = owner;

            public bool Ended
            {
                get
                {
                    lock (_gate)
                        return _endReason != null || _disposed;
                }
            }

            public long DroppedTransfers => Interlocked.Read(ref _remoteDrops) + Interlocked.Read(ref _localDrops);

            public void Accept(byte[] body)
            {
                RadioSignal.Adsb.AdsbBatch batch;
                try { batch = RadioSignal.Adsb.AdsbBatchCodec.Decode(body); }
                catch { return; } // a malformed batch is lost, not fatal
                Interlocked.Exchange(ref _remoteDrops, batch.Dropped);
                lock (_gate)
                {
                    if (_disposed || _endReason != null)
                        return;
                    if (_batches.Count >= CapacityBatches)
                    {
                        _localDrops++;
                        return;
                    }
                    _batches.Enqueue(batch);
                    Monitor.PulseAll(_gate);
                }
            }

            public void End(Exception reason)
            {
                lock (_gate)
                {
                    _endReason ??= reason;
                    Monitor.PulseAll(_gate);
                }
            }

            public RadioSignal.Adsb.AdsbBatch Read()
            {
                lock (_gate)
                {
                    while (true)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (_batches.Count > 0)
                            return _batches.Dequeue();
                        if (_endReason != null)
                            throw _endReason as IOException ?? new IOException(_endReason.Message, _endReason);
                        Monitor.Wait(_gate);
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    _batches.Clear();
                    Monitor.PulseAll(_gate);
                }
                _owner.StopAdsb(this);
            }
        }

        public void SetChannel(double offsetHz, double bandwidthHz, int decimation)
        {
            var wanted = (offsetHz, bandwidthHz, decimation);
            if (_channelSent == wanted)
                return;
            Call(ProbeOp.SetChannel, offsetHz, bandwidthHz, decimation);
            _channelSent = wanted;
        }

        public IRadioRxStream StartRx(bool enableAmp)
        {
            RemoteRxStream rx;
            lock (_rxGate)
            {
                if (StreamBusy)
                    throw new InvalidOperationException("The probe is already streaming; stop the current stream first.");
                rx = new RemoteRxStream(this);
                _rx = rx;
            }
            try
            {
                Call(ProbeOp.StartRx, c: enableAmp ? 1 : 0);
            }
            catch
            {
                lock (_rxGate)
                {
                    if (_rx == rx)
                        _rx = null;
                }
                throw;
            }
            return rx;
        }

        /// <summary>The probe packs its band on the phone (<see cref="StartPackedRx"/>); false for an older probe app.</summary>
        public bool SupportsPacking { get; private init; }

        /// <summary>
        /// The probe can also demodulate the packed channels and send their audio as Opus
        /// (<see cref="IPackedRxStream.SupportsAudio"/>); false for an older probe app.
        /// </summary>
        public bool SupportsPackedAudio { get; private init; }

        public IPackedRxStream StartPackedRx(int fftSize, bool enableAmp)
        {
            if (!SupportsPacking)
                throw new NotSupportedException("This probe can't pack the band: update the probe app.");
            RemotePackedStream stream;
            lock (_rxGate)
            {
                if (StreamBusy)
                    throw new InvalidOperationException("The probe is already streaming; stop the current stream first.");
                stream = new RemotePackedStream(this);
                _packed = stream;
            }
            try
            {
                Call(ProbeOp.StartPackedRx, fftSize, c: enableAmp ? 1 : 0);
            }
            catch
            {
                lock (_rxGate)
                {
                    if (_packed == stream)
                        _packed = null;
                }
                throw;
            }
            return stream;
        }

        /// <summary>Called by a packed stream being disposed: stops it on the probe (best effort).</summary>
        private void StopPacked(RemotePackedStream stream)
        {
            lock (_rxGate)
            {
                if (_packed != stream)
                    return;
                _packed = null;
            }
            if (_failure == null && !_disposed)
            {
                try { Call(ProbeOp.StopRx); } catch { }
            }
        }

        /// <summary>
        /// The raw firmware sweep (~105 Mbit/s of blocks) can't cross the link: a probe sweeps with
        /// <see cref="StartProbeSweep"/>, assembling the passes on the phone.
        /// </summary>
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) =>
            throw new NotSupportedException("A probe can't send the raw sweep: it assembles the sweep on the phone (StartProbeSweep).");

        /// <summary>The probe runs the frequency sweep and assembles it on the phone (<see cref="StartProbeSweep"/>).</summary>
        public bool SupportsProbeSweep { get; private set; }

        /// <summary>
        /// Starts the frequency sweep on the probe. The phone does the per-block FFTs and pass assembly and sends
        /// ~10 updates a second (display trace, peak candidates, each pass's burst events); the caller runs the hop
        /// analysis on the events. Stops nothing on this side: the caller must have stopped RX first. Disposing the
        /// stream stops the sweep. Returns the range and FFT size as the probe normalized them.
        /// </summary>
        internal ProbeSweepStream StartProbeSweep(double startMHz, double stopMHz, int fftSize, bool enableAmp)
        {
            if (!SupportsProbeSweep)
                throw new NotSupportedException("This probe can't sweep: update the probe app.");
            ProbeSweepStream sweep;
            lock (_rxGate)
            {
                if (StreamBusy)
                    throw new InvalidOperationException("The probe is already streaming; stop the current stream first.");
                sweep = new ProbeSweepStream(this);
                _sweep = sweep;
            }
            try
            {
                int c = (fftSize & 0xFFFF) | (enableAmp ? ProbeOpFlags.SweepAmpFlag : 0);
                string normalized = Call(ProbeOp.StartSweep, startMHz, stopMHz, c);
                var parts = normalized.Split(';');
                if (parts.Length >= 3 && int.TryParse(parts[0], out int s) && int.TryParse(parts[1], out int e) && int.TryParse(parts[2], out int f))
                    sweep.Range = (s, e, f);
            }
            catch
            {
                lock (_rxGate)
                {
                    if (_sweep == sweep)
                        _sweep = null;
                }
                throw;
            }
            return sweep;
        }

        /// <summary>Clears the probe sweep's max-hold (peaks, duty cycles); the hop analysis is the caller's to reset.</summary>
        internal void ResetProbeSweepMaxHold() => Call(ProbeOp.ResetSweepMaxHold);

        private void StopSweep(ProbeSweepStream sweep)
        {
            lock (_rxGate)
            {
                if (_sweep != sweep)
                    return;
                _sweep = null;
            }
            if (_failure == null && !_disposed)
            {
                try { Call(ProbeOp.StopRx); } catch { }
            }
        }

        /// <summary>
        /// The updates of a sweep running on the probe. The desktop takes them as it renders; if it falls behind, the
        /// pending update absorbs the next one (<see cref="ProbeSweepUpdate.MergeNewer"/>), so no pass's events are
        /// lost and the queue never grows.
        /// </summary>
        internal sealed class ProbeSweepStream : IDisposable
        {
            private readonly RemoteProbeRadio _owner;
            private readonly object _gate = new();
            private ProbeSweepUpdate? _pending;
            private Exception? _endReason;
            private bool _disposed;

            public ProbeSweepStream(RemoteProbeRadio owner) => _owner = owner;

            /// <summary>The range and FFT size the probe is sweeping, once it answered.</summary>
            public (int StartMHz, int StopMHz, int FftSize)? Range { get; set; }

            /// <summary>The sweep stopped: disposed, ended on the probe, or the link was lost.</summary>
            public bool Ended
            {
                get
                {
                    lock (_gate)
                        return _endReason != null || _disposed;
                }
            }

            public void Accept(byte[] body)
            {
                ProbeSweepUpdate update;
                try
                {
                    update = ProbeSweepUpdate.Read(body);
                }
                catch (InvalidDataException)
                {
                    return; // a malformed update: skip it rather than end the sweep
                }
                lock (_gate)
                {
                    if (_endReason != null || _disposed)
                        return;
                    _pending = _pending == null ? update : _pending.MergeNewer(update);
                    Monitor.PulseAll(_gate);
                }
            }

            public void End(Exception reason)
            {
                lock (_gate)
                {
                    _endReason ??= reason;
                    Monitor.PulseAll(_gate);
                }
            }

            /// <summary>
            /// Waits for the next update. Returns null when <paramref name="cancellationToken"/> fires; throws
            /// <see cref="IOException"/> once the sweep ended on the probe or the link was lost.
            /// </summary>
            public ProbeSweepUpdate? Take(CancellationToken cancellationToken)
            {
                lock (_gate)
                {
                    while (true)
                    {
                        if (_pending != null)
                        {
                            var update = _pending;
                            _pending = null;
                            return update;
                        }
                        if (_disposed)
                            throw new ObjectDisposedException(nameof(ProbeSweepStream));
                        if (_endReason != null)
                            throw new IOException(_endReason.Message, _endReason);
                        if (cancellationToken.IsCancellationRequested)
                            return null;
                        Monitor.Wait(_gate, 100);
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    _pending = null;
                    Monitor.PulseAll(_gate);
                }
                _owner.StopSweep(this);
            }
        }

        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz)
        {
            if (!SupportsTransmit)
                throw new NotSupportedException("This probe doesn't transmit over the link: update the probe app.");
            RemoteTxStream tx;
            lock (_rxGate)
            {
                if (StreamBusy)
                    throw new InvalidOperationException("The probe is already streaming; stop the current stream first.");
                tx = new RemoteTxStream(this, sampleRateMHz);
                _tx = tx;
            }
            try
            {
                Call(ProbeOp.StartTx, sampleRateMHz, RemoteTxStream.StartThresholdBytes, enableAmp ? 1 : 0);
            }
            catch
            {
                lock (_rxGate)
                {
                    if (_tx == tx)
                        _tx = null;
                }
                throw;
            }
            return tx;
        }

        /// <summary>Called by a TX stream being disposed: forgets it.</summary>
        private void EndTx(RemoteTxStream tx)
        {
            lock (_rxGate)
            {
                if (_tx == tx)
                    _tx = null;
            }
        }

        /// <summary>Called by a stream being disposed: stops it on the probe (best effort: the link may be gone).</summary>
        private void StopStream(RemoteRxStream rx)
        {
            lock (_rxGate)
            {
                if (_rx != rx)
                    return;
                _rx = null;
            }
            if (_failure == null && !_disposed)
            {
                try { Call(ProbeOp.StopRx); } catch { }
            }
        }

        /// <summary>The probe records full-rate captures into its outbox, uploaded to Captures later (<see cref="StartOutboxRecording"/>).</summary>
        public bool SupportsOutbox { get; private init; }

        /// <summary>Raised (on the link's reader thread) when the probe stopped the outbox recording itself: the reason.</summary>
        public event Action<string>? OutboxRecordingEnded;

        /// <summary>
        /// Starts recording the full-rate band on the probe, into its outbox (the link can't carry it live).
        /// Returns the recording's id. Throws <see cref="IOException"/> when the probe can't (its outbox is full).
        /// </summary>
        public string StartOutboxRecording(string requestedName)
        {
            if (!SupportsOutbox)
                throw new NotSupportedException("This probe doesn't record full-rate captures: update the probe app.");
            return Call(ProbeOp.StartRecording, text: requestedName ?? "");
        }

        /// <summary>Stops the outbox recording: staged for upload, or deleted with <paramref name="discard"/>. Returns (bytes, dropped bytes).</summary>
        public (long Bytes, long Dropped) StopOutboxRecording(bool discard = false) =>
            ParseCounts(Call(ProbeOp.StopRecording, c: discard ? 1 : 0));

        /// <summary>The recording in progress on the probe: bytes, bytes dropped (disk too slow), and its room; null when none.</summary>
        public (long Bytes, long Dropped, long Room)? OutboxRecordingStatus()
        {
            string message = Call(ProbeOp.RecordingStatus);
            if (message.Length == 0)
                return null;
            var parts = message.Split(';');
            return parts.Length >= 3 && long.TryParse(parts[0], out long bytes) && long.TryParse(parts[1], out long dropped) && long.TryParse(parts[2], out long room)
                ? (bytes, dropped, room)
                : null;
        }

        private static (long, long) ParseCounts(string message)
        {
            var parts = message.Split(';');
            return parts.Length >= 2 && long.TryParse(parts[0], out long a) && long.TryParse(parts[1], out long b) ? (a, b) : (0, 0);
        }

        /// <summary>
        /// Tells the probe this desktop revoked it, so it forgets the pairing at once instead of on its next link (which
        /// a headless probe may never get through). False when it couldn't be told (link down, or an older probe).
        /// </summary>
        public bool TellRevoked()
        {
            try
            {
                Call(ProbeOp.Revoked, timeout: TimeSpan.FromSeconds(3));
                return true;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ObjectDisposedException or ArgumentException)
            {
                return false;
            }
        }

        /// <summary>
        /// Gives the probe this radio's auto power-down setting (an RTL-SDR there is powered down after a while without
        /// a stream). False when it couldn't be told (link down, or an older probe, which keeps powering down).
        /// </summary>
        public bool TellPowerDownWhenIdle(bool on)
        {
            try
            {
                Call(ProbeOp.SetPowerDownWhenIdle, c: on ? 1 : 0, timeout: TimeSpan.FromSeconds(5));
                return true;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ObjectDisposedException or ArgumentException or TimeoutException)
            {
                return false;
            }
        }

        /// <summary>True while the probe reports its RTL-SDR powered down while idle.</summary>
        public bool IsRadioPoweredDown => DeviceStatus is { RadioPoweredDown: true };

        private string Call(ProbeOp op, double a = 0, double b = 0, int c = 0, string? text = null, TimeSpan? timeout = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failure is { } failure)
                throw new IOException($"The probe link is down: {failure.Message}", failure);

            uint id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<(ProbeStatus, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            try
            {
                _connection.Send(ProbeMessageType.Request, w =>
                {
                    w.Write(id);
                    w.Write((byte)op);
                    w.Write(a);
                    w.Write(b);
                    w.Write(c);
                    if (text != null)
                        ProbeProtocol.WriteString(w, text);
                });
                var limit = timeout ?? RequestTimeout;
                if (!tcs.Task.Wait(limit))
                    throw new IOException($"The probe did not answer {op} within {limit.TotalSeconds:0} s.");
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                throw new IOException($"The probe link is down: {ex.Message}", ex);
            }
            catch (AggregateException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }

            var (status, message) = tcs.Task.Result;
            switch (status)
            {
                case ProbeStatus.Ok:
                    return message;
                case ProbeStatus.OutOfRange:
                    throw new ArgumentOutOfRangeException(op.ToString(), message);
                case ProbeStatus.Unsupported:
                    throw new NotSupportedException(message);
                default:
                    throw new IOException($"Probe: {message}");
            }
        }

        private object? _deviceStatus; // boxed ProbeDeviceStatus: swapped whole across threads
        private long _bytesReceived;
        private readonly object _rateGate = new();
        private long _rateMarkBytes;
        private long _rateMarkTicks = Stopwatch.GetTimestamp();
        private double _receiveBytesPerSecond;

        /// <summary>
        /// The probe's battery and supply state as it last reported them; null until it does (older probe apps never
        /// do, nor older board probes).
        /// </summary>
        public ProbeDeviceStatus? DeviceStatus => _deviceStatus as ProbeDeviceStatus?;

        /// <summary>Raised (on the link's reader thread) when the phone reports its battery.</summary>
        public event Action? DeviceStatusChanged;

        /// <summary>Bytes received from the probe on this link so far, framing included.</summary>
        public long BytesReceived => Interlocked.Read(ref _bytesReceived);

        /// <summary>What the link carries from the probe now, bytes a second (over the last second or so; 0 when quiet).</summary>
        public double ReceiveBytesPerSecond
        {
            get
            {
                lock (_rateGate)
                {
                    // Nothing arrived for a while: the rate went to zero without a frame to say so
                    double quiet = Stopwatch.GetElapsedTime(_rateMarkTicks).TotalSeconds;
                    return quiet > 3 ? 0 : _receiveBytesPerSecond;
                }
            }
        }

        private void CountReceived(int bytes)
        {
            long total = Interlocked.Add(ref _bytesReceived, bytes);
            lock (_rateGate)
            {
                double elapsed = Stopwatch.GetElapsedTime(_rateMarkTicks).TotalSeconds;
                if (elapsed < 1)
                    return;
                _receiveBytesPerSecond = (total - _rateMarkBytes) / elapsed;
                _rateMarkBytes = total;
                _rateMarkTicks = Stopwatch.GetTimestamp();
            }
        }

        private void ReadLoop()
        {
            try
            {
                while (!_disposed)
                {
                    var (type, body) = _connection.Receive();
                    CountReceived(body.Length + ProbeProtocol.HeaderBytes);
                    switch (type)
                    {
                        case ProbeMessageType.DeviceStatus when ProbeProtocol.ReadDeviceStatus(body, DateTime.UtcNow) is { } deviceStatus:
                            _deviceStatus = deviceStatus;
                            try { DeviceStatusChanged?.Invoke(); } catch { }
                            break;
                        case ProbeMessageType.Response:
                        {
                            var span = (ReadOnlySpan<byte>)body;
                            uint id = BinaryPrimitives.ReadUInt32LittleEndian(span);
                            var status = (ProbeStatus)span[4];
                            span = span.Slice(5);
                            string message = ProbeProtocol.ReadString(ref span);
                            if (_pending.TryGetValue(id, out var tcs))
                                tcs.TrySetResult((status, message));
                            break;
                        }
                        case ProbeMessageType.Channel:
                            _rx?.AcceptChannelBlock(body);
                            break;
                        case ProbeMessageType.Spectrum:
                            _rx?.AcceptSpectrum(body);
                            break;
                        case ProbeMessageType.PackedBlock:
                            _packed?.Accept(body);
                            break;
                        case ProbeMessageType.PumpStatus:
                            if (_packed != null && ProbeSendQueue.DecodeStatus(body) is { } pump)
                                _packed.PumpStatus = pump;
                            break;
                        case ProbeMessageType.AdsbBatch:
                            _adsb?.Accept(body);
                            break;
                        case ProbeMessageType.RxEnded:
                        {
                            var span = (ReadOnlySpan<byte>)body;
                            string reason = ProbeProtocol.ReadString(ref span);
                            NoteProbeEndedStream();
                            _rx?.End(new IOException($"The probe's radio stopped: {reason}"));
                            _packed?.End(new IOException($"The probe's radio stopped: {reason}"));
                            _adsb?.End(new IOException($"The probe's radio stopped: {reason}"));
                            _sweep?.End(new IOException($"The probe's sweep stopped: {reason}"));
                            break;
                        }
                        case ProbeMessageType.TxStatus:
                            _tx?.AcceptStatus(body);
                            break;
                        case ProbeMessageType.TxEnded:
                        {
                            var span = (ReadOnlySpan<byte>)body;
                            string reason = ProbeProtocol.ReadString(ref span);
                            NoteProbeEndedStream();
                            _tx?.Fail(new IOException($"The probe's radio stopped transmitting: {reason}"));
                            break;
                        }
                        case ProbeMessageType.SweepUpdate:
                            _sweep?.Accept(body);
                            break;
                        case ProbeMessageType.RadioChanged:
                            AcceptRadioChanged(body);
                            break;
                        case ProbeMessageType.SetupReply:
                            _setupReply?.TrySetResult(body);
                            break;
                        case ProbeMessageType.UpdateInfo or ProbeMessageType.UpdateReply:
                            _updateInbox.Writer.TryWrite((type, body));
                            break;
                        case ProbeMessageType.RecordingEnded:
                        {
                            var span = (ReadOnlySpan<byte>)body;
                            string reason = ProbeProtocol.ReadString(ref span);
                            try { OutboxRecordingEnded?.Invoke(reason); } catch { }
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_disposed)
                    return;
                _failure = ex;
                var lost = new IOException($"The probe link was lost: {ex.Message}", ex);
                foreach (var tcs in _pending.Values)
                    tcs.TrySetException(lost);
                _rx?.End(lost);
                _packed?.End(lost);
                _adsb?.End(lost);
                _tx?.Fail(lost);
                _sweep?.End(lost);
            }
            finally
            {
                _updateInbox.Writer.TryComplete(_failure ?? new ObjectDisposedException(nameof(RemoteProbeRadio)));
                _setupReply?.TrySetException(new IOException("The probe link closed."));
                _closed.TrySetResult();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            RemoteRxStream? rx;
            RemotePackedStream? packed;
            ProbeSweepStream? sweep;
            RemoteAdsbStream? adsb;
            lock (_rxGate)
            {
                rx = _rx;
                packed = _packed;
                sweep = _sweep;
                adsb = _adsb;
            }
            adsb?.End(new ObjectDisposedException(nameof(RemoteProbeRadio)));
            if ((rx != null || packed != null || sweep != null || adsb != null) && _failure == null)
            {
                try { Call(ProbeOp.StopRx); } catch { }
            }
            _disposed = true;
            rx?.End(new ObjectDisposedException(nameof(RemoteProbeRadio)));
            packed?.End(new ObjectDisposedException(nameof(RemoteProbeRadio)));
            _tx?.Fail(new ObjectDisposedException(nameof(RemoteProbeRadio)));
            sweep?.End(new ObjectDisposedException(nameof(RemoteProbeRadio)));
            _connection.Dispose();
            foreach (var tcs in _pending.Values)
                tcs.TrySetException(new ObjectDisposedException(nameof(RemoteProbeRadio)));
            if (Thread.CurrentThread != _reader)
                _reader.Join(1000);
            _closed.TrySetResult();
        }

        /// <summary>
        /// A transmission on the probe's radio. Samples are deflated (OOK and FSK bursts are mostly silence and
        /// repeating tones) and sent ahead of the air; the probe keys up once <see cref="StartThresholdBytes"/> are
        /// queued there, so a network stall shorter than that never reaches the air as a gap.
        /// <para>
        /// <see cref="QueuedBytes"/> counts everything not yet radiated, on this side, in flight and on the probe, from
        /// the probe's <see cref="ProbeMessageType.TxStatus"/>. So the pipeline's drain-to-silence still means the air
        /// is quiet before a retune, and a cancelled transmission stops within <see cref="QueueHighWaterBytes"/> of
        /// air time. <see cref="IdleExpected"/> travels in order with the samples.
        /// </para>
        /// </summary>
        private sealed class RemoteTxStream : IRadioTxStream
        {
            /// <summary>~375 ms at 8 MSPS buffered on the probe before it keys up: the jitter the link may have.</summary>
            public const long StartThresholdBytes = 6L * 1024 * 1024;
            /// <summary>Most the pipeline queues ahead of the air (~500 ms at 8 MSPS); a local HackRF takes 4 MB.</summary>
            private const long HighWaterBytes = 8L * 1024 * 1024;
            /// <summary>Hard cap on what may be sent ahead of the probe's radio (its buffer bound is larger).</summary>
            private const long WindowBytes = 16L * 1024 * 1024;
            /// <summary>One TX data message: a USB transfer's worth, small enough to keep requests flowing between them.</summary>
            private const int ChunkBytes = 256 * 1024;
            private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

            private readonly RemoteProbeRadio _owner;
            private readonly object _gate = new();
            private readonly MemoryStream _compressed = new();
            private readonly List<(long AtByte, long Bytes)> _underruns = new();
            private long _written;
            private long _radiated;
            private bool? _idleSent;
            private Exception? _failure;
            private bool _disposed;

            public RemoteTxStream(RemoteProbeRadio owner, double sampleRateMHz)
            {
                _owner = owner;
                SampleRateMHz = sampleRateMHz;
            }

            public double SampleRateMHz { get; }

            public long QueueHighWaterBytes => HighWaterBytes;

            /// <summary>
            /// Written here but not yet radiated by the probe's radio. Once the transmission failed nothing will drain,
            /// so it reads 0: the scheduler then writes again and gets the failure, rather than wait on a queue forever.
            /// </summary>
            public long QueuedBytes
            {
                get
                {
                    lock (_gate)
                        return _failure != null ? 0 : Math.Max(0, _written - _radiated);
                }
            }

            /// <summary>Bytes sent over the link (compressed), for logs and tests.</summary>
            public long LinkBytes { get; private set; }

            public bool IdleExpected
            {
                get
                {
                    lock (_gate)
                        return _idleSent ?? false;
                }
                set
                {
                    lock (_gate)
                    {
                        if (_idleSent == value || _failure != null || _disposed)
                            return;
                        _idleSent = value;
                    }
                    // Only changes cross the link: the pipeline sets it before every write
                    Send(ProbeMessageType.TxIdle, w => w.Write((byte)(value ? 1 : 0)));
                }
            }

            public void Write(byte[] buffer, int offset, int count)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(count);
                for (int sent = 0; sent < count;)
                {
                    int n = Math.Min(ChunkBytes, count - sent);
                    WaitForWindow(n);
                    var piece = new ReadOnlySpan<byte>(buffer, offset + sent, n);
                    _compressed.SetLength(0);
                    using (var deflate = new DeflateStream(_compressed, CompressionLevel.Fastest, leaveOpen: true))
                        deflate.Write(piece);
                    bool useDeflate = _compressed.Length < n * 9L / 10;
                    var payload = useDeflate ? _compressed.GetBuffer().AsSpan(0, (int)_compressed.Length) : piece;
                    // Counted before sending: the probe's status may come back before Send returns
                    lock (_gate)
                        _written += n;
                    Send(ProbeMessageType.TxData, w =>
                    {
                        w.Write((byte)(useDeflate ? ProbeTxCodec.Deflate : ProbeTxCodec.Raw));
                        w.Write((uint)n);
                    }, payload);
                    LinkBytes += ProbeProtocol.HeaderBytes + 5 + payload.Length;
                    sent += n;
                }
            }

            /// <summary>Blocks while more than <see cref="WindowBytes"/> would be ahead of the probe's radio.</summary>
            private void WaitForWindow(int next)
            {
                var deadline = DateTime.UtcNow + WriteTimeout;
                lock (_gate)
                {
                    while (true)
                    {
                        ThrowIfEnded();
                        if (_written - _radiated + next <= WindowBytes)
                            return;
                        var left = deadline - DateTime.UtcNow;
                        if (left <= TimeSpan.Zero)
                            throw new TimeoutException("The probe stopped accepting TX samples.");
                        Monitor.Wait(_gate, left);
                    }
                }
            }

            private void ThrowIfEnded()
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(RemoteTxStream));
                if (_failure is { } failure)
                    throw new IOException(failure.Message, failure);
            }

            private void Send(ProbeMessageType type, Action<BinaryWriter> header, ReadOnlySpan<byte> tail = default)
            {
                try
                {
                    _owner._connection.Send(type, header, tail);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    throw new IOException($"The probe link is down: {ex.Message}", ex);
                }
            }

            public void AcceptStatus(byte[] body)
            {
                var span = (ReadOnlySpan<byte>)body;
                if (span.Length < 10)
                    return;
                long radiated = BinaryPrimitives.ReadInt64LittleEndian(span);
                int count = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(8));
                lock (_gate)
                {
                    _radiated = Math.Max(_radiated, radiated);
                    for (int i = 0; i < count && 10 + (i + 1) * 16 <= span.Length; i++)
                    {
                        _underruns.Add((BinaryPrimitives.ReadInt64LittleEndian(span.Slice(10 + i * 16)),
                                        BinaryPrimitives.ReadInt64LittleEndian(span.Slice(18 + i * 16))));
                    }
                    Monitor.PulseAll(_gate);
                }
            }

            /// <summary>The transmission can't go on (the probe's radio failed, or the link is gone).</summary>
            public void Fail(Exception reason)
            {
                lock (_gate)
                {
                    _failure ??= reason;
                    Monitor.PulseAll(_gate);
                }
            }

            public IReadOnlyList<(long AtByte, long Bytes)> TakeUnderruns()
            {
                lock (_gate)
                {
                    var list = _underruns.ToList();
                    _underruns.Clear();
                    return list;
                }
            }

            /// <summary>Lets the probe send what it has queued and waits until its radio is idle again (amplifier off).</summary>
            public void Dispose()
            {
                long queued;
                bool failed;
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    queued = Math.Max(0, _written - _radiated);
                    failed = _failure != null;
                    Monitor.PulseAll(_gate);
                }
                try
                {
                    if (!failed && !_owner._disposed && _owner._failure == null)
                    {
                        double bytesPerSecond = Math.Max(1, SampleRateMHz * 2e6);
                        var limit = RequestTimeout + TimeSpan.FromSeconds(queued / bytesPerSecond);
                        string final = _owner.Call(ProbeOp.StopTx, timeout: limit);
                        AcceptFinal(final);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Probe] TX stop: {ex.Message}");
                }
                finally
                {
                    _compressed.Dispose();
                    _owner.EndTx(this);
                }
            }

            /// <summary>The StopTx answer, "bytesRadiated;at:len,…": the last underruns, which no status carried.</summary>
            private void AcceptFinal(string message)
            {
                int semi = message.IndexOf(';');
                if (semi < 0)
                    return;
                lock (_gate)
                {
                    if (long.TryParse(message.AsSpan(0, semi), out long radiated))
                        _radiated = Math.Max(_radiated, radiated);
                    foreach (var part in message.Substring(semi + 1).Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var pair = part.Split(':');
                        if (pair.Length == 2 && long.TryParse(pair[0], out long at) && long.TryParse(pair[1], out long len))
                            _underruns.Add((at, len));
                    }
                }
            }
        }

        /// <summary>
        /// The channel samples arriving from the probe, decoded to floating point as each block (~50 ms) arrives and
        /// queued whole. When the reader falls more than <see cref="CapacitySamples"/> behind, new blocks are dropped
        /// and counted, like a HackRF ring overrun, so the delay never grows without bound.
        /// </summary>
        private sealed class RemoteRxStream : IChannelizedRxStream
        {
            /// <summary>~8 s at the default 500 kSPS channel.</summary>
            private const int CapacitySamples = 4 * 1024 * 1024;
            /// <summary>Header of a <see cref="ProbeMessageType.Channel"/> body before the samples.</summary>
            private const int ChannelHeaderBytes = 1 + 8 + 8 + 8 + 4 + 8 + 4;

            private readonly RemoteProbeRadio _owner;
            private readonly object _gate = new();
            private readonly Queue<(ChannelInfo Info, ComplexF[] Samples)> _blocks = new();
            private ComplexF[]? _current;          // block being read
            private ChannelInfo _currentInfo;
            private int _currentOffset;
            private int _queuedSamples;
            private long _remoteDrops;
            private long _localDrops;
            private float _remoteFill;
            private ChannelInfo? _lastRead;
            private volatile WidebandSpectrum? _spectrum;
            private Exception? _endReason;
            private bool _disposed;
            private ComplexF[] _byteReadScratch = Array.Empty<ComplexF>();

            public RemoteRxStream(RemoteProbeRadio owner) => _owner = owner;

            public bool Ended
            {
                get
                {
                    lock (_gate)
                        return _endReason != null || _disposed;
                }
            }

            public long DroppedTransfers => Interlocked.Read(ref _remoteDrops) + Interlocked.Read(ref _localDrops);

            /// <summary>The fuller of the probe's radio ring and this queue.</summary>
            public double RingFill
            {
                get
                {
                    lock (_gate)
                        return Math.Max(_remoteFill, (double)_queuedSamples / CapacitySamples);
                }
            }

            /// <summary>Network arrival times say little about air time, so hopper following is not offered.</summary>
            public RxTransferLog? TransferLog => null;

            public ChannelInfo? LastReadChannel
            {
                get
                {
                    lock (_gate)
                        return _lastRead;
                }
            }

            public WidebandSpectrum? LatestSpectrum => _spectrum;

            public void AcceptChannelBlock(byte[] body)
            {
                var span = (ReadOnlySpan<byte>)body;
                if (span.Length < ChannelHeaderBytes)
                    return;
                var format = (ProbeSampleFormat)span[0];
                var info = new ChannelInfo(
                    CenterMHz: BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(1)),
                    SampleRateMHz: BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(9)),
                    BandwidthKHz: BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(17)),
                    Decimation: BinaryPrimitives.ReadInt32LittleEndian(span.Slice(25)));
                Interlocked.Exchange(ref _remoteDrops, BinaryPrimitives.ReadInt64LittleEndian(span.Slice(29)));
                float fill = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(37));
                var payload = span.Slice(ChannelHeaderBytes);

                ComplexF[] samples;
                switch (format)
                {
                    case ProbeSampleFormat.Cs16:
                        samples = new ComplexF[payload.Length / 4];
                        const float inv = 1f / ProbeSampleScale.Cs16Scale;
                        for (int i = 0; i < samples.Length; i++)
                        {
                            samples[i] = new ComplexF(
                                BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(4 * i)) * inv,
                                BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(4 * i + 2)) * inv);
                        }
                        break;
                    case ProbeSampleFormat.Cs8:
                        samples = new ComplexF[payload.Length / 2];
                        for (int i = 0; i < samples.Length; i++)
                            samples[i] = new ComplexF((sbyte)payload[2 * i], (sbyte)payload[2 * i + 1]);
                        break;
                    default:
                        return; // a format from a newer probe: skip rather than misread
                }

                lock (_gate)
                {
                    _remoteFill = fill;
                    if (_endReason != null || _disposed || samples.Length == 0)
                        return;
                    if (_queuedSamples + samples.Length > CapacitySamples)
                    {
                        Interlocked.Increment(ref _localDrops);
                        return;
                    }
                    _blocks.Enqueue((info, samples));
                    _queuedSamples += samples.Length;
                    Monitor.PulseAll(_gate);
                }
            }

            public void AcceptSpectrum(byte[] body)
            {
                var span = (ReadOnlySpan<byte>)body;
                if (span.Length < 18)
                    return;
                double center = BinaryPrimitives.ReadDoubleLittleEndian(span);
                double rate = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(8));
                int bins = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(16));
                if (span.Length < 18 + bins * 8)
                    return;
                var power = new float[bins];
                var peak = new float[bins];
                for (int i = 0; i < bins; i++)
                {
                    power[i] = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(18 + i * 8));
                    peak[i] = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(22 + i * 8));
                }
                _spectrum = new WidebandSpectrum(center, rate, power, peak);
            }

            public void End(Exception reason)
            {
                lock (_gate)
                {
                    _endReason ??= reason;
                    Monitor.PulseAll(_gate);
                }
            }

            public void ReadSamples(Span<ComplexF> destination)
            {
                int filled = 0;
                lock (_gate)
                {
                    while (filled < destination.Length)
                    {
                        if (_disposed)
                            throw new ObjectDisposedException(nameof(RemoteRxStream));
                        if (_current == null)
                        {
                            if (_blocks.Count == 0)
                            {
                                if (_endReason != null)
                                    throw new IOException(_endReason.Message, _endReason);
                                Monitor.Wait(_gate, 250);
                                continue;
                            }
                            (_currentInfo, _current) = _blocks.Dequeue();
                            _currentOffset = 0;
                        }
                        int take = Math.Min(_current.Length - _currentOffset, destination.Length - filled);
                        _current.AsSpan(_currentOffset, take).CopyTo(destination.Slice(filled));
                        filled += take;
                        _currentOffset += take;
                        _queuedSamples -= take;
                        _lastRead = _currentInfo;
                        if (_currentOffset == _current.Length)
                            _current = null;
                    }
                }
            }

            /// <summary>The samples rounded to 8 bits (loses the channel's noise floor: prefer <see cref="ReadSamples"/>).</summary>
            public void Read(byte[] buffer)
            {
                int n = buffer.Length / 2;
                if (_byteReadScratch.Length < n)
                    _byteReadScratch = new ComplexF[n];
                ReadSamples(_byteReadScratch.AsSpan(0, n));
                ComplexF.ConvertToHackRfBytes(_byteReadScratch.AsSpan(0, n), buffer);
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    _blocks.Clear();
                    _current = null;
                    _queuedSamples = 0;
                    Monitor.PulseAll(_gate);
                }
                _owner.StopStream(this);
            }
        }

        /// <summary>
        /// The packed band arriving from the probe (<see cref="StartPackedRx"/>), decoded as each block (~50 ms)
        /// arrives and queued. When the reader falls more than <see cref="CapacityBlocks"/> behind, new blocks are
        /// dropped and counted. Channel lists go to the probe on a worker so the reader never waits on the link;
        /// only the newest list is sent.
        /// </summary>
        private sealed class RemotePackedStream : IPackedRxStream
        {
            /// <summary>~8 s of 50 ms blocks.</summary>
            private const int CapacityBlocks = 160;

            private readonly RemoteProbeRadio _owner;
            private readonly object _gate = new();
            private readonly Queue<PackedBlock> _blocks = new();
            private long _remoteDrops, _localDrops, _bytes;
            private float _remoteFill;
            private Exception? _endReason;
            private bool _disposed;
            private IReadOnlyList<PackedChannelRequest>? _pendingChannels;
            private IReadOnlyList<RadioSignal.ListeningPost.PackedAudioControl>? _pendingControls;
            private bool _sendingChannels;

            public RemotePackedStream(RemoteProbeRadio owner) => _owner = owner;

            public bool SupportsAudio => _owner.SupportsPackedAudio;

            private ProbePumpStatus? _pumpStatus;

            public ProbePumpStatus? PumpStatus
            {
                get
                {
                    lock (_gate)
                        return _pumpStatus;
                }
                set
                {
                    lock (_gate)
                        _pumpStatus = value;
                }
            }

            public bool Ended
            {
                get
                {
                    lock (_gate)
                        return _endReason != null || _disposed;
                }
            }

            public long DroppedTransfers => Interlocked.Read(ref _remoteDrops) + Interlocked.Read(ref _localDrops);

            public double RingFill
            {
                get
                {
                    lock (_gate)
                        return Math.Max(_remoteFill, (double)_blocks.Count / CapacityBlocks);
                }
            }

            public long BytesReceived => Interlocked.Read(ref _bytes);

            public void Accept(byte[] body)
            {
                Interlocked.Add(ref _bytes, body.Length + ProbeProtocol.HeaderBytes);
                var block = PackedBlockCodec.Decode(body, out long dropped, out float fill);
                if (block == null)
                    return;
                Interlocked.Exchange(ref _remoteDrops, dropped);
                lock (_gate)
                {
                    _remoteFill = fill;
                    if (_endReason != null || _disposed)
                        return;
                    if (_blocks.Count >= CapacityBlocks)
                    {
                        Interlocked.Increment(ref _localDrops);
                        return;
                    }
                    _blocks.Enqueue(block);
                    Monitor.PulseAll(_gate);
                }
            }

            public void End(Exception reason)
            {
                lock (_gate)
                {
                    _endReason ??= reason;
                    Monitor.PulseAll(_gate);
                }
            }

            public PackedBlock ReadBlock()
            {
                lock (_gate)
                {
                    while (true)
                    {
                        if (_disposed)
                            throw new ObjectDisposedException(nameof(RemotePackedStream));
                        if (_blocks.Count > 0)
                            return _blocks.Dequeue();
                        if (_endReason != null)
                            throw new IOException(_endReason.Message, _endReason);
                        Monitor.Wait(_gate, 250);
                    }
                }
            }

            public void SetChannels(IReadOnlyList<PackedChannelRequest> channels)
            {
                lock (_gate)
                {
                    _pendingChannels = channels.ToArray();
                    if (_sendingChannels)
                        return;
                    _sendingChannels = true;
                }
                _ = Task.Run(SendChannels);
            }

            public void SetAudioControls(IReadOnlyList<RadioSignal.ListeningPost.PackedAudioControl> controls)
            {
                lock (_gate)
                {
                    _pendingControls = controls.ToArray();
                    if (_sendingChannels)
                        return;
                    _sendingChannels = true;
                }
                _ = Task.Run(SendChannels);
            }

            /// <summary>Sends the newest channel list, then the newest controls, until neither is waiting.</summary>
            private void SendChannels()
            {
                while (true)
                {
                    IReadOnlyList<PackedChannelRequest>? channels;
                    IReadOnlyList<RadioSignal.ListeningPost.PackedAudioControl>? controls;
                    lock (_gate)
                    {
                        channels = _pendingChannels;
                        controls = _pendingControls;
                        _pendingChannels = null;
                        _pendingControls = null;
                        if ((channels == null && controls == null) || _endReason != null || _disposed)
                        {
                            _sendingChannels = false;
                            return;
                        }
                    }
                    try
                    {
                        if (channels != null)
                            _owner.Call(ProbeOp.SetPackedChannels, text: PackedBlockCodec.FormatChannels(channels));
                        if (controls != null)
                            _owner.Call(ProbeOp.SetPackedAudioControls, text: RadioSignal.ListeningPost.PackedAudioControl.Format(controls));
                    }
                    catch (Exception ex)
                    {
                        // A link that is down ends the stream through the reader; anything else is worth a line
                        Console.WriteLine($"[Probe] Packed channels not applied: {ex.Message}");
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    _blocks.Clear();
                    Monitor.PulseAll(_gate);
                }
                _owner.StopPacked(this);
            }
        }
    }
}
