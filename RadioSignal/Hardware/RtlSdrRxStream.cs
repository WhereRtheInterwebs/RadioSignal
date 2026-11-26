using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// A running RTL-SDR receive stream. A dedicated thread sits in <c>rtlsdr_read_async</c>; each filled buffer is
    /// converted from unsigned to signed 8-bit I/Q (HackRF format) and copied into a ring, and <see cref="Read"/> takes
    /// samples out. If the reader falls so far behind that a buffer does not fit, that whole buffer is dropped and
    /// counted; the samples already queued are kept. Dispose cancels the read and waits for the thread.
    /// Same Read / Dispose / <see cref="IOException"/> contract as <see cref="HackRfRxStream"/>.
    /// </summary>
    public sealed unsafe class RtlSdrRxStream : IRadioRxStream
    {
        /// <summary>4 MB: ~870 ms at 2.4 MSPS.</summary>
        public const int DefaultRingBytes = 4 * 1024 * 1024;

        /// <summary>USB buffers librtlsdr keeps in flight.</summary>
        internal const uint BufferCount = 16;

        /// <summary>64 KB per buffer (~14 ms at 2.4 MSPS); librtlsdr wants a multiple of 512.</summary>
        internal const uint BufferLength = 64 * 1024;

        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);

        private readonly RtlSdrDevice? _device; // null only in unit tests
        private readonly SpscByteRing _ring;
        private readonly AutoResetEvent _dataReady = new(false);
        private GCHandle _self;
        private Thread? _thread;
        private volatile bool _running;
        private volatile bool _ended;
        private volatile bool _stopping;
        private volatile bool _disposed;
        private long _droppedTransfers;
        private long _droppedBytes;

        internal RtlSdrRxStream(RtlSdrDevice? device, int ringBytes)
        {
            _device = device;
            _ring = new SpscByteRing(ringBytes);
            _self = GCHandle.Alloc(this);
        }

        internal IntPtr Context => GCHandle.ToIntPtr(_self);

        /// <summary>True while the async-read thread is inside (or about to enter) rtlsdr_read_async.</summary>
        internal bool IsRunning => _running;

        /// <summary>USB buffers dropped because the ring was full (the reader fell behind).</summary>
        public long DroppedTransfers => Interlocked.Read(ref _droppedTransfers);

        public long DroppedBytes => Interlocked.Read(ref _droppedBytes);

        /// <summary>Bytes received into the ring (excluding dropped buffers).</summary>
        public long BytesReceived => _ring.TotalWritten;

        /// <summary>Fraction of the ring holding unread samples (0..1).</summary>
        public double RingFill => (double)_ring.Count / _ring.Capacity;

        public int RingCapacity => _ring.Capacity;

        /// <summary>Arrival time of every buffer, for turning stream positions into air time.</summary>
        public RxTransferLog TransferLog { get; } = new();

        internal void Start(IntPtr handle)
        {
            _running = true;
            _thread = new Thread(() => Run(handle))
            {
                IsBackground = true,
                Name = "RTL-SDR async read",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
        }

        private void Run(IntPtr handle)
        {
            int result = 0;
            try
            {
                if (!_stopping)
                    result = LibRtlSdr.rtlsdr_read_async(handle, &OnBuffer, Context, BufferCount, BufferLength);
            }
            catch (Exception e)
            {
                Console.WriteLine($"[RTL-SDR] rtlsdr_read_async: {e.Message}");
            }
            finally
            {
                if (!_stopping)
                    Console.WriteLine($"[RTL-SDR] async read ended ({result}); dongle unplugged?");
                MarkEnded();
            }
        }

        /// <summary>The async read has returned: no further callbacks can run.</summary>
        internal void MarkEnded()
        {
            _ended = true;
            _running = false;
            _dataReady.Set();
        }

        /// <summary>
        /// Blocks until <paramref name="destination"/> is completely filled with the next samples. Throws
        /// <see cref="ObjectDisposedException"/> once the stream is disposed and <see cref="IOException"/> if the
        /// dongle stops streaming (e.g. unplugged).
        /// </summary>
        public void Read(Span<byte> destination)
        {
            fixed (byte* dst = destination)
            {
                int filled = 0;
                while (filled < destination.Length)
                {
                    int n = _ring.Read(dst + filled, destination.Length - filled);
                    if (n > 0)
                    {
                        filled += n;
                        continue;
                    }
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(RtlSdrRxStream));
                    if (!_dataReady.WaitOne(250) && _ring.Count == 0 && !_stopping && _ended)
                        throw new IOException("RTL-SDR stopped streaming");
                }
            }
        }

        public void Read(byte[] buffer) => Read(buffer.AsSpan());

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void OnBuffer(byte* buffer, uint length, IntPtr ctx)
        {
            // Runs on the async-read thread inside librtlsdr: must never throw, and must not call librtlsdr
            try
            {
                if (GCHandle.FromIntPtr(ctx).Target is not RtlSdrRxStream stream || stream._stopping)
                    return;
                int n = (int)Math.Min(length, int.MaxValue);
                ConvertU8ToS8(new Span<byte>(buffer, n));
                stream.Accept(buffer, n);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Unsigned 8-bit samples (128 = zero) to signed 8-bit (0 = zero), in place: subtracting 128 is flipping the
        /// top bit.
        /// </summary>
        internal static void ConvertU8ToS8(Span<byte> samples)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated && samples.Length >= Vector<byte>.Count)
            {
                var flip = new Vector<byte>(0x80);
                var vectors = MemoryMarshal.Cast<byte, Vector<byte>>(samples);
                for (int v = 0; v < vectors.Length; v++)
                    vectors[v] ^= flip;
                i = vectors.Length * Vector<byte>.Count;
            }
            for (; i < samples.Length; i++)
                samples[i] ^= 0x80;
        }

        /// <summary>Queues already converted samples, or drops the whole buffer if it does not fit.</summary>
        internal void Accept(byte* data, int length)
        {
            if (length <= 0)
                return;
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp();
            if (length > _ring.Free)
            {
                Interlocked.Increment(ref _droppedTransfers);
                Interlocked.Add(ref _droppedBytes, length);
                TransferLog.Record(0, length, ticks);
            }
            else
            {
                _ring.Write(data, length);
                TransferLog.Record(length, 0, ticks);
            }
            _dataReady.Set();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _stopping = true;
            bool stopped = true;
            try
            {
                if (_thread != null)
                {
                    // Cancel until the thread leaves rtlsdr_read_async: a cancel that lands before the read has started
                    // is ignored by librtlsdr, so one call is not enough.
                    var deadline = DateTime.UtcNow + StopTimeout;
                    while (true)
                    {
                        bool canCancel = _device?.CancelAsync() ?? false;
                        if (_thread.Join(50) || !canCancel || DateTime.UtcNow > deadline)
                            break;
                    }
                    stopped = !_thread.IsAlive;
                }
                if (stopped)
                    _device?.ForgetRx(this);
                else
                    Console.WriteLine("[RTL-SDR] async read did not stop within the timeout.");
            }
            finally
            {
                _disposed = true;
                _dataReady.Set(); // wake a blocked Read
                // Only once rtlsdr_read_async has returned can no callback use the context; otherwise leak it.
                if (stopped && _self.IsAllocated)
                    _self.Free();
            }
        }
    }
}
