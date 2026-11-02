using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using nethackrf;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Streams to the HackRF TX ring. Device configuration (frequency, rate, gain, amp) and the hardware lock
    /// stay with <see cref="RadioPipeline"/>; this sink owns the stream lifetime and the drain-to-silence rule.
    /// </summary>
    internal sealed class HackRfTxSink : ITxSink
    {
        // One libhackrf USB transfer; a ring shallower than this is one late write away from underrun
        private const long NearUnderrunBytes = 256 * 1024;

        private readonly NetHackrf _device;
        private readonly Action<double> _retune;
        private Stream? _stream;
        private bool _primed;

        public HackRfTxSink(NetHackrf device, Action<double> retune)
        {
            _device = device;
            _retune = retune;
        }

        public string Name => "HackRF";
        public bool UsesHardware => true;
        public TxSinkStats Stats { get; } = new();
        public IReadOnlyList<string> OutputFiles => Array.Empty<string>();

        public void Open(TxSessionInfo info)
        {
            _stream = _device.StartTX();
        }

        public long QueuedBytes => _stream?.Length ?? 0;

        public void Write(byte[] buffer, int offset, int count)
        {
            var stream = _stream ?? throw new InvalidOperationException("HackRF TX stream is not open.");
            if (_primed)
                Stats.ObserveQueueDepth(stream.Length, NearUnderrunBytes);
            stream.Write(buffer, offset, count);
            Stats.BytesWritten += count;
            _primed = true;
        }

        // Appends a silence cushion and waits for the ring to empty, so the radio is radiating zeros.
        // Never cancellable: stopping or retuning with signal still queued is what we are avoiding.
        public async Task DrainToSilenceAsync()
        {
            if (_stream == null) return;
            byte[] zeros = new byte[256 * 1024];
            try
            {
                // 1 MB of zeros covers the USB transfers libhackrf keeps in flight
                for (int z = 0; z < 4; z++)
                {
                    _stream.Write(zeros, 0, zeros.Length);
                    Stats.BytesWritten += zeros.Length;
                }

                var drainSw = Stopwatch.StartNew();
                while (_stream.Length > 0 && drainSw.ElapsedMilliseconds < 1000)
                    await Task.Delay(5, CancellationToken.None);
            }
            catch { }
            // The ring is empty by design now; don't count the next write as a near-underrun
            _primed = false;
        }

        public void Retune(double frequencyMHz) => _retune(frequencyMHz);

        public ValueTask DisposeAsync()
        {
            try { _stream?.Dispose(); } catch { }
            _stream = null;
            return ValueTask.CompletedTask;
        }
    }
}
