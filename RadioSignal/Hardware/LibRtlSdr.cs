using System;
using System.Runtime.InteropServices;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// P/Invoke declarations for librtlsdr (rtlsdr.dll on Windows, librtlsdr.so elsewhere), matching
    /// https://github.com/osmocom/rtl-sdr/blob/master/include/rtl-sdr.h. Only the calls this app uses are declared.
    /// All entry points are __cdecl. The async callback is an unmanaged function pointer to a static
    /// [UnmanagedCallersOnly] method, so there is no delegate the GC could collect while librtlsdr holds the pointer.
    /// <para>
    /// On Windows the x64 <c>rtlsdr.dll</c> from the rtl-sdr-blog release (libusb linked in) sits in <c>RadioSignal/</c>
    /// next to <c>hackrf.dll</c> (see <c>rtlsdr.dll.txt</c>); elsewhere install the rtl-sdr package. The device also
    /// needs the WinUSB driver (Zadig) on Windows. Without the library, <see cref="RtlSdrDevice.OpenFirst"/> returns
    /// null and Radio Manager says which library is missing (<see cref="Radios.RadioPipelines.MissingDrivers"/>).
    /// </para>
    /// <para>
    /// <c>rtlsdr_set_tuner_bandwidth</c> and <c>rtlsdr_set_bias_tee</c> exist only in newer builds; callers catch
    /// <see cref="EntryPointNotFoundException"/> for those.
    /// </para>
    /// </summary>
    internal static unsafe class LibRtlSdr
    {
        private const string Dll = "rtlsdr";

        // Linux packages ship only librtlsdr.so.0 (or .so.2) at run time: see NativeLibraryResolver
        static LibRtlSdr() => NativeLibraryResolver.Ensure();

        public const int Success = 0;

        /// <summary>Length of each string buffer rtlsdr_get_device_usb_strings fills (the header asks for 256).</summary>
        public const int UsbStringLength = 256;

        /// <summary>enum rtlsdr_tuner.</summary>
        public enum Tuner
        {
            Unknown = 0,
            E4000 = 1,
            Fc0012 = 2,
            Fc0013 = 3,
            Fc2580 = 4,
            R820T = 5,
            R828D = 6,
        }

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern uint rtlsdr_get_device_count();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr rtlsdr_get_device_name(uint index);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_get_device_usb_strings(uint index, byte* manufacturer, byte* product, byte* serial);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_open(IntPtr* device, uint index);
        /// <summary>Android only: the patched librtlsdr in native/android (rtlsdr-open-by-fd.patch).</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_open_by_fd(IntPtr* device, int fd);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_close(IntPtr device);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern Tuner rtlsdr_get_tuner_type(IntPtr device);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_set_center_freq(IntPtr device, uint freqHz);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_set_sample_rate(IntPtr device, uint rateHz);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_set_freq_correction(IntPtr device, int ppm);

        /// <summary>manual = 1 for manual gain (rtlsdr_set_tuner_gain), 0 for the tuner's AGC.</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_set_tuner_gain_mode(IntPtr device, int manual);
        /// <summary>Fills <paramref name="gains"/> (tenths of a dB) and returns how many; pass null to get the count only.</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_get_tuner_gains(IntPtr device, int* gains);
        /// <summary>Gain in tenths of a dB; must be one of rtlsdr_get_tuner_gains.</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_set_tuner_gain(IntPtr device, int gainTenthsDb);
        /// <summary>The RTL2832's own digital AGC (separate from the tuner's), on = 1.</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_set_agc_mode(IntPtr device, int on);

        /// <summary>Newer librtlsdr only. 0 = automatic (follows the sample rate).</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_set_tuner_bandwidth(IntPtr device, uint bandwidthHz);
        /// <summary>Newer librtlsdr only (RTL-SDR Blog V3 and later): 4.5 V on the antenna port, on = 1.</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_set_bias_tee(IntPtr device, int on);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_reset_buffer(IntPtr device);

        /// <summary>
        /// Blocks, calling <paramref name="callback"/>(buf, len, ctx) for each filled buffer of unsigned 8-bit I/Q,
        /// until rtlsdr_cancel_async or the device is lost. <paramref name="bufLen"/> must be a multiple of 512.
        /// </summary>
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int rtlsdr_read_async(IntPtr device, delegate* unmanaged[Cdecl]<byte*, uint, IntPtr, void> callback, IntPtr ctx, uint bufNum, uint bufLen);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int rtlsdr_cancel_async(IntPtr device);

        public static string? PtrToString(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(p);

        public static string BufferToString(byte* p)
        {
            p[UsbStringLength - 1] = 0;
            return new string((sbyte*)p).Trim();
        }
    }

    /// <summary>A librtlsdr call returned an error code (librtlsdr returns negative libusb / errno values).</summary>
    public sealed class RtlSdrException : Exception
    {
        public RtlSdrException(string call, int code)
            : base($"{call} failed ({code})")
        {
            Call = call;
            Code = code;
        }

        public string Call { get; }
        public int Code { get; }
    }
}
