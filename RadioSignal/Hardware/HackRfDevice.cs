using System;
using System.Collections.Generic;
using System.Text;

namespace RadioSignal.Hardware
{
    /// <summary>Sweep plan for <see cref="HackRfDevice.StartSweepRx"/> (hackrf_init_sweep).</summary>
    public sealed record HackRfSweepConfig(
        IReadOnlyList<(int StartMHz, int StopMHz)> RangesMHz,
        int BytesPerTuning,
        double StepMHz,
        double OffsetMHz,
        bool Interleaved);

    /// <summary>
    /// An open HackRF, driven directly through the official libhackrf. One stream (RX, sweep or TX) at a time.
    /// <para>
    /// RF amplifier safety: the firmware keeps the amplifier setting across RX/TX direction changes and clears it
    /// whenever the radio returns to idle (firmware/common/rf_path.c, rf_path_set_direction). So this class turns
    /// the amplifier (and antenna port power) off when the device is opened, sets it explicitly at the start of
    /// every stream (never inheriting whatever a previous mode left), and turns it off again after every stream
    /// stops and when the device is closed.
    /// </para>
    /// </summary>
    public sealed unsafe class HackRfDevice : IRadioDevice
    {
        private static readonly object InitGate = new();
        private static bool _initialized;

        private readonly object _gate = new();
        private IntPtr _handle;
        private HackRfRxStream? _rx;
        private HackRfTxStream? _tx;
        private bool _amp;
        private double _sampleRateMHz = 10.0; // libhackrf default

        private HackRfDevice(IntPtr handle, string serialNumber)
        {
            _handle = handle;
            SerialNumber = serialNumber;
            ushort api = 0;
            if (LibHackrf.hackrf_usb_api_version_read(handle, &api) == LibHackrf.Success)
                UsbApiVersion = api;
            byte* version = stackalloc byte[256];
            if (LibHackrf.hackrf_version_string_read(handle, version, 255) == LibHackrf.Success)
            {
                version[255] = 0;
                FirmwareVersion = new string((sbyte*)version);
            }
        }

        public string SerialNumber { get; }

        public string FirmwareVersion { get; } = "";

        /// <summary>USB API version reported by the firmware (e.g. 0x0110).</summary>
        public ushort UsbApiVersion { get; }

        public string Name => "HackRF One";

        /// <summary>For logs: serial, firmware, USB API and libhackrf release.</summary>
        public string Description => $"{this} (USB API 0x{UsbApiVersion:X4}, libhackrf {LibraryRelease})";

        public bool SupportsSweep => true;

        public bool SupportsTransmit => true;

        public RadioSignal.Radios.RadioKind Kind => RadioSignal.Radios.RadioKind.HackRf;

        string? IRadioDevice.Serial => string.IsNullOrEmpty(SerialNumber) ? null : SerialNumber;

        public RadioSignal.Radios.RadioCapabilities Capabilities => RadioSignal.Radios.RadioCapabilities.HackRf;

        IRadioRxStream IRadioDevice.StartRx(bool enableAmp) => StartRx(enableAmp);

        IRadioRxStream IRadioDevice.StartSweepRx(HackRfSweepConfig config, bool enableAmp) => StartSweepRx(config, enableAmp);

        IRadioTxStream IRadioDevice.StartTx(bool enableAmp, double sampleRateMHz) => StartTx(enableAmp, sampleRateMHz);

        /// <summary>
        /// True when libhackrf can be loaded. False means hackrf.dll (libhackrf.so.0) or a library it needs is missing.
        /// Reads only the library's version string, so it doesn't initialize libusb.
        /// </summary>
        public static bool IsLibraryAvailable
        {
            get
            {
                try
                {
                    LibHackrf.hackrf_library_version();
                    return true;
                }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    return false;
                }
            }
        }

        /// <summary>libhackrf release string, e.g. "2026.01.3".</summary>
        public static string LibraryRelease
        {
            get
            {
                EnsureInitialized();
                return LibHackrf.PtrToString(LibHackrf.hackrf_library_release()) ?? "";
            }
        }

