using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Destination for a transmit session's cs8 I/Q stream. The TX scheduler in <see cref="RadioPipeline"/>
    /// primes, back-pressures and drains against <see cref="QueuedBytes"/> exactly as it would a HackRF ring.
    /// </summary>
    public interface ITxSink : IAsyncDisposable
    {
        string Name { get; }

        /// <summary>True when the sink drives the HackRF (needs the shared RX/TX hardware lock).</summary>
        bool UsesHardware { get; }

        void Open(TxSessionInfo info);

        /// <summary>Bytes written but not yet radiated.</summary>
        long QueuedBytes { get; }

        /// <summary>Most the scheduler keeps queued ahead of the air (see <see cref="Hardware.IRadioTxStream.QueueHighWaterBytes"/>). Valid after <see cref="Open"/>.</summary>
        long QueueHighWaterBytes => 4L * 1024 * 1024;

        void Write(byte[] buffer, int offset, int count);

        /// <summary>Appends a silence cushion and waits for the ring to empty. Never cancellable.</summary>
        Task DrainToSilenceAsync();

        /// <summary>Called after a drain, before samples for a new carrier frequency are written.</summary>
        void Retune(double frequencyMHz);

        TxSinkStats Stats { get; }

        IReadOnlyList<string> OutputFiles { get; }
    }
}
