using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RadioSignal.Remote
{
    /// <summary>What the phone's LAN listener needs to accept its paired desktop: who it is, and the LAN key from pairing.</summary>
    public sealed record ProbeLanIdentity(string DeviceId, string DeviceName, string ServerId, string LanKey);

    public enum ProbeLanRefusal
    {
        /// <summary>The phone isn't paired with this desktop (or with any): pair it with the QR code.</summary>
        NotPaired,
        /// <summary>The phone says it's paired, but this desktop doesn't know it (revoked here): pair it again.</summary>
        UnknownDevice,
        /// <summary>The two sides' LAN keys differ (one of them paired again since): pair it again.</summary>
        WrongKey,
        /// <summary>The phone is paired with this desktop, but its probe isn't started: start it on the phone.</summary>
        ProbeStopped,
        /// <summary>The probe isn't paired, but a pairing code was typed into it: pair it with <see cref="ProbeLanSecurity.DialWithCode"/>.</summary>
        AwaitingCode,
        /// <summary>The code typed into the probe isn't this desktop's (key confirmation failed).</summary>
        WrongCode,
    }

    /// <summary>The desktop dialed a probe on the LAN and the pairing check failed. The message is ready to show.</summary>
    public sealed class ProbeLanException : IOException
    {
        public ProbeLanException(ProbeLanRefusal refusal, string message, string? deviceId = null, string? deviceName = null)
            : base(message)
        {
            Refusal = refusal;
            DeviceId = deviceId;
            DeviceName = deviceName;
        }

        public ProbeLanRefusal Refusal { get; }

        public string? DeviceId { get; }

        public string? DeviceName { get; }
    }

    /// <summary>
    /// The paired LAN link: the desktop dials the phone's listener (<see cref="ProbeServer"/>) over plain TCP, and this
    /// turns that into a mutually authenticated, encrypted link before any probe message crosses it.
    /// <para>
    /// Both sides hold the 256-bit LAN key the desktop handed out at pairing (<see cref="ProbePairResponse.LanKey"/>).
    /// Each side sends a random nonce and an ephemeral P-256 key; the session keys come from HKDF over the ECDH secret,
    /// salted with the LAN key, with the whole handshake transcript as context. So only the two paired sides can
    /// derive them, a recorded session stays unreadable even if the LAN key leaks later, and each side proves it holds
    /// the keys (an HMAC) before the other trusts it. From then on every frame travels sealed with AES-256-GCM, one key
    /// per direction, its nonce the frame counter.
    /// </para>
    /// <code>
    ///   desktop → phone  LanHello:   u32 magic, u16 version, string serverId, string serverName, nonce[32], point[64]
    ///   phone → desktop  LanReply:   u8 status (0 ok, 1 not paired with this desktop, 2 paired but the probe isn't started,
    ///                                3 not paired but a pairing code is typed in: see DialWithCode),
    ///                                string deviceId, string deviceName,
    ///                                then when ok: nonce[32], point[64], proof[32]
    ///   desktop → phone  LanConfirm: proof[32]
    ///   then both ways   Sealed:     AES-GCM(frame) ‖ tag[16]
    /// </code>
    /// </summary>
    internal static class ProbeLanSecurity
    {
        private const int NonceBytes = 32;
        private const int CoordinateBytes = 32;
        private const int ProofBytes = 32;
        private const int TagBytes = 16;
        private const byte StatusOk = 0;
        private const byte StatusNotPaired = 1;
        private const byte StatusProbeStopped = 2;
        private const byte StatusAwaitingCode = 3;

        private static readonly byte[] CodeContext = Encoding.ASCII.GetBytes("RadioSignal probe LAN code pairing v1");

        private static readonly byte[] Context = Encoding.ASCII.GetBytes("RadioSignal probe LAN link v1");
        private static readonly byte[] DesktopProofLabel = Encoding.ASCII.GetBytes("desktop");
        private static readonly byte[] PhoneProofLabel = Encoding.ASCII.GetBytes("phone");

        /// <summary>A new LAN key: 32 random bytes, base64url.</summary>
        public static string NewKey() => ProbeBase64Url.Encode(RandomNumberGenerator.GetBytes(32));

        /// <summary>
        /// The desktop's side, on a fresh connection to a phone: returns the sealed link and who answered. Throws
        /// <see cref="ProbeLanException"/> when the pairing check fails, <see cref="IOException"/> for anything else.
        /// </summary>
        /// <param name="lanKeyFor">The LAN key of a paired phone, by device id; null for a phone this desktop doesn't know.</param>
        public static (IProbeFrameLink Link, string DeviceId, string DeviceName) Dial(IProbeFrameLink link, string serverId, string serverName, Func<string, string?> lanKeyFor,
            ProbeMessageType helloType = ProbeMessageType.LanHello)
        {
            using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] nonceD = RandomNumberGenerator.GetBytes(NonceBytes);
            byte[] hello = Body(w =>
            {
                w.Write(ProbeProtocol.Magic);
                w.Write(ProbeProtocol.Version);
                ProbeProtocol.WriteString(w, serverId);
                ProbeProtocol.WriteString(w, serverName);
                w.Write(nonceD);
                WritePoint(w, ecdh);
            });
            Send(link, helloType, hello);

            var (type, reply) = link.Read();
            if (type != ProbeMessageType.LanReply || reply.Length < 1)
                throw new IOException($"{link.RemoteEndPoint} isn't a paired RadioSignal probe (or its app is older than this desktop).");
            ReadOnlySpan<byte> span = reply;
            byte status = span[0];
            span = span.Slice(1);
            string deviceId = ProbeProtocol.ReadString(ref span);
            string deviceName = ProbeProtocol.ReadString(ref span);
            if (status == StatusNotPaired)
                throw new ProbeLanException(ProbeLanRefusal.NotPaired,
                    $"{Named(deviceName)} isn't paired with this desktop. Scan the pairing code with it, or type the code into it.", deviceId, deviceName);
            if (status == StatusAwaitingCode)
                throw new ProbeLanException(ProbeLanRefusal.AwaitingCode,
                    $"{Named(deviceName)} has a pairing code typed in: pairing with it.", deviceId, deviceName);
            if (status == StatusProbeStopped)
                throw new ProbeLanException(ProbeLanRefusal.ProbeStopped,
                    $"{Named(deviceName)} is paired, but its probe isn't started. Tap Start probe on the phone.", deviceId, deviceName);
            if (status != StatusOk || span.Length != NonceBytes + 2 * CoordinateBytes + ProofBytes)
                throw new IOException($"{link.RemoteEndPoint} answered the LAN handshake with something this desktop doesn't understand.");
            string? lanKey = lanKeyFor(deviceId);
            if (lanKey == null)
                throw new ProbeLanException(ProbeLanRefusal.UnknownDevice,
                    $"{Named(deviceName)} isn't paired with this desktop any more (revoked, or paired before LAN links). Pair it again.", deviceId, deviceName);

            byte[] pointP = span.Slice(NonceBytes, 2 * CoordinateBytes).ToArray();
            byte[] proofP = span.Slice(NonceBytes + 2 * CoordinateBytes).ToArray();
            byte[] replyCore = reply.AsSpan(0, reply.Length - ProofBytes).ToArray();
            var keys = Derive(ecdh, pointP, lanKey, hello, replyCore);
            if (!CryptographicOperations.FixedTimeEquals(proofP, HMACSHA256.HashData(keys.PhoneProof, PhoneProofLabel)))
                throw new ProbeLanException(ProbeLanRefusal.WrongKey,
                    $"{Named(deviceName)} has a different LAN key from this desktop's (one side paired again since). Pair it again.", deviceId, deviceName);
            Send(link, ProbeMessageType.LanConfirm, HMACSHA256.HashData(keys.DesktopProof, DesktopProofLabel));
            return (new SealedFrameLink(link, keys.DesktopToPhone, keys.PhoneToDesktop), deviceId, deviceName);
        }

        /// <summary>
        /// The phone's side, on a connection a desktop opened: returns the sealed link, or null when the desktop isn't
        /// the paired one (told so, then the caller closes). Throws <see cref="IOException"/> for a desktop that fails
        /// the check or doesn't speak the handshake.
        /// </summary>
        public static IProbeFrameLink? Answer(IProbeFrameLink link, ProbeLanIdentity identity) => Answer(link, identity, out _);

        /// <summary>
        /// <see cref="Answer(IProbeFrameLink, ProbeLanIdentity)"/>, also saying which link the desktop opened:
        /// <see cref="ProbeMessageType.LanHello"/> (a probe session) or <see cref="ProbeMessageType.LanUpdateHello"/>
        /// (a software update, <see cref="ProbeUpdateSession"/>).
        /// </summary>
        public static IProbeFrameLink? Answer(IProbeFrameLink link, ProbeLanIdentity identity, out ProbeMessageType helloType)
        {
            var hello = ReadHello(link);
            helloType = hello.Type;
            // A desktop that wants to pair talks to the responder, not to a running probe
            if (hello.ServerId != identity.ServerId || hello.Type is ProbeMessageType.LanPairHello or ProbeMessageType.LanCodeHello)
            {
                Refuse(link, paired: false, identity.DeviceId, identity.DeviceName);
                return null;
            }
            return Accept(link, hello, identity);
        }

        /// <summary>A desktop's opening message, read on the phone.</summary>
        /// <param name="Type"><see cref="ProbeMessageType.LanHello"/>, or <see cref="ProbeMessageType.LanPairHello"/> to pair (<see cref="ProbeLanPairing"/>),
        /// or <see cref="ProbeMessageType.LanCodeHello"/> to pair by a typed code (<see cref="Point"/> is then the SPAKE2 share).</param>
        public sealed record DesktopHello(string ServerId, string ServerName, byte[] Raw, byte[] Point, ProbeMessageType Type = ProbeMessageType.LanHello);

        /// <summary>Reads the desktop's opening message; throws <see cref="IOException"/> for anything else.</summary>
        public static DesktopHello ReadHello(IProbeFrameLink link)
        {
            var (type, hello) = link.Read();
            if (type is not (ProbeMessageType.LanHello or ProbeMessageType.LanPairHello or ProbeMessageType.LanCodeHello or ProbeMessageType.LanUpdateHello) ||
                hello.Length < 6 || BinaryPrimitives.ReadUInt32LittleEndian(hello) != ProbeProtocol.Magic)
                throw new IOException("not a RadioSignal desktop (or one older than this app)");
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hello.AsSpan(4));
            if (version != ProbeProtocol.Version)
                throw new IOException($"the desktop speaks protocol version {version}; this probe speaks {ProbeProtocol.Version}");
            ReadOnlySpan<byte> span = hello.AsSpan(6);
            string serverId, serverName;
            try
            {
                serverId = ProbeProtocol.ReadString(ref span);
                serverName = ProbeProtocol.ReadString(ref span);
            }
            catch (ArgumentOutOfRangeException)
            {
                throw new IOException("a malformed LAN hello");
            }
            if (type == ProbeMessageType.LanCodeHello)
            {
                if (span.Length != ProbeCodePake.ElementBytes)
                    throw new IOException("a malformed LAN code hello");
                return new DesktopHello(serverId, serverName, hello, span.ToArray(), type);
            }
            if (span.Length != NonceBytes + 2 * CoordinateBytes)
                throw new IOException("a malformed LAN hello");
            return new DesktopHello(serverId, serverName, hello, span.Slice(NonceBytes).ToArray(), type);
        }

        /// <summary>
        /// Tells the desktop it can't have this phone now: not paired with it (<paramref name="paired"/> false), or
        /// paired but with the probe stopped. The caller closes the connection after.
        /// </summary>
        public static void Refuse(IProbeFrameLink link, bool paired, string deviceId, string deviceName) =>
            SendStatus(link, paired ? StatusProbeStopped : StatusNotPaired, deviceId, deviceName);

        /// <summary>
        /// Tells a desktop that dialed an unpaired probe that a pairing code was typed into it: the desktop then pairs
        /// it with <see cref="DialWithCode"/>. The caller closes the connection after.
        /// </summary>
        public static void RefuseAwaitingCode(IProbeFrameLink link, string deviceId, string deviceName) =>
            SendStatus(link, StatusAwaitingCode, deviceId, deviceName);

        private static void SendStatus(IProbeFrameLink link, byte status, string deviceId, string deviceName) =>
            Send(link, ProbeMessageType.LanReply, Body(w =>
            {
                w.Write(status);
                ProbeProtocol.WriteString(w, deviceId);
                ProbeProtocol.WriteString(w, deviceName);
            }));

        // ---- Pairing by a code typed into the probe: SPAKE2 (ProbeCodePake) instead of the LAN key --------------------
        //
        //   desktop → probe  LanCodeHello: u32 magic, u16 version, string serverId, string serverName, X[256]
        //   probe → desktop  LanReply:     u8 status (0 ok, 1 no code typed in), string deviceId, string deviceName,
        //                                  then when ok: Y[256], proof[32]
        //   desktop → probe  LanConfirm:   proof[32]
        //   then both ways   Sealed
        //
        // The session keys come from HKDF over K, salted with the code's scalar, with the whole transcript as context.
        // The probe's proof goes first: that is safe with SPAKE2, since a party without the code learns nothing from it
        // that would test a second guess.

        /// <summary>
        /// The desktop's side, on a fresh connection to a probe that said <see cref="ProbeLanRefusal.AwaitingCode"/>:
        /// pairs by <paramref name="code"/> and returns the sealed link and who answered. Throws
        /// <see cref="ProbeLanException"/> with <see cref="ProbeLanRefusal.WrongCode"/> when the probe's code differs, or
        /// <see cref="ProbeLanRefusal.NotPaired"/> when it has none (any more).
        /// </summary>
        public static (IProbeFrameLink Link, string DeviceId, string DeviceName) DialWithCode(IProbeFrameLink link, string serverId, string serverName, string code)
        {
            var pake = ProbeCodePake.ForDesktop(code);
            byte[] hello = Body(w =>
            {
                w.Write(ProbeProtocol.Magic);
                w.Write(ProbeProtocol.Version);
                ProbeProtocol.WriteString(w, serverId);
                ProbeProtocol.WriteString(w, serverName);
                w.Write(pake.Share);
            });
            Send(link, ProbeMessageType.LanCodeHello, hello);

            var (type, reply) = link.Read();
            if (type != ProbeMessageType.LanReply || reply.Length < 1)
                throw new IOException($"{link.RemoteEndPoint} doesn't pair by typed code (or its app is older than this desktop).");
            ReadOnlySpan<byte> span = reply;
            byte status = span[0];
            span = span.Slice(1);
            string deviceId = ProbeProtocol.ReadString(ref span);
            string deviceName = ProbeProtocol.ReadString(ref span);
            if (status == StatusNotPaired)
                throw new ProbeLanException(ProbeLanRefusal.NotPaired,
                    $"{Named(deviceName)} has no pairing code typed in. Type this desktop's code into it.", deviceId, deviceName);
            if (status != StatusOk || span.Length != ProbeCodePake.ElementBytes + ProofBytes)
                throw new IOException($"{link.RemoteEndPoint} answered the code pairing with something this desktop doesn't understand.");

            byte[] secret = pake.SecretFrom(span[..ProbeCodePake.ElementBytes]);
            byte[] proofP = span.Slice(ProbeCodePake.ElementBytes).ToArray();
            byte[] replyCore = reply.AsSpan(0, reply.Length - ProofBytes).ToArray();
            var keys = DeriveFromCode(secret, code, hello, replyCore);
            if (!CryptographicOperations.FixedTimeEquals(proofP, HMACSHA256.HashData(keys.PhoneProof, PhoneProofLabel)))
                throw new ProbeLanException(ProbeLanRefusal.WrongCode,
                    $"The code typed into {Named(deviceName)} isn't this desktop's. Type it again.", deviceId, deviceName);
            Send(link, ProbeMessageType.LanConfirm, HMACSHA256.HashData(keys.DesktopProof, DesktopProofLabel));
            return (new SealedFrameLink(link, keys.DesktopToPhone, keys.PhoneToDesktop), deviceId, deviceName);
        }

        /// <summary>
        /// The probe's side, for a <see cref="ProbeMessageType.LanCodeHello"/> while <paramref name="code"/> is typed in:
        /// returns the sealed link, or throws <see cref="IOException"/> when the desktop's code differs.
        /// </summary>
        internal static IProbeFrameLink AcceptCode(IProbeFrameLink link, DesktopHello desktop, string code, string deviceId, string deviceName)
        {
            var pake = ProbeCodePake.ForProbe(code);
            byte[] secret = pake.SecretFrom(desktop.Point);
            byte[] replyCore = Body(w =>
            {
                w.Write(StatusOk);
                ProbeProtocol.WriteString(w, deviceId);
                ProbeProtocol.WriteString(w, deviceName);
                w.Write(pake.Share);
            });
            var keys = DeriveFromCode(secret, code, desktop.Raw, replyCore);
            byte[] reply = new byte[replyCore.Length + ProofBytes];
            replyCore.CopyTo(reply, 0);
            HMACSHA256.HashData(keys.PhoneProof, PhoneProofLabel).CopyTo(reply, replyCore.Length);
            Send(link, ProbeMessageType.LanReply, reply);

            ProbeMessageType confirmType;
            byte[] proofD;
            try
            {
                (confirmType, proofD) = link.Read();
            }
            catch (EndOfStreamException)
            {
                // The desktop found our proof wrong and hung up: its code is a different one
                throw new IOException("the desktop's pairing code doesn't match the one typed in");
            }
            if (confirmType != ProbeMessageType.LanConfirm ||
                !CryptographicOperations.FixedTimeEquals(proofD, HMACSHA256.HashData(keys.DesktopProof, DesktopProofLabel)))
                throw new IOException("the desktop's pairing code doesn't match the one typed in");
            return new SealedFrameLink(link, keys.PhoneToDesktop, keys.DesktopToPhone);
        }

        private static SessionKeys DeriveFromCode(byte[] secret, string code, byte[] hello, byte[] replyCore)
        {
            byte[] salt = ProbeCodePake.Encode(ProbeCodePake.CodeScalar(code));
            byte[] transcript = new byte[hello.Length + replyCore.Length];
            hello.CopyTo(transcript, 0);
            replyCore.CopyTo(transcript, hello.Length);
            byte[] info = new byte[CodeContext.Length + 32];
            CodeContext.CopyTo(info, 0);
            SHA256.HashData(transcript).CopyTo(info, CodeContext.Length);
            byte[] okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 4 * 32, salt, info);
            return new SessionKeys(okm[..32], okm[32..64], okm[64..96], okm[96..]);
        }

        /// <summary>The rest of the phone's side for the paired desktop: the key exchange and proofs, then the sealed link.</summary>
        internal static IProbeFrameLink Accept(IProbeFrameLink link, DesktopHello desktop, ProbeLanIdentity identity)
        {
            byte[] hello = desktop.Raw, pointD = desktop.Point;

            using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] nonceP = RandomNumberGenerator.GetBytes(NonceBytes);
            byte[] replyCore = Body(w =>
            {
                w.Write(StatusOk);
                ProbeProtocol.WriteString(w, identity.DeviceId);
                ProbeProtocol.WriteString(w, identity.DeviceName);
                w.Write(nonceP);
                WritePoint(w, ecdh);
            });
            var keys = Derive(ecdh, pointD, identity.LanKey, hello, replyCore);
            byte[] proofP = HMACSHA256.HashData(keys.PhoneProof, PhoneProofLabel);
            byte[] reply = new byte[replyCore.Length + ProofBytes];
            replyCore.CopyTo(reply, 0);
            proofP.CopyTo(reply, replyCore.Length);
            Send(link, ProbeMessageType.LanReply, reply);

            var (confirmType, proofD) = link.Read();
            if (confirmType != ProbeMessageType.LanConfirm ||
                !CryptographicOperations.FixedTimeEquals(proofD, HMACSHA256.HashData(keys.DesktopProof, DesktopProofLabel)))
                throw new IOException("the desktop didn't prove it holds this phone's LAN key");
            return new SealedFrameLink(link, keys.PhoneToDesktop, keys.DesktopToPhone);
        }

        private sealed record SessionKeys(byte[] DesktopToPhone, byte[] PhoneToDesktop, byte[] DesktopProof, byte[] PhoneProof);

        private static SessionKeys Derive(ECDiffieHellman mine, byte[] theirPoint, string lanKey, byte[] hello, byte[] replyCore)
        {
            byte[] salt;
            try
            {
                salt = ProbeBase64Url.Decode(lanKey);
            }
            catch (FormatException)
            {
                throw new IOException("the stored LAN key is damaged: pair again");
            }
            using var theirs = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = theirPoint[..CoordinateBytes], Y = theirPoint[CoordinateBytes..] },
            });
            byte[] secret;
            try
            {
                secret = mine.DeriveKeyFromHash(theirs.PublicKey, HashAlgorithmName.SHA256);
            }
            catch (CryptographicException ex)
            {
                throw new IOException("the other side's key isn't a valid P-256 point", ex);
            }
            byte[] transcript = new byte[hello.Length + replyCore.Length];
            hello.CopyTo(transcript, 0);
            replyCore.CopyTo(transcript, hello.Length);
            byte[] info = new byte[Context.Length + 32];
            Context.CopyTo(info, 0);
            SHA256.HashData(transcript).CopyTo(info, Context.Length);
            byte[] okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 4 * 32, salt, info);
            return new SessionKeys(okm[..32], okm[32..64], okm[64..96], okm[96..]);
        }

        private static void WritePoint(BinaryWriter w, ECDiffieHellman ecdh)
        {
            var q = ecdh.ExportParameters(includePrivateParameters: false).Q;
            w.Write(Pad(q.X!));
            w.Write(Pad(q.Y!));
        }

        private static byte[] Pad(byte[] coordinate)
        {
            if (coordinate.Length == CoordinateBytes)
                return coordinate;
            var padded = new byte[CoordinateBytes];
            coordinate.CopyTo(padded, CoordinateBytes - coordinate.Length);
            return padded;
        }

        private static byte[] Body(Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                write(w);
            return stream.ToArray();
        }

        /// <summary>One frame straight on the link (the handshake runs before <see cref="ProbeConnection"/> exists).</summary>
        private static void Send(IProbeFrameLink link, ProbeMessageType type, byte[] body)
        {
            byte[] frame = new byte[ProbeProtocol.HeaderBytes + body.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
            frame[4] = (byte)type;
            body.CopyTo(frame, ProbeProtocol.HeaderBytes);
            link.Write(frame);
        }

        private static string Named(string deviceName) => string.IsNullOrWhiteSpace(deviceName) ? "That phone" : deviceName;

        /// <summary>
        /// Every frame sealed whole (header included) as the body of one <see cref="ProbeMessageType.Sealed"/> frame:
        /// AES-256-GCM, a key per direction, nonce = the frame's number in that direction. A frame that was altered,
        /// replayed, dropped or reordered fails to open, which ends the link.
        /// </summary>
        private sealed class SealedFrameLink : IProbeFrameLink
        {
            private readonly IProbeFrameLink _inner;
            private readonly AesGcm _seal, _open;
            private ulong _sent, _received; // writes are serialized by ProbeConnection; reads belong to one thread

            public SealedFrameLink(IProbeFrameLink inner, byte[] sendKey, byte[] receiveKey)
            {
                _inner = inner;
                _seal = new AesGcm(sendKey, TagBytes);
                _open = new AesGcm(receiveKey, TagBytes);
            }

            public string RemoteEndPoint => _inner.RemoteEndPoint;

            public void Write(ReadOnlyMemory<byte> frame)
            {
                int sealedLength = frame.Length + TagBytes;
                byte[] outer = new byte[ProbeProtocol.HeaderBytes + sealedLength];
                BinaryPrimitives.WriteUInt32LittleEndian(outer, (uint)sealedLength);
                outer[4] = (byte)ProbeMessageType.Sealed;
                Span<byte> nonce = stackalloc byte[12];
                BinaryPrimitives.WriteUInt64LittleEndian(nonce.Slice(4), _sent++);
                var body = outer.AsSpan(ProbeProtocol.HeaderBytes);
                _seal.Encrypt(nonce, frame.Span, body[..frame.Length], body[frame.Length..]);
                _inner.Write(outer);
            }

            public (ProbeMessageType Type, byte[] Body) Read()
            {
                var (type, body) = _inner.Read();
                if (type != ProbeMessageType.Sealed || body.Length < TagBytes + ProbeProtocol.HeaderBytes)
                    throw new InvalidDataException("An unsealed message on the paired LAN link.");
                byte[] plain = new byte[body.Length - TagBytes];
                Span<byte> nonce = stackalloc byte[12];
                BinaryPrimitives.WriteUInt64LittleEndian(nonce.Slice(4), _received++);
                try
                {
                    _open.Decrypt(nonce, body.AsSpan(0, plain.Length), body.AsSpan(plain.Length), plain);
                }
                catch (CryptographicException ex)
                {
                    throw new InvalidDataException("A message on the LAN link failed its integrity check.", ex);
                }
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(plain);
                if (length != plain.Length - ProbeProtocol.HeaderBytes)
                    throw new InvalidDataException("A sealed message's length doesn't match its contents.");
                return ((ProbeMessageType)plain[4], plain.AsSpan(ProbeProtocol.HeaderBytes).ToArray());
            }

            public void Dispose()
            {
                _inner.Dispose();
                _seal.Dispose();
                _open.Dispose();
            }
        }
    }

    internal static class ProbeBase64Url
    {
        public static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static byte[] Decode(string text)
        {
            string s = text.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
    }
}
