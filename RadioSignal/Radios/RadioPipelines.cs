using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Hardware;

namespace RadioSignal.Radios
{
    /// <summary>
    /// One <see cref="RadioPipeline"/> per radio, so tools can work on different radios at once, each with its own
    /// independent processing. The main pipeline (the one the Oscilloscope and transmissions use) serves whatever radio
    /// it has attached. Every other radio gets a pipeline of its own on first use (<see cref="RadioPipeline.ForRadio"/>),
    /// which starts from the main pipeline's gains. All of them ask the same <see cref="RadioScheduler"/> before every
    /// session, so priorities hold across tools. A radio's pipeline is disposed when the radio leaves the registry.
    /// </summary>
    public sealed class RadioPipelines : IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, RadioPipeline> _byRadio = new(StringComparer.Ordinal);
        private bool _disposed;

        public RadioPipelines(RadioPipeline primary)
        {
            Primary = primary ?? throw new ArgumentNullException(nameof(primary));
            Primary.Registry.Changed += OnRegistryChanged;
            Primary.TxRouter = RouteTransmission;
        }

        /// <summary>
        /// Where a transmission asked of the main pipeline goes: its own radio when free, or else another radio on this
        /// computer that is free and may transmit there (pins and antennas allowing), so the Oscilloscope or the Listening
        /// Post isn't kept waiting or paused. Null keeps it on the main radio (it queues there as before).
        /// </summary>
        private RadioPipeline? RouteTransmission(RadioRequest request)
        {
            string? main = Primary.RadioIdInUse;
            if (main == null || Scheduler.LeaseOn(main) == null)
                return null;
            var host = Scheduler.Place(request with { Match = h => !h.IsRemote }, h => h.Id == main ? 1 : 0);
            if (host == null || host.Id == main || Scheduler.LeaseOn(host.Id) != null)
                return null;
            return For(host);
        }

        /// <summary>The main pipeline: the radio the Oscilloscope, sweeps and transmissions use.</summary>
        public RadioPipeline Primary { get; }

        public RadioRegistry Registry => Primary.Registry;

        public RadioScheduler Scheduler => Primary.Scheduler;

