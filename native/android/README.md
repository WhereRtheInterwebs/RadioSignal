# Native libraries for Android

Android apps can't enumerate USB devices, so stock libhackrf can't open a HackRF there. The app gets a file
descriptor from Android's `UsbManager` once the user grants permission, and libhackrf has to open the device
from that descriptor. libhackrf 2026.01.3 can't do that yet: its CMake has a `DISABLE_USB_DEVICE_DISCOVERY`
option, but `hackrf.c` never uses it.

## Files

| File | What it is |
|---|---|
| `hackrf-open-by-fd.patch` | Patch against the HackRF 2026.01.3 source: adds `hackrf_open_by_fd(int fd, hackrf_device**)` (via `libusb_wrap_sys_device`), makes `DISABLE_USB_DEVICE_DISCOVERY` set `LIBUSB_OPTION_NO_DEVICE_DISCOVERY` before `libusb_init`, and narrows the transfer thread's signal mask (see below). |
| `rtlsdr-open-by-fd.patch` | Patch against rtl-sdr-blog V1.4.1 (the release the Windows `rtlsdr.dll` comes from): adds `rtlsdr_open_by_fd(rtlsdr_dev_t**, int fd)` (via `libusb_wrap_sys_device`) and a `DISABLE_USB_DEVICE_DISCOVERY` CMake option that sets `LIBUSB_OPTION_NO_DEVICE_DISCOVERY` before `libusb_init`. |
| `build-android.ps1` | Builds `libusb1.0.so`, the patched `libhackrf.so` and `librtlsdr.so`, and `libopus.so` with the NDK, and checks the result. |
| `build/`, `out/` | Build scratch and output (git-ignored). |

The patch is safe on other platforms as long as `DISABLE_USB_DEVICE_DISCOVERY` stays off there. It's off by
default everywhere except Android, and with it off, `hackrf_init` behaves exactly as before. So the same patched
source can still build the Windows `hackrf.dll`. Checked on Windows with vcpkg libusb 1.0.30:

- `hackrf_open_by_fd` returns `HACKRF_ERROR_LIBUSB` ("Operation not supported"), because libusb can't wrap a
  descriptor there.
- Don't turn `DISABLE_USB_DEVICE_DISCOVERY` on for Windows: libusb doesn't support that option there, so
  `hackrf_init` fails.

### Why the signal mask changes

