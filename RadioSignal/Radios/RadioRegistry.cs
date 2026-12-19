using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RadioSignal.Hardware;

namespace RadioSignal.Radios
{
    /// <summary>
    /// Every radio this desktop has open: local HackRFs, remote probes, and later RTL-SDRs and the simulated radio. Each
    /// is a <see cref="RadioHost"/> under a stable id, with the user's <see cref="RadioProfile"/> for it. The registry
    /// owns the radios: <see cref="Remove"/> and <see cref="Dispose"/> dispose them.
    /// <para>
    /// Tools do not pick radios from here themselves; the resource scheduler (docs/multi-radio-architecture.md) hands
    /// them out. Thread-safe.
    /// </para>
    /// </summary>
    public sealed class RadioRegistry : IDisposable
    {
        private readonly object _gate = new();
        private readonly List<RadioHost> _hosts = new();
        private int _anonymous;
        private bool _disposed;

        /// <param name="profiles">Where the user's radio profiles are kept; null keeps them in memory only.</param>
        public RadioRegistry(RadioProfileStore? profiles = null)
        {
            Profiles = profiles ?? new RadioProfileStore(null);
            Profiles.Changed += profile =>
            {
                if (Find(profile.Id) is { } host)
                    ApplyPowerSetting(host);
                RaiseChanged();
            };
        }

