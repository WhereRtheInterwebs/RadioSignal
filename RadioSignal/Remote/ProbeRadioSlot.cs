using System;
using System.Threading;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    /// <summary>
    /// The radio behind one of a probe's links, which can change while the link stays up: a radio unplugged leaves a
    /// <see cref="ProbeNoRadio"/> in its place, and one plugged in takes the place of that. The probe's sessions serve
    /// the slot, stop their streams when it changes, and tell the desktop (<see cref="ProbeMessageType.RadioChanged"/>),
    /// so neither the link nor the desktop's page for the probe goes away with the radio.
    /// </summary>
    public sealed class ProbeRadioSlot : IRadioDevice
    {
        private IRadioDevice _current;

        public ProbeRadioSlot(IRadioDevice radio)
        {
            _current = radio ?? throw new ArgumentNullException(nameof(radio));
        }

        /// <summary>The radio in the slot now (a <see cref="ProbeNoRadio"/> while none is plugged in).</summary>
        public IRadioDevice Current => Volatile.Read(ref _current);

        /// <summary>False while no radio is plugged in.</summary>
        public bool HasRadio => Current is not ProbeNoRadio;

        private int _powerDownWish = -1; // -1: the desktop hasn't said; else 0/1

        /// <summary>
        /// The desktop's auto power-down setting for this link's radio (<see cref="ProbeOp.SetPowerDownWhenIdle"/>), or
        /// null until it says. Applied to the RTL-SDR in the slot now and to any plugged in later; other radios ignore it.
        /// </summary>
        public bool? PowerDownWhenIdle
        {
            get => Volatile.Read(ref _powerDownWish) switch { 0 => false, 1 => true, _ => null };
            set
            {
                Volatile.Write(ref _powerDownWish, value switch { false => 0, true => 1, null => -1 });
                ApplyPowerDown(Current);
            }
        }

        /// <summary>True while the slot's RTL-SDR is powered down to save power.</summary>
        public bool IsRadioPoweredDown => Current is RtlSdrDevice { IsPoweredDown: true };

        private void ApplyPowerDown(IRadioDevice radio)
        {
            if (radio is RtlSdrDevice rtl && PowerDownWhenIdle is bool on)
                rtl.PowerDownWhenIdle = on;
        }

        /// <summary>
        /// Raised (synchronously, inside <see cref="Swap"/>) after the radio changed: sessions stop what ran on the old
        /// one before <see cref="Swap"/> returns, so the caller can close it safely afterwards.
        /// </summary>
        public event Action? Changed;

        /// <summary>
        /// Puts <paramref name="radio"/> in the slot (a <see cref="ProbeNoRadio"/> for none) and returns the radio it
        /// replaces, for the caller to dispose once this returns. <paramref name="swapped"/> is set as soon as the slot
        /// holds the new radio, before the sessions have stopped what ran on the old one.
        /// </summary>
        public IRadioDevice Swap(IRadioDevice radio, ManualResetEventSlim? swapped = null)
        {
            ArgumentNullException.ThrowIfNull(radio);
            ApplyPowerDown(radio);
            var old = Interlocked.Exchange(ref _current, radio);
            swapped?.Set();
            if (ReferenceEquals(old, radio))
                return old;
            foreach (var handler in Changed?.GetInvocationList() ?? Array.Empty<Delegate>())
            {
                try { ((Action)handler)(); }
                catch (Exception ex) { Console.WriteLine($"[Probe] Radio change: {ex.Message}"); }
            }
            return old;
        }

        public string Name => Current.Name;

        public string Description => Current.Description;

        public RadioSignal.Radios.RadioKind Kind => Current.Kind;

        public string? Serial => Current.Serial;

        public RadioSignal.Radios.RadioCapabilities Capabilities => Current.Capabilities;

        public bool SupportsSweep => Current.SupportsSweep;

        public bool SupportsTransmit => Current.SupportsTransmit;

        public double CarrierFrequencyMHz { set => Current.CarrierFrequencyMHz = value; }

        public double? TunedFrequencyMHz => Current.TunedFrequencyMHz;

        public double SampleFrequencyMHz
        {
            get => Current.SampleFrequencyMHz;
            set => Current.SampleFrequencyMHz = value;
        }

        public double FilterBandwidthMHz { set => Current.FilterBandwidthMHz = value; }

        public double LNAGainDb { set => Current.LNAGainDb = value; }

        public double VGAGainDb { set => Current.VGAGainDb = value; }

        public double TXVGAGainDb { set => Current.TXVGAGainDb = value; }

        public bool AMPEnable { set => Current.AMPEnable = value; }

        public bool IsStreaming => Current.IsStreaming;

        public IRadioRxStream StartRx(bool enableAmp) => Current.StartRx(enableAmp);

        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => Current.StartSweepRx(config, enableAmp);

        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => Current.StartTx(enableAmp, sampleRateMHz);

        /// <summary>Closes the radio in the slot.</summary>
        public void Dispose() => Current.Dispose();

        /// <summary>The radio itself: the slot's current radio, or <paramref name="radio"/> when it isn't a slot.</summary>
        public static IRadioDevice Unwrap(IRadioDevice radio) => radio is ProbeRadioSlot slot ? slot.Current : radio;
    }
}
