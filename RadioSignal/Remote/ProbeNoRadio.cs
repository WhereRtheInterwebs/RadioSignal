using System;
using System.IO;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    /// <summary>
    /// What a probe serves while no radio is plugged into it, so a desktop can still connect: it sees the probe online
    /// (its battery, its outbox) with no radio to use. The hello says the probe has no radios
    /// (<see cref="ProbeSession"/>), so a desktop new enough doesn't offer it as one; tuning is ignored, and any stream
    /// fails with <see cref="Message"/>. The probe starts over with the real radio once one is plugged in.
    /// </summary>
    public sealed class ProbeNoRadio : IRadioDevice
    {
        /// <summary>Why a stream can't start.</summary>
        public const string Message = "No radio is plugged into the probe.";

        public string Name => "No radio";

        public string Description => "No radio plugged in";

        // Sane values for the hello's capabilities (an older desktop takes the probe for a HackRF and checks them)
        public RadioSignal.Radios.RadioCapabilities Capabilities => RadioSignal.Radios.RadioCapabilities.HackRf with { Transmit = null, CanSweep = false };

        public bool SupportsSweep => false;

        public bool SupportsTransmit => false;

        public double CarrierFrequencyMHz { set { } }

        public double SampleFrequencyMHz { get; set; } = 2;

        public double FilterBandwidthMHz { set { } }

        public double LNAGainDb { set { } }

        public double VGAGainDb { set { } }

        public double TXVGAGainDb { set { } }

        public bool AMPEnable { set { } }

        public bool IsStreaming => false;

        public IRadioRxStream StartRx(bool enableAmp) => throw new IOException(Message);

        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException(Message);

        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException(Message);

        public void Dispose()
        {
        }
    }
}
