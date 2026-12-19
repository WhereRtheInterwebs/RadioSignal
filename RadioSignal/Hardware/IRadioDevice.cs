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

        /// <summary>What kind of radio this is (the registry builds its id from this and <see cref="Serial"/>).</summary>
        RadioSignal.Radios.RadioKind Kind => RadioSignal.Radios.RadioKind.Other;

        /// <summary>
        /// What tells this radio apart from others of its kind across restarts (a HackRF's serial, a paired phone's
        /// id), or null when nothing does.
        /// </summary>
        string? Serial => null;

        /// <summary>What the radio can do, for the scheduler. Defaults to a guess from the flags below.</summary>
        RadioSignal.Radios.RadioCapabilities Capabilities => RadioSignal.Radios.RadioCapabilities.Infer(this);

        /// <summary>True when <see cref="StartSweepRx"/> works. The pipeline does not offer a sweep otherwise.</summary>
        bool SupportsSweep { get; }

        /// <summary>True when <see cref="StartTx"/> works. Transmissions fall back to loopback otherwise.</summary>
        bool SupportsTransmit { get; }

        /// <summary>RF centre frequency. Also retunes a running RX stream.</summary>
        double CarrierFrequencyMHz { set; }

        /// <summary>
        /// The RF centre frequency the radio was last tuned to (as set, so with any ppm correction in it), or null
        /// before the first tuning or when the radio cannot tell.
        /// </summary>
        double? TunedFrequencyMHz => null;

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

    /// <summary>
    /// A radio that filters to a channel itself and delivers only that channel (a remote probe channelizes on the
    /// phone so that only the narrow channel crosses the network). Its RX streams are
    /// <see cref="IChannelizedRxStream"/>s: the samples are already shifted, filtered and decimated, so the pipeline
    /// processes them as a pre-filtered channel and takes the wideband spectrum from the radio.
    /// </summary>
    public interface IChannelizingRadio
    {
        /// <summary>
        /// Selects the channel: <paramref name="offsetHz"/> from the carrier frequency, low-pass to
        /// <paramref name="bandwidthHz"/>, and every <paramref name="decimation"/>-th sample of the radio's sample rate.
        /// Takes effect on the following samples, while streaming too.
        /// </summary>
        void SetChannel(double offsetHz, double bandwidthHz, int decimation);
    }

    /// <summary>What a block of channelized samples is: its centre, its sample rate and the bandwidth it was filtered to.</summary>
    public readonly record struct ChannelInfo(double CenterMHz, double SampleRateMHz, double BandwidthKHz, int Decimation);

    /// <summary>
    /// A wideband power spectrum the radio computed over its full sample rate: <see cref="PowerDb"/> bins from
    /// centre − rate/2 to centre + rate/2 in the pipeline's dB scale, and the slowly decaying <see cref="PeakDb"/>.
    /// </summary>
    public sealed record WidebandSpectrum(double CenterMHz, double SampleRateMHz, float[] PowerDb, float[] PeakDb);

    /// <summary>
    /// An RX stream of an <see cref="IChannelizingRadio"/>: channel samples plus what they are. The channel is filtered
    /// out of a much wider band, so its noise sits far below one 8-bit step: read it with <see cref="ReadSamples"/> at
    /// full precision. <see cref="IRadioRxStream.Read"/> still works, but rounds the samples to 8 bits.
    /// </summary>
    public interface IChannelizedRxStream : IRadioRxStream
    {
        /// <summary>
        /// Blocks until <paramref name="destination"/> is completely filled with the next channel samples, in 8-bit
        /// (HackRF) units at full precision. Same end-of-stream behaviour as <see cref="IRadioRxStream.Read"/>.
        /// </summary>
        void ReadSamples(Span<RadioSignal.Dsp.ComplexF> destination);

        /// <summary>The channel of the samples returned by the last <see cref="IRadioRxStream.Read"/> (null before the first).</summary>
        ChannelInfo? LastReadChannel { get; }

        /// <summary>The most recent wideband spectrum from the radio, or null if none has arrived yet.</summary>
        WidebandSpectrum? LatestSpectrum { get; }
    }

    /// <summary>
    /// A radio that can pack its band (a remote probe): it splits the whole band with a
    /// <see cref="RadioSignal.Dsp.BandPacker"/> and delivers only the channels asked for, each at its own low rate,
    /// plus the band's power spectrum. So the Listening Post can hear every station of a band over a link that could
    /// never carry the band itself.
    /// </summary>
    public interface IPackingRadio
    {
        /// <summary>False for a radio that cannot pack (an older probe app).</summary>
        bool SupportsPacking { get; }

        /// <summary>
        /// Starts receiving the band packed (tune it first, as for <see cref="IRadioDevice.StartRx"/>), split by an FFT
        /// of <paramref name="fftSize"/> bins. No channel is packed until <see cref="IPackedRxStream.SetChannels"/>.
        /// </summary>
        IPackedRxStream StartPackedRx(int fftSize, bool enableAmp);
    }

    /// <summary>One block of a packed band: what each wanted channel received, and (now and then) the band's power.</summary>
    public sealed class PackedBlock
    {
        public double CenterMHz { get; init; }

        public double SampleRateMHz { get; init; }

        /// <summary>Samples of the band this block covers (air time = this / the sample rate).</summary>
        public int InputSamples { get; init; }

        /// <summary>
        /// The band's power spectrum, the average per block in dB, bins from −rate/2 to +rate/2, over
        /// <see cref="PowerBlocks"/> blocks of the bank; null in blocks that carry none.
        /// </summary>
        public float[]? PowerDb { get; init; }

        public int PowerBlocks { get; init; }

        /// <summary>The samples of each packed channel, by request id, in 8-bit (HackRF) units.</summary>
        public IReadOnlyList<(int Id, RadioSignal.Dsp.ComplexF[] Samples)> Channels { get; init; } = Array.Empty<(int, RadioSignal.Dsp.ComplexF[])>();

        /// <summary>The channels asked for as audio: what the radio demodulated for each this block.</summary>
        public IReadOnlyList<RadioSignal.ListeningPost.PackedAudioReport> Audio { get; init; } = Array.Empty<RadioSignal.ListeningPost.PackedAudioReport>();
    }

    /// <summary>A running packed receive (<see cref="IPackingRadio.StartPackedRx"/>). Dispose stops it.</summary>
    public interface IPackedRxStream : IDisposable
    {
        /// <summary>
        /// Blocks until the next block arrives. Throws <see cref="ObjectDisposedException"/> once the stream is disposed
        /// and an <see cref="System.IO.IOException"/> if the radio stops streaming.
        /// </summary>
        PackedBlock ReadBlock();

        /// <summary>Packs exactly these channels from the next blocks on. Returns at once; the newest list wins.</summary>
        void SetChannels(IReadOnlyList<RadioSignal.Dsp.PackedChannelRequest> channels);

        /// <summary>
        /// True when the radio can demodulate a channel itself and send its audio (a request with
        /// <see cref="RadioSignal.Dsp.PackedChannelRequest.Audio"/>): a probe app new enough.
        /// </summary>
        bool SupportsAudio => false;

        /// <summary>The desktop's settings for the channels asked for as audio, replacing the last. Returns at once.</summary>
        void SetAudioControls(IReadOnlyList<RadioSignal.ListeningPost.PackedAudioControl> controls)
        {
        }

        /// <summary>The probe's own report on keeping up (its processing and its link); null when it sends none.</summary>
        RadioSignal.Remote.ProbePumpStatus? PumpStatus => null;

        /// <summary>Transfers or blocks lost on the way (a running total).</summary>
        long DroppedTransfers { get; }

        /// <summary>Fraction of the receive buffers holding unread data (0..1).</summary>
        double RingFill { get; }

        /// <summary>Bytes received for this stream so far: what the link carried.</summary>
        long BytesReceived { get; }
    }

    /// <summary>A running transmit stream of interleaved signed 8-bit I/Q bytes. Dispose flushes and stops it.</summary>
    public interface IRadioTxStream : IDisposable
    {
        double SampleRateMHz { get; }

        /// <summary>Bytes written but not yet sent to the radio.</summary>
        long QueuedBytes { get; }

        /// <summary>
        /// Most the TX scheduler should keep queued ahead of the air. A local HackRF takes 4 MB (~250 ms at 8 MSPS); a
        /// radio across a network wants more, to ride out the link's jitter.
        /// </summary>
        long QueueHighWaterBytes => 4L * 1024 * 1024;

        /// <summary>True while an empty queue is intended silence rather than an underrun.</summary>
        bool IdleExpected { get; set; }

        /// <summary>Queues samples, blocking while the queue is full.</summary>
        void Write(byte[] buffer, int offset, int count);

        /// <summary>Underruns since the previous call: stream byte position and length of each gap.</summary>
        IReadOnlyList<(long AtByte, long Bytes)> TakeUnderruns();
    }
}
