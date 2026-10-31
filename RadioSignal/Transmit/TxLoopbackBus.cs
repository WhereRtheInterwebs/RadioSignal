using System.Threading;
using System.Threading.Channels;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Carries loopback TX I/Q, in air-time order, to the simulated RX stream.
    /// Blocks are only queued while a live simulated stream is consuming them.
    /// </summary>
    public sealed class TxLoopbackBus
    {
        private readonly Channel<byte[]> _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

        private int _activeSessions;
        private volatile bool _hasConsumer;

        /// <summary>True while a loopback transmission is on the (virtual) air.</summary>
        public bool IsActive => Volatile.Read(ref _activeSessions) > 0;

        /// <summary>Set by the simulated RX stream while it is running.</summary>
        public bool HasConsumer
        {
            get => _hasConsumer;
            internal set
            {
                _hasConsumer = value;
                if (!value) Clear();
            }
        }

        public bool HasPending => _channel.Reader.Count > 0;

        internal void BeginSession() => Interlocked.Increment(ref _activeSessions);
        internal void EndSession() => Interlocked.Decrement(ref _activeSessions);

        internal void Publish(byte[] block)
        {
            if (_hasConsumer)
                _channel.Writer.TryWrite(block);
        }

        internal bool TryRead(out byte[] block) => _channel.Reader.TryRead(out block!);

        internal void Clear()
        {
            while (_channel.Reader.TryRead(out _)) { }
        }
    }
}
