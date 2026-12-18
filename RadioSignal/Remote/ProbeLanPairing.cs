using System;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;

namespace RadioSignal.Remote
{
    /// <summary>
    /// What the desktop hands a phone that paired over the LAN: as <see cref="ProbePairResponse"/>, plus the LAN key.
    /// <paramref name="Address"/> is the desktop's address for the probe to dial (the one its pairing code shows); a
    /// probe paired by typed code has no QR code to take it from. Older phones ignore it. <paramref name="UpdateSigner"/>:
    /// the desktop's update key, for a Linux probe to take updates from it (see <see cref="PairedDesktop"/>).
    /// </summary>
    public sealed record ProbeLanPairOffer(string Token, string ServerId, string ServerName, string LanKey,
        string? KeyPin = null, string? LanAddress = null, string? Address = null, string? UpdateSigner = null);

    /// <summary>
    /// Pairing without reaching the desktop's address, for a phone that is only on the LAN (no VPN to the public
    /// hostname, no LAN HTTPS endpoint). The QR code carries a one-time 256-bit secret (<see cref="ProbeInvite.PairingSecret"/>).
    /// After scanning, the phone waits; the desktop, which already dialed the phone to find it unpaired, dials again
    /// with <see cref="ProbeMessageType.LanPairHello"/>, and the two run the LAN handshake (<see cref="ProbeLanSecurity"/>)
    /// with that secret as the key: each proves it holds it, so nobody else on the LAN can pose as either. Over the
    /// sealed link the desktop then sends the device token and LAN key (<see cref="ProbeLanPairOffer"/>), and the phone
    /// confirms once it has stored them.
    /// <para>
    /// A probe without a camera (the Windows / Linux probe) pairs by the 6-digit code instead: typed into it, it
    /// answers the desktop's poll with <see cref="ProbeLanRefusal.AwaitingCode"/>, and the desktop dials again with
    /// <see cref="ProbeMessageType.LanCodeHello"/>, a handshake keyed by the code through SPAKE2 (<see cref="ProbeCodePake"/>).
    /// The rest is the same.
    /// </para>
    /// </summary>
    public static class ProbeLanPairing
    {
        /// <summary>
        /// The desktop's side: dials the phone and pairs it, if it has scanned the code (else
        /// <see cref="ProbeLanException"/> with <see cref="ProbeLanRefusal.NotPaired"/>: try again shortly, or
        /// <see cref="ProbeLanRefusal.AwaitingCode"/>: pair it with <see cref="PairPhoneWithCode"/>).
        /// <paramref name="issue"/> pairs the phone in the registry (device id, name) and returns what it gets.
        /// Returns the phone's device id and name.
        /// </summary>
        public static (string DeviceId, string DeviceName) PairPhone(string host, int port, string serverId, string serverName, string secret,
            Func<string, string, ProbeLanPairOffer> issue, TimeSpan? timeout = null) =>
            Pair(host, port, timeout, raw => ProbeLanSecurity.Dial(raw, serverId, serverName, _ => secret, ProbeMessageType.LanPairHello), issue);

        /// <summary>
        /// The desktop's side for a probe with a code typed in: pairs it if the code is <paramref name="code"/>. Throws
        /// <see cref="ProbeLanException"/> with <see cref="ProbeLanRefusal.WrongCode"/> when the typed code differs (the
        /// probe drops it; count it as a wrong try), or <see cref="ProbeLanRefusal.NotPaired"/> when it has none.
        /// </summary>
        public static (string DeviceId, string DeviceName) PairPhoneWithCode(string host, int port, string serverId, string serverName, string code,
            Func<string, string, ProbeLanPairOffer> issue, TimeSpan? timeout = null) =>
            Pair(host, port, timeout, raw => ProbeLanSecurity.DialWithCode(raw, serverId, serverName, code), issue);

        private static (string DeviceId, string DeviceName) Pair(string host, int port, TimeSpan? timeout,
            Func<IProbeFrameLink, (IProbeFrameLink Link, string DeviceId, string DeviceName)> handshake, Func<string, string, ProbeLanPairOffer> issue)
        {
            var limit = timeout ?? TimeSpan.FromSeconds(5);
            var raw = new SocketFrameLink(RemoteProbeRadio.OpenSocket(host, port, limit));
            using var timer = new Timer(_ => raw.Dispose(), null, limit, Timeout.InfiniteTimeSpan);
            try
            {
                var (link, deviceId, deviceName) = handshake(raw);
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
            // The address from the QR code stays the one the phone dials when away; the desktop's own LAN address comes first at home
            return Receive(link, invite.ServerId, offer => new PairedDesktop(invite.Address, offer.ServerId, offer.ServerName, deviceId, offer.Token,
                !string.IsNullOrEmpty(invite.KeyPin) ? invite.KeyPin : offer.KeyPin, IgnoreTrust: false, offer.LanKey, offer.LanAddress, offer.UpdateSigner), store);
        }

        /// <summary>
        /// The probe's side, for a <see cref="ProbeMessageType.LanCodeHello"/> while <paramref name="code"/> is typed in:
        /// the SPAKE2 handshake, then the desktop's offer. The desktop's address and key pin come in the offer, over
        /// the link the code authenticated. Throws for a desktop whose code differs.
        /// </summary>
        internal static PairedDesktop AnswerCode(IProbeFrameLink raw, ProbeLanSecurity.DesktopHello hello, string code,
            string deviceId, string deviceName, Action<PairedDesktop> store)
        {
            var link = ProbeLanSecurity.AcceptCode(raw, hello, code, deviceId, deviceName);
            return Receive(link, hello.ServerId, offer =>
            {
                string address = !string.IsNullOrEmpty(offer.Address) ? offer.Address
                    : !string.IsNullOrEmpty(offer.LanAddress) ? offer.LanAddress
                    : throw new IOException("the desktop sent no address to reach it at");
                return new PairedDesktop(address, offer.ServerId, offer.ServerName, deviceId, offer.Token, offer.KeyPin, IgnoreTrust: false,
                    offer.LanKey, offer.LanAddress, offer.UpdateSigner);
            }, store);
        }

        private static PairedDesktop Receive(IProbeFrameLink link, string serverId, Func<ProbeLanPairOffer, PairedDesktop> pairing, Action<PairedDesktop> store)
        {
            using var connection = new ProbeConnection(link);
            var (type, body) = connection.Receive();
            if (type != ProbeMessageType.LanPairOffer)
                throw new IOException("the desktop sent no pairing offer");
            var offer = JsonSerializer.Deserialize(body, ProbeJsonContext.Default.ProbeLanPairOffer)
                ?? throw new IOException("an empty pairing offer");
            if (offer.ServerId != serverId || string.IsNullOrEmpty(offer.Token) || string.IsNullOrEmpty(offer.LanKey))
                throw new IOException("a pairing offer that doesn't match the desktop that asked");
            var paired = pairing(offer);
            store(paired);
            connection.Send(ProbeMessageType.LanPairDone, null);
            return paired;
        }
    }
}