        /// <summary>
        /// Gives an RTL-SDR its profile's auto power-down setting: one on this computer directly, one on a probe over
        /// the link (in the background: it waits for the probe's answer). Other radios ignore it.
        /// </summary>
        private static void ApplyPowerSetting(RadioHost host)
        {
            bool on = host.Profile.PowerDownWhenIdle;
            if (host.Device is RtlSdrDevice rtl)
                rtl.PowerDownWhenIdle = on;
            else if (host.Device is RadioSignal.Remote.RemoteProbeRadio probe && host.HardwareKind == RadioKind.RtlSdr)
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    if (!probe.TellPowerDownWhenIdle(on))
                        Console.WriteLine($"[Radios] {host}: couldn't give the probe its auto power-down setting (older probe, or link down)");
                });
        }

        public RadioProfileStore Profiles { get; }

        /// <summary>Raised when a radio is added or removed, a profile changes, or a radio is taken or released.</summary>
        public event Action? Changed;

        /// <summary>The radios, oldest first.</summary>
        public IReadOnlyList<RadioHost> Hosts
        {
            get { lock (_gate) return _hosts.ToList(); }
        }

        public RadioHost? Find(string id)
        {
            lock (_gate) return _hosts.FirstOrDefault(h => h.Id == id);
        }

        public RadioHost? FindByDevice(IRadioDevice device)
        {
            lock (_gate) return _hosts.FirstOrDefault(h => ReferenceEquals(h.Device, device));
        }

        public bool Contains(string id) => Find(id) != null;

        /// <summary>The registry id a radio of <paramref name="kind"/> with <paramref name="serial"/> gets.</summary>
        public static string IdFor(RadioKind kind, string serial) => $"{Prefix(kind)}:{serial}";

        private static string Prefix(RadioKind kind) => kind switch
        {
            RadioKind.HackRf => "hackrf",
            RadioKind.RtlSdr => "rtlsdr",
            RadioKind.Probe => "probe",
            RadioKind.Simulated => "sim",
            _ => "radio",
        };

        /// <summary>
        /// Adds an open radio; the registry owns it from here. Its id comes from its kind and serial. A radio that has
        /// no serial gets an id for this run only, so its profile is not kept.
        /// <para>
        /// A newer radio with the id of one already registered replaces it in the registry: what a phone that lost its
        /// link and redialed looks like. The older one is handed back in <paramref name="displaced"/>. It is no longer
        /// registered, and the caller decides when to dispose it (it may still be streaming).
        /// </para>
        /// </summary>
        public RadioHost Add(IRadioDevice device, out RadioHost? displaced)
        {
            ArgumentNullException.ThrowIfNull(device);
            RadioHost host;
            displaced = null;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var existing = _hosts.FirstOrDefault(h => ReferenceEquals(h.Device, device));
                if (existing != null)
                    return existing;

                var kind = device.Kind;
                string? serial = device.Serial;
                bool persistent = !string.IsNullOrWhiteSpace(serial);
                string id = persistent ? IdFor(kind, serial!) : $"{Prefix(kind)}-{Interlocked.Increment(ref _anonymous)}";
                int index = _hosts.FindIndex(h => h.Id == id);
                if (index >= 0)
                {
                    displaced = _hosts[index];
                    _hosts.RemoveAt(index);
                }
                host = new RadioHost(this, id, device, persistent);
                _hosts.Add(host);
            }
            ApplyPowerSetting(host);
            if (device is RtlSdrDevice rtl)
                rtl.PowerChanged += _ => RaiseChanged(); // the Radio Manager shows a powered-down radio
            Console.WriteLine($"[Radios] Added {host}");
            RaiseChanged();
            return host;
        }

        /// <summary>Adds an open radio (see <see cref="Add(IRadioDevice, out RadioHost?)"/>), disposing any it displaces.</summary>
        public RadioHost Add(IRadioDevice device)
        {
            var host = Add(device, out var displaced);
            if (displaced != null)
                DisposeQuietly(displaced.Device);
            return host;
        }

        /// <summary>
        /// Removes <paramref name="device"/> and disposes it. False when it was not registered (it was displaced, or
        /// removed already); then it is not disposed here.
        /// </summary>
        public bool Remove(IRadioDevice device) => Remove(device, dispose: true);

        /// <summary>
        /// Takes <paramref name="device"/> out of the registry without closing it (a probe whose radio was unplugged:
        /// its link stays up). False when it was not registered.
        /// </summary>
        public bool Detach(IRadioDevice device) => Remove(device, dispose: false);

        private bool Remove(IRadioDevice device, bool dispose)
        {
            RadioHost? host;
            lock (_gate)
            {
                int index = _hosts.FindIndex(h => ReferenceEquals(h.Device, device));
                if (index < 0)
                    return false;
                host = _hosts[index];
                _hosts.RemoveAt(index);
            }
            if (dispose)
                DisposeQuietly(host.Device);
            Console.WriteLine($"[Radios] Removed {host}");
            RaiseChanged();
            return true;
        }


        internal RadioProfile ProfileOf(RadioHost host) =>
            host.Persistent ? Profiles.Get(host.Id) : _transient.GetOrAdd(host.Id, id => new RadioProfile { Id = id });

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RadioProfile> _transient = new();

        /// <summary>
        /// Saves the user's configuration of a radio. It is kept across restarts when the radio's id is
        /// (<see cref="RadioHost.Persistent"/>), and only for this run otherwise.
        /// </summary>
        public void UpdateProfile(RadioProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            var host = Find(profile.Id);
            if (host is { Persistent: false })
            {
                _transient[profile.Id] = profile;
                ApplyPowerSetting(host);
                RaiseChanged();
                return;
            }
            Profiles.Save(profile);
        }

        /// <summary>
        /// Takes in a measurement of radio <paramref name="id"/>'s frequency error. It is kept when the radio has no
        /// correction yet or one of the same source. A measurement from broadcast FM is blended into an earlier one
        /// (halfway, so the correction settles instead of jumping) and never replaces a calibrated or typed-in value. A
        /// calibration replaces whatever was there. Returns the radio's correction afterwards, or null when the radio
        /// isn't registered.
        /// </summary>
        public FrequencyCorrection? LearnCorrection(string id, double measuredPpm, CorrectionSource source)
        {
            var host = Find(id);
            if (host == null || !double.IsFinite(measuredPpm) || Math.Abs(measuredPpm) > 200)
                return host?.Profile.Correction;
            var profile = host.Profile;
            var old = profile.Correction;
            double ppm = measuredPpm;
            if (old != null && source == CorrectionSource.FmBroadcast)
            {
                if (old.Source != CorrectionSource.FmBroadcast)
                    return old;
                ppm = old.Ppm + (measuredPpm - old.Ppm) * 0.5;
            }
            ppm = Math.Round(ppm, 2);
            // Small moves aren't worth a write to disk
            if (old != null && old.Source == source && Math.Abs(old.Ppm - ppm) < 0.1)
                return old;
            var learned = new FrequencyCorrection(ppm, source, DateTime.UtcNow);
            UpdateProfile(profile with { Correction = learned });
            return learned;
        }

        internal void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch (Exception ex) { Console.WriteLine($"[Radios] A Changed handler failed: {ex.Message}"); }
        }

        private static void DisposeQuietly(IRadioDevice device)
        {
            try { device.Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[Radios] Exception while disposing {device.Name}: {ex.Message}"); }
        }

        public void Dispose()
        {
            List<RadioHost> hosts;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                hosts = _hosts.ToList();
                _hosts.Clear();
            }
            foreach (var host in hosts)
                DisposeQuietly(host.Device);
        }
    }
}
