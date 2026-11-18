using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    /// <summary>
    /// The probe's side of one transmission (<see cref="ProbeOp.StartTx"/> … <see cref="ProbeOp.StopTx"/>). The desktop
    /// sends the samples ahead of the air as <see cref="ProbeMessageType.TxData"/>; they queue here and a pump thread
    /// feeds them to the radio's TX stream. The radio keys up only once <c>startBytes</c> are queued (or the desktop
    /// signals a drain, or the end), so a network hiccup shorter than that buffer never reaches the air as a gap.
    /// <para>
    /// The desktop paces itself on <see cref="ProbeMessageType.TxStatus"/>: what has been handed to the radio. It
    /// never sends more than its window ahead, so <see cref="AcceptData"/> (on the session's reader thread) never
    /// blocks: requests such as a retune keep flowing while samples queue.
    /// </para>
    /// </summary>
    internal sealed class ProbeTransmitter
    {
        private const int StatusIntervalMs = 20;
        /// <summary>Bound on what the probe queues ahead of the radio, whatever the desktop sends (guards memory).</summary>
        private const long MaxQueuedBytes = 64L * 1024 * 1024;

        private readonly IRadioTxStream _stream;
        private readonly ProbeConnection _connection;
        private readonly Action<string> _log;
        private readonly long _startBytes;
        private readonly object _gate = new();
        private readonly Queue<(byte[]? Data, bool Idle)> _queue = new();
        private readonly Thread _pump;
        private readonly ManualResetEventSlim _done = new(false);
        private long _queuedBytes;     // in _queue, not yet written to the stream
        private long _bytesToStream;   // written to the stream
        private bool _started;
        private bool _ending;
        private volatile bool _aborted;
        private volatile string? _failure;
        private readonly List<(long AtByte, long Bytes)> _finalUnderruns = new();

        public ProbeTransmitter(IRadioDevice radio, ProbeConnection connection, bool enableAmp, double sampleRateMHz, long startBytes, Action<string> log)
        {
            _connection = connection;
            _log = log;
            _startBytes = Math.Clamp(startBytes, 1, MaxQueuedBytes / 2);
            SampleRateMHz = sampleRateMHz;
            _stream = radio.StartTx(enableAmp, sampleRateMHz);
            _pump = new Thread(Pump) { IsBackground = true, Name = "Probe TX pump", Priority = ThreadPriority.AboveNormal };
            _pump.Start();
        }

        public double SampleRateMHz { get; }

        /// <summary>Bytes handed to the radio's USB transfers so far (written to the stream minus what its ring holds).</summary>
        private long Radiated => Math.Max(0, Interlocked.Read(ref _bytesToStream) - _stream.QueuedBytes);

        /// <summary>A <see cref="ProbeMessageType.TxData"/> body: decodes it and queues the samples (reader thread; never blocks).</summary>
        public void AcceptData(byte[] body)
        {
            if (body.Length < 5)
                throw new InvalidDataException("TX data message shorter than its header.");
            var codec = (ProbeTxCodec)body[0];
            int rawLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(1));
            if (rawLength < 0 || rawLength > ProbeProtocol.MaxBodyBytes)
                throw new InvalidDataException($"TX data of {rawLength} bytes exceeds the limit.");
            byte[] samples;
            switch (codec)
            {
                case ProbeTxCodec.Raw:
                    if (body.Length - 5 != rawLength)
                        throw new InvalidDataException("TX data length does not match its header.");
                    samples = body.AsSpan(5).ToArray();
                    break;
                case ProbeTxCodec.Deflate:
                    samples = new byte[rawLength];
                    using (var inflate = new DeflateStream(new MemoryStream(body, 5, body.Length - 5), CompressionMode.Decompress))
                        inflate.ReadExactly(samples);
                    break;
                default:
                    throw new InvalidDataException($"Unknown TX codec {codec}.");
            }

            lock (_gate)
            {
                if (_aborted || _failure != null || _ending)
                    return; // the transmission already ended here; the desktop learns it from TxEnded
                if (_queuedBytes + samples.Length > MaxQueuedBytes)
                {
                    Fail("the desktop sent more than the probe's TX buffer holds");
                    return;
                }
                _queue.Enqueue((samples, false));
                _queuedBytes += samples.Length;
                if (_queuedBytes >= _startBytes)
                    _started = true;
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>A <see cref="ProbeMessageType.TxIdle"/>: applied in order with the samples; a drain also keys up a waiting transmission.</summary>
        public void AcceptIdle(bool idleExpected)
        {
            lock (_gate)
            {
                if (_aborted || _ending)
                    return;
                _queue.Enqueue((null, idleExpected));
                if (idleExpected)
                    _started = true;
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>
        /// <see cref="ProbeOp.StopTx"/>: sends what is queued, flushes, returns the radio to idle. Returns the final
        /// status, "bytesRadiated;at:len,…". Throws <see cref="IOException"/> if the transmission failed here.
        /// </summary>
        public string Finish(TimeSpan timeout)
        {
            lock (_gate)
            {
                _ending = true;
                _started = true;
                Monitor.PulseAll(_gate);
            }
            if (!_done.Wait(timeout))
            {
                Abort();
                throw new IOException($"The probe's radio did not finish transmitting within {timeout.TotalSeconds:0} s.");
            }
            if (_failure is { } failure)
                throw new IOException(failure);

            var sb = new StringBuilder();
            sb.Append(Interlocked.Read(ref _bytesToStream)).Append(';');
            lock (_finalUnderruns)
            {
                for (int i = 0; i < _finalUnderruns.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(_finalUnderruns[i].AtByte).Append(':').Append(_finalUnderruns[i].Bytes);
                }
            }
            return sb.ToString();
        }

        /// <summary>The link closed or a new transmission replaces this one: stop at once, dropping what is queued.</summary>
        public void Abort()
        {
            lock (_gate)
            {
                _aborted = true;
                _queue.Clear();
                _queuedBytes = 0;
                Monitor.PulseAll(_gate);
            }
            if (Thread.CurrentThread != _pump)
                _pump.Join(3000);
        }

        private void Fail(string reason)
        {
            // Called with _gate held or from the pump
            if (_failure != null)
                return;
            _failure = reason;
            _log($"TX stopped: {reason}");
            try { _connection.Send(ProbeMessageType.TxEnded, w => ProbeProtocol.WriteString(w, reason)); } catch { }
        }

        private void Pump()
        {
            var statusClock = Stopwatch.StartNew();
            try
            {
                while (true)
                {
                    (byte[]? Data, bool Idle)? item = null;
                    bool stop = false;
                    lock (_gate)
                    {
                        while (true)
                        {
                            if (_aborted || _failure != null || (_ending && _queue.Count == 0))
                            {
                                stop = true;
                                break;
                            }
                            if (_started && _queue.Count > 0)
                            {
                                var next = _queue.Dequeue();
                                if (next.Data != null)
                                    _queuedBytes -= next.Data.Length;
                                item = next;
                                break;
                            }
                            // Waiting for samples while the radio drains: keep the desktop's view of the queue current
                            if (_started && statusClock.ElapsedMilliseconds >= StatusIntervalMs)
                                break;
                            Monitor.Wait(_gate, StatusIntervalMs);
                        }
                    }
                    if (stop)
                        break;

                    if (item is { Data: { } data })
                    {
                        // Blocks while the radio's ring is full: that is the pacing
                        _stream.Write(data, 0, data.Length);
                        Interlocked.Add(ref _bytesToStream, data.Length);
                    }
                    else if (item is { } marker)
                    {
                        _stream.IdleExpected = marker.Idle;
                    }

                    if (statusClock.ElapsedMilliseconds >= StatusIntervalMs)
                    {
                        statusClock.Restart();
                        SendStatus(_stream.TakeUnderruns());
                    }
                }
            }
            catch (Exception ex) when (!_aborted)
            {
                lock (_gate)
                    Fail(ex.Message);
            }
            catch
            {
                // Aborted: the stream is disposed below
            }
            finally
            {
                // Dispose sends what the radio's ring still holds, waits for its flush, and returns the radio to idle
                // (amplifier off). After an abort that is at most the ring (~0.5 s at 8 MSPS).
                try { _stream.Dispose(); } catch (Exception ex) { _log($"TX stop: {ex.Message}"); }
                lock (_finalUnderruns)
                    _finalUnderruns.AddRange(_stream.TakeUnderruns());
                _done.Set();
            }
        }

        private void SendStatus(IReadOnlyList<(long AtByte, long Bytes)> underruns)
        {
            long radiated = Radiated;
            int count = Math.Min(underruns.Count, ushort.MaxValue);
            _connection.Send(ProbeMessageType.TxStatus, w =>
            {
                w.Write(radiated);
                w.Write((ushort)count);
                for (int i = 0; i < count; i++)
                {
                    w.Write(underruns[i].AtByte);
                    w.Write(underruns[i].Bytes);
                }
            });
        }
    }
}
