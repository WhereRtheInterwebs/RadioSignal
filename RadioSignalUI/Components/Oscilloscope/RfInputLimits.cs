using System;
using RadioSignal;
using RadioSignal.Radios;

namespace RadioSignalUI.Components.Oscilloscope
{
    /// <summary>
    /// The ranges the Oscilloscope's RF inputs allow, for the radio in use: a HackRF's (also with no radio, for
    /// simulation and replay) or an RTL-SDR's, whose tuner covers less and has one gain table instead of LNA + VGA.
    /// </summary>
    public sealed record RfInputLimits
    {
        public bool IsRtlSdr { get; init; }

        public double MinCenterFreqMHz { get; init; }
        public double MaxCenterFreqMHz { get; init; }
        public double MinSampleRateMSPS { get; init; }
        public double MaxSampleRateMSPS { get; init; }

        public double MinLnaGainDb { get; init; }
        public double MaxLnaGainDb { get; init; }
        public double LnaGainStepDb { get; init; }
        public double MinVgaGainDb { get; init; }
        public double MaxVgaGainDb { get; init; }
        public double VgaGainStepDb { get; init; }

        public double MinTxPowerDb { get; init; }
        public double MaxTxPowerDb { get; init; }

        /// <summary>The rate a live stream starts at when the one set is outside what live RX can use.</summary>
        public double DefaultLiveSampleRateMSPS { get; init; }

        /// <summary>The lowest rate a live stream runs at (lower rates are for viewing captures).</summary>
        public double MinLiveSampleRateMSPS { get; init; }

        /// <summary>HackRF One: 1 MHz to 6 GHz; LNA 0–40 dB in 8 dB steps, VGA 0–62 dB in 2 dB steps, TX VGA 0–47 dB.</summary>
        public static RfInputLimits HackRf { get; } = new()
        {
            MinCenterFreqMHz = 1.0,
            MaxCenterFreqMHz = 6000.0,
            MinSampleRateMSPS = 0.01,
            MaxSampleRateMSPS = 20.0,
            MinLnaGainDb = 0.0,
            MaxLnaGainDb = 40.0,
            LnaGainStepDb = 8.0,
            MinVgaGainDb = 0.0,
            MaxVgaGainDb = 62.0,
            VgaGainStepDb = 2.0,
            MinTxPowerDb = 0.0,
            MaxTxPowerDb = 47.0,
            DefaultLiveSampleRateMSPS = 8.0,
            MinLiveSampleRateMSPS = 2.0,
        };

        /// <summary>
        /// An RTL-SDR (R820T-family): its tuning range and top sample rate from <paramref name="caps"/> (the 0.01 MSPS
        /// floor stays, for viewing filtered captures; live streams start at its lowest rate). LNA + VGA is
        /// summed onto the tuner's gain table (0–49.6 dB), so each input goes to 49.6 in 1 dB steps.
        /// </summary>
        public static RfInputLimits RtlSdr(RadioCapabilities caps) => HackRf with
        {
            IsRtlSdr = true,
            MinCenterFreqMHz = caps.Receive.LowMHz,
            MaxCenterFreqMHz = caps.Receive.HighMHz,
            MaxSampleRateMSPS = caps.MaxSampleRateMHz,
            MaxLnaGainDb = 49.6,
            LnaGainStepDb = 1.0,
            MaxVgaGainDb = 49.6,
            VgaGainStepDb = 1.0,
            DefaultLiveSampleRateMSPS = Math.Min(RadioSignal.Hardware.RtlSdrDevice.StableMaxSampleRateMHz, caps.MaxSampleRateMHz),
            MinLiveSampleRateMSPS = caps.MinSampleRateMHz,
        };

        /// <summary>The limits for the radio <paramref name="radio"/> is using.</summary>
        public static RfInputLimits For(RadioPipeline radio) =>
            radio.HardwareKind == RadioKind.RtlSdr
                ? RtlSdr(radio.Capabilities ?? RadioSignal.Hardware.RtlSdrDevice.DefaultCapabilities)
                : HackRf;
    }
}
