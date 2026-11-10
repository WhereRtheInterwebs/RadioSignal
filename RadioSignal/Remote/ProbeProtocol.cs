using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace RadioSignal.Remote
{
    /// <summary>
    /// Wire format between a remote probe (<see cref="ProbeServer"/>, on the phone with the HackRF) and the desktop
    /// (<see cref="RemoteProbeRadio"/>). One TCP connection carries everything:
    /// <code>
    ///   frame   = u32 bodyLength (little-endian), u8 type, body[bodyLength]
    ///   string  = u16 byteLength, UTF-8 bytes
    /// </code>
    /// The client opens with <see cref="ProbeMessageType.ClientHello"/>; the server answers with
    /// <see cref="ProbeMessageType.ServerHello"/>. From then on the client sends <see cref="ProbeMessageType.Request"/>s
    /// (each answered by a <see cref="ProbeMessageType.Response"/> with the same id), and while receiving the server
    /// sends <see cref="ProbeMessageType.Channel"/> blocks and <see cref="ProbeMessageType.Spectrum"/> frames.
    /// <para>
    /// Only the filtered channel crosses the network: the probe channelizes on the phone and sends the channel as
    /// 16-bit I/Q: channel rate × 4 bytes (e.g. 8 MSPS / 16 = 500 kSPS ≈ 16 Mbit/s, 1/8 of the raw 128 Mbit/s) plus ~10
    /// spectra a second of 512 bins (~4 KB each).
    /// </para>
    /// </summary>
    public static class ProbeProtocol
    {
        public const uint Magic = 0x42505352; // "RSPB" little-endian
        public const ushort Version = 1;
        public const int DefaultPort = 5317;

        /// <summary>Largest body accepted: guards against a corrupt or hostile length prefix.</summary>
        internal const int MaxBodyBytes = 16 * 1024 * 1024;

        internal static string ReadString(ref ReadOnlySpan<byte> span)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(span);
            string s = Encoding.UTF8.GetString(span.Slice(2, length));
            span = span.Slice(2 + length);
            return s;
        }

        internal static void WriteString(BinaryWriter w, string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s ?? "");
            if (bytes.Length > ushort.MaxValue)
                Array.Resize(ref bytes, ushort.MaxValue);
            w.Write((ushort)bytes.Length);
            w.Write(bytes);
        }
    }

    internal enum ProbeMessageType : byte
    {
        /// <summary>Client → server: u32 magic, u16 version.</summary>
        ClientHello = 1,

        /// <summary>Server → client: u32 magic, u16 version, string name, string description, u8 supportsSweep, u8 supportsTransmit.</summary>
        ServerHello = 2,

        /// <summary>Client → server: u32 id, u8 <see cref="ProbeOp"/>, f64 a, f64 b, i32 c.</summary>
        Request = 3,

        /// <summary>Server → client: u32 id, u8 <see cref="ProbeStatus"/>, string message.</summary>
        Response = 4,

        /// <summary>
        /// Server → client: u8 <see cref="ProbeSampleFormat"/>, f64 channelCentreMHz, f64 channelRateMHz,
        /// f64 channelBandwidthKHz, i32 decimation, i64 droppedTransfers (total), f32 ringFill, then the samples.
        /// </summary>
        Channel = 5,

        /// <summary>Server → client: f64 centreMHz, f64 rateMHz, u16 bins, then bins × (f32 powerDb, f32 peakDb).</summary>
        Spectrum = 6,

        /// <summary>Server → client: the RX stream stopped on its own (radio error, unplugged): string reason.</summary>
        RxEnded = 7,
    }

    internal enum ProbeOp : byte
    {
        SetCarrierMHz = 1,
        SetSampleRateMHz = 2,
        SetFilterBandwidthMHz = 3,
        SetLnaDb = 4,
        SetVgaDb = 5,
        SetTxVgaDb = 6,
        /// <summary>c = 0 off / 1 on.</summary>
        SetAmp = 7,
        /// <summary>a = offset Hz, b = bandwidth Hz, c = decimation.</summary>
        SetChannel = 8,
        /// <summary>c = enableAmp (0/1).</summary>
        StartRx = 9,
        StopRx = 10,
    }

    internal enum ProbeStatus : byte
    {
        Ok = 0,
        /// <summary>The radio cannot take the value (maps to <see cref="ArgumentOutOfRangeException"/>).</summary>
        OutOfRange = 1,
        /// <summary>The radio failed (maps to <see cref="IOException"/>: the client disconnects it).</summary>
        Failed = 2,
        Unsupported = 3,
    }

    /// <summary>Sample encoding of a <see cref="ProbeMessageType.Channel"/> block.</summary>
    public enum ProbeSampleFormat : byte
    {
        /// <summary>Interleaved signed 8-bit I/Q, the HackRF / .cs8 format.</summary>
        Cs8 = 1,

        /// <summary>
        /// Interleaved signed 16-bit little-endian I/Q, <see cref="ProbeSampleScale.Cs16Scale"/> counts per 8-bit step. What the probe sends: a
        /// channel filtered out of a much wider band has its noise far below one 8-bit step (200 kHz of 8 MHz: ~16 dB
        /// down), so rounding it to 8 bits would erase the noise floor and weak signals with it.
        /// </summary>
        Cs16 = 2,
    }

    public static class ProbeSampleScale
    {
        /// <summary>Cs16 counts per 8-bit (HackRF) step: the full 8-bit range fits with 7 bits below one step.</summary>
        public const float Cs16Scale = 128f;
    }

    /// <summary>
    /// Framed message I/O over a connected socket. Writes are serialized (the server's response and data threads
    /// share the connection); reads belong to one thread.
    /// </summary>
    internal sealed class ProbeConnection : IDisposable
    {
        private readonly Socket _socket;
        private readonly NetworkStream _stream;
        private readonly object _writeGate = new();
        private readonly byte[] _header = new byte[5];
        private readonly MemoryStream _scratch = new();
        private readonly BinaryWriter _scratchWriter;
        private volatile bool _disposed;

        public ProbeConnection(Socket socket)
        {
            _socket = socket;
            _socket.NoDelay = true;
            _socket.SendBufferSize = 1 << 20;
            _socket.ReceiveBufferSize = 1 << 20;
            _stream = new NetworkStream(socket, ownsSocket: true);
            _scratchWriter = new BinaryWriter(_scratch, Encoding.UTF8, leaveOpen: true);
        }

        public string RemoteEndPoint => _socket.RemoteEndPoint?.ToString() ?? "?";

        /// <summary>Bytes sent so far, framing included (what the link carried).</summary>
        public long BytesSent => Interlocked.Read(ref _bytesSent);

        private long _bytesSent;

        /// <summary>Sends one message: the body is written by <paramref name="writeBody"/>, then <paramref name="tail"/> appended as is.</summary>
        public void Send(ProbeMessageType type, Action<BinaryWriter>? writeBody, ReadOnlySpan<byte> tail = default)
        {
            lock (_writeGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _scratch.SetLength(0);
                writeBody?.Invoke(_scratchWriter);
                _scratchWriter.Flush();
                int bodyLength = checked((int)_scratch.Length + tail.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(_header, (uint)bodyLength);
                _header[4] = (byte)type;
                _stream.Write(_header, 0, 5);
                _stream.Write(_scratch.GetBuffer(), 0, (int)_scratch.Length);
                if (!tail.IsEmpty)
                    _stream.Write(tail);
                Interlocked.Add(ref _bytesSent, 5 + bodyLength);
            }
        }

        /// <summary>Reads the next message. Throws <see cref="EndOfStreamException"/> when the peer closed the connection.</summary>
        public (ProbeMessageType Type, byte[] Body) Receive()
        {
            Span<byte> header = stackalloc byte[5];
            _stream.ReadExactly(header);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length > ProbeProtocol.MaxBodyBytes)
                throw new InvalidDataException($"Probe message of {length} bytes exceeds the {ProbeProtocol.MaxBodyBytes}-byte limit.");
            var body = new byte[length];
            _stream.ReadExactly(body);
            return ((ProbeMessageType)header[4], body);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            _stream.Dispose();
            _scratchWriter.Dispose();
        }
    }
}
