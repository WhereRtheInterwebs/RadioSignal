using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace RadioSignal.Remote
{
    /// <summary>
    /// Holds the phone's LAN port while the probe isn't running (<see cref="ProbeServer"/> takes it when the probe
    /// starts), so a desktop that dials the phone gets an answer instead of a refused connection: "not paired with
    /// you" (the desktop then shows its pairing code) or "paired, but the probe isn't started". It never touches the
    /// radio and runs no probe session. A desktop that dials raises <see cref="DesktopKnocked"/>, so the phone can
    /// offer to scan that desktop's code.
    /// </summary>
    public sealed class ProbeLanResponder : IDisposable
    {
        private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

        private readonly string _deviceId;
        private readonly string _deviceName;
        private readonly Func<string?> _pairedServerId;
        private readonly Action<string> _log;
        private TcpListener? _listener;
        private volatile bool _disposed;

        /// <param name="pairedServerId">The id of the desktop this phone is paired with now, or null when none.</param>
        public ProbeLanResponder(string deviceId, string deviceName, Func<string?> pairedServerId, int port = ProbeProtocol.DefaultPort, Action<string>? log = null)
        {
            _deviceId = deviceId;
            _deviceName = deviceName;
            _pairedServerId = pairedServerId;
            Port = port;
            _log = log ?? (m => Console.WriteLine($"[ProbeLanResponder] {m}"));
        }

        /// <summary>
        /// The invite the phone scanned and is waiting to finish over the LAN (<see cref="ProbeLanPairing"/>), or null.
        /// A desktop with that code's secret pairs the phone when it dials.
        /// </summary>
        public Func<ProbeInvite?>? PendingInvite { get; init; }

        /// <summary>
        /// The pairing code typed into this probe (a probe without a camera), or null. While there is one, a desktop
        /// polling to pair is told so and pairs by the code (<see cref="ProbeLanPairing.PairPhoneWithCode"/>).
        /// </summary>
        public Func<string?>? PendingCode { get; init; }

        /// <summary>
        /// Called after each attempt to pair by the typed code, whether it worked or not (true when it did). A code is
        /// good for one attempt: drop it, so a wrong one isn't tried again and nobody gets a second guess at it.
        /// </summary>
        public Action<bool>? CodeUsed { get; init; }

        /// <summary>The paired desktop's LAN identity, for software updates while the probe isn't running (null: none).</summary>
        public Func<ProbeLanIdentity?>? Identity { get; init; }

        /// <summary>Installs software updates from the paired desktop (null: refused).</summary>
        public IProbeUpdateTarget? UpdateTarget { get; init; }

        /// <summary>Keeps a pairing made over the LAN (before the phone confirms it to the desktop).</summary>
        public Action<PairedDesktop>? StorePairing { get; init; }

        /// <summary>Raised (on a background thread) once a pairing over the LAN is stored.</summary>
        public event Action<PairedDesktop>? PairedOverLan;

        /// <summary>The TCP port (after <see cref="Start"/>, the bound one, also when 0 asked for any free port).</summary>
        public int Port { get; private set; }

        /// <summary>
        /// Raised (on a background thread) when a desktop dials: its name, its address, and whether it's the paired one
        /// (which was told to wait for Start probe) or another (told this phone isn't paired with it).
        /// </summary>
        public event Action<string, string, bool>? DesktopKnocked;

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
                _ = Task.Run(() => Answer(socket));
            }
        }

        private void Answer(Socket socket)
        {
            var link = new SocketFrameLink(socket);
            string who = link.RemoteEndPoint;
            using var timer = new Timer(_ => link.Dispose(), null, HelloTimeout, Timeout.InfiniteTimeSpan);
            try
            {
                var hello = ProbeLanSecurity.ReadHello(link);
                string? code = PendingCode?.Invoke() is { Length: > 0 } typed && StorePairing != null ? typed : null;
                if (hello.Type == ProbeMessageType.LanCodeHello)
                {
                    if (code == null)
                    {
                        ProbeLanSecurity.Refuse(link, paired: false, _deviceId, _deviceName);
                        return;
                    }
                    bool worked = false;
                    try
                    {
                        var stored = ProbeLanPairing.AnswerCode(link, hello, code, _deviceId, _deviceName, StorePairing!);
                        worked = true;
                        _log($"Paired with {stored.ServerName} over the LAN by its code ({who})");
                        try { PairedOverLan?.Invoke(stored); } catch (Exception ex) { _log($"PairedOverLan handler: {ex.Message}"); }
                    }
                    catch (Exception ex)
                    {
                        _log($"Pairing with {(string.IsNullOrWhiteSpace(hello.ServerName) ? who : hello.ServerName)} by code failed: {ex.Message}");
                    }
                    finally
                    {
                        try { CodeUsed?.Invoke(worked); } catch (Exception ex) { _log($"CodeUsed handler: {ex.Message}"); }
                    }
                    return;
                }
                if (hello.Type == ProbeMessageType.LanPairHello)
                {
                    if (PendingInvite?.Invoke() is { PairingSecret.Length: > 0 } invite && invite.ServerId == hello.ServerId && StorePairing != null)
                    {
                        var stored = ProbeLanPairing.Answer(link, hello, invite, _deviceId, _deviceName, StorePairing);
                        _log($"Paired with {stored.ServerName} over the LAN ({who})");
                        try { PairedOverLan?.Invoke(stored); } catch (Exception ex) { _log($"PairedOverLan handler: {ex.Message}"); }
                    }
                    else if (code != null)
                    {
                        ProbeLanSecurity.RefuseAwaitingCode(link, _deviceId, _deviceName);
                    }
                    else
                    {
                        // The desktop asks again every few seconds until the code is scanned: no log line, no prompt
                        ProbeLanSecurity.Refuse(link, paired: false, _deviceId, _deviceName);
                    }
                    return;
                }
                bool paired = hello.ServerId == _pairedServerId();
                if (hello.Type == ProbeMessageType.LanUpdateHello)
                {
                    // A software update from the paired desktop: it doesn't need the probe running (or a HackRF)
                    if (paired && Identity?.Invoke() is { } identity && identity.ServerId == hello.ServerId && UpdateTarget != null)
                    {
                        var secured = ProbeLanSecurity.Accept(link, hello, identity);
                        timer.Change(Timeout.Infinite, Timeout.Infinite); // the update session has its own idle limit
                        ProbeUpdateSession.Serve(secured, UpdateTarget, _log);
                    }
                    else if (!paired)
                    {
                        ProbeLanSecurity.Refuse(link, paired: false, _deviceId, _deviceName);
                    }
                    // Paired, but this device doesn't update over the LAN (the phone app): closing says so
                    return;
                }
                if (!paired && code != null)
                {
                    ProbeLanSecurity.RefuseAwaitingCode(link, _deviceId, _deviceName);
                    return;
                }
                ProbeLanSecurity.Refuse(link, paired, _deviceId, _deviceName);
                string name = string.IsNullOrWhiteSpace(hello.ServerName) ? "A desktop" : hello.ServerName;
                _log(paired
                    ? $"{name} ({who}) dialed this phone on the LAN: start the probe to connect"
                    : $"{name} ({who}) dialed this phone on the LAN, but this phone isn't paired with it");
                try { DesktopKnocked?.Invoke(name, who, paired); } catch (Exception ex) { _log($"DesktopKnocked handler: {ex.Message}"); }
            }
            catch (Exception ex)
            {
                _log($"{who}: {ex.Message}");
            }
            finally
            {
                link.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _listener?.Stop(); } catch { }
        }
    }
}
