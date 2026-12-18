using System;
using System.Runtime.InteropServices;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// Finds the radio libraries by their versioned names on Linux. Distribution packages ship only the run-time
    /// names (libhackrf.so.0, librtlsdr.so.0 or .so.2; the plain .so comes with the -dev package), and .NET looks for
    /// the plain name. Windows and Android keep the default lookup. .NET allows one resolver per assembly, so
    /// <see cref="LibHackrf"/> and <see cref="LibRtlSdr"/> both register through <see cref="Ensure"/>.
    /// </summary>
    internal static class NativeLibraryResolver
    {
        private static readonly object Gate = new();
        private static bool _registered;

        public static void Ensure()
        {
            lock (Gate)
            {
                if (_registered)
                    return;
                _registered = true;
                NativeLibrary.SetDllImportResolver(typeof(NativeLibraryResolver).Assembly, Resolve);
            }
        }

        private static IntPtr Resolve(string name, System.Reflection.Assembly assembly, DllImportSearchPath? path)
        {
            if (!OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
                return IntPtr.Zero;
            string[] candidates = name switch
            {
                "hackrf" => new[] { "libhackrf.so.0" },
                "rtlsdr" => new[] { "librtlsdr.so.0", "librtlsdr.so.2" },
                _ => Array.Empty<string>(),
            };
            foreach (string candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, assembly, path, out var handle))
                    return handle;
            }
            return IntPtr.Zero;
        }
    }
}
