using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    public enum ProbeUplinkState
    {
        Stopped,
        /// <summary>Opening the WebSocket to the desktop.</summary>
        Connecting,
        /// <summary>The desktop has the probe: it can tune it and stream from it.</summary>
        Connected,
        /// <summary>The last attempt failed or the link dropped; the next attempt starts after a backoff delay.</summary>
        Retrying,
        /// <summary>The desktop refused this phone's device token (revoked, or never paired). The uplink has stopped: pair again.</summary>
        Unpaired,
    }

    /// <summary>
    /// The phone's side of the usual probe link: it dials the desktop's WebSocket endpoint
    /// (<see cref="ProbeProtocol.StreamPath"/>, on the same HTTPS address as the desktop UI) and serves its radio over
    /// that connection with a <see cref="ProbeSession"/>. Dialing out is what lets a phone on cellular or behind NAT
    /// be a probe: it never has to accept a connection. The link is kept up: when it drops or the desktop can't be
    /// reached, the uplink retries with a growing delay (1 s, doubling to 30 s) until <see cref="Dispose"/>.
    /// </summary>
    public sealed class ProbeUplink : IDisposable
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan MinRetryDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
        /// <summary>A link that stayed up this long resets the retry delay to <see cref="MinRetryDelay"/>.</summary>
        private static readonly TimeSpan StableLink = TimeSpan.FromSeconds(30);
        /// <summary>
        /// WebSocket ping interval and the time to wait for its pong. It finds a dead link (Wi-Fi gone, cellular
        /// handover) within ~30 s, and keeps idle proxies (Cloudflare drops a connection after 100 s idle) from
        /// closing a probe that isn't streaming.
        /// </summary>
        private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

        private readonly IRadioDevice _radio;
        private readonly Action<string> _log;
        private readonly CancellationTokenSource _stop = new();
        private readonly object _gate = new();
        private Thread? _thread;
        private ProbeSession? _session;
        private ProbeUplinkState _state;
        private string _status = "Not started";

        /// <param name="radio">The radio to serve (the uplink does not own it).</param>
        /// <param name="endpoint">The desktop's probe endpoint; see <see cref="EndpointFromAddress"/>.</param>
        public ProbeUplink(IRadioDevice radio, Uri endpoint, Action<string>? log = null)
        {
            _radio = radio ?? throw new ArgumentNullException(nameof(radio));
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            if (endpoint.Scheme != "ws" && endpoint.Scheme != "wss")
                throw new ArgumentException("The probe endpoint must be a ws:// or wss:// address.", nameof(endpoint));
            _log = log ?? (m => Console.WriteLine($"[ProbeUplink] {m}"));
        }

        /// <summary>
        /// The probe endpoint for what the user typed, the desktop's address as used in the browser:
        /// <c>radio.example.com</c> → <c>wss://radio.example.com/probe/stream</c>, <c>http://host:5306</c> →
        /// <c>ws://…</c> (see <see cref="ProbeAddress.BaseUri"/>). Throws <see cref="FormatException"/> for something
        /// that isn't an address.
        /// </summary>
        public static Uri EndpointFromAddress(string address) => ProbeAddress.StreamUri(address);

        /// <summary>
        /// The device token from pairing (<see cref="ProbePairingClient"/>), sent as <c>Authorization: Bearer</c>. The
        /// desktop refuses the link without a valid one.
        /// </summary>
        public string? DeviceToken { get; init; }

        /// <summary>
        /// The server certificate check (<see cref="PairedDesktop.CertificateValidator"/>): public trust or the pinned
        /// key. Null: the platform's default, public trust only.
        /// </summary>
        public System.Net.Security.RemoteCertificateValidationCallback? CertificateValidation { get; init; }

        /// <summary>Where the desktop's full-rate recordings are staged (null: this probe doesn't offer them).</summary>
        public ProbeOutbox? Outbox { get; init; }

        public Uri Endpoint { get; }

        /// <summary>
        /// Lets the caller adjust each connection attempt's options: the device token (pairing) and the server
        /// certificate check go here.
        /// </summary>
        public Action<ClientWebSocketOptions>? ConfigureWebSocket { get; init; }

        public ProbeUplinkState State
        {
            get { lock (_gate) return _state; }
        }

        /// <summary>One line for the UI: what the uplink is doing, or why the last attempt failed.</summary>
        public string StatusMessage
        {
            get { lock (_gate) return _status; }
        }

        /// <summary>Raised (on the uplink's thread) whenever <see cref="State"/> or <see cref="StatusMessage"/> changes.</summary>
        public event Action? StateChanged;

        public bool IsStreaming => _session?.IsStreaming ?? false;

        /// <summary>Bytes sent over the current link (0 when none): what the network carried.</summary>
        public long BytesSent => _session?.Connection.BytesSent ?? 0;

        /// <summary>Raw sample bytes read from the radio over the current link: what full-bandwidth streaming would have sent.</summary>
        public long RadioBytesRead => _session?.RadioBytesRead ?? 0;

        /// <summary>Starts dialing (on a background thread) and keeps the link up until <see cref="Dispose"/>.</summary>
        public void Start()
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            if (_thread != null)
                return;
            _thread = new Thread(Run) { IsBackground = true, Name = "Probe uplink" };
            _thread.Start();
        }

        private void Run()
        {
            var delay = MinRetryDelay;
            var token = _stop.Token;
            while (!token.IsCancellationRequested)
            {
                SetState(ProbeUplinkState.Connecting, $"Connecting to {Endpoint.Authority}…");
                ClientWebSocket? socket = new ClientWebSocket();
                try
                {
                    socket.Options.KeepAliveInterval = KeepAlive;
                    socket.Options.KeepAliveTimeout = KeepAlive;
                    socket.Options.CollectHttpResponseDetails = true; // to tell "not paired" from other refusals
                    if (!string.IsNullOrEmpty(DeviceToken))
                        socket.Options.SetRequestHeader("Authorization", $"Bearer {DeviceToken}");
                    if (CertificateValidation != null)
                        socket.Options.RemoteCertificateValidationCallback = CertificateValidation;
                    ConfigureWebSocket?.Invoke(socket.Options);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                    attempt.CancelAfter(ConnectTimeout);
                    socket.ConnectAsync(Endpoint, attempt.Token).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    int status = (int)socket.HttpStatusCode;
                    bool unpaired = ProbePairingClient.IsUnpairedResponse(status, socket.HttpResponseHeaders);
                    socket.Dispose();
                    if (token.IsCancellationRequested)
                        break;
                    if (unpaired)
                    {
                        // Retrying can't help: the desktop has to pair this phone again (it was revoked, or never paired)
                        SetState(ProbeUplinkState.Unpaired, $"{Endpoint.Authority} doesn't accept this phone any more. Pair it again.");
                        _log($"{Endpoint.Authority} refused this phone's token");
                        return;
                    }
                    string reason = ex is OperationCanceledException ? $"no answer within {ConnectTimeout.TotalSeconds:0} s"
                        : ProbeTrust.IsCertificateFailure(ex) ? ProbeTrust.CertificateFailureHelp
                        : status != 0 ? DescribeHttpStatus(status)
                        : Describe(ex);
                    Retry($"Can't reach {Endpoint.Authority}: {reason}", ref delay);
                    continue;
                }

                var session = new ProbeSession(_radio, new ProbeConnection(socket, Endpoint.Authority), _log, Outbox);
                lock (_gate)
                    _session = session;
                SetState(ProbeUplinkState.Connected, $"Connected to {Endpoint.Authority}");
                var connectedAt = DateTime.UtcNow;
                session.Run(); // until the link ends
                lock (_gate)
                    _session = null;
                if (token.IsCancellationRequested)
                    break;

                if (DateTime.UtcNow - connectedAt >= StableLink)
                    delay = MinRetryDelay;
                Retry(session.HandshakeDone
                        ? $"Link to {Endpoint.Authority} closed"
                        : $"{Endpoint.Authority} didn't complete the probe handshake (is it RadioSignal, and the same version?)",
                    ref delay);
            }
            SetState(ProbeUplinkState.Stopped, "Stopped");
        }

        private void Retry(string reason, ref TimeSpan delay)
        {
            // Reported through StateChanged / StatusMessage, not the log: the app shows the status itself
            SetState(ProbeUplinkState.Retrying, $"{reason}. Retrying in {delay.TotalSeconds:0} s");
            _stop.Token.WaitHandle.WaitOne(delay);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }

        /// <summary>
        /// An HTTP answer instead of the WebSocket upgrade, in words (the trimmed Android build has no text for .NET's
        /// own message, which would read "net_WebSockets_ConnectStatusExpected, 502, 101").
        /// </summary>
        private static string DescribeHttpStatus(int status) => status switch
        {
            502 or 503 or 504 or 521 or 522 or 523 or 530 =>
                $"the address answered HTTP {status}: the proxy in front of the desktop can't reach it (is the desktop running?)",
            401 or 403 or 302 =>
                $"the address answered HTTP {status}: something in front of the desktop wants a sign-in (on Cloudflare Access, turn on WARP)",
            404 => "the address answered HTTP 404: no probe endpoint there (is it RadioSignal, and up to date?)",
            _ => $"the address answered HTTP {status} instead of opening the probe link",
        };

        /// <summary>The innermost useful message: WebSocket errors wrap the HTTP or socket failure that explains them.</summary>
        private static string Describe(Exception ex)
        {
            var inner = ex;
            while (inner.InnerException != null)
                inner = inner.InnerException;
            return inner == ex || inner.Message.Length == 0 ? ex.Message : $"{ex.Message} ({inner.Message})";
        }

        private void SetState(ProbeUplinkState state, string status)
        {
            lock (_gate)
            {
                if (_state == state && _status == status)
                    return;
                _state = state;
                _status = status;
            }
            try { StateChanged?.Invoke(); } catch { }
        }

        public void Dispose()
        {
            if (_stop.IsCancellationRequested)
                return;
            _stop.Cancel();
            ProbeSession? session;
            lock (_gate)
                session = _session;
            session?.Close();
            if (_thread != null && _thread != Thread.CurrentThread)
                _thread.Join(5000);
            _thread = null;
            if (_state != ProbeUplinkState.Stopped)
                SetState(ProbeUplinkState.Stopped, "Stopped");
        }
    }
}
