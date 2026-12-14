using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace RadioSignal.Remote
{
    // Setting up a headless probe (a Raspberry Pi with no screen or keyboard) over Bluetooth LE.
    //
    // The probe runs a GATT service (ProbeSetupGatt describes it); the desktop reaches it through a browser's Web
    // Bluetooth, which only relays bytes: everything below runs on the desktop server (ProbeSetupClient) and on the
    // probe (ProbeSetupServer). Each request gets one reply.
    //
    //   1. About (clear): who the probe is, whether it's paired, and with which desktop.
    //   2. Hello / Confirm: SPAKE2 (ProbeCodePake) keyed by a secret both sides know, with key confirmation:
    //        - unpaired probe, the default: no secret (open mode). Flash, power on, set up. Anyone who only listens
    //          learns nothing, but anyone in range can set up an unpaired probe, and a device pretending to be one
    //          would get the Wi-Fi password typed for it.
    //        - unpaired probe with a setup code (radiosignal-probe setup-code new): that code, 8 digits. Someone in
    //          Bluetooth range gets one guess per exchange, and after a few wrong ones each next guess waits longer.
    //        - paired probe: the LAN key of its pairing, which only it and its desktop hold (owner mode). A desktop
    //          that revoked the probe keeps that key, so it can still come in and unpair it.
    //   3. Requests: JSON (ProbeSetupRequest → ProbeSetupReply), sealed with AES-GCM under keys from the exchange.
    //      Wi-Fi networks to scan, add and remove; the desktop's pairing invite; status; unpair (owner only).
    //
    // Nothing secret crosses the air in clear: not the code, not the Wi-Fi passwords, not the invite.

    /// <summary>The GATT service a headless probe offers for setup, and how messages are cut up to cross it.</summary>
    public static class ProbeSetupGatt
    {
        public const string ServiceUuid = "8d1f0a10-4c3b-4f6e-9a2d-52a1b0c7e301";

        /// <summary>Written by the desktop: pieces of a request (see <see cref="Piece"/>).</summary>
        public const string RequestUuid = "8d1f0a11-4c3b-4f6e-9a2d-52a1b0c7e301";

        /// <summary>
        /// Read by the desktop: <c>[seq][state][len u16 LE][reply]</c>, state 0 = working on request seq, 1 = its reply
        /// is here. Notifies <c>[seq][state]</c> when the state changes.
        /// </summary>
        public const string ReplyUuid = "8d1f0a12-4c3b-4f6e-9a2d-52a1b0c7e301";

        /// <summary>What the probe advertises as its name (the full name is in About).</summary>
        public const string AdvertisedName = "RS Probe";

        /// <summary>Bytes of request in one written piece: small enough for one write on most links.</summary>
        public const int PieceData = 180;

        /// <summary>Header of a written piece: <c>[seq][msgLen u16 LE][start u16 LE][len u8]</c>.</summary>
        public const int PieceHeader = 6;

        /// <summary>The longest reply: a GATT value is at most 512 bytes, and the read header takes 4.</summary>
        public const int MaxReply = 508;

        public const byte StateWorking = 0;
        public const byte StateReady = 1;

        /// <summary>Cuts a request into the pieces to write, in order.</summary>
        public static List<byte[]> Piece(byte seq, ReadOnlySpan<byte> message)
        {
            if (message.Length > ushort.MaxValue)
                throw new ArgumentException("A setup request is at most 65535 bytes.");
            var pieces = new List<byte[]>();
            int start = 0;
            do
            {
                int length = Math.Min(PieceData, message.Length - start);
                byte[] piece = new byte[PieceHeader + length];
                piece[0] = seq;
                BinaryPrimitives.WriteUInt16LittleEndian(piece.AsSpan(1), (ushort)message.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(piece.AsSpan(3), (ushort)start);
                piece[5] = (byte)length;
                message.Slice(start, length).CopyTo(piece.AsSpan(PieceHeader));
                pieces.Add(piece);
                start += length;
            }
            while (start < message.Length);
            return pieces;
        }

        /// <summary>The reply characteristic's value: <c>[seq][state][len u16 LE][reply]</c>.</summary>
        public static byte[] ReplyValue(byte seq, byte state, ReadOnlySpan<byte> reply)
        {
            byte[] value = new byte[4 + reply.Length];
            value[0] = seq;
            value[1] = state;
            BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(2), (ushort)reply.Length);
            reply.CopyTo(value.AsSpan(4));
            return value;
        }
    }

    /// <summary>
    /// The probe's side of the request characteristic: puts written pieces back together. A long GATT write may arrive
    /// as several writes at increasing offsets (prepared writes), so each piece is gathered first, then placed in its
    /// request. Not thread-safe (BlueZ delivers writes one at a time).
    /// </summary>
    public sealed class ProbeSetupAssembler
    {
        private byte[] _piece = new byte[ProbeSetupGatt.PieceHeader + 255];
        private int _pieceLength;
        private byte _seq;
        private byte[]? _message;
        private bool[]? _have;
        private int _received;

        /// <summary>
        /// Takes one GATT write (<paramref name="offset"/> is the ATT offset within the piece). Returns the request's
        /// seq and bytes once its last piece is in, else null.
        /// </summary>
        public (byte Seq, byte[] Message)? Write(ReadOnlySpan<byte> value, int offset)
        {
            if (offset == 0)
                _pieceLength = 0;
            if (offset != _pieceLength || offset + value.Length > _piece.Length)
            {
                _pieceLength = 0; // out of order: drop the piece; the desktop times out and retries
                return null;
            }
            value.CopyTo(_piece.AsSpan(offset));
            _pieceLength += value.Length;
            if (_pieceLength < ProbeSetupGatt.PieceHeader || _pieceLength < ProbeSetupGatt.PieceHeader + _piece[5])
                return null;

            byte seq = _piece[0];
            int total = BinaryPrimitives.ReadUInt16LittleEndian(_piece.AsSpan(1));
            int start = BinaryPrimitives.ReadUInt16LittleEndian(_piece.AsSpan(3));
            int length = _piece[5];
            _pieceLength = 0;
            if (_message == null || seq != _seq || _message.Length != total)
            {
                _seq = seq;
                _message = new byte[total];
                _have = new bool[total];
                _received = 0;
            }
            if (start + length > total)
                return null;
            for (int i = 0; i < length; i++)
            {
                if (!_have![start + i])
                {
                    _have[start + i] = true;
                    _received++;
                }
            }
            _piece.AsSpan(ProbeSetupGatt.PieceHeader, length).CopyTo(_message.AsSpan(start));
            if (_received < total)
                return null;
            var done = (seq, _message);
            _message = null;
            _have = null;
            return done;
        }
    }

    // ---- Messages ------------------------------------------------------------------------------------------------------

    /// <summary>Who the probe is, in clear, before any exchange.</summary>
    /// <param name="SetupCode">True while the probe asks for its setup code (unpaired, and it has one).</param>
    /// <param name="Open">True while anyone may set the probe up with no code (unpaired, and it has no setup code).</param>
    /// <param name="WaitSeconds">How long until the probe takes another setup-code guess (after several wrong ones).</param>
    public sealed record ProbeSetupAbout(string DeviceId, string Name, bool Paired, string? ServerId, string? ServerName,
        bool SetupCode, int WaitSeconds, string Version, bool Open = false);

    /// <summary>
    /// One request. <see cref="Op"/>: <c>status</c>, <c>scan</c> (Wi-Fi networks in range), <c>wifi-list</c> (the saved
    /// ones), <c>wifi-add</c> (<see cref="Ssid"/>, <see cref="Password"/>, <see cref="Priority"/>, <see cref="Hidden"/>,
    /// and optionally <see cref="Country"/>), <c>wifi-remove</c> (<see cref="Ssid"/>), <c>pair</c> (<see cref="Invite"/>,
    /// the desktop's rsprobe link), and <c>unpair</c> (owner mode only).
    /// </summary>
    /// <param name="Country">The Wi-Fi regulatory country (ISO 3166 alpha-2, "US"), which the probe sets before it saves
    /// the network. Older probes ignore it.</param>
    public sealed record ProbeSetupRequest(string Op, string? Ssid = null, string? Password = null, int? Priority = null,
        bool Hidden = false, string? Invite = null, string? Country = null);

    public sealed record ProbeSetupReply(bool Ok, string? Error = null, ProbeSetupStatus? Status = null,
        List<ProbeWifiNetwork>? Networks = null, List<ProbeWifiSaved>? Saved = null, bool Truncated = false);

    /// <summary>The probe's state, for the desktop's setup page.</summary>
    /// <param name="Pairing">What pairing with the desktop is doing right now (null when nothing is going on).</param>
    /// <param name="LanAddress">Where the desktop can dial the probe's LAN listener ("ip:port"), or null without a network.</param>
    /// <param name="Networks">Each network interface that is up: "wlan0 192.168.1.40 (MyWifi)".</param>
    /// <param name="WifiCountry">The Wi-Fi regulatory country in force ("US"), or null when none is set (the world
    /// domain) or the probe can't tell. Older probes don't send it.</param>
    public sealed record ProbeSetupStatus(string DeviceId, string Name, string? PairedWith, string? PairedServerId,
        string? Pairing, string? LanAddress, List<string> Networks, string? Radio, string? WifiCountry = null);

    /// <summary>A Wi-Fi network in range. <see cref="Signal"/> is 0-100.</summary>
    public sealed record ProbeWifiNetwork(string Ssid, int Signal, bool Secured, bool Saved);

    /// <summary>A Wi-Fi network the probe joins by itself. Higher <see cref="Priority"/> wins when several are in range.</summary>
    public sealed record ProbeWifiSaved(string Ssid, int Priority, bool Active);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(ProbeSetupAbout))]
    [JsonSerializable(typeof(ProbeSetupRequest))]
    [JsonSerializable(typeof(ProbeSetupReply))]
    public sealed partial class ProbeSetupJsonContext : JsonSerializerContext
    {
    }

    /// <summary>A setup step failed; the message is ready to show.</summary>
    public sealed class ProbeSetupException : Exception
    {
        public ProbeSetupException(string message, int waitSeconds = 0) : base(message) => WaitSeconds = waitSeconds;

        /// <summary>For a refused guess: seconds until the probe takes another.</summary>
        public int WaitSeconds { get; }
    }

    // ---- Frames and keys -------------------------------------------------------------------------------------------------

    internal static class ProbeSetupFrames
    {
        public const byte About = 0x00, Hello = 0x01, Confirm = 0x02, Request = 0x03;
        public const byte AboutReply = 0x80, HelloReply = 0x81, ConfirmReply = 0x82, RequestReply = 0x83, Error = 0x8F;

        public const byte ModeSetupCode = 0, ModeOwner = 1, ModeOpen = 2;

        public const byte HelloOk = 0, HelloWait = 1, HelloNoSetupCode = 2, HelloNotOwner = 3, HelloCodeRequired = 4, HelloNoCodeSet = 5;
        public const byte ConfirmOk = 0, ConfirmWrong = 1;

        private const string SetupCodeLabel = "RadioSignal probe setup code v1";
        private const string OpenLabel = "RadioSignal probe open setup v1";
        private const string OwnerLabel = "RadioSignal probe owner key v1";
        private const int ConfirmBytes = 32;
        public const int ConfirmLength = ConfirmBytes;

        /// <summary>The setup code's digits ("1234-5678" is "12345678").</summary>
        public static string NormalizeCode(string code) => ProbeCodePake.Normalize(code);

        public static System.Numerics.BigInteger Scalar(byte mode, string secret) =>
            ProbeCodePake.PasswordScalar(mode == ModeOwner ? OwnerLabel : mode == ModeOpen ? OpenLabel : SetupCodeLabel,
                mode == ModeOwner ? secret : mode == ModeOpen ? "" : NormalizeCode(secret));

        /// <summary>The session keys from the exchange: both confirmations and one AES key each way.</summary>
        public static SessionKeys Derive(byte[] k, byte mode, string deviceId, string serverId, ReadOnlySpan<byte> x, ReadOnlySpan<byte> y)
        {
            using var transcript = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            transcript.AppendData(Encoding.UTF8.GetBytes("RadioSignal probe setup v1\0"));
            transcript.AppendData(new[] { mode });
            AppendString(transcript, deviceId);
            AppendString(transcript, serverId);
            transcript.AppendData(x);
            transcript.AppendData(y);
            byte[] salt = transcript.GetHashAndReset();
            byte[] okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, k, 4 * 32, salt, Encoding.UTF8.GetBytes("keys"));
            var keys = new SessionKeys(
                HMACSHA256.HashData(okm.AsSpan(0, 32), Encoding.UTF8.GetBytes("probe confirms")),
                HMACSHA256.HashData(okm.AsSpan(32, 32), Encoding.UTF8.GetBytes("desktop confirms")),
                okm.AsSpan(64, 32).ToArray(),
                okm.AsSpan(96, 32).ToArray());
            CryptographicOperations.ZeroMemory(okm);
            return keys;
        }

        private static void AppendString(IncrementalHash hash, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        public static byte[] Frame(byte type, ReadOnlySpan<byte> body)
        {
            byte[] frame = new byte[1 + body.Length];
            frame[0] = type;
            body.CopyTo(frame.AsSpan(1));
            return frame;
        }

        public static byte[] ErrorFrame(string message) => Frame(Error, Encoding.UTF8.GetBytes(message));
    }

    internal sealed record SessionKeys(byte[] ProbeConfirm, byte[] DesktopConfirm, byte[] DesktopToProbe, byte[] ProbeToDesktop);

    /// <summary>AES-GCM one way, with a counter nonce: a frame replayed or out of order fails to open.</summary>
    internal sealed class ProbeSetupSealer : IDisposable
    {
        private readonly AesGcm _aes;
        private ulong _counter;

        public ProbeSetupSealer(byte[] key) => _aes = new AesGcm(key, 16);

        private byte[] NextNonce()
        {
            byte[] nonce = new byte[12];
            BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), _counter++);
            return nonce;
        }

        public byte[] Seal(byte type, ReadOnlySpan<byte> plain)
        {
            byte[] frame = new byte[1 + plain.Length + 16];
            frame[0] = type;
            _aes.Encrypt(NextNonce(), plain, frame.AsSpan(1, plain.Length), frame.AsSpan(1 + plain.Length), new[] { type });
            return frame;
        }

        /// <summary>The plain text of a sealed frame; throws <see cref="CryptographicException"/> if it doesn't open.</summary>
        public byte[] Open(ReadOnlySpan<byte> frame)
        {
            if (frame.Length < 17)
                throw new CryptographicException("A sealed frame too short.");
            byte[] plain = new byte[frame.Length - 17];
            _aes.Decrypt(NextNonce(), frame.Slice(1, plain.Length), frame.Slice(1 + plain.Length), plain, new[] { frame[0] });
            return plain;
        }

        public void Dispose() => _aes.Dispose();
    }

    // ---- The probe's side ----------------------------------------------------------------------------------------------

    /// <summary>What <see cref="ProbeSetupServer"/> asks of the probe.</summary>
    public interface IProbeSetupHandler
    {
        ProbeSetupAbout About();

        /// <summary>The setup code while the probe takes it (unpaired), else null.</summary>
        string? SetupCode { get; }

        /// <summary>The LAN key of the pairing with <paramref name="serverId"/>, or null when the probe isn't paired with it.</summary>
        string? OwnerKey(string serverId);

        /// <param name="owner">True when the desktop proved it is the one the probe is paired with.</param>
        Task<ProbeSetupReply> HandleAsync(ProbeSetupRequest request, bool owner, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The probe's end of setup: answers each request frame from the desktop. One session at a time (a new Hello
    /// replaces it); a session idle for <see cref="SessionIdle"/> ends. Thread-safe.
    /// </summary>
    public sealed class ProbeSetupServer
    {
        public static readonly TimeSpan SessionIdle = TimeSpan.FromMinutes(10);

        /// <summary>Wrong setup-code guesses allowed before each next one has to wait.</summary>
        public const int FreeGuesses = 5;

        private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(15);

        private readonly IProbeSetupHandler _handler;
        private readonly Func<DateTime> _clock;
        private readonly Action<string>? _log;
        private readonly SemaphoreSlim _gate = new(1, 1);

        // The exchange in progress (Hello answered, Confirm not yet)
        private SessionKeys? _pending;
        private byte _pendingMode;

        // The confirmed session
        private ProbeSetupSealer? _in, _out;
        private bool _owner;
        private DateTime _lastUsed;

        private int _wrongGuesses;
        private DateTime _nextGuess;

        public ProbeSetupServer(IProbeSetupHandler handler, Func<DateTime>? clock = null, Action<string>? log = null)
        {
            _handler = handler;
            _clock = clock ?? (() => DateTime.UtcNow);
            _log = log;
        }

        /// <summary>True while a desktop has a confirmed session.</summary>
        public bool HasSession => _in != null && _clock() - _lastUsed < SessionIdle;

        /// <summary>Seconds until the next setup-code guess is taken (0 when one is now).</summary>
        public int WaitSeconds => Math.Max(0, (int)Math.Ceiling((_nextGuess - _clock()).TotalSeconds));

        /// <summary>The reply to one request frame (never throws for a bad frame: it answers with an error frame).</summary>
        public async Task<byte[]> HandleAsync(byte[] frame, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (frame.Length == 0)
                    return ProbeSetupFrames.ErrorFrame("An empty request.");
                switch (frame[0])
                {
                    case ProbeSetupFrames.About:
                        return ProbeSetupFrames.Frame(ProbeSetupFrames.AboutReply,
                            JsonSerializer.SerializeToUtf8Bytes(_handler.About() with { WaitSeconds = WaitSeconds }, ProbeSetupJsonContext.Default.ProbeSetupAbout));
                    case ProbeSetupFrames.Hello:
                        return Hello(frame);
                    case ProbeSetupFrames.Confirm:
                        return Confirm(frame);
                    case ProbeSetupFrames.Request:
                        return await Request(frame, cancellationToken).ConfigureAwait(false);
                    default:
                        return ProbeSetupFrames.ErrorFrame("An unknown request (is the desktop newer than this probe?).");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Invoke($"Setup request failed: {ex.Message}");
                return ProbeSetupFrames.ErrorFrame(ex.Message);
            }
            finally
            {
                _gate.Release();
            }
        }

        private byte[] Hello(byte[] frame)
        {
            EndSession();
            if (frame.Length < 2 + ProbeCodePake.ElementBytes)
                return ProbeSetupFrames.ErrorFrame("A short hello.");
            byte mode = frame[1];
            byte[] x = frame.AsSpan(2, ProbeCodePake.ElementBytes).ToArray();
            string serverId = Encoding.UTF8.GetString(frame.AsSpan(2 + ProbeCodePake.ElementBytes));
            var about = _handler.About();

            string? secret;
            if (mode == ProbeSetupFrames.ModeOwner)
            {
                secret = serverId.Length > 0 ? _handler.OwnerKey(serverId) : null;
                if (secret == null)
                    return ProbeSetupFrames.Frame(ProbeSetupFrames.HelloReply, new[] { ProbeSetupFrames.HelloNotOwner });
            }
            else if (about.Paired)
            {
                // Once paired, only the paired desktop gets in (owner mode)
                return ProbeSetupFrames.Frame(ProbeSetupFrames.HelloReply, new[] { ProbeSetupFrames.HelloNoSetupCode });
            }
            else if (mode == ProbeSetupFrames.ModeOpen)
            {
                // No setup code on this probe: anyone in range may set it up while it is unpaired. The exchange still
                // keeps the Wi-Fi passwords from anyone who only listens.
                if (_handler.SetupCode != null)
                    return ProbeSetupFrames.Frame(ProbeSetupFrames.HelloReply, new[] { ProbeSetupFrames.HelloCodeRequired });
                secret = "";
            }
            else
            {
                secret = _handler.SetupCode;
                if (secret == null)
                    return ProbeSetupFrames.Frame(ProbeSetupFrames.HelloReply, new[] { ProbeSetupFrames.HelloNoCodeSet });
                if (WaitSeconds is var wait and > 0)
                {
                    byte[] body = new byte[3];
                    body[0] = ProbeSetupFrames.HelloWait;
                    BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), (ushort)Math.Min(wait, ushort.MaxValue));
                    return ProbeSetupFrames.Frame(ProbeSetupFrames.HelloReply, body);
                }
                // Counted now: whoever sent this hello can check its guess against our confirmation without ever
                // sending Confirm. A right code takes the count back down.
                CountWrongGuess();
            }

            var pake = ProbeCodePake.ForProbe(ProbeSetupFrames.Scalar(mode, secret));
            byte[] k = pake.SecretFrom(x);
            var keys = ProbeSetupFrames.Derive(k, mode, about.DeviceId, serverId, x, pake.Share);
            CryptographicOperations.ZeroMemory(k);
            _pending = keys;
            _pendingMode = mode;

            byte[] reply = new byte[1 + ProbeCodePake.ElementBytes + ProbeSetupFrames.ConfirmLength];
            reply[0] = ProbeSetupFrames.HelloOk;
            pake.Share.CopyTo(reply, 1);
            keys.ProbeConfirm.CopyTo(reply, 1 + ProbeCodePake.ElementBytes);
            return ProbeSetupFrames.Frame(ProbeSetupFrames.HelloReply, reply);
        }

        private byte[] Confirm(byte[] frame)
        {
            var keys = _pending;
            _pending = null;
            if (keys == null)
                return ProbeSetupFrames.ErrorFrame("No exchange to confirm: start again.");
            if (frame.Length != 1 + ProbeSetupFrames.ConfirmLength ||
                !CryptographicOperations.FixedTimeEquals(frame.AsSpan(1), keys.DesktopConfirm))
            {
                _log?.Invoke(_pendingMode == ProbeSetupFrames.ModeOwner ? "Bluetooth: a desktop's owner key didn't match." : "Bluetooth: wrong setup code.");
                return ProbeSetupFrames.Frame(ProbeSetupFrames.ConfirmReply, new[] { ProbeSetupFrames.ConfirmWrong });
            }
            if (_pendingMode == ProbeSetupFrames.ModeSetupCode)
            {
                _wrongGuesses = 0;
                _nextGuess = DateTime.MinValue;
            }
            _in = new ProbeSetupSealer(keys.DesktopToProbe);
            _out = new ProbeSetupSealer(keys.ProbeToDesktop);
            _owner = _pendingMode == ProbeSetupFrames.ModeOwner;
            _lastUsed = _clock();
            _log?.Invoke(_owner ? "Bluetooth: the paired desktop connected."
                : _pendingMode == ProbeSetupFrames.ModeOpen ? "Bluetooth: a desktop connected for setup."
                : "Bluetooth: a desktop connected with the setup code.");
            return ProbeSetupFrames.Frame(ProbeSetupFrames.ConfirmReply, new[] { ProbeSetupFrames.ConfirmOk });
        }

        private async Task<byte[]> Request(byte[] frame, CancellationToken cancellationToken)
        {
            if (_in == null || _out == null || _clock() - _lastUsed >= SessionIdle)
            {
                EndSession();
                return ProbeSetupFrames.ErrorFrame("No session: connect again.");
            }
            ProbeSetupRequest? request;
            try
            {
                request = JsonSerializer.Deserialize(_in.Open(frame), ProbeSetupJsonContext.Default.ProbeSetupRequest);
            }
            catch (CryptographicException)
            {
                EndSession();
                return ProbeSetupFrames.ErrorFrame("A request that didn't open: connect again.");
            }
            _lastUsed = _clock();
            ProbeSetupReply reply;
            if (request == null || string.IsNullOrEmpty(request.Op))
                reply = new ProbeSetupReply(false, "An empty request.");
            else if (request.Op == "unpair" && !_owner)
                reply = new ProbeSetupReply(false, "Only the paired desktop can unpair this probe.");
            else
                reply = await _handler.HandleAsync(request, _owner, cancellationToken).ConfigureAwait(false);
            return _out.Seal(ProbeSetupFrames.RequestReply, Fit(reply));
        }

        /// <summary>The reply as JSON, short enough for one GATT read: the weakest networks go first.</summary>
        private static byte[] Fit(ProbeSetupReply reply)
        {
            const int limit = ProbeSetupGatt.MaxReply - 1 - 16;
            while (true)
            {
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(reply, ProbeSetupJsonContext.Default.ProbeSetupReply);
                if (json.Length <= limit)
                    return json;
                if (reply.Networks is { Count: > 0 } networks)
                    reply = reply with { Networks = networks.GetRange(0, networks.Count - 1), Truncated = true };
                else if (reply.Saved is { Count: > 0 } saved)
                    reply = reply with { Saved = saved.GetRange(0, saved.Count - 1), Truncated = true };
                else if (reply.Status is { Networks.Count: > 0 } status)
                    reply = reply with { Status = status with { Networks = status.Networks.GetRange(0, status.Networks.Count - 1) }, Truncated = true };
                else
                    return JsonSerializer.SerializeToUtf8Bytes(new ProbeSetupReply(false, "The reply is too long."), ProbeSetupJsonContext.Default.ProbeSetupReply);
            }
        }

        private void CountWrongGuess()
        {
            _wrongGuesses++;
            if (_wrongGuesses >= FreeGuesses)
            {
                int doublings = Math.Min(_wrongGuesses - FreeGuesses, 10);
                var wait = TimeSpan.FromTicks(Math.Min(FirstWait.Ticks << doublings, LongestWait.Ticks));
                _nextGuess = _clock() + wait;
            }
        }

        private void EndSession()
        {
            _pending = null;
            _in?.Dispose();
            _out?.Dispose();
            _in = _out = null;
            _owner = false;
        }
    }

    // ---- The desktop's side --------------------------------------------------------------------------------------------

    /// <summary>
    /// The desktop's end of setup, over any transport that carries one request and returns its reply (Web Bluetooth
    /// through the browser, in RadioSignalUI). Not thread-safe: one call at a time.
    /// </summary>
    public sealed class ProbeSetupClient : IDisposable
    {
        private readonly Func<byte[], CancellationToken, Task<byte[]>> _exchange;
        private ProbeSetupSealer? _out, _in;

        public ProbeSetupClient(Func<byte[], CancellationToken, Task<byte[]>> exchange) => _exchange = exchange;

        /// <summary>True for something that reads as a setup code: 8 digits, with any spaces or dashes.</summary>
        public static bool LooksLikeSetupCode(string? code) => ProbeCodePake.Normalize(code ?? "").Length == 8;

        /// <summary>True once <see cref="AuthenticateAsync"/> succeeded.</summary>
        public bool Authenticated => _out != null;

        /// <summary>True when authenticated with the pairing's LAN key rather than the setup code.</summary>
        public bool IsOwner { get; private set; }

        public async Task<ProbeSetupAbout> AboutAsync(CancellationToken cancellationToken = default)
        {
            byte[] reply = Expect(await _exchange(new[] { ProbeSetupFrames.About }, cancellationToken).ConfigureAwait(false), ProbeSetupFrames.AboutReply);
            return JsonSerializer.Deserialize(reply.AsSpan(1), ProbeSetupJsonContext.Default.ProbeSetupAbout)
                ?? throw new ProbeSetupException("The probe sent an empty answer.");
        }

        /// <summary>
        /// Opens a session with an unpaired probe that has no setup code (<see cref="ProbeSetupAbout.Open"/>). Nothing
        /// proves who is at either end, but the session is still encrypted against anyone who only listens.
        /// </summary>
        public Task AuthenticateOpenAsync(string deviceId, CancellationToken cancellationToken = default) =>
            Authenticate(deviceId, "", ProbeSetupFrames.ModeOpen, "", cancellationToken);

        /// <summary>
        /// Proves to the probe that this desktop knows its setup code (<paramref name="ownerServerId"/> null), or holds
        /// the LAN key of its pairing (<paramref name="secret"/> = the key, <paramref name="ownerServerId"/> = this
        /// desktop's id). Throws <see cref="ProbeSetupException"/> with the reason when it doesn't work.
        /// </summary>
        public Task AuthenticateAsync(string deviceId, string secret, string? ownerServerId, CancellationToken cancellationToken = default) =>
            Authenticate(deviceId, secret, ownerServerId != null ? ProbeSetupFrames.ModeOwner : ProbeSetupFrames.ModeSetupCode,
                ownerServerId ?? "", cancellationToken);

        private async Task Authenticate(string deviceId, string secret, byte mode, string serverId, CancellationToken cancellationToken)
        {
            EndSession();
            var pake = ProbeCodePake.ForDesktop(ProbeSetupFrames.Scalar(mode, secret));

            byte[] serverIdBytes = Encoding.UTF8.GetBytes(serverId);
            byte[] hello = new byte[2 + ProbeCodePake.ElementBytes + serverIdBytes.Length];
            hello[0] = ProbeSetupFrames.Hello;
            hello[1] = mode;
            pake.Share.CopyTo(hello, 2);
            serverIdBytes.CopyTo(hello, 2 + ProbeCodePake.ElementBytes);

            byte[] reply = Expect(await _exchange(hello, cancellationToken).ConfigureAwait(false), ProbeSetupFrames.HelloReply);
            if (reply.Length < 2)
                throw new ProbeSetupException("The probe sent a short answer.");
            switch (reply[1])
            {
                case ProbeSetupFrames.HelloOk:
                    break;
                case ProbeSetupFrames.HelloWait:
                    int wait = reply.Length >= 4 ? BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(2)) : 60;
                    throw new ProbeSetupException($"Too many wrong setup codes: the probe takes the next one in {Duration(wait)}.", wait);
                case ProbeSetupFrames.HelloNoSetupCode:
                    throw new ProbeSetupException("This probe is paired with a desktop, so only that desktop can set it up. Unpair it from that desktop first.");
                case ProbeSetupFrames.HelloCodeRequired:
                    throw new ProbeSetupException("This probe has a setup code: enter it to set it up.");
                case ProbeSetupFrames.HelloNoCodeSet:
                    throw new ProbeSetupException("This probe has no setup code: connect again without one.");
                case ProbeSetupFrames.HelloNotOwner:
                    throw new ProbeSetupException("This probe isn't paired with this desktop.");
                default:
                    throw new ProbeSetupException("The probe refused the exchange.");
            }
            if (reply.Length != 2 + ProbeCodePake.ElementBytes + ProbeSetupFrames.ConfirmLength)
                throw new ProbeSetupException("The probe sent a malformed answer.");
            byte[] y = reply.AsSpan(2, ProbeCodePake.ElementBytes).ToArray();
            byte[] k;
            try
            {
                k = pake.SecretFrom(y);
            }
            catch (IOException ex)
            {
                throw new ProbeSetupException($"The probe sent a bad key share ({ex.Message}).");
            }
            var keys = ProbeSetupFrames.Derive(k, mode, deviceId, serverId, pake.Share, y);
            CryptographicOperations.ZeroMemory(k);

            // Check the probe's confirmation first: a wrong code shows here, and nothing more goes out
            bool probeConfirmed = CryptographicOperations.FixedTimeEquals(reply.AsSpan(2 + ProbeCodePake.ElementBytes), keys.ProbeConfirm);
            byte[] confirm = ProbeSetupFrames.Frame(ProbeSetupFrames.Confirm, probeConfirmed ? keys.DesktopConfirm : new byte[ProbeSetupFrames.ConfirmLength]);
            byte[] confirmed = Expect(await _exchange(confirm, cancellationToken).ConfigureAwait(false), ProbeSetupFrames.ConfirmReply);
            if (!probeConfirmed || confirmed.Length < 2 || confirmed[1] != ProbeSetupFrames.ConfirmOk)
                throw new ProbeSetupException(mode == ProbeSetupFrames.ModeOwner
                    ? "The probe's pairing key doesn't match this desktop's: pair it again."
                    : "Wrong setup code.");
            _out = new ProbeSetupSealer(keys.DesktopToProbe);
            _in = new ProbeSetupSealer(keys.ProbeToDesktop);
            IsOwner = mode == ProbeSetupFrames.ModeOwner;
        }

        /// <summary>Sends one request; the reply says whether it worked (<see cref="ProbeSetupReply.Ok"/>).</summary>
        public async Task<ProbeSetupReply> CallAsync(ProbeSetupRequest request, CancellationToken cancellationToken = default)
        {
            if (_out == null || _in == null)
                throw new ProbeSetupException("Not connected to the probe.");
            byte[] frame = _out.Seal(ProbeSetupFrames.Request, JsonSerializer.SerializeToUtf8Bytes(request, ProbeSetupJsonContext.Default.ProbeSetupRequest));
            byte[] reply = await _exchange(frame, cancellationToken).ConfigureAwait(false);
            if (reply.Length > 0 && reply[0] == ProbeSetupFrames.Error)
            {
                EndSession();
                throw new ProbeSetupException(Encoding.UTF8.GetString(reply.AsSpan(1)));
            }
            if (reply.Length == 0 || reply[0] != ProbeSetupFrames.RequestReply)
                throw new ProbeSetupException("The probe sent an unexpected answer.");
            byte[] plain;
            try
            {
                plain = _in.Open(reply);
            }
            catch (CryptographicException)
            {
                EndSession();
                throw new ProbeSetupException("The probe's answer didn't open: connect again.");
            }
            return JsonSerializer.Deserialize(plain, ProbeSetupJsonContext.Default.ProbeSetupReply)
                ?? throw new ProbeSetupException("The probe sent an empty answer.");
        }

        private static byte[] Expect(byte[] reply, byte type)
        {
            if (reply.Length > 0 && reply[0] == ProbeSetupFrames.Error)
                throw new ProbeSetupException(Encoding.UTF8.GetString(reply.AsSpan(1)));
            if (reply.Length == 0 || reply[0] != type)
                throw new ProbeSetupException("The probe sent an unexpected answer.");
            return reply;
        }

        private static string Duration(int seconds) =>
            seconds < 90 ? $"{seconds} s" : $"{(seconds + 59) / 60} minutes";

        private void EndSession()
        {
            _out?.Dispose();
            _in?.Dispose();
            _out = _in = null;
            IsOwner = false;
        }

        public void Dispose() => EndSession();
    }
}