        private static void EnsureInitialized()
        {
            lock (InitGate)
            {
                if (_initialized)
                    return;
                Check(LibHackrf.hackrf_init(), "hackrf_init");
                _initialized = true;
            }
        }

        /// <summary>
        /// Opens every connected HackRF whose serial <paramref name="skipSerial"/> does not reject. A HackRF that won't
        /// open (another program has it) is reported to <paramref name="failed"/> with its serial and skipped.
        /// </summary>
        public static List<HackRfDevice> OpenAll(Func<string, bool>? skipSerial, Action<string, Exception>? failed = null)
        {
            EnsureInitialized();
            var opened = new List<HackRfDevice>();
            var list = LibHackrf.hackrf_device_list();
            if (list == null)
                return opened;
            try
            {
                for (int i = 0; i < list->DeviceCount; i++)
                {
                    string serial = list->SerialNumbers != null ? LibHackrf.PtrToString(list->SerialNumbers[i]) ?? "" : "";
                    if (skipSerial != null && serial.Length > 0 && skipSerial(serial))
                        continue;
                    HackRfDevice? device = null;
                    try
                    {
                        IntPtr handle;
                        Check(LibHackrf.hackrf_device_list_open(list, i, &handle), "hackrf_device_list_open");
                        device = new HackRfDevice(handle, serial);
                        device.EnterSafeState();
                        opened.Add(device);
                    }
                    catch (Exception ex)
                    {
                        device?.Dispose();
                        failed?.Invoke(serial, ex);
                    }
                }
            }
            finally
            {
                LibHackrf.hackrf_device_list_free(list);
            }
            return opened;
        }

        /// <summary>
        /// The serials of the HackRFs plugged in, open or not; null when the list can't be read (libhackrf missing, or
        /// USB failed), which is not the same as none plugged in.
        /// </summary>
        public static List<string>? ConnectedSerials()
        {
            try
            {
                EnsureInitialized();
                var list = LibHackrf.hackrf_device_list();
                if (list == null)
                    return null;
                try
                {
                    var serials = new List<string>(list->DeviceCount);
                    for (int i = 0; i < list->DeviceCount; i++)
                        serials.Add(list->SerialNumbers != null ? LibHackrf.PtrToString(list->SerialNumbers[i]) ?? "" : "");
                    return serials;
                }
                finally { LibHackrf.hackrf_device_list_free(list); }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return null;
            }
        }

        /// <summary>How many HackRFs are plugged in, open or not (0 when libhackrf is missing).</summary>
        public static int ConnectedCount()
        {
            try
            {
                EnsureInitialized();
                var list = LibHackrf.hackrf_device_list();
                if (list == null)
                    return 0;
                try { return list->DeviceCount; }
                finally { LibHackrf.hackrf_device_list_free(list); }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return 0;
            }
        }

