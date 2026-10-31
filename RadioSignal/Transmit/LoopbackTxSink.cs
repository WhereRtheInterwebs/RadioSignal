using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Feeds the real TX I/Q, through a <see cref="TxChannelModel"/>, into the oscilloscope. Blocks are
    /// released to the <see cref="TxLoopbackBus"/> as their air time passes, so a live simulated RX stream
    /// sees transmissions as they happen. The start of the session is also kept for one-shot display.
    /// Optionally records what the HackRF would have received (before the channel model, including any
    /// underrun zero fill) to .cs8 + sidecar files; a retune starts a new segment file.
    /// </summary>
    public sealed class LoopbackTxSink : VirtualClockTxSink
    {
        private readonly TxLoopbackBus _bus;
        private readonly double _offsetKHz;
        private readonly double _noiseStdDev;
        private readonly int _captureLimitBytes;
        private readonly bool _recordToFile;
        private readonly string? _recordDirectory;
        private readonly Queue<byte[]> _pending = new();
        private readonly MemoryStream _capture = new();
        private TxChannelModel? _channel;
        private Cs8SegmentWriter? _writer;
        private string _sessionDescription = string.Empty;
        private long _releasedBytes;
        private int _headOffset;
        private bool _sessionStarted;

        public LoopbackTxSink(TxLoopbackBus bus, double offsetKHz, double noiseStdDev, int captureLimitSamples = 8_000_000,
            bool recordToFile = false, string? recordDirectory = null)
        {
            _bus = bus;
            _offsetKHz = offsetKHz;
            _noiseStdDev = noiseStdDev;
            _captureLimitBytes = captureLimitSamples * 2;
            _recordToFile = recordToFile;
            _recordDirectory = recordDirectory;
        }

        public override string Name => _recordToFile ? "Loopback + File" : "Loopback";
        public override IReadOnlyList<string> OutputFiles => _writer?.Files ?? (IReadOnlyList<string>)Array.Empty<string>();

        /// <summary>The first <c>captureLimitSamples</c> of the session as received through the channel model.</summary>
        public byte[] CapturedIq => _capture.ToArray();

        protected override void OnOpen(TxSessionInfo info)
        {
            _channel = new TxChannelModel(info.SampleRateMHz * 1_000_000.0, _offsetKHz, _noiseStdDev);
            if (_recordToFile)
            {
                _sessionDescription = info.Description;
                _writer = new Cs8SegmentWriter(_recordDirectory, info.SampleRateMHz)
                {
                    DescribeSegment = () => $"TX recording (loopback): {_sessionDescription} | {Stats.Summarize()}"
                };
                _writer.StartSegment(info.CenterFrequencyMHz);
            }
            _bus.BeginSession();
            _sessionStarted = true;
        }

        public override void Retune(double frequencyMHz) => _writer?.StartSegment(frequencyMHz);

        protected override void Emit(ReadOnlySpan<byte> data)
        {
            _writer?.Write(data);

            byte[] block = data.ToArray();
            _channel?.Process(block);

            int room = (int)Math.Max(0, _captureLimitBytes - _capture.Length);
            if (room > 0)
                _capture.Write(block, 0, Math.Min(room, block.Length));

            _pending.Enqueue(block);
        }

        protected override void OnAired(long airedBytes)
        {
            while (_pending.Count > 0)
            {
                long canRelease = (airedBytes - _releasedBytes) & ~1L;
                if (canRelease <= 0) break;

                byte[] head = _pending.Peek();
                int available = head.Length - _headOffset;
                if (canRelease >= available)
                {
                    _bus.Publish(_headOffset == 0 ? head : head.AsSpan(_headOffset).ToArray());
                    _pending.Dequeue();
                    _headOffset = 0;
                    _releasedBytes += available;
                }
                else
                {
                    // Split the block at the air position; the remainder waits for the next tick
                    _bus.Publish(head.AsSpan(_headOffset, (int)canRelease).ToArray());
                    _headOffset += (int)canRelease;
                    _releasedBytes += canRelease;
                    break;
                }
            }
        }

        protected override ValueTask OnCloseAsync()
        {
            _writer?.Dispose();
            if (_sessionStarted)
            {
                _bus.EndSession();
                _sessionStarted = false;
            }
            return ValueTask.CompletedTask;
        }
    }
}
