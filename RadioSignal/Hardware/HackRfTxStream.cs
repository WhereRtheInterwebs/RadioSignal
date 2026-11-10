using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// A HackRF transmit stream. <see cref="Write"/> queues samples in a ring that libhackrf's USB thread drains.
    /// The radio starts transmitting on the first write (so the ring is primed first), with the RF amplifier set
    /// to exactly <see cref="EnableAmp"/> at that moment.
    /// <para>
    /// If the ring runs dry the transfer is completed with zeros (no RF output) and the gap is recorded; the stream
    /// never stops by itself. Dispose ends the transmission with libhackrf's TX flush, which reports when the
    /// last queued samples have left the radio, then returns the radio to idle (the firmware switches the amplifier
    /// off in idle). A firmware underrun limit of ~1 s is set as a watchdog: if this process stops feeding the radio
    /// (hang or crash), the HackRF returns to idle on its own instead of transmitting indefinitely.
    /// </para>
    /// </summary>
    public sealed unsafe class HackRfTxStream : IRadioTxStream
    {
        /// <summary>8 MB: ~500 ms at 8 MSPS. The TX scheduler keeps at most ~4 MB queued.</summary>
        public const int DefaultRingBytes = 8 * 1024 * 1024;

        private const int WriteTimeoutMs = 5000;
        private const int FlushTimeoutMs = 1500;

        private readonly HackRfDevice? _device; // null only in unit tests
        private readonly SpscByteRing _ring;
        private readonly AutoResetEvent _spaceFreed = new(false);
        private readonly ManualResetEventSlim _flushed = new(false);
        private readonly ConcurrentQueue<(long AtByte, long Bytes)> _underruns = new();
        private GCHandle _self;
        private volatile bool _started;
        private volatile bool _ending;
        private volatile bool _idleExpected;
        private volatile bool _disposed;
        private long _bytesSent;      // written by the USB thread only
        private long _paddedBytes;

        internal HackRfTxStream(HackRfDevice? device, bool enableAmp, double sampleRateMHz, int ringBytes)
        {
            _device = device;
            EnableAmp = enableAmp;
            SampleRateMHz = sampleRateMHz;
            _ring = new SpscByteRing(ringBytes);
            _self = GCHandle.Alloc(this);
        }

        internal IntPtr Context => GCHandle.ToIntPtr(_self);

        /// <summary>RF amplifier state applied when the transmission starts.</summary>
        public bool EnableAmp { get; }

        public double SampleRateMHz { get; }

        /// <summary>True once the radio is transmitting (after the first write).</summary>
        public bool IsStarted => _started;

        /// <summary>Bytes written but not yet handed to USB.</summary>
        public long QueuedBytes => _ring.Count;

        /// <summary>Bytes handed to USB so far, including zero padding.</summary>
        public long BytesSent => Interlocked.Read(ref _bytesSent);

        /// <summary>Zero bytes inserted because the ring ran dry (including while <see cref="IdleExpected"/>).</summary>
        public long PaddedBytes => Interlocked.Read(ref _paddedBytes);

        /// <summary>
        /// Set while the caller has deliberately let the ring empty (draining to silence before a retune or the
        /// end): zero padding then is intended silence, not an underrun.
        /// </summary>
        public bool IdleExpected
        {
            get => _idleExpected;
            set => _idleExpected = value;
        }

        /// <summary>Queues samples, blocking while the ring is full. Starts the transmission on the first call.</summary>
        public void Write(ReadOnlySpan<byte> data)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(HackRfTxStream));

            fixed (byte* src = data)
            {
                int written = 0;
                while (written < data.Length)
                {
                    int free = (int)Math.Min(_ring.Free, data.Length - written);
                    if (free > 0)
                    {
                        _ring.Write(src + written, free);
                        written += free;
                        continue;
                    }

                    // Ring full: it only drains once the radio is transmitting
                    if (!_started)
                    {
                        Start();
                        continue;
                    }
                    if (!_spaceFreed.WaitOne(WriteTimeoutMs))
                        throw new TimeoutException("HackRF TX stopped accepting samples");
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(HackRfTxStream));
                    if (!(_device?.IsStreaming ?? true))
                        throw new IOException("HackRF is not transmitting");
                }
            }

            if (!_started)
                Start();
        }

        public void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        private void Start()
        {
            _device?.BeginTx(this);
            _started = true;
        }

        /// <summary>Gaps where the ring ran dry while signal was expected: (position in the stream, length) in bytes.</summary>
        public IReadOnlyList<(long AtByte, long Bytes)> TakeUnderruns()
        {
            var list = new List<(long, long)>();
            while (_underruns.TryDequeue(out var u))
                list.Add(u);
            return list;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int OnTransfer(LibHackrf.HackrfTransfer* transfer)
        {
            // Runs on libhackrf's USB thread (and inside hackrf_start_tx for the first buffers): never throw
            try
            {
                if (GCHandle.FromIntPtr(transfer->TxCtx).Target is not HackRfTxStream stream)
                    return -1;
                return stream.Fill(transfer);
            }
            catch
            {
                return -1;
            }
        }

        internal int Fill(LibHackrf.HackrfTransfer* transfer)
        {
            int length = transfer->BufferLength;
            int n = _ring.Read(transfer->Buffer, length);
            if (n < length)
            {
                if (_ending)
                {
                    // End of transmission: send what is left, then a nonzero return makes libhackrf flush and finish
                    if (n == 0)
                        return -1;
                    transfer->ValidLength = n;
                    Interlocked.Add(ref _bytesSent, n);
                    _spaceFreed.Set();
                    return 0;
                }

                // Ran dry mid-stream: complete the transfer with silence rather than stop transmitting
                int gap = length - n;
                new Span<byte>(transfer->Buffer + n, gap).Clear();
                Interlocked.Add(ref _paddedBytes, gap);
                if (!_idleExpected)
                    _underruns.Enqueue((Interlocked.Read(ref _bytesSent) + n, gap));
            }
            transfer->ValidLength = length;
            Interlocked.Add(ref _bytesSent, length);
            _spaceFreed.Set();
            return 0;
        }

        /// <summary>No more samples: the USB thread sends what is queued, then ends the transfer stream (and flushes).</summary>
        internal void RequestEnd() => _ending = true;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void OnFlush(IntPtr flushCtx, int success)
        {
            try
            {
                if (GCHandle.FromIntPtr(flushCtx).Target is HackRfTxStream stream)
                    stream._flushed.Set();
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            bool stopped = true;
            try
            {
                if (_started)
                {
                    // Let the queued samples go out, then libhackrf's flush confirms they left the radio
                    RequestEnd();
                    if (!_flushed.Wait(FlushTimeoutMs))
                        Console.WriteLine("[HackRF] TX flush did not complete in time; stopping anyway");
                    stopped = _device?.StopTx(this) ?? true;
                }
                else
                {
                    _device?.ForgetTx(this);
                }
            }
            finally
            {
                _disposed = true;
                _spaceFreed.Set();
                // After hackrf_stop_tx no callback runs any more; if stopping failed, keep the context alive
                if (stopped && _self.IsAllocated)
                    _self.Free();
            }
        }
    }
}
