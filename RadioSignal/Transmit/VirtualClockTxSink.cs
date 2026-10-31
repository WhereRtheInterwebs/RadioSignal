using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Software stand-in for the HackRF TX ring: a wall clock "radiates" bytes at the sample rate from the
    /// first write, so the scheduler's prime / high-water / drain logic paces exactly as it does on hardware.
    /// If the producer falls behind and the virtual ring runs dry, the missing air time is filled with zeros
    /// in the output (roughly what an underrunning radio sends) and recorded in <see cref="Stats"/>.
    /// </summary>
    public abstract class VirtualClockTxSink : ITxSink
    {
        private const long NearUnderrunBytes = 256 * 1024;
        private const int ZeroChunkBytes = 64 * 1024;
        private static readonly byte[] ZeroChunk = new byte[ZeroChunkBytes];

        private readonly object _gate = new();
        private readonly Stopwatch _clock = new();
        private Timer? _timer;
        private double _bytesPerMs;
        private long _emitted;       // every byte in the output, including underrun fill
        private long _airBase;       // output position at which the clock last (re)started
        private bool _running;       // false before the first write and after a completed drain
        private bool _draining;      // a drain empties the ring on purpose: that idle time is not an underrun
        private bool _primed;

        public abstract string Name { get; }
        public bool UsesHardware => false;
        public TxSinkStats Stats { get; } = new();
        public virtual IReadOnlyList<string> OutputFiles => Array.Empty<string>();

        /// <summary>Total bytes emitted to the output, including zero fill for underruns.</summary>
        public long EmittedBytes
        {
            get { lock (_gate) return _emitted; }
        }

        public void Open(TxSessionInfo info)
        {
            _bytesPerMs = info.SampleRateMHz * 1_000_000.0 * 2.0 / 1000.0;
            OnOpen(info);
            // Keeps air time (and loopback delivery) moving while the scheduler is sleeping between writes
            _timer = new Timer(_ => Tick(), null, 20, 20);
        }

        public long QueuedBytes
        {
            get
            {
                lock (_gate)
                {
                    Advance();
                    return _running ? _emitted - AiredUnlocked() : 0;
                }
            }
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            lock (_gate)
            {
                Advance();
                if (!_running)
                {
                    _airBase = _emitted;
                    _clock.Restart();
                    _running = true;
                    _draining = false;
                }
                else if (_primed)
                {
                    Stats.ObserveQueueDepth(_emitted - AiredUnlocked(), NearUnderrunBytes);
                }

                Emit(new ReadOnlySpan<byte>(buffer, offset, count));
                _emitted += count;
                Stats.BytesWritten += count;
                _primed = true;
            }
        }

        public async Task DrainToSilenceAsync()
        {
            lock (_gate)
            {
                Advance();
                if (!_running) return;

                // Same 1 MB cushion the HackRF sink appends, so the output holds the identical bytes
                for (int z = 0; z < 16; z++)
                    Emit(ZeroChunk);
                _emitted += 16 * ZeroChunkBytes;
                Stats.BytesWritten += 16 * ZeroChunkBytes;
                _draining = true;
            }

            var drainSw = Stopwatch.StartNew();
            while (QueuedBytes > 0 && drainSw.ElapsedMilliseconds < 1000)
                await Task.Delay(5, CancellationToken.None);

            lock (_gate)
            {
                _running = false;
                _draining = false;
                _primed = false;
                OnAired(_emitted);
            }
        }

        public virtual void Retune(double frequencyMHz) { }

        protected abstract void OnOpen(TxSessionInfo info);

        /// <summary>Receives every output byte in order. Called under the sink lock.</summary>
        protected abstract void Emit(ReadOnlySpan<byte> data);

        /// <summary>Output bytes [0, airedBytes) have now been radiated. Called under the sink lock.</summary>
        protected virtual void OnAired(long airedBytes) { }

        protected virtual ValueTask OnCloseAsync() => ValueTask.CompletedTask;

        private long AiredUnlocked() => _airBase + ((long)(_clock.Elapsed.TotalMilliseconds * _bytesPerMs) & ~1L);

        private void Advance()
        {
            if (!_running) return;

            long aired = AiredUnlocked();
            if (aired > _emitted)
            {
                if (_draining)
                {
                    _running = false;
                }
                else
                {
                    long gap = aired - _emitted;
                    Stats.AddUnderrun(new TxUnderrun(_emitted / _bytesPerMs, gap / _bytesPerMs));
                    for (long left = gap; left > 0; left -= ZeroChunkBytes)
                        Emit(new ReadOnlySpan<byte>(ZeroChunk, 0, (int)Math.Min(left, ZeroChunkBytes)));
                    _emitted += gap;
                }
            }

            OnAired(Math.Min(aired, _emitted));
        }

        private void Tick()
        {
            try
            {
                lock (_gate) Advance();
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            var timer = _timer;
            _timer = null;
            if (timer != null)
                await timer.DisposeAsync();

            lock (_gate)
            {
                _running = false;
                OnAired(_emitted);
            }
            await OnCloseAsync();
            GC.SuppressFinalize(this);
        }
    }
}
