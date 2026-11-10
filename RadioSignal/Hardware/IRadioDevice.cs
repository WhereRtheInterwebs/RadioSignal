using System;
using System.Collections.Generic;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// A transceiver as <see cref="RadioPipeline"/> drives it: tuning, gains, the RF amplifier, and one RX, sweep or
    /// TX stream at a time. <see cref="HackRfDevice"/> (a HackRF on local USB) implements it, and so can a radio
    /// reached some other way (a remote probe).
    /// <para>
    /// Implementations must be safe to call from several threads at once (the live reader, the sweep and the UI
    /// setters all reach the radio), and must keep the RF amplifier off unless a running stream asked for it:
    /// opening leaves it off, every stream start sets it explicitly from its own <c>enableAmp</c>, and stopping a
    /// stream turns it off again.
    /// </para>
    /// <para>
    /// Setters throw <see cref="ArgumentOutOfRangeException"/> for a value the radio cannot take (the pipeline
    /// ignores those) and any other exception when the radio has failed (the pipeline then disconnects it).
    /// </para>
    /// </summary>
    public interface IRadioDevice : IDisposable
    {
        /// <summary>Short display name, e.g. "HackRF One".</summary>
        string Name { get; }

        /// <summary>One line for logs: serial, firmware, library versions and the like.</summary>
        string Description { get; }

        /// <summary>RF centre frequency. Also retunes a running RX stream.</summary>
        double CarrierFrequencyMHz { set; }

        /// <summary>Sample rate. Setting it may reset the baseband filter, so set the filter afterwards.</summary>
        double SampleFrequencyMHz { get; set; }

        /// <summary>Baseband (anti-alias) filter bandwidth; the radio rounds to what it supports.</summary>
        double FilterBandwidthMHz { set; }

        /// <summary>RX IF gain (HackRF: 0-40 dB in 8 dB steps).</summary>
        double LNAGainDb { set; }

        /// <summary>RX baseband gain (HackRF: 0-62 dB in 2 dB steps).</summary>
        double VGAGainDb { set; }

        /// <summary>TX IF gain (HackRF: 0-47 dB).</summary>
        double TXVGAGainDb { set; }

        /// <summary>The RF front-end amplifier, applied at once to the current direction.</summary>
        bool AMPEnable { set; }

        /// <summary>True while an RX, sweep or TX stream is running.</summary>
        bool IsStreaming { get; }

        /// <summary>Starts receiving at the current tuning, with the RF amplifier set to exactly <paramref name="enableAmp"/>.</summary>
        IRadioRxStream StartRx(bool enableAmp);

        /// <summary>
        /// Starts a firmware frequency sweep (HackRF sweep mode: blocks of 8192 samples, each prefixed by its tuning).
        /// Radios without a sweep mode throw <see cref="NotSupportedException"/>.
        /// </summary>
        IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp);

        /// <summary>
        /// Starts transmitting at <paramref name="sampleRateMHz"/> with the RF amplifier set to exactly
        /// <paramref name="enableAmp"/> once the first samples go out. Radios that cannot transmit throw
        /// <see cref="NotSupportedException"/>.
        /// </summary>
        IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz);
    }

    /// <summary>A running receive (or sweep) stream of interleaved signed 8-bit I/Q bytes. Dispose stops it.</summary>
    public interface IRadioRxStream : IDisposable
    {
        /// <summary>
        /// Blocks until <paramref name="buffer"/> is completely filled with the next samples. Throws
        /// <see cref="ObjectDisposedException"/> once the stream is disposed and an <see cref="System.IO.IOException"/>
        /// if the radio stops streaming.
        /// </summary>
        void Read(byte[] buffer);

        /// <summary>Transfers dropped because the reader fell behind (a running total).</summary>
        long DroppedTransfers { get; }

        /// <summary>Fraction of the receive buffer holding unread samples (0..1), or NaN when unknown.</summary>
        double RingFill { get; }

        /// <summary>Arrival times of the transfers, or null when the stream cannot tell (needed to follow a hopper).</summary>
        RxTransferLog? TransferLog { get; }
    }

    /// <summary>A running transmit stream of interleaved signed 8-bit I/Q bytes. Dispose flushes and stops it.</summary>
    public interface IRadioTxStream : IDisposable
    {
        double SampleRateMHz { get; }

        /// <summary>Bytes written but not yet sent to the radio.</summary>
        long QueuedBytes { get; }

        /// <summary>True while an empty queue is intended silence rather than an underrun.</summary>
        bool IdleExpected { get; set; }

        /// <summary>Queues samples, blocking while the queue is full.</summary>
        void Write(byte[] buffer, int offset, int count);

        /// <summary>Underruns since the previous call: stream byte position and length of each gap.</summary>
        IReadOnlyList<(long AtByte, long Bytes)> TakeUnderruns();
    }
}
