using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// A running HackRF receive (or sweep) stream. libhackrf's USB thread copies each completed transfer
    /// (256 KB) into a ring; <see cref="Read"/> takes samples out. If the reader falls so far behind that a transfer
    /// does not fit, that one transfer is dropped and counted; the samples already queued are kept, and transfers
    /// stay whole, so sweep blocks never split at a drop. Dispose stops the stream (the radio returns to idle,
    /// which the firmware also uses to switch the RF amplifier off).
    /// </summary>
    public sealed unsafe class HackRfRxStream : IRadioRxStream
    {
        /// <summary>16 MB: ~1 s at 8 MSPS, ~400 ms at 20 MSPS.</summary>
        public const int DefaultRingBytes = 16 * 1024 * 1024;

        private readonly HackRfDevice? _device; // null only in unit tests
        private readonly SpscByteRing _ring;
        private readonly AutoResetEvent _dataReady = new(false);
        private GCHandle _self;
        private volatile bool _stopping;
        private volatile bool _disposed;
        private long _droppedTransfers;
        private long _droppedBytes;

        internal HackRfRxStream(HackRfDevice? device, int ringBytes)
        {
            _device = device;
            _ring = new SpscByteRing(ringBytes);
            _self = GCHandle.Alloc(this);
        }

        internal IntPtr Context => GCHandle.ToIntPtr(_self);

        /// <summary>USB transfers dropped because the ring was full (the reader fell behind).</summary>
        public long DroppedTransfers => Interlocked.Read(ref _droppedTransfers);

        public long DroppedBytes => Interlocked.Read(ref _droppedBytes);

        /// <summary>Bytes received into the ring (excluding dropped transfers).</summary>
        public long BytesReceived => _ring.TotalWritten;

        /// <summary>Fraction of the ring holding unread samples (0..1).</summary>
        public double RingFill => (double)_ring.Count / _ring.Capacity;

        public int RingCapacity => _ring.Capacity;

        /// <summary>Arrival time of every transfer, for turning stream positions into air time.</summary>
        public RxTransferLog TransferLog { get; } = new();

        /// <summary>
        /// Blocks until <paramref name="destination"/> is completely filled with the next samples. Throws
        /// <see cref="ObjectDisposedException"/> once the stream is disposed and <see cref="IOException"/> if the
        /// radio stops streaming (e.g. unplugged).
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
                        throw new ObjectDisposedException(nameof(HackRfRxStream));
                    if (!_dataReady.WaitOne(250) && _ring.Count == 0 && !_stopping && !(_device?.IsStreaming ?? true))
                        throw new IOException("HackRF stopped streaming");
                }
            }
        }

        public void Read(byte[] buffer) => Read(buffer.AsSpan());

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int OnTransfer(LibHackrf.HackrfTransfer* transfer)
        {
            // Runs on libhackrf's USB thread: must never throw, and must not call libhackrf
            try
            {
                if (GCHandle.FromIntPtr(transfer->RxCtx).Target is not HackRfRxStream stream || stream._stopping)
                    return -1;
                // Never copy more than the buffer libhackrf actually owns, whatever valid_length claims
                int length = Math.Min(transfer->ValidLength, transfer->BufferLength);
                stream.Accept(transfer->Buffer, length);
                return 0;
            }
            catch
            {
                return -1;
            }
        }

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

        /// <summary>
        /// Retires a stream whose start failed (the device has already forgotten it). The context handle, which
        /// roots this stream and its pinned ring, is freed only when <paramref name="callbacksImpossible"/>: if
        /// libhackrf may still have transfers in flight it must stay valid, so it is leaked like in Dispose.
        /// </summary>
        internal void AbandonAfterFailedStart(bool callbacksImpossible)
        {
            _stopping = true;
            _disposed = true;
            _dataReady.Set();
            if (callbacksImpossible && _self.IsAllocated)
                _self.Free();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _stopping = true;
            bool stopped = false;
            try
            {
                stopped = _device?.StopRx(this) ?? true;
            }
            finally
            {
                _disposed = true;
                _dataReady.Set(); // wake a blocked Read
                // hackrf_stop_rx returns after the last callback has run; only then is the context safe to free.
                // If stopping failed the USB thread may still call back, so the handle is deliberately leaked.
                if (stopped && _self.IsAllocated)
                    _self.Free();
            }
        }
    }
}
