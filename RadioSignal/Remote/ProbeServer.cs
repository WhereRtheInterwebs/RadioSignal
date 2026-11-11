using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    /// <summary>
    /// Serves a local radio (the HackRF on the phone) to a desktop that dials it over TCP on the LAN: the direct
    /// mode, for development and for a desktop on the same network. The usual mode is the other direction, the
    /// phone dialing the desktop's HTTPS address (<see cref="ProbeUplink"/>); both run the same
    /// <see cref="ProbeSession"/>.
    /// <para>
    /// One desktop at a time: a new connection replaces the current one (a desktop that restarted reconnects
    /// without waiting for a timeout). There is no authentication: run it on a network you trust.
    /// </para>
    /// </summary>
    public sealed class ProbeServer : IDisposable
    {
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

        /// <summary>The TCP port (after <see cref="Start"/>, the bound one, also when 0 asked for any free port).</summary>
        public int Port { get; private set; }

        /// <summary>The desktop currently connected, or null.</summary>
        public string? ClientEndPoint => _session?.Connection.RemoteEndPoint;

        public bool IsStreaming => _session?.IsStreaming ?? false;

        /// <summary>Bytes sent to the current desktop so far (0 when none is connected): what the network carried.</summary>
        public long BytesSent => _session?.Connection.BytesSent ?? 0;

        /// <summary>Raw sample bytes read from the radio in the current session: what full-bandwidth streaming would have sent.</summary>
        public long RadioBytesRead => _session?.RadioBytesRead ?? 0;

        /// <summary>Starts listening on every interface.</summary>
        public void Start()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _log($"Listening on port {Port}");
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

                var session = new ProbeSession(_radio, new ProbeConnection(socket), _log, Outbox);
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
                    session.Run();
                    lock (_sessionGate)
                    {
                        if (_session == session)
                            _session = null;
                    }
                }, TaskCreationOptions.LongRunning);
            }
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
