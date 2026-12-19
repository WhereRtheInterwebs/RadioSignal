using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace RadioSignal.Remote
{
    // ---- Updating a probe's software from its paired desktop, over the LAN -------------------------------------------
    //
    // The desktop dials the probe's LAN port with LanUpdateHello: the same handshake as its probe link, keyed by the LAN
    // key from pairing, so only the paired desktop gets in and everything after it is encrypted. The link never touches
    // the radio, so it works with no HackRF plugged in, and beside a probe session that's streaming. The same messages also run
    // over a probe link itself, after UpdateQuery (answered by UpdateInfo), so a probe that dials in from behind NAT
    // updates too: the desktop uses a link when the probe says in its hello that it can update (ProbeAbout.CanUpdate).
    //
    //   probe → desktop   UpdateInfo    JSON ProbeUpdateInfo (what runs, and whether it can update itself)
    //   desktop → probe   UpdateBegin   JSON ProbeUpdateOffer (version, runtime, size, SHA-256, the desktop's signature)
    //   probe → desktop   UpdateReply   ok, or why not
    //   desktop → probe   UpdateData…   the bundle (a .tar.gz of the published probe), in order
    //   desktop → probe   UpdateCommit
    //   probe → desktop   UpdateReply   staged (size, SHA-256 and signature checked), or why not
    //
    // The probe only stages the bundle: it runs unprivileged and can't write its own install. A root helper on the
    // board (linux/radiosignal-probe-update.sh, started by a systemd path unit) checks the signature again against the
    // signing key it pinned, installs it, restarts the probe, and rolls back if the new one doesn't come up. Its outcome
    // is in the next UpdateInfo's LastResult.

    /// <summary>What a probe runs, and whether it can take an update over the LAN.</summary>
    /// <param name="Version">The probe's informational version (e.g. "2026.1214.1530+e553d35").</param>
    /// <param name="Runtime">Its .NET runtime identifier ("linux-arm64"): a bundle must be built for it.</param>
    /// <param name="CanUpdate">It has the root helper that installs updates (a board from the probe image or install-pi.sh).</param>
    /// <param name="Reason">Why it can't, when it can't.</param>
    /// <param name="Busy">An update is being staged or installed now.</param>
    /// <param name="LastResult">How the last update went (the root helper's report), or null.</param>
    public sealed record ProbeUpdateInfo(string Version, string Runtime, bool CanUpdate, string? Reason = null, bool Busy = false,
        ProbeUpdateResult? LastResult = null);

    /// <summary>The root helper's report on an update.</summary>
    /// <param name="Outcome">"installed", "rolled-back" or "failed".</param>
    public sealed record ProbeUpdateResult(string Outcome, string Version, string Message, DateTimeOffset? At = null)
    {
        public bool Installed => Outcome == "installed";
    }

    /// <summary>An update the desktop offers: the bundle's identity, signed by the desktop's update key.</summary>
    /// <param name="Signature">ECDSA P-256 / SHA-256 over <see cref="ProbeUpdateSigner.SignedText"/>, base64 (DER).</param>
    /// <param name="SignerKey">The desktop's public key (SubjectPublicKeyInfo, base64): the probe's helper pins the first one.</param>
    public sealed record ProbeUpdateOffer(string Version, string Runtime, long Size, string Sha256, string Signature = "", string SignerKey = "");

    public sealed record ProbeUpdateReply(bool Ok, string Message);

    /// <summary>The probe's side of an update (the probe host implements it; null where a probe can't update).</summary>
    public interface IProbeUpdateTarget
    {
        ProbeUpdateInfo Info();

        /// <summary>Starts staging <paramref name="offer"/>. Throws <see cref="InvalidOperationException"/> (the message says why) to refuse it.</summary>
        IProbeUpdateStaging Begin(ProbeUpdateOffer offer);
    }

    /// <summary>A bundle being received. Disposing it before <see cref="Commit"/> throws away what arrived.</summary>
    public interface IProbeUpdateStaging : IDisposable
    {
        void Write(ReadOnlySpan<byte> data);

        /// <summary>Checks the whole bundle and hands it to the installer. Returns what to tell the desktop; throws <see cref="InvalidOperationException"/> when it doesn't check out.</summary>
        string Commit();
    }

    /// <summary>
    /// The probe's side of an update, message by message: on an update link of its own (<see cref="ProbeUpdateSession"/>),
    /// or on a probe link (<see cref="ProbeSession"/>, after <see cref="ProbeMessageType.UpdateQuery"/>).
    /// </summary>
    internal sealed class ProbeUpdateHandler : IDisposable
    {
        private readonly IProbeUpdateTarget _target;
        private readonly Action<string> _log;
        private readonly string _who;
        private readonly Action<ProbeMessageType, byte[]> _send;
        private IProbeUpdateStaging? _staging;
        private ProbeUpdateOffer? _offer;
        private long _received;

        public ProbeUpdateHandler(IProbeUpdateTarget target, Action<string> log, string who, Action<ProbeMessageType, byte[]> send)
        {
            _target = target;
            _log = log;
            _who = who;
            _send = send;
        }

        public void SendInfo() =>
            _send(ProbeMessageType.UpdateInfo, JsonSerializer.SerializeToUtf8Bytes(_target.Info(), ProbeJsonContext.Default.ProbeUpdateInfo));

        /// <summary>
        /// Handles one update message. Returns false when the desktop broke the order of things (the bundle in progress
        /// is dropped; an update link closes).
        /// </summary>
        public bool Handle(ProbeMessageType type, byte[] body)
        {
            switch (type)
            {
                case ProbeMessageType.UpdateQuery:
                    SendInfo();
                    return true;
                case ProbeMessageType.UpdateBegin:
                    Drop();
                    try
                    {
                        _offer = JsonSerializer.Deserialize(body, ProbeJsonContext.Default.ProbeUpdateOffer)
                            ?? throw new InvalidOperationException("An empty update offer.");
                        _staging = _target.Begin(_offer);
                        _received = 0;
                        _log($"{_who} is sending update {_offer.Version} ({_offer.Size / 1e6:0.0} MB)");
                        Reply(true, "");
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException or UnauthorizedAccessException)
                    {
                        _log($"Update refused: {ex.Message}");
                        Reply(false, ex.Message);
                    }
                    return true;
                case ProbeMessageType.UpdateData:
                    if (_staging == null)
                    {
                        Reply(false, "Bundle data before an accepted offer.");
                        return false;
                    }
                    _received += body.Length;
                    if (_received > _offer!.Size)
                    {
                        Drop();
                        Reply(false, $"More than the {_offer.Size} bytes offered.");
                        return false;
                    }
                    _staging.Write(body);
                    return true;
                case ProbeMessageType.UpdateCommit:
                    if (_staging == null)
                    {
                        Reply(false, "Nothing to commit.");
                        return false;
                    }
                    try
                    {
                        string message = _staging.Commit();
                        _staging = null;
                        _log($"Update {_offer!.Version} staged: the installer takes it from here");
                        Reply(true, message);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or CryptographicException)
                    {
                        _log($"Update {_offer!.Version} refused: {ex.Message}");
                        Reply(false, ex.Message);
                    }
                    finally
                    {
                        Drop();
                    }
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>The desktop went mid-update: throws away what arrived.</summary>
        public void Abandon(string why)
        {
            if (_staging != null)
                _log($"Update from {_who} stopped after {_received / 1e6:0.0} MB: {why}");
            Drop();
        }

        private void Drop()
        {
            _staging?.Dispose();
            _staging = null;
        }

        public void Dispose() => Drop();

        private void Reply(bool ok, string message) =>
            _send(ProbeMessageType.UpdateReply, JsonSerializer.SerializeToUtf8Bytes(new ProbeUpdateReply(ok, message), ProbeJsonContext.Default.ProbeUpdateReply));
    }

    /// <summary>The probe's side of the update link, after the LAN handshake.</summary>
    internal static class ProbeUpdateSession
    {
        /// <summary>A desktop that goes quiet this long mid-update is dropped (and its partial bundle with it).</summary>
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

        public static void Serve(IProbeFrameLink link, IProbeUpdateTarget target, Action<string> log)
        {
            using var connection = new ProbeConnection(link);
            using var idle = new Timer(_ => connection.Dispose(), null, IdleTimeout, Timeout.InfiniteTimeSpan);
            using var handler = new ProbeUpdateHandler(target, log, link.RemoteEndPoint, (type, body) => connection.Send(type, null, body));
            try
            {
                handler.SendInfo();
                while (true)
                {
                    var (type, body) = connection.Receive();
                    idle.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
                    if (!handler.Handle(type, body))
                        return;
                }
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or SocketException or InvalidDataException)
            {
                // The desktop went, or the disk filled (a write failed)
                handler.Abandon(ex.Message);
            }
        }
    }

    /// <summary>One conversation about an update: an update link of its own, or a probe link lent for it.</summary>
    internal interface IProbeUpdateChannel
    {
        void Send(ProbeMessageType type, ReadOnlySpan<byte> body);

        /// <summary>The probe's next update message. Throws <see cref="IOException"/> when it doesn't come within <paramref name="limit"/>.</summary>
        (ProbeMessageType Type, byte[] Body) Receive(TimeSpan limit, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The desktop's side of an update: over an update link it dials on the LAN (<see cref="ProbeUpdateSession"/>), or
    /// over the probe's own link, however that link runs (LAN, the probe dialing in from behind NAT, or the public
    /// address).
    /// </summary>
    public static class ProbeUpdateClient
    {
        public const int ChunkBytes = 256 * 1024;

        /// <summary>Dials the probe and asks what it runs. Throws like <see cref="RemoteProbeRadio.ConnectLan"/>.</summary>
        public static ProbeUpdateInfo QueryInfo(string host, int port, string serverId, Func<string, string?> lanKeyFor, string? expectedDeviceId = null,
            TimeSpan? timeout = null, string serverName = "")
        {
            using var connection = Open(host, port, serverId, lanKeyFor, expectedDeviceId, timeout ?? TimeSpan.FromSeconds(6), serverName, out var info);
            return info;
        }

        /// <summary>
        /// Asks the probe what it runs over its own link (<see cref="RemoteProbeRadio.CanUpdateOverLink"/>). Throws
        /// <see cref="IOException"/> when it doesn't answer.
        /// </summary>
        public static ProbeUpdateInfo QueryInfo(RemoteProbeRadio link, TimeSpan? timeout = null) =>
            link.UseUpdateChannel(channel => Ask(channel, timeout ?? TimeSpan.FromSeconds(6), CancellationToken.None));

        /// <summary>
        /// Sends <paramref name="bundle"/> (as <paramref name="offer"/> describes it, signed) to the probe, which stages it
        /// for its installer. Returns the probe's message. Throws <see cref="IOException"/> when the probe refuses it or
        /// the link fails; <see cref="OperationCanceledException"/> when cancelled.
        /// </summary>
        /// <param name="progress">Bytes sent so far.</param>
        public static string Push(string host, int port, string serverId, Func<string, string?> lanKeyFor, string? expectedDeviceId,
            ProbeUpdateOffer offer, Stream bundle, Action<long>? progress = null, CancellationToken cancellationToken = default, string serverName = "")
        {
            var connection = Open(host, port, serverId, lanKeyFor, expectedDeviceId, TimeSpan.FromSeconds(6), serverName, out var info);
            using var registration = cancellationToken.Register(connection.Dispose);
            try
            {
                return Send(new ConnectionChannel(connection), info, offer, bundle, progress, cancellationToken);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is IOException or ObjectDisposedException or SocketException)
            {
                throw new OperationCanceledException("Update cancelled.", ex, cancellationToken);
            }
            catch (Exception ex) when (ex is EndOfStreamException or SocketException or ObjectDisposedException)
            {
                throw new IOException($"The probe closed the update link: {ex.Message}", ex);
            }
            finally
            {
                connection.Dispose();
            }
        }

        /// <summary>
        /// <see cref="Push(string, int, string, Func{string, string?}, string?, ProbeUpdateOffer, Stream, Action{long}?, CancellationToken, string)"/>
        /// over the probe's own link, beside whatever it streams. Cancelling leaves the link up; the probe throws away
        /// what arrived.
        /// </summary>
        public static string Push(RemoteProbeRadio link, ProbeUpdateOffer offer, Stream bundle, Action<long>? progress = null,
            CancellationToken cancellationToken = default) =>
            link.UseUpdateChannel(channel =>
            {
                var info = Ask(channel, TimeSpan.FromSeconds(6), cancellationToken);
                try
                {
                    return Send(channel, info, offer, bundle, progress, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // A commit of a partial bundle fails its checks, and the probe drops it (the answer is drained next time)
                    try { channel.Send(ProbeMessageType.UpdateCommit, default); } catch { }
                    throw;
                }
            });

        private static ProbeUpdateInfo Ask(IProbeUpdateChannel channel, TimeSpan limit, CancellationToken cancellationToken)
        {
            channel.Send(ProbeMessageType.UpdateQuery, default);
            var (type, body) = channel.Receive(limit, cancellationToken);
            if (type != ProbeMessageType.UpdateInfo)
                throw new IOException("The probe didn't answer what it runs.");
            return JsonSerializer.Deserialize(body, ProbeJsonContext.Default.ProbeUpdateInfo) ?? throw new IOException("An empty update info.");
        }

        private static string Send(IProbeUpdateChannel channel, ProbeUpdateInfo info, ProbeUpdateOffer offer, Stream bundle, Action<long>? progress,
            CancellationToken cancellationToken)
        {
            if (!info.CanUpdate)
                throw new IOException(info.Reason ?? "This probe can't install updates.");
            if (!string.Equals(info.Runtime, offer.Runtime, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The probe runs {info.Runtime}, the bundle is for {offer.Runtime}.");
            channel.Send(ProbeMessageType.UpdateBegin, JsonSerializer.SerializeToUtf8Bytes(offer, ProbeJsonContext.Default.ProbeUpdateOffer));
            ExpectOk(channel, TimeSpan.FromSeconds(20), cancellationToken);

            byte[] buffer = new byte[ChunkBytes];
            long sent = 0;
            int read;
            while ((read = bundle.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                channel.Send(ProbeMessageType.UpdateData, buffer.AsSpan(0, read));
                sent += read;
                progress?.Invoke(sent);
            }
            if (sent != offer.Size)
                throw new IOException($"The bundle is {sent} bytes, the offer said {offer.Size}.");
            channel.Send(ProbeMessageType.UpdateCommit, default);
            // The probe hashes and checks the whole bundle (a few seconds on a Pi 3)
            return ExpectOk(channel, TimeSpan.FromMinutes(2), cancellationToken);
        }

        private static ProbeConnection Open(string host, int port, string serverId, Func<string, string?> lanKeyFor, string? expectedDeviceId,
            TimeSpan limit, string serverName, out ProbeUpdateInfo info)
        {
            var (link, deviceId) = RemoteProbeRadio.DialLan(host, port, serverId, lanKeyFor, limit, serverName, ProbeMessageType.LanUpdateHello);
            var connection = new ProbeConnection(link);
            try
            {
                if (expectedDeviceId != null && deviceId != expectedDeviceId)
                    throw new IOException($"Another probe answers at {host}:{port} now.");
                var (type, body) = ReceiveWithin(connection, limit);
                if (type != ProbeMessageType.UpdateInfo)
                    throw new IOException("The probe didn't answer the update link.");
                info = JsonSerializer.Deserialize(body, ProbeJsonContext.Default.ProbeUpdateInfo) ?? throw new IOException("An empty update info.");
                return connection;
            }
            catch (Exception ex)
            {
                connection.Dispose();
                if (ex is EndOfStreamException or ObjectDisposedException or SocketException)
                    throw new IOException($"{host}:{port} closed the update link: it doesn't take updates over the LAN (a phone, or a probe older than LAN updates).", ex);
                throw;
            }
        }

        private static string ExpectOk(IProbeUpdateChannel channel, TimeSpan limit, CancellationToken cancellationToken)
        {
            var (type, body) = channel.Receive(limit, cancellationToken);
            if (type != ProbeMessageType.UpdateReply)
                throw new IOException("The probe answered the update with something else.");
            var reply = JsonSerializer.Deserialize(body, ProbeJsonContext.Default.ProbeUpdateReply) ?? throw new IOException("An empty update reply.");
            if (!reply.Ok)
                throw new IOException(reply.Message);
            return reply.Message;
        }

        private static (ProbeMessageType, byte[]) ReceiveWithin(ProbeConnection connection, TimeSpan limit)
        {
            using var timer = new Timer(_ => connection.Dispose(), null, limit, Timeout.InfiniteTimeSpan);
            try
            {
                return connection.Receive();
            }
            catch (ObjectDisposedException ex)
            {
                throw new IOException($"The probe didn't answer within {limit.TotalSeconds:0} s.", ex);
            }
        }

        /// <summary>An update link of its own (cancelling disposes it, which ends a wait).</summary>
        private sealed class ConnectionChannel(ProbeConnection connection) : IProbeUpdateChannel
        {
            public void Send(ProbeMessageType type, ReadOnlySpan<byte> body) => connection.Send(type, null, body);

            public (ProbeMessageType Type, byte[] Body) Receive(TimeSpan limit, CancellationToken cancellationToken) => ReceiveWithin(connection, limit);
        }
    }

    /// <summary>
    /// The desktop's update signing key (ECDSA P-256), and the checks on both sides. The probe's root helper pins the
    /// first key that signs an update it installs (or the one the image was built with), so a probe whose service
    /// account was taken over still can't get root by staging its own "update".
    /// </summary>
    public sealed partial class ProbeUpdateSigner : IDisposable
    {
        private readonly ECDsa _key;

        private ProbeUpdateSigner(ECDsa key) => _key = key;

        /// <summary>Where the desktop keeps its key by default (next to its probe list).</summary>
        public static string DefaultPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "probe-update-key.pem");

        /// <summary>The public half, written beside the key, for building a probe image that trusts this desktop from the start.</summary>
        public static string PublicPathFor(string privateKeyPath) =>
            Path.Combine(Path.GetDirectoryName(privateKeyPath) ?? ".", "probe-update-signer.pem");

        /// <summary>Loads the key at <paramref name="path"/>, or makes one there (and its public half beside it).</summary>
        public static ProbeUpdateSigner LoadOrCreate(string path)
        {
            var key = ECDsa.Create();
            if (File.Exists(path))
            {
                key.ImportFromPem(File.ReadAllText(path));
            }
            else
            {
                key.GenerateKey(ECCurve.NamedCurves.nistP256);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
            }
            var signer = new ProbeUpdateSigner(key);
            string publicPath = PublicPathFor(path);
            if (!File.Exists(publicPath) || File.ReadAllText(publicPath).Trim() != signer.PublicKeyPem.Trim())
                File.WriteAllText(publicPath, signer.PublicKeyPem + "\n");
            return signer;
        }

        /// <summary>A throwaway key (tests).</summary>
        public static ProbeUpdateSigner CreateEphemeral() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

        public string PublicKey => Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());

        public string PublicKeyPem => _key.ExportSubjectPublicKeyInfoPem();

        /// <summary>A short fingerprint of the public key, to show.</summary>
        public string Fingerprint => FingerprintOf(PublicKey);

        public static string FingerprintOf(string publicKeyBase64) =>
            Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(publicKeyBase64)), 0, 8).ToLowerInvariant();

        /// <summary>Whether two public keys (SPKI, base64) are the same key; false when either isn't base64.</summary>
        public static bool SameKey(string? a, string? b)
        {
            try
            {
                return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
                    Convert.FromBase64String(a).AsSpan().SequenceEqual(Convert.FromBase64String(b));
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>Signs an offer for a bundle of <paramref name="size"/> bytes with SHA-256 <paramref name="sha256"/> (hex).</summary>
        public ProbeUpdateOffer Sign(string version, string runtime, long size, string sha256)
        {
            var offer = new ProbeUpdateOffer(version, runtime, size, sha256.ToLowerInvariant());
            byte[] signature = _key.SignData(SignedText(offer), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return offer with { Signature = Convert.ToBase64String(signature), SignerKey = PublicKey };
        }

        /// <summary>What the signature covers: everything that identifies the bundle.</summary>
        public static byte[] SignedText(ProbeUpdateOffer offer) =>
            Encoding.UTF8.GetBytes($"RadioSignal probe update v1\n{offer.Version}\n{offer.Runtime}\n{offer.Size}\n{offer.Sha256.ToLowerInvariant()}\n");

        /// <summary>Null when <paramref name="offer"/> is signed by <paramref name="publicKeyBase64"/>; otherwise why not.</summary>
        public static string? Verify(ProbeUpdateOffer offer, string publicKeyBase64)
        {
            try
            {
                using var key = ECDsa.Create();
                key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
                return key.VerifyData(SignedText(offer), Convert.FromBase64String(offer.Signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
                    ? null
                    : "The update's signature doesn't match its signing key.";
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                return $"The update's signature can't be checked: {ex.Message}";
            }
        }

        /// <summary>The base64 key in a PEM "PUBLIC KEY" file (what the probe pins).</summary>
        public static string PublicKeyFromPem(string pem)
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(pem);
            return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        }

        public static string PemFromPublicKey(string publicKeyBase64)
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            return key.ExportSubjectPublicKeyInfoPem();
        }

        /// <summary>A version string safe to put in file names and shell scripts.</summary>
        public static bool IsSafeVersion(string? version) => version != null && SafeVersion().IsMatch(version);

        [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.+_-]{0,99}$")]
        private static partial Regex SafeVersion();

        public void Dispose() => _key.Dispose();
    }
}
