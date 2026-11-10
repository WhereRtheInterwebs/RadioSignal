# RadioSignal Probe Test (Android)

A minimal app for the remote probe. It **serves the phone's HackRF to the desktop**, and it also tests the
phone itself.

## Serve to the desktop (remote probe)

1. Plug the HackRF into the phone and tap **Connect HackRF**, then **Serve to desktop**. The log shows the
   address to use, e.g. `192.168.1.137:5317`.
2. On the desktop, in RadioSignalUI's Home top bar, click **Probe**, enter the phone's address (the port
   defaults to 5317), and press Enter. The radio shows as *HackRF One (probe)*, and the oscilloscope streams
   from it as from a local HackRF.

Only the filtered channel crosses the network. The phone runs the channel filter and decimation the desktop
asks for, and sends the channel as 16-bit I/Q, plus a 512-bin wideband spectrum about 10 times a second.
Measured on a Pixel 9 over home Wi-Fi at 8 MSPS with M=16: **16 Mbit/s instead of 128 Mbit/s raw**, with 0
overruns. Every 2 s while streaming, the app logs the link rate against the raw rate.

Not yet over the probe link: frequency sweep, transmit and hopper following. The desktop falls back for
those: TX goes to loopback, and the sweep reports that the probe has none. The wideband *envelope* (Filter
Envelope off) is necessarily the channel's, because a channel-only link can't carry the whole band. There is
no authentication, so serve only on a network you trust.

## Tests

It answers three questions on the phone itself:

1. **Can the HackRF be opened through Android's USB permission flow?** It uses the patched
   libhackrf's `hackrf_open_by_fd` through `HackRfDevice.OpenFromFileDescriptor`.
2. **Does USB keep up?** *RX 10/20 MSPS* streams for 10 s at 915 MHz and reports:
   - MB/s against the expected rate (sample rate × 2 bytes)
   - host drops (the app fell behind)
   - firmware shortfalls (USB didn't drain the HackRF fast enough)
3. **Does the CPU keep up?**
   - *RX + channel* also runs the probe's shift + FIR + decimate-by-16 on every buffer, and reports what
     share of real time that took.
   - *DSP benchmark* runs the desktop's 1 s / 20 MSPS benchmark, an interleaved A/B of the one-shot filter
     against `StreamingChannelizer` on chunked input, and a single-core scalar vs Vector128 (NEON)
     comparison. It needs no HackRF.
4. **Diagnostics**:
   - The *Soak* buttons run one channelizer variant for ~8 s, so `simpleperf` can sample it on its own. The
     manifest is `profileable`:
     `adb shell simpleperf record --app com.radiosignal.probetest -e cpu-clock --duration 4 -o /data/local/tmp/perf.data`
   - *Copy speeds* compares copy methods. On the Pixel 9, `Array.Copy` runs at ~20 GB/s and every span copy at
     ~1.1 GB/s, so hot sample paths use arrays on Android.

Measure on Release builds only. A debuggable build runs the DSP about 10× slower.

The app compiles `RadioSignal/Hardware/*.cs`, `ComplexF.cs`, `SimdKernels.cs` and `DecimatingFirFilter.cs`
directly. `RadioSignal` itself is an x64-only Windows exe. This project is not in `RadioSignal.sln`, so desktop
builds don't need the Android workload.

## Runtime: CoreCLR (Mono available)

The app builds on **CoreCLR**, which is experimental on Android in .NET 10 (the build warns XA1040). Add
`-p:UseMonoRuntime=true` to get the default Mono runtime instead. Pixel 9, Release builds:

| | Mono | CoreCLR |
|---|---|---|
| Shifted FIR, 1 s of 20 MSPS, all cores | 203 ms | 79 ms |
| Shifted FIR kernel, one core (NEON) | 482 ms | 179 ms |
| 8-bit → float conversion, 1 s of 20 MSPS | 56 ms | 10 ms |
| Span copy of samples | 1.1 GB/s | 35 GB/s |
| Live RX 20 MSPS + channelizing | 55% of real time | 39% of real time |

## Build

```powershell
.\native\android\build-android.ps1 -HackrfSource C:\Users\Mark\Downloads\hackrf-2026.01.3   # once
dotnet build RadioSignalProbeTest -c Release "-p:JavaSdkDirectory=C:\Program Files\Android\openjdk\jdk-21.0.8"
```

.NET for Android 36.1 needs JDK 21. Android Studio's bundled `jbr` is JDK 25, which the build rejects
(XA0030), so point `JavaSdkDirectory` at a JDK 21.

The APK is `bin\Release\net10.0-android\com.radiosignal.probetest-Signed.apk`, signed with the debug key.

## Install

The HackRF takes the phone's only USB port, so use wireless debugging:

1. On the phone: Settings > System > Developer options > **Wireless debugging** > on, then **Pair device with
   pairing code**.
2. `adb pair <ip>:<pairing-port> <code>`, then `adb connect <ip>:<port>`. The connect port is the one shown on
   the Wireless debugging screen itself, not the pairing port.
3. `adb install -r bin\Release\net10.0-android\com.radiosignal.probetest-Signed.apk`

Or copy the APK to the phone and open it (allow installs from that app).

## Use

Plug in the HackRF. Android offers to open **RadioSignal Probe Test**: allow it, and tick *always* if you want.
The app connects on its own. Then tap the tests. To watch the log from the PC:

```powershell
adb logcat -s RSProbe
```
