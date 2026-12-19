using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    /// <summary>
    /// Serves a local radio (the HackRF on the phone) to a desktop that dials it over TCP on the LAN. The other
    /// direction is the phone dialing the desktop's HTTPS address (<see cref="ProbeUplink"/>); both run the same
    /// <see cref="ProbeSession"/>, and the phone runs both at once so either side can open the link.
    /// <para>
    /// With an <see cref="Identity"/> (the paired desktop), every connection must pass the paired LAN handshake
    /// (<see cref="ProbeLanSecurity"/>) and is encrypted from then on; anyone else is turned away before any probe
    /// message. Without one the listener takes any desktop, unauthenticated: for tests and development only.
    /// </para>
    /// <para>
    /// One desktop at a time: a new connection replaces the current one (a desktop that restarted reconnects
    /// without waiting for a timeout).
    /// </para>
    /// </summary>
    public sealed class ProbeServer : IDisposable
    {
        private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

        private readonly IRadioDevice _radio;
        private readonly Action<string> _log;
        private readonly object _sessionGate = new();
        private TcpListener? _listener;
        private ProbeSession? _session;
        private volatile bool _disposed;

        public ProbeServer(IRadioDevice radio, int port = ProbeProtocol.DefaultPort, Action<string>? log = null)
        {
            _radio = radio ?? throw new ArgumentNullException(nameof(radio));
            Port = port;
            _log = log ?? (m => Console.WriteLine($"[ProbeServer] {m}"));
        }

        /// <summary>Where the desktop's full-rate recordings are staged (null: this probe doesn't offer them).</summary>
        public ProbeOutbox? Outbox { get; init; }

        /// <summary>The phone's battery level, sent to the desktop every ~30 s (null: none sent).</summary>
        public Func<ProbeDeviceStatus?>? DeviceStatus { get; init; }

        /// <summary>The desktop revoked this probe over a link (<see cref="ProbeOp.Revoked"/>): forget the pairing. Null: refused as unsupported.</summary>
        public Action? Revoked { get; init; }

        /// <summary>Installs software updates the paired desktop sends over the LAN (null: this probe can't update itself).</summary>
        public IProbeUpdateTarget? UpdateTarget { get; init; }

        /// <summary>Answers setup frames the desktop sends over a link (Wi-Fi); null on a probe whose Wi-Fi can't be set.</summary>
        public Func<byte[], CancellationToken, System.Threading.Tasks.Task<byte[]>>? Setup { get; init; }

        /// <summary>Which of the probe's radios this listener serves (0 = the first, on the default port).</summary>
        public int RadioIndex { get; init; }

        /// <summary>How many radios the probe serves, each on a listener of its own.</summary>
        public int RadioCount { get; init; } = 1;

        /// <summary>What the probe is, for the desktop (<see cref="ProbeSession.About"/>).</summary>
        public Func<ProbeAbout?>? About { get; init; }

        /// <summary>The paired desktop this listener accepts (null: any desktop, unauthenticated; tests only).</summary>
        public ProbeLanIdentity? Identity { get; init; }

        /// <summary>The TCP port (after <see cref="Start"/>, the bound one, also when 0 asked for any free port).</summary>
        public int Port { get; private set; }

        /// <summary>The desktop currently connected, or null.</summary>
        public string? ClientEndPoint => _session?.Connection.RemoteEndPoint;

        public bool IsStreaming => _session?.IsStreaming ?? false;

        /// <summary>Bytes sent to the current desktop so far (0 when none is connected): what the network carried.</summary>
        public long BytesSent => _session?.Connection.BytesSent ?? 0;

        /// <summary>Raw sample bytes read from the radio in the current session: what full-bandwidth streaming would have sent.</summary>
        public long RadioBytesRead => _session?.RadioBytesRead ?? 0;

        /// <summary>
        /// Raised (on the link's thread) when a desktop's link is about to use the radio, before the session starts:
        /// a handler that serves the radio elsewhere (the uplink) must let go of it before returning.
        /// </summary>
        public event Action? LinkStarted;

        /// <summary>Raised when the last desktop link ended (not when a newer link replaced it).</summary>
        public event Action? LinkEnded;

        /// <summary>Starts listening on every interface.</summary>
        public void Start()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _listener = new TcpListener(IPAddress.Any, Port);
            // The responder and the probe listener hand the port to each other: rebind at once, even with closed
            // connections still in TIME_WAIT (Windows allows that already, and there the option means something else)
            if (!OperatingSystem.IsWindows())
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _log($"Listening on port {Port}{(Identity != null ? " for the paired desktop" : " (no authentication)")}");
            _ = Task.Factory.StartNew(AcceptLoop, TaskCreationOptions.LongRunning);
        }

        private void AcceptLoop()
        {
            while (!_disposed)
            {
                Socket socket;
                try
                {
                    socket = _listener!.AcceptSocket();
                }
                catch when (_disposed)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log($"Accept failed: {ex.Message}");
                    continue;
                }

                if (Identity is not { } identity)
                {
                    StartSession(new ProbeConnection(socket));
                    continue;
                }
                // The handshake on its own thread: a slow or silent caller mustn't hold up the next one
                _ = Task.Factory.StartNew(() =>
                {
                    var link = Secure(new SocketFrameLink(socket), identity, out var helloType);
                    if (link != null && !_disposed && helloType == ProbeMessageType.LanUpdateHello)
                        ServeUpdate(link);
                    else if (link != null && !_disposed)
                        StartSession(new ProbeConnection(link));
                    else
                        link?.Dispose();
                }, TaskCreationOptions.LongRunning);
            }
        }

        /// <summary>The paired LAN handshake, bounded in time; null (connection closed) for anyone but the paired desktop.</summary>
        private IProbeFrameLink? Secure(SocketFrameLink raw, ProbeLanIdentity identity, out ProbeMessageType helloType)
        {
            helloType = ProbeMessageType.LanHello;
            string who = raw.RemoteEndPoint;
            int outcome = 0; // 0 = waiting, 1 = done, 2 = timed out (the timer closed the connection)
            using var timer = new Timer(_ =>
            {
                if (Interlocked.CompareExchange(ref outcome, 2, 0) == 0)
                    raw.Dispose();
            }, null, HandshakeTimeout, Timeout.InfiniteTimeSpan);
            try
            {
                var link = ProbeLanSecurity.Answer(raw, identity, out helloType);
                if (Interlocked.CompareExchange(ref outcome, 1, 0) != 0)
                    throw new TimeoutException();
                if (link == null)
                {
                    _log($"{who} is another desktop than the paired one: told it this phone isn't paired with it");
                    raw.Dispose();
                }
                return link;
            }
            catch (Exception ex)
            {
                raw.Dispose();
                _log(Volatile.Read(ref outcome) == 2
                    ? $"{who} didn't finish the LAN handshake in time"
                    : $"{who} refused: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// A software update from the paired desktop (<see cref="ProbeUpdateSession"/>): beside the probe session, which
        /// it doesn't replace or touch. Refused when this probe has no <see cref="UpdateTarget"/>.
        /// </summary>
        private void ServeUpdate(IProbeFrameLink link)
        {
            if (UpdateTarget is not { } target)
            {
                _log($"{link.RemoteEndPoint} asked to update this probe, which can't update itself");
                link.Dispose();
                return;
            }
            ProbeUpdateSession.Serve(link, target, _log);
        }

        private void StartSession(ProbeConnection connection)
        {
            var session = new ProbeSession(_radio, connection, _log, Outbox, DeviceStatus) { Revoked = Revoked, RadioIndex = RadioIndex, RadioCount = RadioCount, About = About, UpdateTarget = UpdateTarget, Setup = Setup };
            ProbeSession? previous;
            lock (_sessionGate)
            {
                previous = _session;
                _session = session;
            }
            if (previous != null)
            {
                _log($"{session.Connection.RemoteEndPoint} replaces {previous.Connection.RemoteEndPoint}");
                previous.Close();
            }
            _ = Task.Factory.StartNew(() =>
            {
                try { LinkStarted?.Invoke(); } catch (Exception ex) { _log($"LinkStarted handler: {ex.Message}"); }
                session.Run();
                bool last;
                lock (_sessionGate)
                {
                    last = _session == session;
                    if (last)
                        _session = null;
                }
                if (last)
                {
                    try { LinkEnded?.Invoke(); } catch (Exception ex) { _log($"LinkEnded handler: {ex.Message}"); }
                }
            }, TaskCreationOptions.LongRunning);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _listener?.Stop(); } catch { }
            ProbeSession? session;
            lock (_sessionGate)
            {
                session = _session;
                _session = null;
            }
            session?.Close();
        }
    }
}
