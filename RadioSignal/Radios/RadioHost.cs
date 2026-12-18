using System;
using System.Linq;
using RadioSignal.Hardware;

namespace RadioSignal.Radios
{
    /// <summary>
    /// One radio in the <see cref="RadioRegistry"/>: the open <see cref="IRadioDevice"/>, its identity, what it can do,
    /// the user's <see cref="RadioProfile"/> for it, and who is using it. The registry owns the device and disposes it
    /// when the radio is removed.
    /// </summary>
    public sealed class RadioHost
    {
        private readonly RadioRegistry _registry;
        private readonly object _gate = new();
        private string? _holder;

        internal RadioHost(RadioRegistry registry, string id, IRadioDevice device, bool persistent)
        {
            _registry = registry;
            Id = id;
            Device = device;
            Persistent = persistent;
            Kind = device.Kind;
            HardwareKind = device is RadioSignal.Remote.RemoteProbeRadio probe ? probe.RemoteRadioKind : device.Kind;
            Capabilities = device.Capabilities;
            AddedUtc = DateTime.UtcNow;
        }

        /// <summary>Stable across restarts when <see cref="Persistent"/>: "hackrf:&lt;serial&gt;", "probe:&lt;device id&gt;"…</summary>
        public string Id { get; }

        public RadioKind Kind { get; }

        /// <summary>The radio hardware itself: <see cref="Kind"/>, or for a probe the radio plugged into it (HackRF or RTL-SDR).</summary>
        public RadioKind HardwareKind { get; }

        public IRadioDevice Device { get; }

        /// <summary>True when <see cref="Id"/> identifies the radio across restarts, so its profile is kept.</summary>
        public bool Persistent { get; }

        public RadioCapabilities Capabilities { get; }

        public DateTime AddedUtc { get; }

        /// <summary>The user's configuration of this radio (a default one until they change it).</summary>
        public RadioProfile Profile => _registry.ProfileOf(this);

        /// <summary>
        /// What the user calls it, else the radio's own name, with the end of its serial when another radio has the
        /// same name ("HackRF One …6dc3").
        /// </summary>
        public string DisplayName
        {
            get
            {
                if (Profile.DisplayName is { Length: > 0 } name)
                    return name;
                string own = Device.Name;
                string? serial = Device.Serial;
                bool shared = _registry.Hosts.Any(h => !ReferenceEquals(h, this) && h.Device.Name == own);
                return shared && serial is { Length: > 0 } ? $"{own} …{serial[^Math.Min(4, serial.Length)..]}" : own;
            }
        }

        /// <summary>Who is using the radio ("Oscilloscope", "Listening Post"…), or null while it is idle.</summary>
        public string? Holder
        {
            get { lock (_gate) return _holder; }
        }

        public bool IsIdle => Holder == null;

        /// <summary>True when the user set this radio aside (<see cref="RadioRegistry.Park"/>): no tool may use it.</summary>
        public bool IsParked => _registry.IsParked(Id);

        /// <summary>A radio reached over a network (a probe) rather than plugged into this computer.</summary>
        public bool IsRemote => Kind == RadioKind.Probe;

        /// <summary>Marks the radio as used by <paramref name="holder"/>; false when someone else already holds it.</summary>
        internal bool TryAcquire(string holder)
        {
            lock (_gate)
            {
                if (_holder != null)
                    return false;
                _holder = holder;
            }
            _registry.RaiseChanged();
            return true;
        }

        internal void Release()
        {
            lock (_gate)
            {
                if (_holder == null)
                    return;
                _holder = null;
            }
            _registry.RaiseChanged();
        }

        public override string ToString() => $"{DisplayName} [{Id}]";
    }
}
