using System;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;

namespace RadioSignal.Remote
{
    /// <summary>What the desktop hands a phone that paired over the LAN: as <see cref="ProbePairResponse"/>, plus the LAN key.</summary>
    public sealed record ProbeLanPairOffer(string Token, string ServerId, string ServerName, string LanKey,
        string? KeyPin = null, string? LanAddress = null);

    /// <summary>
    /// Pairing without reaching the desktop's address, for a phone that is only on the LAN (no VPN to the public
    /// hostname, no LAN HTTPS endpoint). The QR code carries a one-time 256-bit secret (<see cref="ProbeInvite.PairingSecret"/>).
    /// After scanning, the phone waits; the desktop, which already dialed the phone to find it unpaired, dials again
    /// with <see cref="ProbeMessageType.LanPairHello"/>, and the two run the LAN handshake (<see cref="ProbeLanSecurity"/>)
    /// with that secret as the key: each proves it holds it, so nobody else on the LAN can pose as either. Over the
    /// sealed link the desktop then sends the device token and LAN key (<see cref="ProbeLanPairOffer"/>), and the phone
    /// confirms once it has stored them.
    /// </summary>
    public static class ProbeLanPairing
    {
        /// <summary>
        /// The desktop's side: dials the phone and pairs it, if it has scanned the code (else
        /// <see cref="ProbeLanException"/> with <see cref="ProbeLanRefusal.NotPaired"/>: try again shortly).
        /// <paramref name="issue"/> pairs the phone in the registry (device id, name) and returns what it gets.
        /// Returns the phone's device id and name.
        /// </summary>
        public static (string DeviceId, string DeviceName) PairPhone(string host, int port, string serverId, string serverName, string secret,
            Func<string, string, ProbeLanPairOffer> issue, TimeSpan? timeout = null)
        {
            var limit = timeout ?? TimeSpan.FromSeconds(5);
            var raw = new SocketFrameLink(RemoteProbeRadio.OpenSocket(host, port, limit));
            using var timer = new Timer(_ => raw.Dispose(), null, limit, Timeout.InfiniteTimeSpan);
            try
            {
                var (link, deviceId, deviceName) = ProbeLanSecurity.Dial(raw, serverId, serverName, _ => secret, ProbeMessageType.LanPairHello);
                using var connection = new ProbeConnection(link);
                var offer = issue(deviceId, deviceName);
                connection.Send(ProbeMessageType.LanPairOffer, null, JsonSerializer.SerializeToUtf8Bytes(offer, ProbeJsonContext.Default.ProbeLanPairOffer));
                var (type, _) = connection.Receive();
                if (type != ProbeMessageType.LanPairDone)
                    throw new IOException("The phone didn't confirm the pairing.");
                return (deviceId, deviceName);
            }
            catch (ProbeLanException)
            {
                raw.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is EndOfStreamException or SocketException or ObjectDisposedException)
            {
                raw.Dispose();
                throw new IOException($"{host}:{port} closed the connection while pairing.", ex);
            }
        }

        /// <summary>
        /// The phone's side, for a <see cref="ProbeMessageType.LanPairHello"/> from the desktop whose code it scanned:
        /// the handshake keyed by the code's secret, then the desktop's offer. <paramref name="store"/> keeps the
        /// pairing before the phone confirms. Throws for a desktop that fails the check.
        /// </summary>
        internal static PairedDesktop Answer(IProbeFrameLink raw, ProbeLanSecurity.DesktopHello hello, ProbeInvite invite,
            string deviceId, string deviceName, Action<PairedDesktop> store)
        {
            var link = ProbeLanSecurity.Accept(raw, hello, new ProbeLanIdentity(deviceId, deviceName, invite.ServerId, invite.PairingSecret!));
            using var connection = new ProbeConnection(link);
            var (type, body) = connection.Receive();
            if (type != ProbeMessageType.LanPairOffer)
                throw new IOException("the desktop sent no pairing offer");
            var offer = JsonSerializer.Deserialize(body, ProbeJsonContext.Default.ProbeLanPairOffer)
                ?? throw new IOException("an empty pairing offer");
            if (offer.ServerId != invite.ServerId || string.IsNullOrEmpty(offer.Token) || string.IsNullOrEmpty(offer.LanKey))
                throw new IOException("a pairing offer that doesn't match the scanned code");
            // The address from the QR code stays the one the phone dials when away; the desktop's own LAN address comes first at home
            var paired = new PairedDesktop(invite.Address, offer.ServerId, offer.ServerName, deviceId, offer.Token,
                !string.IsNullOrEmpty(invite.KeyPin) ? invite.KeyPin : offer.KeyPin, IgnoreTrust: false, offer.LanKey, offer.LanAddress);
            store(paired);
            connection.Send(ProbeMessageType.LanPairDone, null);
            return paired;
        }
    }
}