Upstream, libhackrf's transfer thread blocks **every** signal, so that `hackrf_transfer`'s `SIGALRM`
statistics and Ctrl-C handling land on the main thread (upstream issue #1323). That thread also runs the
RX/TX callbacks, which are managed code here. Mono (Android) and CoreCLR (Linux) pause threads for
garbage collection by sending them a signal. If a GC started while the USB thread was inside a callback, it
waited forever for that thread, and the whole app froze ("not responding"). On a Pixel 9 this happened on
every 20 MSPS run.

The patch blocks only `SIGALRM`, `SIGINT`, `SIGTERM`, `SIGHUP`, `SIGQUIT` and `SIGABRT`. That keeps the
#1323 behaviour for the command-line tools and leaves the runtime's signals deliverable. It also leaves
`SIGSEGV` deliverable, which Mono uses to turn null dereferences into `NullReferenceException`. Windows is
unaffected, because that code is `#ifndef _WIN32`.

## Getting the libraries without the NDK

GitHub Actions builds all four libraries from source (`.github/workflows/android-native.yml`: pinned HackRF and
rtl-sdr-blog commits, these patches, NDK r29) and publishes them, with a `PROVENANCE.txt` of versions and SHA-256 hashes, as a release
whose tag starts with `native-android-`. To publish a new build, push a tag such as `native-android-2`.

```powershell
.\native\android\fetch-prebuilt.ps1      # needs the GitHub CLI (gh), signed in if the repo is private
```

The RadioSignalProbe build runs this by itself when `libhackrf.so` or `libusb1.0.so` is missing from `out\arm64-v8a\`. Licenses for the
libraries are in `THIRD-PARTY-NOTICES.md` at the repo root.

## Prerequisites (to build locally)

- **Android NDK** (tested with r29, `ndk;29.0.14206865`; r28 or newer builds the 16 KB-page-aligned libraries
  that Android 15+ devices need): Android Studio > SDK Manager > SDK Tools > *NDK (Side by side)*, or
  `sdkmanager "ndk;29.0.14206865"`. Set `ANDROID_NDK_HOME` or pass `-NdkPath`. ndk-build does not cope with
  spaces in the NDK path, so if your SDK is under `C:\Program Files (x86)`, install the NDK somewhere without
  spaces and pass `-NdkPath`.
- **Ninja**: the Android SDK *CMake* package includes it, and so does Visual Studio's CMake component. The
  script finds either one, or you can pass `-Ninja`.
- **CMake** and **git** on `PATH`.
- Internet access the first time, to download the libusb release tarball from GitHub and the libopus one from xiph.org. For 1.0.29 the script
  checks the tarball's SHA-256 against the value recorded from the first successful build. For any other version
  it only prints the hash.

## Build

```powershell
.\native\android\build-android.ps1 -HackrfSource C:\Users\Mark\Downloads\hackrf-2026.01.3
```

Your HackRF source folder is never modified: the script copies `host\libhackrf` and `host\cmake` into
`build\hackrf` and patches the copy. The output goes to `out\arm64-v8a\`:

- `libhackrf.so`: depends on `libusb1.0.so` and reports its release as `2026.01.3+android-fd`
- `libusb1.0.so`
- `libopus.so`: libopus 1.5.2 (float, NEON), downloaded from downloads.xiph.org and hash-checked. The Concentus
  Opus library finds it in the APK and codes the Listening Post stations' audio with it instead of its own,
  several times slower, C# encoder. The app works without it. Rebuild just this one with
  `.\native\android\build-android.ps1 -OpusOnly` (no HackRF source needed).

At the end, the script checks that `hackrf_open_by_fd` is exported, the SONAME is unversioned (Android only
loads `lib*.so` names), and libhackrf links against `libusb1.0.so`; and that libopus exports its encoder
and decoder.

## Using it from the app

1. Package the `.so` files as Android native libraries for `arm64-v8a`. In a .NET for Android project:
   `<AndroidNativeLibrary Include="..\native\android\out\arm64-v8a\*.so" Abi="arm64-v8a" />`.
   `DllImport("hackrf")` then resolves to `libhackrf.so` with no code changes.
2. Declare a USB device filter for the HackRF One (VID `0x1d50`, PID `0x6089`), then request permission
   through `UsbManager`.
3. Open a `UsbDeviceConnection`, then call
   `HackRfDevice.OpenFromFileDescriptor(connection.FileDescriptor, usbDevice.SerialNumber)`.
   Keep the connection open until the `HackRfDevice` is disposed. libusb doesn't take ownership of the
   descriptor.

Don't use `HackRfDevice.OpenFirst()` on Android. It enumerates devices, and with discovery disabled the list is
always empty.

## RTL-SDR dongles (librtlsdr.so)

The same approach as libhackrf: `rtlsdr-open-by-fd.patch` lets librtlsdr open a dongle from the descriptor Android
hands the app. Build it with the rest by adding `-RtlsdrSource`, or on its own:

```powershell
git clone --depth 1 --branch V1.4.1 https://github.com/rtlsdrblog/rtl-sdr-blog C:\src\rtl-sdr-blog
.\native\android\build-android.ps1 -RtlsdrOnly -RtlsdrSource C:\src\rtl-sdr-blog
```

The app opens it with `RtlSdrDevice.OpenFromFileDescriptor(connection.FileDescriptor, serial, productName)`, after
claiming interface 0 with `force` so a kernel DVB-T driver (if the phone's kernel has one) lets go of the dongle.
The device filter covers Realtek `0x0bda`:`0x2838` and `0x2832`. `librtlsdr.so` is optional in the APK: without
it the probe still works with a HackRF and logs that an RTL-SDR can't be opened.

As with libhackrf, don't call `RtlSdrDevice.OpenFirst()` on Android: with discovery disabled it finds nothing.