        /// <summary>
        /// The pipeline that drives <paramref name="host"/>: the main pipeline when it has that radio, else the radio's
        /// own pipeline (made now if needed). Null when another pipeline already drives the radio, or it has gone.
        /// </summary>
        public RadioPipeline? For(RadioHost host)
        {
            ArgumentNullException.ThrowIfNull(host);
            if (Primary.RadioIdInUse == host.Id)
                return Primary;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_byRadio.TryGetValue(host.Id, out var existing))
                {
                    if (existing.IsHardwareConnected && existing.RadioIdInUse == host.Id)
                        return existing;
                    _byRadio.Remove(host.Id);
                    existing.Dispose();
                }
                var pipeline = RadioPipeline.ForRadio(host, Scheduler, Primary.CenterFrequencyMHz);
                if (!pipeline.IsHardwareConnected)
                {
                    pipeline.Dispose();
                    return null;
                }
                pipeline.LNAGainDb = Primary.LNAGainDb;
                pipeline.VGAGainDb = Primary.VGAGainDb;
                pipeline.TXVGAGainDb = Primary.TXVGAGainDb;
                // Pages follow transmissions on the main pipeline: ones routed to this radio are reported there too
                pipeline.TransmissionCompleted += Primary.ForwardTransmissionCompleted;
                _byRadio[host.Id] = pipeline;
                Console.WriteLine($"[Radios] Own pipeline for {host}");
                return pipeline;
            }
        }

        /// <summary>
        /// Closes <paramref name="host"/>'s own pipeline when no session runs on it, so the radio is free for the main
        /// pipeline. True when the radio is now free of any own pipeline.
        /// </summary>
        public bool Release(RadioHost host)
        {
            ArgumentNullException.ThrowIfNull(host);
            RadioPipeline? pipeline;
            lock (_gate)
            {
                if (!_byRadio.TryGetValue(host.Id, out pipeline))
                    return true;
                if (Scheduler.LeaseOn(host.Id) != null)
                    return false;
                _byRadio.Remove(host.Id);
            }
            pipeline.Dispose();
            return true;
        }

        /// <summary>The pipeline driving <paramref name="host"/> now (the main one or its own), or null; never makes one.</summary>
        public RadioPipeline? Driving(RadioHost host)
        {
            if (Primary.RadioIdInUse == host.Id)
                return Primary;
            lock (_gate)
                return _byRadio.TryGetValue(host.Id, out var own) && own.RadioIdInUse == host.Id ? own : null;
        }

        /// <summary>The radios' own pipelines made so far (not the main one).</summary>
        public IReadOnlyList<RadioPipeline> Others
        {
            get { lock (_gate) return _byRadio.Values.ToList(); }
        }

        /// <summary>A radio library this process can't load, so radios of that kind are never found.</summary>
        public sealed record MissingDriver(RadioKind Kind, string Radio, string File, string Fix);

        /// <summary>
        /// The radio libraries that can't be loaded here (none when every kind can be opened). A missing library makes
        /// <see cref="OpenLocalRadios"/> find no radios of that kind without saying why, so the UI shows these.
        /// </summary>
        public static IReadOnlyList<MissingDriver> MissingDrivers()
        {
            bool windows = OperatingSystem.IsWindows();
            var missing = new List<MissingDriver>();
            if (!HackRfDevice.IsLibraryAvailable)
                missing.Add(new MissingDriver(RadioKind.HackRf, "HackRF",
                    windows ? "hackrf.dll" : "libhackrf.so.0",
                    windows
                        ? "Put hackrf.dll (with libusb-1.0.dll and pthreadVC3.dll) next to the app."
                        : "Install the hackrf package (libhackrf0)."));
            if (!RtlSdrDevice.IsLibraryAvailable)
                missing.Add(new MissingDriver(RadioKind.RtlSdr, "RTL-SDR",
                    windows ? "rtlsdr.dll" : "librtlsdr.so",
                    windows
                        ? "Put an x64 rtlsdr.dll (from the rtl-sdr-blog Windows release) next to the app."
                        : "Install the rtl-sdr package (librtlsdr)."));
            return missing;
        }

        /// <summary>
        /// Opens every local radio this process doesn't hold yet (each HackRF and RTL-SDR on USB) and adds it to the registry,
        /// where the scheduler can hand it out. Returns how many it added. Never throws: a missing driver just means
        /// none.
        /// </summary>
        public static int OpenLocalRadios(RadioRegistry registry)
        {
            ArgumentNullException.ThrowIfNull(registry);
            List<HackRfDevice> opened;
            try
            {
                opened = HackRfDevice.OpenAll(
                    serial => registry.Contains(RadioRegistry.IdFor(RadioKind.HackRf, serial)),
                    (serial, ex) => Console.WriteLine(serial.Length == 0
                        // An open HackRF often can't report its serial: most likely one this or another program holds
                        ? $"[Radios] Skipped a HackRF that is already open (its serial can't be read): {ex.Message}"
                        : $"[Radios] HackRF …{serial[^Math.Min(4, serial.Length)..]} is not available (in use by another program?): {ex.Message}"));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Radios] Could not look for HackRFs: {ex.Message}");
                return 0;
            }
            foreach (var radio in opened)
                registry.Add(radio);
            int added = opened.Count;

            // RTL-SDR dongles, when librtlsdr is installed (OpenFirst says once if it isn't, and skips busy dongles)
            try
            {
                while (RtlSdrDevice.OpenFirst(id => registry.Contains(RadioRegistry.IdFor(RadioKind.RtlSdr, id))) is { } rtl)
                {
                    registry.Add(rtl);
                    added++;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Radios] Could not look for RTL-SDRs: {ex.Message}");
            }
            return added;
        }

        private void OnRegistryChanged()
        {
            List<RadioPipeline> gone;
            lock (_gate)
            {
                if (_disposed)
                    return;
                var ids = Registry.Hosts.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
                gone = _byRadio.Where(kv => !ids.Contains(kv.Key)).Select(kv => kv.Value).ToList();
                foreach (var pipeline in gone)
                    _byRadio.Remove(pipeline.BoundRadioId!);
            }
            foreach (var pipeline in gone)
            {
                try { pipeline.Dispose(); }
                catch (Exception ex) { Console.WriteLine($"[Radios] Closing a radio's pipeline failed: {ex.Message}"); }
            }
        }

        public void Dispose()
        {
            List<RadioPipeline> all;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                all = _byRadio.Values.ToList();
                _byRadio.Clear();
            }
            Primary.Registry.Changed -= OnRegistryChanged;
            if (Primary.TxRouter == RouteTransmission)
                Primary.TxRouter = null;
            foreach (var pipeline in all)
            {
                try { pipeline.Dispose(); } catch { }
            }
        }
    }
}
