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

        void Write(byte[] buffer, int offset, int count);

        /// <summary>Appends a silence cushion and waits for the ring to empty. Never cancellable.</summary>
        Task DrainToSilenceAsync();

        /// <summary>Called after a drain, before samples for a new carrier frequency are written.</summary>
        void Retune(double frequencyMHz);

        TxSinkStats Stats { get; }

        IReadOnlyList<string> OutputFiles { get; }
    }
}
