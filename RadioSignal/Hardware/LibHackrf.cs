using System;
using System.Runtime.InteropServices;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// P/Invoke declarations for the official libhackrf (hackrf.dll), matching
    /// https://github.com/greatscottgadgets/hackrf/blob/v2026.01.3/host/libhackrf/src/hackrf.h.
    /// Only the calls this app uses are declared. All entry points are __cdecl on Windows (ADDCALL).
    /// Callbacks are passed as unmanaged function pointers to static [UnmanagedCallersOnly] methods, so there is
    /// no delegate the GC could collect while libhackrf still holds the pointer.
    /// </summary>
    internal static unsafe class LibHackrf
    {
        private const string Dll = "hackrf";

        // Linux packages ship only libhackrf.so.0 at run time (the plain .so comes with the -dev package), and .NET
        // looks for the plain name: try the versioned one as well. Windows and Android keep the default lookup.
        static LibHackrf() => NativeLibrary.SetDllImportResolver(typeof(LibHackrf).Assembly, (name, assembly, path) =>
        {
            if (name == Dll && OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()
                && NativeLibrary.TryLoad("libhackrf.so.0", assembly, path, out var handle))
                return handle;
            return IntPtr.Zero;
        });

        public const int Success = 0;
        public const int True = 1;

        /// <summary>Samples per sweep block (8192 IQ pairs; the first 10 bytes are the frequency header).</summary>
        public const int SamplesPerBlock = 8192;
        public const int BytesPerBlock = 16384;
        public const int MaxSweepRanges = 10;

        /// <summary>USB API version that added hackrf_init_sweep (0x0102) / hackrf_start_rx_sweep (0x0104).</summary>
        public const ushort UsbApiSweep = 0x0104;
        /// <summary>USB API version that added hackrf_get_m0_state and the underrun / overrun limits.</summary>
        public const ushort UsbApiM0State = 0x0106;

        /// <summary>hackrf_transfer: one USB transfer handed to the RX/TX callback.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct HackrfTransfer
        {
            public IntPtr Device;
            public byte* Buffer;
            public int BufferLength;
            public int ValidLength;
            public IntPtr RxCtx;
            public IntPtr TxCtx;
        }

        /// <summary>hackrf_device_list_t.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct HackrfDeviceList
        {
            public IntPtr* SerialNumbers;   // char**
            public int* UsbBoardIds;        // enum hackrf_usb_board_id*
            public int* UsbDeviceIndex;     // int*
            public int DeviceCount;
            public IntPtr UsbDevices;       // void**
            public int UsbDeviceCount;
        }

        /// <summary>hackrf_m0_state: the streaming core's state, including sample shortfalls (RX overrun / TX underrun).</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct HackrfM0State
        {
            public ushort RequestedMode;
            public ushort RequestFlag;
            public uint ActiveMode;
            public uint M0Count;
            public uint M4Count;
            public uint NumShortfalls;
            public uint LongestShortfall;
            public uint ShortfallLimit;
            public uint Threshold;
            public uint NextMode;
            public uint Error;
        }

        /// <summary>enum sweep_style.</summary>
        public enum SweepStyle
        {
            Linear = 0,
            Interleaved = 1
        }

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_init();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr hackrf_library_version();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr hackrf_library_release();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr hackrf_error_name(int errcode);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern HackrfDeviceList* hackrf_device_list();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_device_list_open(HackrfDeviceList* list, int idx, IntPtr* device);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void hackrf_device_list_free(HackrfDeviceList* list);
        /// <summary>Not in stock libhackrf: added by native/android/hackrf-open-by-fd.patch for Android USB access.</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_open_by_fd(int fd, IntPtr* device);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_close(IntPtr device);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_usb_api_version_read(IntPtr device, ushort* version);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_version_string_read(IntPtr device, byte* version, byte length);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_start_rx(IntPtr device, delegate* unmanaged[Cdecl]<HackrfTransfer*, int> callback, IntPtr rxCtx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_stop_rx(IntPtr device);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_start_tx(IntPtr device, delegate* unmanaged[Cdecl]<HackrfTransfer*, int> callback, IntPtr txCtx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_enable_tx_flush(IntPtr device, delegate* unmanaged[Cdecl]<IntPtr, int, void> callback, IntPtr flushCtx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_stop_tx(IntPtr device);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_is_streaming(IntPtr device);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_get_m0_state(IntPtr device, HackrfM0State* state);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_tx_underrun_limit(IntPtr device, uint value);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_rx_overrun_limit(IntPtr device, uint value);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_freq(IntPtr device, ulong freqHz);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_sample_rate(IntPtr device, double freqHz);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_baseband_filter_bandwidth(IntPtr device, uint bandwidthHz);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint hackrf_compute_baseband_filter_bw(uint bandwidthHz);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_amp_enable(IntPtr device, byte value);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_antenna_enable(IntPtr device, byte value);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_lna_gain(IntPtr device, uint value);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_vga_gain(IntPtr device, uint value);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_set_txvga_gain(IntPtr device, uint value);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int hackrf_init_sweep(IntPtr device, ushort* frequencyList, int numRanges, uint numBytes, uint stepWidth, uint offset, SweepStyle style);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int hackrf_start_rx_sweep(IntPtr device, delegate* unmanaged[Cdecl]<HackrfTransfer*, int> callback, IntPtr rxCtx);

        public static string ErrorName(int code)
        {
            try { return Marshal.PtrToStringAnsi(hackrf_error_name(code)) ?? code.ToString(); }
            catch { return code.ToString(); }
        }

        public static string? PtrToString(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(p);
    }

    /// <summary>A libhackrf call returned an error code.</summary>
    public sealed class HackRfException : Exception
    {
        public HackRfException(string call, int code)
            : base($"{call} failed: {LibHackrf.ErrorName(code)} ({code})")
        {
            Call = call;
            Code = code;
        }

        public string Call { get; }
        public int Code { get; }
    }
}
