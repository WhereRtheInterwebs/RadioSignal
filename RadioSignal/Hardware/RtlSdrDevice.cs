using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using RadioSignal.Radios;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// An open RTL-SDR (RTL2832U + R820T/R828D/E4000 tuner), receive only, driven through librtlsdr. One RX stream
    /// at a time. Its samples are converted to signed 8-bit I/Q, so everything downstream sees HackRF-format bytes.
    /// <para>
    /// There is no RF amplifier to switch, so <see cref="AMPEnable"/> is a no-op and the amplifier-off contract of
    /// <see cref="IRadioDevice"/> holds trivially. The bias tee (antenna-port power, where the build and dongle have
    /// one) is turned off on open and on close, as the HackRF's antenna power is.
    /// </para>
    /// <para>
    /// Powering down: with <see cref="PowerDownWhenIdle"/> on, the dongle is closed once it has had no stream for
    /// <see cref="PowerDownDelay"/>, which powers its tuner down (an open dongle runs warm even when nothing streams).
    /// The object stays, with its identity and settings; tuning while it is down is only remembered, and the next
    /// <see cref="StartRx(bool, int)"/> opens the dongle again (by identity, or by the same file descriptor) and applies
    /// them. While it is down another program can take the dongle, and then that start fails.
    /// </para>
    /// <para>
    /// Gain: the tuner has one discrete gain table, so <see cref="LNAGainDb"/> + <see cref="VGAGainDb"/> is mapped onto
    /// the nearest entry, in manual gain mode with the RTL2832's digital AGC off.
    /// </para>
    /// </summary>
    public sealed unsafe class RtlSdrDevice : IRadioDevice
    {
        /// <summary>Default rate: the highest that runs without dropped samples on most hosts.</summary>
        public const double StableMaxSampleRateMHz = 2.4;

        /// <summary>
        /// An RTL-SDR with an R820T-family tuner: 24–1766 MHz, 0.25–3.2 MSPS (2.4 stable), no transmit, no sweep.
        /// The RTL2832's decimating filter is cleaner than the HackRF's, but the tuner IF filter rolls off near the
        /// edges, hence 0.85. It has a visible DC / LO-leak spike at the centre.
        /// </summary>
        public static RadioCapabilities DefaultCapabilities { get; } = new()
        {
            Receive = new FrequencyRange(24, 1766),
            Transmit = null,
            MinSampleRateMHz = 0.25,
            MaxSampleRateMHz = 3.2,
            UsableBandwidthFraction = 0.85,
            DcKeepOutKHz = 30,
            CanSweep = false,
        };

        /// <summary>How long a dongle with <see cref="PowerDownWhenIdle"/> stays powered after its last stream ends.</summary>
        public static readonly TimeSpan DefaultPowerDownDelay = TimeSpan.FromSeconds(30);

        private readonly object _gate = new();
        private IntPtr _handle;
        private bool _disposed;
        private readonly int _fileDescriptor = -1;
        private RtlSdrRxStream? _rx;
        private System.Threading.Timer? _powerDownTimer;
        private bool _powerDownWhenIdle;
        private TimeSpan _powerDownDelay = DefaultPowerDownDelay;
        // What the dongle was told, so that powering it up again restores it
        private uint? _centerHz;
        private uint? _bandwidthHz;
        private int? _correctionPpm;
        private double _sampleRateMHz;
        private double _lnaGainDb = 16;
        private double _vgaGainDb = 16;
        private int _appliedGainTenthsDb = int.MinValue;
        private bool _bandwidthUnsupported;
        private readonly int[] _gainTable;

        private RtlSdrDevice(IntPtr handle, uint index, string identity, string usbSerial, string deviceName, int fileDescriptor = -1)
        {
            _handle = handle;
            _fileDescriptor = fileDescriptor;
            Index = index;
            Identity = identity;
            UsbSerial = usbSerial;
            DeviceName = deviceName;
            if (handle == IntPtr.Zero)
            {
                _gainTable = Array.Empty<int>();
                return;
            }
            try { Tuner = LibRtlSdr.rtlsdr_get_tuner_type(handle); } catch { }
            _gainTable = ReadGainTable(handle);
        }

        /// <summary>Test seam: a device with no native handle (every radio call throws ObjectDisposedException).</summary>
        internal static RtlSdrDevice CreateDetachedForTests(string identity = "00000001") =>
            new(IntPtr.Zero, 0, identity, identity, "test");

        /// <summary>USB index this device was opened at (changes when dongles are replugged, and may when it powers up again).</summary>
        public uint Index { get; private set; }

        /// <summary>The serial string from the dongle's EEPROM (often "00000001" on cheap dongles).</summary>
        public string UsbSerial { get; }

        /// <summary>
        /// What tells this dongle apart: the USB serial when it is unique among the connected RTL-SDRs, else the serial
        /// plus the USB index (see <see cref="AssignIdentities"/>).
        /// </summary>
        public string Identity { get; }

        /// <summary>librtlsdr's name for the dongle, e.g. "Generic RTL2832U OEM".</summary>
        public string DeviceName { get; }

        internal LibRtlSdr.Tuner Tuner { get; } = LibRtlSdr.Tuner.Unknown;

        /// <summary>The tuner chip, e.g. "R820T" (Unknown when librtlsdr couldn't tell).</summary>
        public string TunerName => Tuner.ToString();

        /// <summary>The tuner's gain steps, in tenths of a dB, ascending.</summary>
        public IReadOnlyList<int> GainTableTenthsDb => _gainTable;

        public string Name => "RTL-SDR";

        public string Description => $"{this} ({DeviceName}, tuner {Tuner}, USB index {Index})";

        public RadioKind Kind => RadioKind.RtlSdr;

        string? IRadioDevice.Serial => string.IsNullOrEmpty(Identity) ? null : Identity;

        public RadioCapabilities Capabilities => DefaultCapabilities;

        public bool SupportsSweep => false;

        public bool SupportsTransmit => false;

        #region Opening
        /// <summary>
        /// True when librtlsdr can be loaded. False means rtlsdr.dll (librtlsdr.so) is missing; see
        /// <see cref="LibRtlSdr"/> for how to supply it.
        /// </summary>
        public static bool IsLibraryAvailable
        {
            get
            {
                try
                {
                    LibRtlSdr.rtlsdr_get_device_count();
                    return true;
                }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    return false;
                }
            }
        }

        private static bool _missingLibraryLogged;
        private static readonly HashSet<string> CollisionHintsLogged = new();

        /// <summary>How many RTL-SDRs are plugged in, open or not (0 when librtlsdr is missing).</summary>
        public static int ConnectedCount()
        {
            try
            {
                return (int)LibRtlSdr.rtlsdr_get_device_count();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return 0;
            }
        }

        /// <summary>
        /// Opens the first connected RTL-SDR whose identity (<see cref="Identity"/>) <paramref name="skipSerial"/> does not
        /// reject (pass one to skip the dongles this process already has open), or returns null when there is no such
        /// dongle, or librtlsdr is not installed. Dongles another process holds are skipped.
        /// </summary>
        public static RtlSdrDevice? OpenFirst(Func<string, bool>? skipSerial = null)
        {
            uint count;
            try
            {
                count = LibRtlSdr.rtlsdr_get_device_count();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                if (!_missingLibraryLogged)
                {
                    _missingLibraryLogged = true;
                    Console.WriteLine($"[RTL-SDR] librtlsdr not available ({e.GetType().Name}): put an x64 rtlsdr.dll next to hackrf.dll in RadioSignal/ to use RTL-SDR dongles.");
                }
                return null;
            }
            if (count == 0)
                return null;

            var serials = new string[count];
            for (uint i = 0; i < count; i++)
                serials[i] = ReadUsbSerial(i);
            var identities = AssignIdentities(serials);
            LogCollisionHints(serials);

            for (uint i = 0; i < count; i++)
            {
                if (skipSerial != null && skipSerial(identities[i]))
                    continue;
                IntPtr handle;
                int result = LibRtlSdr.rtlsdr_open(&handle, i);
                if (result != LibRtlSdr.Success || handle == IntPtr.Zero)
                {
                    Console.WriteLine($"[RTL-SDR] rtlsdr_open({i}) failed ({result}); in use by another program, or no WinUSB driver?");
                    continue;
                }
                string name = LibRtlSdr.PtrToString(LibRtlSdr.rtlsdr_get_device_name(i)) ?? "";
                var device = new RtlSdrDevice(handle, i, identities[i], serials[i], name);
                try
                {
                    device.EnterSafeState();
                }
                catch
                {
                    device.Dispose();
                    throw;
                }
                return device;
            }
            return null;
        }

        /// <summary>
        /// Opens a dongle from a USB file descriptor the OS already opened, e.g. on Android from
        /// <c>UsbDeviceConnection.FileDescriptor</c> after the user granted permission. Needs the patched librtlsdr
        /// from native/android (<c>rtlsdr_open_by_fd</c>). Keep the descriptor open until this device is disposed.
        /// </summary>
        /// <param name="serialNumber">The dongle's USB serial, as Android reports it ("" when it has none).</param>
        /// <param name="deviceName">What to call the dongle, e.g. Android's product name.</param>
        public static RtlSdrDevice OpenFromFileDescriptor(int fileDescriptor, string serialNumber = "", string deviceName = "")
        {
            ArgumentOutOfRangeException.ThrowIfNegative(fileDescriptor);
            IntPtr handle;
            int result = LibRtlSdr.rtlsdr_open_by_fd(&handle, fileDescriptor);
            if (result != LibRtlSdr.Success || handle == IntPtr.Zero)
                throw new RtlSdrException("rtlsdr_open_by_fd", result);
            string serial = serialNumber ?? "";
            var device = new RtlSdrDevice(handle, 0, serial.Length > 0 ? serial : "rtl#0", serial,
                string.IsNullOrWhiteSpace(deviceName) ? "RTL2832U" : deviceName, fileDescriptor);
            try
            {
                device.EnterSafeState();
            }
            catch
            {
                device.Dispose();
                throw;
            }
            return device;
        }

        /// <summary>
        /// The identities (<see cref="Identity"/>) of the dongles plugged in, open or not; null when librtlsdr is
        /// missing.
        /// </summary>
        public static string[]? ConnectedIdentities()
        {
            try
            {
                uint count = LibRtlSdr.rtlsdr_get_device_count();
                var serials = new string[count];
                for (uint i = 0; i < count; i++)
                    serials[i] = ReadUsbSerial(i);
                return AssignIdentities(serials);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return null;
            }
        }

        private static string ReadUsbSerial(uint index)
        {
            byte* manufacturer = stackalloc byte[LibRtlSdr.UsbStringLength];
            byte* product = stackalloc byte[LibRtlSdr.UsbStringLength];
            byte* serial = stackalloc byte[LibRtlSdr.UsbStringLength];
            serial[0] = 0;
            if (LibRtlSdr.rtlsdr_get_device_usb_strings(index, manufacturer, product, serial) != LibRtlSdr.Success)
                return "";
            return LibRtlSdr.BufferToString(serial);
        }

        /// <summary>
        /// The identity of each dongle by USB index: its serial when that is non-empty and unique, else
        /// "serial#index" ("rtl#index" without a serial). Index-based identities change when dongles are replugged.
        /// </summary>
        internal static string[] AssignIdentities(IReadOnlyList<string> serials)
        {
            var counts = serials.Where(s => s.Length > 0).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var identities = new string[serials.Count];
            for (int i = 0; i < serials.Count; i++)
            {
                string s = serials[i];
                identities[i] = s.Length > 0 && counts[s] == 1 ? s : $"{(s.Length > 0 ? s : "rtl")}#{i}";
            }
            return identities;
        }

        private static void LogCollisionHints(IReadOnlyList<string> serials)
        {
            foreach (var group in serials.Where(s => s.Length > 0).GroupBy(s => s).Where(g => g.Count() > 1))
            {
                lock (CollisionHintsLogged)
                {
                    if (!CollisionHintsLogged.Add(group.Key))
                        continue;
                }
                Console.WriteLine($"[RTL-SDR] {group.Count()} dongles share serial \"{group.Key}\"; telling them apart by USB index, which changes when they are replugged. " +
                                  "Give each its own serial with `rtl_eeprom -d <index> -s <serial>` (then replug).");
            }
        }

        private static int[] ReadGainTable(IntPtr handle)
        {
            try
            {
                int n = LibRtlSdr.rtlsdr_get_tuner_gains(handle, null);
                if (n <= 0)
                    return Array.Empty<int>();
                var gains = new int[n];
                fixed (int* p = gains)
                    n = LibRtlSdr.rtlsdr_get_tuner_gains(handle, p);
                return gains.Take(Math.Max(0, n)).Order().ToArray();
            }
            catch
            {
                return Array.Empty<int>();
            }
        }

        private void EnterSafeState()
        {
            SetBiasTeeQuietly(false);
            Check(LibRtlSdr.rtlsdr_set_agc_mode(Handle, 0), "rtlsdr_set_agc_mode");
            Check(LibRtlSdr.rtlsdr_set_tuner_gain_mode(Handle, 1), "rtlsdr_set_tuner_gain_mode");
            ApplyGain();
            SampleFrequencyMHz = StableMaxSampleRateMHz;
        }

        private void SetBiasTeeQuietly(bool on)
        {
            if (_handle == IntPtr.Zero)
                return;
            try { LibRtlSdr.rtlsdr_set_bias_tee(_handle, on ? 1 : 0); } catch { } // older librtlsdr: no bias tee
        }

        private IntPtr Handle => _handle != IntPtr.Zero ? _handle : throw new ObjectDisposedException(nameof(RtlSdrDevice));

        /// <summary>True while the dongle is open; false while it is powered down (or disposed). Tuning then only remembers.</summary>
        private bool IsOpen => _handle != IntPtr.Zero;

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

        private static void Check(int result, string call)
        {
            if (result != LibRtlSdr.Success)
                throw new RtlSdrException(call, result);
        }
        #endregion

        #region Tuning and gain
        // Every librtlsdr call below runs under _gate, and Dispose closes the device inside the same lock. (The async
        // read itself runs on the stream's thread outside the lock; librtlsdr allows retuning while it runs.)

        public double CarrierFrequencyMHz
        {
            set
            {
                if (!double.IsFinite(value) || !DefaultCapabilities.Receive.Contains(value))
                    throw new ArgumentOutOfRangeException(nameof(value), value, $"An RTL-SDR tunes {DefaultCapabilities.Receive}.");
                uint hz = (uint)Math.Round(value * 1_000_000.0);
                lock (_gate)
                {
                    ThrowIfDisposed();
                    if (IsOpen)
                        TuneTo(hz);
                    _centerHz = hz;
                    _tunedMHz = value;
                }
            }
        }

        private double _tunedMHz = double.NaN;

        // True from opening the dongle until its first tune. The rtl-sdr-blog librtlsdr opens it in direct sampling
        // (it starts at 0 Hz) and leaves that on the first tune above 24 MHz by initialising the tuner again, which
        // puts the tuner back on automatic gain at its own bandwidth. Gain and bandwidth set before then are lost
        // (and _appliedGainTenthsDb would still claim them): measured on an R820T, 34% of samples clipped.
        private bool _tunerFresh = true;

        /// <summary>Under _gate, open: tunes, and after the first tune gives the tuner back its manual gain and bandwidth.</summary>
        private void TuneTo(uint hz)
        {
            Check(LibRtlSdr.rtlsdr_set_center_freq(_handle, hz), "rtlsdr_set_center_freq");
            if (!_tunerFresh)
                return;
            _tunerFresh = false;
            Check(LibRtlSdr.rtlsdr_set_tuner_gain_mode(_handle, 1), "rtlsdr_set_tuner_gain_mode");
            _appliedGainTenthsDb = int.MinValue;
            ApplyGain();
            ApplyBandwidth();
        }

        public double? TunedFrequencyMHz { get { double f = System.Threading.Volatile.Read(ref _tunedMHz); return double.IsNaN(f) ? null : f; } }

        /// <summary>True for a rate the RTL2832 accepts: 225–300 kSPS or 0.9–3.2 MSPS (above 2.4 drops samples).</summary>
        public static bool IsValidSampleRate(double mhz) =>
            double.IsFinite(mhz) && ((mhz > 0.225 && mhz <= 0.3) || (mhz > 0.9 && mhz <= 3.2));

        public double SampleFrequencyMHz
        {
            get => _sampleRateMHz;
            set
            {
                if (!IsValidSampleRate(value))
                    throw new ArgumentOutOfRangeException(nameof(value), value, "An RTL-SDR samples at 0.225–0.3 or 0.9–3.2 MSPS.");
                lock (_gate)
                {
                    ThrowIfDisposed();
                    if (IsOpen)
                        Check(LibRtlSdr.rtlsdr_set_sample_rate(_handle, (uint)Math.Round(value * 1_000_000.0)), "rtlsdr_set_sample_rate");
                    _sampleRateMHz = value;
                }
            }
        }

        /// <summary>The tuner's IF bandwidth, where librtlsdr supports setting it; ignored otherwise.</summary>
        public double FilterBandwidthMHz
        {
            set
            {
                if (double.IsNaN(value))
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Filter bandwidth must be a number.");
                uint hz = (uint)Math.Clamp(Math.Round(value * 1_000_000.0), 0, uint.MaxValue);
                lock (_gate)
                {
                    ThrowIfDisposed();
                    _bandwidthHz = hz;
                    if (IsOpen)
                        ApplyBandwidth();
                }
            }
        }

        private void ApplyBandwidth()
        {
            if (_bandwidthUnsupported || _bandwidthHz is not uint hz)
                return;
            try
            {
                Check(LibRtlSdr.rtlsdr_set_tuner_bandwidth(Handle, hz), "rtlsdr_set_tuner_bandwidth");
            }
            catch (EntryPointNotFoundException)
            {
                _bandwidthUnsupported = true;
            }
        }

        /// <summary>Added to <see cref="VGAGainDb"/>; the sum goes to the nearest step of the tuner's gain table.</summary>
        public double LNAGainDb
        {
            set
            {
                lock (_gate)
                {
                    _lnaGainDb = double.IsFinite(value) ? value : 0;
                    ApplyGain();
                }
            }
        }

        /// <summary>Added to <see cref="LNAGainDb"/>; the sum goes to the nearest step of the tuner's gain table.</summary>
        public double VGAGainDb
        {
            set
            {
                lock (_gate)
                {
                    _vgaGainDb = double.IsFinite(value) ? value : 0;
                    ApplyGain();
                }
            }
        }

        /// <summary>The gain applied last, in dB, or NaN before any.</summary>
        public double AppliedGainDb => _appliedGainTenthsDb == int.MinValue ? double.NaN : _appliedGainTenthsDb / 10.0;

        private void ApplyGain()
        {
            if (!IsOpen)
                return; // remembered in _lnaGainDb/_vgaGainDb; applied when the dongle powers up
            int? tenths = NearestGainTenthsDb(_gainTable, _lnaGainDb + _vgaGainDb);
            if (tenths is not int g || g == _appliedGainTenthsDb)
                return;
            Check(LibRtlSdr.rtlsdr_set_tuner_gain(Handle, g), "rtlsdr_set_tuner_gain");
            _appliedGainTenthsDb = g;
        }

        /// <summary>
        /// The entry of <paramref name="tableTenthsDb"/> (tenths of a dB, any order) nearest to <paramref name="gainDb"/>,
        /// the lower one on a tie; null for an empty table.
        /// </summary>
        internal static int? NearestGainTenthsDb(IReadOnlyList<int> tableTenthsDb, double gainDb)
        {
            if (tableTenthsDb.Count == 0)
                return null;
            double target = double.IsFinite(gainDb) ? gainDb * 10.0 : 0;
            int best = tableTenthsDb[0];
            foreach (int g in tableTenthsDb)
            {
                double d = Math.Abs(g - target), bestD = Math.Abs(best - target);
                if (d < bestD || (d == bestD && g < best))
                    best = g;
            }
            return best;
        }

        /// <summary>Receive only: ignored.</summary>
        public double TXVGAGainDb
        {
            set { }
        }

        /// <summary>No RF amplifier: ignored (so it is always off).</summary>
        public bool AMPEnable
        {
            get => false;
            set { }
        }

        /// <summary>Crystal correction in parts per million (for calibrating against a known tone).</summary>
        public int FrequencyCorrectionPpm
        {
            set
            {
                lock (_gate)
                {
                    ThrowIfDisposed();
                    _correctionPpm = value;
                    if (IsOpen)
                        ApplyCorrection();
                }
            }
        }

        private void ApplyCorrection()
        {
            if (_correctionPpm is not int ppm)
                return;
            int result = LibRtlSdr.rtlsdr_set_freq_correction(Handle, ppm);
            // librtlsdr returns -2 when the value is already set
            if (result != LibRtlSdr.Success && result != -2)
                throw new RtlSdrException("rtlsdr_set_freq_correction", result);
        }

        public bool IsStreaming
        {
            get
            {
                lock (_gate)
                    return _handle != IntPtr.Zero && _rx is { IsRunning: true };
            }
        }
        #endregion

        #region Powering down while idle
        /// <summary>
        /// Close the dongle (powering its tuner down) once it has gone <see cref="PowerDownDelay"/> without a stream,
        /// and open it again when the next stream starts. Off by default.
        /// </summary>
        public bool PowerDownWhenIdle
        {
            get { lock (_gate) return _powerDownWhenIdle; }
            set
            {
                lock (_gate)
                {
                    if (_powerDownWhenIdle == value || _disposed)
                        return;
                    _powerDownWhenIdle = value;
                    ArmPowerDown();
                }
            }
        }

        /// <summary>How long the dongle stays powered after its last stream (<see cref="DefaultPowerDownDelay"/>).</summary>
        public TimeSpan PowerDownDelay
        {
            get { lock (_gate) return _powerDownDelay; }
            set
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
                lock (_gate)
                {
                    _powerDownDelay = value;
                    ArmPowerDown();
                }
            }
        }

        /// <summary>True while the dongle is closed to save power; the next stream opens it again.</summary>
        public bool IsPoweredDown
        {
            get { lock (_gate) return !_disposed && _handle == IntPtr.Zero; }
        }

        /// <summary>Raised (on a timer or stream-starting thread) when the dongle powers down, and when it powers up again.</summary>
        public event Action<RtlSdrDevice>? PowerChanged;

        /// <summary>Under _gate: (re)starts the countdown when idle and asked to, else stops it.</summary>
        private void ArmPowerDown()
        {
            if (_disposed || !_powerDownWhenIdle || _rx != null || _handle == IntPtr.Zero)
            {
                _powerDownTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }
            _powerDownTimer ??= new System.Threading.Timer(_ => PowerDownIfIdle(), null, Timeout.Infinite, Timeout.Infinite);
            _powerDownTimer.Change(_powerDownDelay, Timeout.InfiniteTimeSpan);
        }

        private void PowerDownIfIdle()
        {
            lock (_gate)
            {
                if (_disposed || !_powerDownWhenIdle || _rx != null || _handle == IntPtr.Zero)
                    return;
                CloseNative();
                Console.WriteLine($"[RTL-SDR] {this}: no stream for {_powerDownDelay.TotalSeconds:0} s, powered down until the next one.");
            }
            RaisePowerChanged();
        }

        /// <summary>Under _gate: opens a powered-down dongle again and gives it back its settings.</summary>
        private void PowerUp()
        {
            IntPtr handle;
            if (_fileDescriptor >= 0)
            {
                int result = LibRtlSdr.rtlsdr_open_by_fd(&handle, _fileDescriptor);
                if (result != LibRtlSdr.Success || handle == IntPtr.Zero)
                    throw new RtlSdrException("rtlsdr_open_by_fd", result);
            }
            else
            {
                handle = OpenByIdentity(Identity, out uint index);
                Index = index;
            }
            _handle = handle;
            _appliedGainTenthsDb = int.MinValue;
            _tunerFresh = true;
            try
            {
                SetBiasTeeQuietly(false);
                Check(LibRtlSdr.rtlsdr_set_agc_mode(_handle, 0), "rtlsdr_set_agc_mode");
                Check(LibRtlSdr.rtlsdr_set_tuner_gain_mode(_handle, 1), "rtlsdr_set_tuner_gain_mode");
                Check(LibRtlSdr.rtlsdr_set_sample_rate(_handle, (uint)Math.Round(_sampleRateMHz * 1_000_000.0)), "rtlsdr_set_sample_rate");
                ApplyCorrection();
                // Tuning first: the first tune initialises the tuner again (see _tunerFresh), then gain and bandwidth
                if (_centerHz is uint hz)
                    TuneTo(hz);
                ApplyGain();
                ApplyBandwidth();
            }
            catch
            {
                CloseNative();
                throw;
            }
            Console.WriteLine($"[RTL-SDR] {this}: powered up for a stream.");
        }

        /// <summary>Opens the plugged-in dongle with this identity, or explains why it can't.</summary>
        private static IntPtr OpenByIdentity(string identity, out uint index)
        {
            uint count = LibRtlSdr.rtlsdr_get_device_count();
            var serials = new string[count];
            for (uint i = 0; i < count; i++)
                serials[i] = ReadUsbSerial(i);
            int found = Array.IndexOf(AssignIdentities(serials), identity);
            if (found < 0)
                throw new System.IO.IOException($"RTL-SDR {identity} was powered down while idle and isn't plugged in any more.");
            index = (uint)found;
            IntPtr handle;
            int result = LibRtlSdr.rtlsdr_open(&handle, index);
            if (result != LibRtlSdr.Success || handle == IntPtr.Zero)
                throw new System.IO.IOException($"RTL-SDR {identity} was powered down while idle and can't be opened again ({result}): another program may have it.");
            return handle;
        }

        /// <summary>Under _gate: bias tee off, then closes the native device; the object stays usable unless disposed.</summary>
        private void CloseNative()
        {
            if (_handle == IntPtr.Zero)
                return;
            SetBiasTeeQuietly(false);
            int result = LibRtlSdr.rtlsdr_close(_handle);
            _handle = IntPtr.Zero;
            _appliedGainTenthsDb = int.MinValue;
            if (result != LibRtlSdr.Success)
                Console.WriteLine($"[RTL-SDR] rtlsdr_close: {result}");
        }

        private void RaisePowerChanged()
        {
            try { PowerChanged?.Invoke(this); }
            catch (Exception ex) { Console.WriteLine($"[RTL-SDR] {ex.Message}"); }
        }
        #endregion

        #region Streams
        IRadioRxStream IRadioDevice.StartRx(bool enableAmp) => StartRx(enableAmp);

        /// <summary>Starts receiving at the current tuning. There is no amplifier, so <paramref name="enableAmp"/> is ignored.</summary>
        public RtlSdrRxStream StartRx(bool enableAmp, int ringBytes = RtlSdrRxStream.DefaultRingBytes)
        {
            bool poweredUp = false;
            try
            {
                lock (_gate)
                {
                    ThrowIfDisposed();
                    if (_rx != null)
                        throw new InvalidOperationException("The RTL-SDR is already streaming; stop the current stream first.");
                    if (_handle == IntPtr.Zero)
                    {
                        PowerUp();
                        poweredUp = true;
                    }
                    _powerDownTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    Check(LibRtlSdr.rtlsdr_reset_buffer(Handle), "rtlsdr_reset_buffer");
                    var stream = new RtlSdrRxStream(this, ringBytes);
                    _rx = stream;
                    stream.Start(_handle);
                    return stream;
                }
            }
            finally
            {
                lock (_gate)
                    ArmPowerDown(); // a start that failed leaves it idle, to power down again
                if (poweredUp)
                    RaisePowerChanged();
            }
        }

        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) =>
            throw new NotSupportedException("An RTL-SDR has no sweep mode.");

        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) =>
            throw new NotSupportedException("An RTL-SDR cannot transmit.");

        /// <summary>Asks the async read to end (stream thread, under _gate). False when the device is already closed.</summary>
        internal bool CancelAsync()
        {
            lock (_gate)
            {
                if (_handle == IntPtr.Zero)
                    return false;
                LibRtlSdr.rtlsdr_cancel_async(_handle);
                return true;
            }
        }

        internal void ForgetRx(RtlSdrRxStream stream)
        {
            lock (_gate)
            {
                if (_rx == stream)
                    _rx = null;
                ArmPowerDown();
            }
        }
        #endregion

        public void Dispose()
        {
            RtlSdrRxStream? rx;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _powerDownTimer?.Dispose();
                _powerDownTimer = null;
                if (_handle == IntPtr.Zero)
                    return;
                rx = _rx;
            }

            try { rx?.Dispose(); } catch { }

            lock (_gate)
            {
                if (_handle == IntPtr.Zero)
                    return;
                if (_rx is { IsRunning: true })
                {
                    // rtlsdr_close waits for the async read to finish, so closing now would hang: leak the handle instead
                    Console.WriteLine("[RTL-SDR] async read did not stop; leaving the device open.");
                    return;
                }
                CloseNative();
                _rx = null;
            }
        }

        public override string ToString()
        {
            var sb = new StringBuilder("RTL-SDR");
            if (!string.IsNullOrEmpty(Identity)) sb.Append(' ').Append(Identity);
            return sb.ToString();
        }
    }
}
