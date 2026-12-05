using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace RadioSignal.Remote
{
    /// <summary>
    /// What the probe's packed pump tells the desktop about itself, about once a second
    /// (<see cref="ProbeMessageType.PumpStatus"/>): whether the phone keeps up with the band, and whether the link does.
    /// </summary>
    /// <param name="Load">Processing time as a share of air time, smoothed: above 1 the phone can't keep up.</param>
    /// <param name="PeakLoad">The worst single block in the last report's span.</param>
    /// <param name="SendBusy">Share of the span the link spent sending: near 1 the link is the bottleneck.</param>
    /// <param name="QueueSeconds">Air time waiting to be sent now.</param>
    /// <param name="DroppedBlocks">Blocks the send queue dropped because the link fell too far behind (a running total).</param>
    /// <param name="Codec">The Opus encoder the phone codes stations with ("libopus 1.5.2", or "Concentus …" for the C# one); empty when none yet.</param>
    public readonly record struct ProbePumpStatus(double Load, double PeakLoad, double SendBusy, double QueueSeconds, long DroppedBlocks,
        string Codec = "");

    /// <summary>
    /// Sends a pump's blocks on a thread of its own, so a link that stalls (Wi-Fi power save, a congested hop) never
    /// stops the pump reading the radio: the radio's buffer only covers about 1.6 s at 20 MSPS. Holds up to
    /// <see cref="MaxQueueSeconds"/> of air; past that the oldest blocks are dropped and counted, so a long stall costs
    /// a gap rather than ever-growing delay.
    /// </summary>
    internal sealed class ProbeSendQueue : IDisposable
    {
        /// <summary>The most air time held back. Long enough for Wi-Fi power save and roaming; short enough to stay live.</summary>
        public const double MaxQueueSeconds = 2.0;

        private readonly ProbeConnection _connection;
        private readonly object _gate = new();
        private readonly Queue<(ProbeMessageType Type, byte[] Body, double AirSeconds)> _queue = new();
        private readonly Thread _thread;
        private double _queuedSeconds;
        private long _droppedBlocks;
        private long _busyTicks;
        private bool _stopping;

        public ProbeSendQueue(ProbeConnection connection)
        {
            _connection = connection;
            _thread = new Thread(Run) { IsBackground = true, Name = "Probe sender", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        /// <summary>Set once a send failed: the connection is gone and the pump should stop.</summary>
        public Exception? Failure { get; private set; }

        public long DroppedBlocks => Interlocked.Read(ref _droppedBlocks);

        public double QueuedSeconds
        {
            get
            {
                lock (_gate)
                    return _queuedSeconds;
            }
        }

        /// <summary>Time spent inside sends since the last call (Stopwatch ticks), for the busy share.</summary>
        public long TakeBusyTicks() => Interlocked.Exchange(ref _busyTicks, 0);

        /// <summary>
        /// Queues one message; <paramref name="airSeconds"/> is the air time it carries (0 for a status). Throws the
        /// send failure once the link is gone.
        /// </summary>
        public void Enqueue(ProbeMessageType type, byte[] body, double airSeconds)
        {
            lock (_gate)
            {
                if (Failure != null)
                    throw new IOException("The probe link is gone.", Failure);
                _queue.Enqueue((type, body, airSeconds));
                _queuedSeconds += airSeconds;
                // Too far behind: drop the oldest blocks (never the newest, so what arrives is current)
                while (_queuedSeconds > MaxQueueSeconds + 1e-6 && _queue.Count > 1)
                {
                    var old = _queue.Dequeue();
                    _queuedSeconds -= old.AirSeconds;
                    if (old.AirSeconds > 0)
                        _droppedBlocks++;
                }
                Monitor.Pulse(_gate);
            }
        }

        private void Run()
        {
            while (true)
            {
                (ProbeMessageType Type, byte[] Body, double AirSeconds) next;
                lock (_gate)
                {
                    while (_queue.Count == 0 && !_stopping)
                        Monitor.Wait(_gate);
                    if (_queue.Count == 0)
                        return;
                    next = _queue.Dequeue();
                    _queuedSeconds = Math.Max(0, _queuedSeconds - next.AirSeconds);
                }
                long started = Stopwatch.GetTimestamp();
                try
                {
                    _connection.Send(next.Type, null, next.Body);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    lock (_gate)
                    {
                        Failure = ex;
                        _queue.Clear();
                        _queuedSeconds = 0;
                    }
                    return;
                }
                Interlocked.Add(ref _busyTicks, Stopwatch.GetTimestamp() - started);
            }
        }

        /// <summary>Stops the sender: what is still queued is dropped (the stream is ending), a send under way finishes.</summary>
        public void Dispose()
        {
            lock (_gate)
            {
                _stopping = true;
                _queue.Clear();
                _queuedSeconds = 0;
                Monitor.Pulse(_gate);
            }
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        /// <summary>The body of a <see cref="ProbeMessageType.PumpStatus"/>.</summary>
        public static byte[] EncodeStatus(ProbePumpStatus status)
        {
            byte[] codec = System.Text.Encoding.UTF8.GetBytes(status.Codec ?? "");
            if (codec.Length > 255)
                Array.Resize(ref codec, 255);
            var body = new byte[4 * 4 + 8 + 1 + codec.Length];
            var span = body.AsSpan();
            span[24] = (byte)codec.Length;
            codec.CopyTo(span.Slice(25));
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(span, (float)status.Load);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(span.Slice(4), (float)status.PeakLoad);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(span.Slice(8), (float)status.SendBusy);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(span.Slice(12), (float)status.QueueSeconds);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(span.Slice(16), status.DroppedBlocks);
            return body;
        }

        /// <summary>Reads <see cref="EncodeStatus"/>'s body; null when it is too short.</summary>
        public static ProbePumpStatus? DecodeStatus(ReadOnlySpan<byte> body)
        {
            if (body.Length < 24)
                return null;
            // Then (newer probes) u8 length and the encoder's name
            string codec = body.Length > 24 && body.Length >= 25 + body[24]
                ? System.Text.Encoding.UTF8.GetString(body.Slice(25, body[24]))
                : "";
            return new ProbePumpStatus(
                System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(body),
                System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(body.Slice(4)),
                System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(body.Slice(8)),
                System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(body.Slice(12)),
                System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(body.Slice(16)),
                codec);
        }
    }
}
