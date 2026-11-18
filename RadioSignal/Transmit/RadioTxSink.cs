using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Streams to a radio's TX stream (the HackRF TX ring). Device configuration (frequency, rate, gain) and the hardware lock stay with
    /// <see cref="RadioPipeline"/>; this sink owns the stream lifetime and the drain-to-silence rule. The RF
    /// amplifier is applied by the stream itself, from <see cref="TxSessionInfo.EnableAmp"/>, at the moment the
    /// radio starts transmitting.
    /// </summary>
    internal sealed class RadioTxSink : ITxSink
    {
        // One libhackrf USB transfer; a ring shallower than this is one late write away from underrun
        private const long NearUnderrunBytes = 256 * 1024;

        private readonly IRadioDevice _device;
        private readonly Action<double> _retune;
        private IRadioTxStream? _stream;
        private bool _primed;

        public RadioTxSink(IRadioDevice device, Action<double> retune)
        {
            _device = device;
            _retune = retune;
        }

        public string Name => _device.Name;
        public bool UsesHardware => true;
        public TxSinkStats Stats { get; } = new();
        public IReadOnlyList<string> OutputFiles => Array.Empty<string>();

        public void Open(TxSessionInfo info)
        {
            _stream = _device.StartTx(info.EnableAmp, info.SampleRateMHz);
        }

        public long QueuedBytes => _stream?.QueuedBytes ?? 0;

        public long QueueHighWaterBytes => _stream?.QueueHighWaterBytes ?? 4L * 1024 * 1024;

        public void Write(byte[] buffer, int offset, int count)
        {
            var stream = _stream ?? throw new InvalidOperationException($"{Name} TX stream is not open.");
            if (_primed)
                Stats.ObserveQueueDepth(stream.QueuedBytes, NearUnderrunBytes);
            // Signal again: from here a dry ring is an underrun, not the silence of a drain
            stream.IdleExpected = false;
            stream.Write(buffer, offset, count);
            Stats.BytesWritten += count;
            _primed = true;
        }

        // Appends a silence cushion and waits for the ring to empty, so the radio is radiating zeros.
        // Never cancellable: retuning or finishing with signal still queued is what we are avoiding.
        // The stream keeps transmitting (zeros) afterwards, so a following write or retune needs no restart.
        public async Task DrainToSilenceAsync()
        {
            if (_stream == null) return;
            byte[] zeros = new byte[256 * 1024];
            try
            {
                // 1 MB of zeros covers the USB transfers libhackrf keeps in flight (4 x 256 KB)
                for (int z = 0; z < 4; z++)
                {
                    _stream.Write(zeros, 0, zeros.Length);
                    Stats.BytesWritten += zeros.Length;
                }
                // Everything after the cushion is intended silence
                _stream.IdleExpected = true;

                // A radio across a network holds more ahead of the air: allow for all of it, plus a second
                double bytesPerMs = Math.Max(1, _stream.SampleRateMHz * 2000.0);
                long limitMs = 1000 + (long)(_stream.QueuedBytes / bytesPerMs);
                var drainSw = Stopwatch.StartNew();
                while (_stream.QueuedBytes > 0 && drainSw.ElapsedMilliseconds < limitMs)
                    await Task.Delay(5, CancellationToken.None);
            }
            catch { }
            // The ring is empty by design now; don't count the next write as a near-underrun
            _primed = false;
        }

        public void Retune(double frequencyMHz) => _retune(frequencyMHz);

        public ValueTask DisposeAsync()
        {
            var stream = _stream;
            _stream = null;
            if (stream != null)
            {
                // Finishes with the radio's TX flush (libhackrf's on a HackRF), then returns it to idle (amplifier off)
                try { stream.Dispose(); } catch { }

                double bytesPerMs = stream.SampleRateMHz * 2.0 * 1000.0;
                if (bytesPerMs > 0)
                {
                    foreach (var (atByte, bytes) in stream.TakeUnderruns())
                        Stats.AddUnderrun(new TxUnderrun(atByte / bytesPerMs, bytes / bytesPerMs));
                }
            }
            return ValueTask.CompletedTask;
        }
    }
}