        /// <summary>
        /// Opens the first connected HackRF whose serial <paramref name="skipSerial"/> does not reject (pass one to skip
        /// the HackRFs this process already has open), or returns null when there is no such HackRF.
        /// </summary>
        public static HackRfDevice? OpenFirst(Func<string, bool>? skipSerial = null)
        {
            EnsureInitialized();
            var list = LibHackrf.hackrf_device_list();
            if (list == null)
                return null;
            try
            {
                int index = -1;
                string serial = "";
                for (int i = 0; i < list->DeviceCount; i++)
                {
                    string candidate = list->SerialNumbers != null ? LibHackrf.PtrToString(list->SerialNumbers[i]) ?? "" : "";
                    if (skipSerial != null && candidate.Length > 0 && skipSerial(candidate))
                        continue;
                    index = i;
                    serial = candidate;
                    break;
                }
                if (index < 0)
                    return null;
                IntPtr handle;
                Check(LibHackrf.hackrf_device_list_open(list, index, &handle), "hackrf_device_list_open");
                var device = new HackRfDevice(handle, serial);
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
            finally
            {
                LibHackrf.hackrf_device_list_free(list);
            }
        }

        /// <summary>
        /// Opens a HackRF from a USB file descriptor the OS already opened for this process. On Android that is
        /// <c>UsbDeviceConnection.getFileDescriptor()</c> after the user granted USB permission, since apps there may
        /// not enumerate USB devices themselves. The caller keeps the connection (and so the descriptor) open until
        /// after this device is disposed. <paramref name="serialNumber"/> is only reported back (Android's
        /// <c>UsbDevice.getSerialNumber()</c>); libhackrf does not read it on this path.
        /// Needs the patched libhackrf from native/android (hackrf_open_by_fd): the stock 2026.01.3 build has no such
        /// export and this throws <see cref="EntryPointNotFoundException"/>.
        /// </summary>
        public static HackRfDevice OpenFromFileDescriptor(int fileDescriptor, string serialNumber = "")
        {
            ArgumentOutOfRangeException.ThrowIfNegative(fileDescriptor);
            EnsureInitialized();
            IntPtr handle;
            Check(LibHackrf.hackrf_open_by_fd(fileDescriptor, &handle), "hackrf_open_by_fd");
            var device = new HackRfDevice(handle, serialNumber);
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

        private void EnterSafeState()
        {
            Check(LibHackrf.hackrf_set_amp_enable(Handle, 0), "hackrf_set_amp_enable");
            _amp = false;
            Check(LibHackrf.hackrf_set_antenna_enable(Handle, 0), "hackrf_set_antenna_enable");
        }

        private IntPtr Handle => _handle != IntPtr.Zero ? _handle : throw new ObjectDisposedException(nameof(HackRfDevice));

        private static void Check(int result, string call)
        {
            if (result != LibHackrf.Success)
                throw new HackRfException(call, result);
        }

        #region Tuning and gain
        // Every libhackrf call below runs under _gate. Dispose frees the native device inside the same lock, so no
        // call can ever reach libhackrf with a handle that hackrf_close has already freed (another thread may be
        // tuning, polling IsStreaming or reading M0 state while a stall or unplug disconnects the radio).

        /// <summary>libhackrf's own tuning limit (FREQ_MAX_MHZ).</summary>
        private const double MaxCarrierFrequencyMHz = 7250.0;

        /// <summary>Generous bound on the sample rate (the hardware is specified to 20 MSPS).</summary>
        private const double MaxSampleFrequencyMHz = 40.0;

        public double CarrierFrequencyMHz
        {
            set
            {
                if (!double.IsFinite(value) || value <= 0 || value > MaxCarrierFrequencyMHz)
                    throw new ArgumentOutOfRangeException(nameof(value), value, $"Carrier frequency must be between 0 and {MaxCarrierFrequencyMHz} MHz.");
                lock (_gate)
                {
                    Check(LibHackrf.hackrf_set_freq(Handle, (ulong)Math.Round(value * 1_000_000.0)), "hackrf_set_freq");
                    _tunedMHz = value;
                }
            }
        }

        private double _tunedMHz = double.NaN;

        public double? TunedFrequencyMHz { get { double f = System.Threading.Volatile.Read(ref _tunedMHz); return double.IsNaN(f) ? null : f; } }

        /// <summary>Also resets the baseband filter to its default (&lt;= 0.75 Fs), so set the filter afterwards.</summary>
        public double SampleFrequencyMHz
        {
            get => _sampleRateMHz;
            set
            {
                if (!double.IsFinite(value) || value <= 0 || value > MaxSampleFrequencyMHz)
                    throw new ArgumentOutOfRangeException(nameof(value), value, $"Sample rate must be between 0 and {MaxSampleFrequencyMHz} MHz.");
                lock (_gate)
                {
                    Check(LibHackrf.hackrf_set_sample_rate(Handle, value * 1_000_000.0), "hackrf_set_sample_rate");
                    _sampleRateMHz = value;
                }
            }
        }

        /// <summary>Rounded to the nearest bandwidth the MAX2837 supports (1.75 - 28 MHz).</summary>
        public double FilterBandwidthMHz
        {
            set
            {
                if (double.IsNaN(value))
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Filter bandwidth must be a number.");
                uint requested = (uint)Math.Clamp(Math.Round(value * 1_000_000.0), 0, uint.MaxValue);
                uint bw = LibHackrf.hackrf_compute_baseband_filter_bw(requested);
                lock (_gate)
                    Check(LibHackrf.hackrf_set_baseband_filter_bandwidth(Handle, bw), "hackrf_set_baseband_filter_bandwidth");
            }
        }

        /// <summary>RX IF gain, 0-40 dB in 8 dB steps (rounded down).</summary>
        public double LNAGainDb
        {
            set
            {
                lock (_gate)
                    Check(LibHackrf.hackrf_set_lna_gain(Handle, (uint)Math.Clamp((int)value / 8 * 8, 0, 40)), "hackrf_set_lna_gain");
            }
        }

        /// <summary>RX baseband gain, 0-62 dB in 2 dB steps (rounded down).</summary>
        public double VGAGainDb
        {
            set
            {
                lock (_gate)
                    Check(LibHackrf.hackrf_set_vga_gain(Handle, (uint)Math.Clamp((int)value / 2 * 2, 0, 62)), "hackrf_set_vga_gain");
            }
        }

        /// <summary>TX IF gain, 0-47 dB in 1 dB steps.</summary>
        public double TXVGAGainDb
        {
            set
            {
                lock (_gate)
                    Check(LibHackrf.hackrf_set_txvga_gain(Handle, (uint)Math.Clamp((int)value, 0, 47)), "hackrf_set_txvga_gain");
            }
        }

        /// <summary>
        /// The ~11-14 dB RF amplifier. Applies to the current direction immediately; stream starts set it again
        /// explicitly. Reading returns the last value set.
        /// </summary>
        public bool AMPEnable
        {
            get => _amp;
            set
            {
                lock (_gate)
                {
                    Check(LibHackrf.hackrf_set_amp_enable(Handle, value ? (byte)1 : (byte)0), "hackrf_set_amp_enable");
                    _amp = value;
                }
            }
        }

        public bool IsStreaming
        {
            get
            {
                lock (_gate)
                    return _handle != IntPtr.Zero && LibHackrf.hackrf_is_streaming(_handle) == LibHackrf.True;
            }
        }

        /// <summary>Firmware streaming-core state (sample shortfalls etc.); null if the firmware is too old.</summary>
        internal LibHackrf.HackrfM0State? TryGetM0State()
        {
            if (UsbApiVersion < LibHackrf.UsbApiM0State)
                return null;
            lock (_gate)
            {
                if (_handle == IntPtr.Zero)
                    return null;
                LibHackrf.HackrfM0State state;
                return LibHackrf.hackrf_get_m0_state(_handle, &state) == LibHackrf.Success ? state : null;
            }
        }
        #endregion

        #region Streams
        private void EnsureIdle()
        {
            if (_rx != null || _tx != null)
                throw new InvalidOperationException("The HackRF is already streaming; stop the current stream first.");
        }

        private void ApplyAmpForStart(bool enableAmp) => AMPEnable = enableAmp;

        private void TurnAmpOffQuietly()
        {
            if (_handle == IntPtr.Zero)
                return;
            try
            {
                LibHackrf.hackrf_set_amp_enable(_handle, 0);
            }
            catch
            {
            }
            _amp = false;
        }

        /// <summary>Starts receiving with the RF amplifier set to exactly <paramref name="enableAmp"/>.</summary>
        public HackRfRxStream StartRx(bool enableAmp, int ringBytes = HackRfRxStream.DefaultRingBytes)
        {
            lock (_gate)
            {
                EnsureIdle();
                var stream = new HackRfRxStream(this, ringBytes);
                try
                {
                    ApplyAmpForStart(enableAmp);
                    // No firmware overrun limit: this host drops whole transfers itself, and the limit is shared with TX
                    if (UsbApiVersion >= LibHackrf.UsbApiM0State)
                        LibHackrf.hackrf_set_rx_overrun_limit(Handle, 0);
                    _rx = stream;
                    Check(LibHackrf.hackrf_start_rx(Handle, &HackRfRxStream.OnTransfer, stream.Context), "hackrf_start_rx");
                    return stream;
                }
                catch
                {
                    AbandonFailedRxStart(stream);
                    throw;
                }
            }
        }

        /// <summary>Starts the firmware frequency sweep with the RF amplifier set to exactly <paramref name="enableAmp"/>.</summary>
        public HackRfRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp, int ringBytes = HackRfRxStream.DefaultRingBytes)
        {
            if (config.RangesMHz.Count is < 1 or > LibHackrf.MaxSweepRanges)
                throw new ArgumentOutOfRangeException(nameof(config), $"1 to {LibHackrf.MaxSweepRanges} sweep ranges are supported.");
            if (config.BytesPerTuning <= 0 || config.BytesPerTuning % LibHackrf.BytesPerBlock != 0)
                throw new ArgumentOutOfRangeException(nameof(config), $"Bytes per tuning must be a multiple of {LibHackrf.BytesPerBlock}.");

            lock (_gate)
            {
                EnsureIdle();
                if (UsbApiVersion < LibHackrf.UsbApiSweep)
                    throw new NotSupportedException($"HackRF firmware USB API 0x{UsbApiVersion:X4} is too old for sweep mode (needs 0x{LibHackrf.UsbApiSweep:X4}).");

                var stream = new HackRfRxStream(this, ringBytes);
                try
                {
                    ushort* ranges = stackalloc ushort[config.RangesMHz.Count * 2];
                    for (int i = 0; i < config.RangesMHz.Count; i++)
                    {
                        ranges[2 * i] = checked((ushort)config.RangesMHz[i].StartMHz);
                        ranges[2 * i + 1] = checked((ushort)config.RangesMHz[i].StopMHz);
                    }
                    Check(LibHackrf.hackrf_init_sweep(
                        Handle,
                        ranges,
                        config.RangesMHz.Count,
                        (uint)config.BytesPerTuning,
                        (uint)Math.Round(config.StepMHz * 1_000_000.0),
                        (uint)Math.Round(config.OffsetMHz * 1_000_000.0),
                        config.Interleaved ? LibHackrf.SweepStyle.Interleaved : LibHackrf.SweepStyle.Linear), "hackrf_init_sweep");

                    ApplyAmpForStart(enableAmp);
                    if (UsbApiVersion >= LibHackrf.UsbApiM0State)
                        LibHackrf.hackrf_set_rx_overrun_limit(Handle, 0);
                    _rx = stream;
                    Check(LibHackrf.hackrf_start_rx_sweep(Handle, &HackRfRxStream.OnTransfer, stream.Context), "hackrf_start_rx_sweep");
                    return stream;
                }
                catch
                {
                    AbandonFailedRxStart(stream);
                    throw;
                }
            }
        }

        /// <summary>
        /// Cleans up after a failed RX/sweep start (caller holds _gate). Without this the stream's GCHandle, and the
        /// 16 MB pinned ring it roots, would leak on every failed start. A start that failed part-way may have
        /// submitted transfers, so the radio is stopped first and the context is freed only if that succeeded.
        /// </summary>
        private void AbandonFailedRxStart(HackRfRxStream stream)
        {
            bool startAttempted = _rx == stream;
            _rx = null;
            bool callbacksImpossible = true;
            if (startAttempted && _handle != IntPtr.Zero)
                callbacksImpossible = LibHackrf.hackrf_stop_rx(_handle) == LibHackrf.Success;
            TurnAmpOffQuietly();
            stream.AbandonAfterFailedStart(callbacksImpossible);
        }

        /// <summary>Returns true when the radio was stopped cleanly (no further callbacks can run).</summary>
        internal bool StopRx(HackRfRxStream stream)
        {
            lock (_gate)
            {
                if (_rx != stream)
                    return true;
                _rx = null;
                if (_handle == IntPtr.Zero)
                    return true; // closed: hackrf_close already stopped the transfers
                int result = LibHackrf.hackrf_stop_rx(_handle);
                TurnAmpOffQuietly();
                if (result != LibHackrf.Success)
                    Console.WriteLine($"[HackRF] hackrf_stop_rx: {LibHackrf.ErrorName(result)}");
                return result == LibHackrf.Success;
            }
        }

        /// <summary>
        /// Prepares a transmission. Nothing is radiated until the first <see cref="HackRfTxStream.Write"/>, which
        /// starts the radio at <paramref name="sampleRateMHz"/> with the amplifier set to <paramref name="enableAmp"/>.
        /// </summary>
        public HackRfTxStream StartTx(bool enableAmp, double sampleRateMHz, int ringBytes = HackRfTxStream.DefaultRingBytes)
        {
            lock (_gate)
            {
                EnsureIdle();
                _tx = new HackRfTxStream(this, enableAmp, sampleRateMHz, ringBytes);
                return _tx;
            }
        }

        internal void BeginTx(HackRfTxStream stream)
        {
            lock (_gate)
            {
                if (_tx != stream)
                    throw new InvalidOperationException("This TX stream is no longer active.");
                try
                {
                    Check(LibHackrf.hackrf_enable_tx_flush(Handle, &HackRfTxStream.OnFlush, stream.Context), "hackrf_enable_tx_flush");
                    ApplyAmpForStart(stream.EnableAmp);
                    // Watchdog: ~1 s without samples from this process (hang / crash) returns the radio to idle
                    if (UsbApiVersion >= LibHackrf.UsbApiM0State)
                    {
                        uint oneSecondBytes = (uint)Math.Min(uint.MaxValue, stream.SampleRateMHz * 1_000_000.0 * 2.0);
                        Check(LibHackrf.hackrf_set_tx_underrun_limit(Handle, oneSecondBytes), "hackrf_set_tx_underrun_limit");
                    }
                    Check(LibHackrf.hackrf_start_tx(Handle, &HackRfTxStream.OnTransfer, stream.Context), "hackrf_start_tx");
                }
                catch
                {
                    TurnAmpOffQuietly();
                    throw;
                }
            }
        }

        internal bool StopTx(HackRfTxStream stream)
        {
            lock (_gate)
            {
                if (_tx != stream)
                    return true;
                _tx = null;
                if (_handle == IntPtr.Zero)
                    return true;
                int result = LibHackrf.hackrf_stop_tx(_handle);
                TurnAmpOffQuietly();
                if (UsbApiVersion >= LibHackrf.UsbApiM0State)
                    LibHackrf.hackrf_set_tx_underrun_limit(_handle, 0);
                if (result != LibHackrf.Success)
                    Console.WriteLine($"[HackRF] hackrf_stop_tx: {LibHackrf.ErrorName(result)}");
                return result == LibHackrf.Success;
            }
        }

        /// <summary>A TX stream that never started is discarded without touching the radio.</summary>
        internal void ForgetTx(HackRfTxStream stream)
        {
            lock (_gate)
            {
                if (_tx == stream)
                    _tx = null;
                TurnAmpOffQuietly();
            }
        }
        #endregion

        public void Dispose()
        {
            HackRfRxStream? rx;
            HackRfTxStream? tx;
            lock (_gate)
            {
                if (_handle == IntPtr.Zero)
                    return;
                rx = _rx;
                tx = _tx;
            }

            try { rx?.Dispose(); } catch { }
            try { tx?.Dispose(); } catch { }

            lock (_gate)
            {
                if (_handle == IntPtr.Zero)
                    return;
                TurnAmpOffQuietly();
                try { LibHackrf.hackrf_set_antenna_enable(_handle, 0); } catch { }
                int result = LibHackrf.hackrf_close(_handle);
                _handle = IntPtr.Zero;
                _rx = null;
                _tx = null;
                if (result != LibHackrf.Success)
                    Console.WriteLine($"[HackRF] hackrf_close: {LibHackrf.ErrorName(result)}");
            }
        }

        public override string ToString()
        {
            var sb = new StringBuilder("HackRF");
            if (!string.IsNullOrEmpty(SerialNumber)) sb.Append(' ').Append(SerialNumber.TrimStart('0'));
            if (!string.IsNullOrEmpty(FirmwareVersion)) sb.Append(", firmware ").Append(FirmwareVersion);
            return sb.ToString();
        }
    }
}
