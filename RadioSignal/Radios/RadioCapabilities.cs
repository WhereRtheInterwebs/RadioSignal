using System;
using RadioSignal.Hardware;

namespace RadioSignal.Radios
{
    /// <summary>What kind of radio a <see cref="RadioHost"/> holds.</summary>
    public enum RadioKind
    {
        Other,
        HackRf,
        RtlSdr,
        Probe,
        Simulated,
    }

    /// <summary>
    /// What a radio can do, as the scheduler and the Listening Post coverage planner match against it (see
    /// docs/multi-radio-architecture.md). Replaces type checks such as <c>is IChannelizingRadio</c> when choosing a
    /// radio for a job.
    /// </summary>
    public sealed record RadioCapabilities
    {
        /// <summary>The frequencies it can receive.</summary>
        public FrequencyRange Receive { get; init; }

        /// <summary>The frequencies it can transmit, or null for a receive-only radio.</summary>
        public FrequencyRange? Transmit { get; init; }

        public double MinSampleRateMHz { get; init; }

        public double MaxSampleRateMHz { get; init; }

        /// <summary>
        /// The share of the sample rate that is clean enough to use, since the anti-alias filter rolls off towards the
        /// edges (about 0.8 for a HackRF).
        /// </summary>
        public double UsableBandwidthFraction { get; init; } = 0.8;

        /// <summary>How far either side of the centre to keep wanted signals, away from the DC spike, in kHz.</summary>
        public double DcKeepOutKHz { get; init; }

        public bool CanSweep { get; init; }

        /// <summary>Filters to one channel itself and delivers only that (a remote probe).</summary>
        public bool IsChannelizing { get; init; }

        /// <summary>Can pack a whole band into the channels asked for (a remote probe new enough).</summary>
        public bool CanPackBand { get; init; }

        public bool CanTransmit => Transmit != null;

        /// <summary>The clean span at <paramref name="sampleRateMHz"/>, capped at what the radio can sample.</summary>
        public double UsableBandwidthMHz(double sampleRateMHz) =>
            Math.Min(sampleRateMHz, MaxSampleRateMHz) * UsableBandwidthFraction;

        /// <summary>The widest clean span this radio can cover in one stream.</summary>
        public double MaxUsableBandwidthMHz => UsableBandwidthMHz(MaxSampleRateMHz);

        /// <summary>A HackRF One: 1 MHz to 6 GHz both ways, 2 to 20 MSPS, half-duplex.</summary>
        public static RadioCapabilities HackRf { get; } = new()
        {
            Receive = new FrequencyRange(1, 6000),
            Transmit = new FrequencyRange(1, 6000),
            MinSampleRateMHz = 2,
            MaxSampleRateMHz = 20,
            UsableBandwidthFraction = 0.8,
            DcKeepOutKHz = 50,
            CanSweep = true,
        };

        /// <summary>
        /// The best guess for a radio that does not describe itself: HackRF-like tuning, with the sweep, transmit,
        /// channelizing and packing it reports.
        /// </summary>
        public static RadioCapabilities Infer(IRadioDevice device)
        {
            ArgumentNullException.ThrowIfNull(device);
            return HackRf with
            {
                Transmit = device.SupportsTransmit ? HackRf.Transmit : null,
                CanSweep = device.SupportsSweep,
                IsChannelizing = device is IChannelizingRadio,
                CanPackBand = device is IPackingRadio { SupportsPacking: true },
            };
        }
    }
}
