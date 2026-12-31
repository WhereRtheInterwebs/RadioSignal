# Android and the remote probe: what was tried, measured and decided

Work of November 2026 on running the HackRF from a Pixel 9 (Tensor G4, Android 17). The details live in:
- [native/android/README.md](../native/android/README.md): libhackrf patch and NDK build
- [RadioSignalProbe/README.md](../RadioSignalProbe/README.md): the phone app
- [RadioSignal/Remote/README.md](../RadioSignal/Remote/README.md): the probe protocol

## Decisions

| Question | Decision | Why |
|---|---|---|
| Full Android port, phone-only app, or probe? | **Remote probe**: the phone is the radio, the desktop processes, displays and keeps the captures | The desktop has the CPU, the screen and the capture library. The goal is a portable radio, not a second system. |
| What crosses the network? | **The filtered channel (16-bit) plus a wideband spectrum**, never the raw band | Raw is 128 Mbit/s at 8 MSPS; the channel is 16 Mbit/s. Full-quality raw recording over the link is deliberately not offered. |
| Runtime on the phone | **CoreCLR** (experimental in .NET 10; the app targets .NET 11 since 2026-11-13, which builds it without the XA1040 warning; phone measurements were taken on .NET 10) | 2.5–5× faster than Mono for this DSP (table below). |
| Standalone viewing on the phone (no desktop)? | **Not now (plan A)**: probe + store-and-forward outbox + a Desktop view tab that opens the desktop UI | One library, small change. If the desktop is often unreachable, the step up is the oscilloscope page in Blazor Hybrid (Blazor *Server* doesn't run on Android), with phone captures kept as an outbox only. |
| Probe link beyond home Wi-Fi | First choice: **Tailscale** for the stream, Cloudflare for the browser UI and HTTPS uploads. **Superseded (plan A design):** the phone dials out to a WebSocket on the desktop's own HTTPS address, through Cloudflare (Access, passed with the WARP client) or directly on the LAN (self-signed key pinned by QR pairing). | Raw TCP works unchanged over Tailscale. But one address for the UI and the stream, and a phone on cellular that can't accept connections, point to a phone-initiated WebSocket. WARP gets past Access and the edge rate limits. |
| How the phone app shares code | **It references the `RadioSignal` class library** (formerly an x64 exe; its console entry points moved to `RadioSignal.Cli`) | One copy of everything, including the pipeline and captures the outbox will need, and no hand-kept list of linked files. A separate `RadioSignal.Core` split wasn't needed: the whole library builds for Android. |

## What it took to get a HackRF working on Android

1. **USB access.** Android apps can't enumerate USB, and libhackrf 2026.01.3 can't open a device from a file
   descriptor. Fix: `native/android/hackrf-open-by-fd.patch` adds `hackrf_open_by_fd` (via
   `libusb_wrap_sys_device`) and makes the unused `DISABLE_USB_DEVICE_DISCOVERY` option work. Built with NDK
   r29 for arm64; the libraries are 16 KB page aligned for Android 15+.
2. **"App not responding" at 20 MSPS: a GC deadlock.** libhackrf's USB thread blocks every signal, and that
   thread runs our managed RX callback. Mono (and CoreCLR on Linux/Android) pause threads for garbage
   collection by sending a signal, so a GC that started mid-callback waited forever. Found with
   `debuggerd -b` on a debuggable build (the parked threads were in `sigsuspend`; the USB thread in `poll`).
   Fix: the patch blocks only `SIGALRM`, `SIGINT`, `SIGTERM`, `SIGHUP`, `SIGQUIT` and `SIGABRT`.
3. **Throughput.** 10 and 20 MSPS RX at 99.9%, zero host drops, on both runtimes. A single firmware shortfall
   showed up now and then at 20 MSPS while channelizing, so it's worth watching.

## Performance findings

### SIMD
The kernels were AVX2-only (`Vector256`), so phones (128-bit NEON) ran scalar code. `Vector128` paths were
added. On a single phone core, NEON is 4.2× faster than scalar on Mono (3.1× before the accumulator fix
below) and 3.7× on CoreCLR.

### Mono rules (if the phone ever runs Mono again)
- **Span copies are slow:** `Span<T>.CopyTo` ran at ~1.1 GB/s against ~20 GB/s for `Array.Copy` (measured with
  the app's *Copy speeds* button). A span-fed channelizer was 1.7× slower purely from the copy, done on one
  thread while the workers waited. This took many experiments to find: kernel, parallel split, sin/cos,
  pointer stores, alignment, throttling, AOT vs JIT and false sharing were each ruled out, and finally
  copy methods were compared directly. Hot sample paths therefore use arrays (`StreamingChannelizer`'s array
  overload).
- **Loop-carried vector accumulators get spilled:** Mono keeps values in registers only within a basic block,
  so every accumulator carried around a loop is stored and reloaded on each pass (seen in the AOT
  disassembly). The `Vector128` kernels now use one or two accumulators and sum products in temporaries,
  which made the one-core kernel 26% faster on Mono and left desktop speed unchanged.

### Mono vs CoreCLR (Pixel 9, Release builds)

| | Mono | CoreCLR |
|---|---|---|
| Shifted FIR, 1 s of 20 MSPS, all cores | 203 ms | 79 ms |
| Same, one core (NEON kernel) | 482 ms | 179 ms |
| 8-bit → float, 1 s of 20 MSPS | 56 ms | 10 ms |
| Span copy | 1.1 GB/s | 35 GB/s |
| Live RX 20 MSPS + channelizing | 55% of real time | 39% |

On CoreCLR the Mono rules above stop mattering, but they cost nothing to keep.

### Streaming channelizer
`StreamingChannelizer` keeps filter history and mixer phase between calls, so chunked input gives exactly the
one-pass result, with no edges or phase jumps. It shares `DecimatingFirFilter.FilterCentres`. Each call is a
fork/join, so feed it ~50 ms blocks rather than individual USB transfers. Live 20 MSPS channelizing went from
73% of real time (one-shot filter per transfer, Mono) to 55% (streaming, Mono) to 39% (streaming, CoreCLR).

## Bugs found on the way (affecting the desktop too)

- **FIR output phase precision.** `DecimatingFirFilter` rotated its output by `(float)(ω × centre)`. A float
  can't resolve that phase deep into a long buffer, so the error reached ~1 rad by 1 s into a 20 MSPS buffer
  at a few MHz offset, which matters to FSK. It's now double precision, reduced mod 2π;
  `FirDecimator_OutputPhaseStaysAccurateDeepIntoLongBuffers` guards it.
- **8-bit channel erases the noise floor.** A narrow channel's noise sits far below one 8-bit step, which is
  why the probe sends 16-bit (see the probe README). Filtered-channel recordings are still 8-bit, so they have
  the same limitation for weak signals.

## Practical notes

- **Builds:** .NET for Android needs JDK 21 (Visual Studio puts one under `C:\Program Files\Android\openjdk`), because Android
  Studio's JDK 25 is rejected. Build the native libraries once with `native/android/build-android.ps1`.
- **Measure on Release builds only:** a debuggable build ran the DSP about 10× slower.
- **Profiling without root:** the probe app is `profileable`, so
  `adb shell simpleperf record --app com.radiosignal.probe -e cpu-clock --duration 4 -o /data/local/tmp/perf.data`
  works.
- **Thread dumps of a hung app:** build Debug with `-p:EmbedAssembliesIntoApk=true -p:AndroidIncludeDebugSymbols=true`
  (debuggable), then `adb shell debuggerd -b <pid>`. Setting `android:debuggable` by hand in a Release manifest
  breaks .NET Android's native method registration.
- **Wireless adb:** the HackRF takes the phone's USB port, so pair over Wi-Fi (see the probe app README).
