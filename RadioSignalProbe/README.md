# Radio Signal Probe (Android)

The phone app for the remote probe. It **serves the radio plugged into the phone, a HackRF or an RTL-SDR, to the
desktop**, in the background if needed. It records full-rate captures for the desktop (the outbox), shows the
desktop's UI (the Desktop view tab), and also tests the phone itself.

## Serve to the desktop (remote probe)

1. **Pair once.** On the desktop, open **Probes** > **Add a probe** > **Phone** and say where the phone is:
   - **On this network**: type the phone's IP address and click *Call the phone*. The desktop finds it and shows the code.
   - **Somewhere else**: check the address the phone reaches the desktop at and click *Show pairing code*.

   On the phone, tap **Scan QR code** and point it at the code. Or type the address the page shows (as in the
   browser: `radio.example.com`, or `http://192.168.1.20:5206` for a LAN desktop without TLS), tap **Pair with
   code** and enter the 6 digits. The phone remembers the desktop and shows which one it is.
2. Plug the radio into the phone and tap **Connect** on the Radio card, then **Start probe**. The probe starts by itself
   right after pairing, and runs without a radio too: one plugged in later joins the same link. The phone dials the desktop's `/probe/stream` WebSocket with its device token and keeps
   the link up, redialing if it drops. On the desktop the radio joins the Radio Manager. It becomes the main radio,
   which the oscilloscope streams from as from a local one, when the desktop has no other; otherwise click *Make
   main* there.
3. **Stop probe** ends the link. **Forget this desktop** drops the pairing on the phone, and on the desktop too if
   it can reach it.

**If the desktop revokes the phone** (*Revoke* on the Probes page), the link closes, the phone drops the
pairing, and it says to pair again.

**On the LAN over HTTPS:** with `Probe:LanHttpsUrl` set, the desktop serves its own certificate. The QR code
carries its key, so scanning it is enough. The status line then says *key pinned*. Typing the code instead
works only through a publicly trusted address (it learns the key from the answer), or with **Ignore
certificate trust (unsafe)** on. That accepts any certificate: still encrypted, but not proof it's your
desktop, and the app asks first.

**On the LAN the desktop can dial the phone too.** While the probe runs, the phone also listens on port 5317
for its paired desktop. The desktop dials it once when it starts, when its Probes page opens, and on **Connect** or
**Scan LAN** there, at the LAN address the phone reported. Only the paired desktop gets through: both sides prove they hold the LAN
key from pairing, and the link is encrypted (see `RadioSignal/Remote/ProbeLanSecurity.cs`). While that link
is up, the phone's own dial-out waits, and it dials again when the LAN link ends. The phone also tries the
desktop's LAN HTTPS address before its public one. A phone paired before LAN links needs pairing once more.

**Testing against a desktop on the PC running adb:** run `adb reverse tcp:5306 tcp:5306` and pair with
`http://localhost:5306`. To test pairing without the camera, send a desktop's invite straight to the app:
`adb shell am start -a android.intent.action.VIEW -d "'rsprobe://pair?v=1&a=...&c=...&s=...'"`.

Only the filtered channel crosses the network. The phone runs the channel filter and decimation the desktop
asks for, and sends the channel as 16-bit I/Q, plus a 512-bin wideband spectrum about 10 times a second.
Measured on a Pixel 9 at 8 MSPS with M=16: **16 Mbit/s instead of 128 Mbit/s raw**, with 0 overruns. That's
over TCP on home Wi-Fi, and the same over the WebSocket (12.7%). Every 2 s while streaming, the app logs the
link rate against the raw rate.

For the desktop's **Listening Post**, the phone packs the whole band instead: it splits it with the same channel
bank the desktop uses and sends only the stations the desktop has found, plus the band's power spectrum (see
[Packed band](../RadioSignal/Remote/README.md#packed-band-the-listening-post-over-a-probe)). FM broadcast with
five stations is about 51 Mbit/s instead of 320 Mbit/s raw.

**Transmit:** whatever the desktop transmits (Oscilloscope, Packet Analyzer, Telecommand Studio and Deck) goes
out of the phone's HackRF while it's the desktop's main radio (an RTL-SDR only receives). The desktop sends the samples compressed and ahead of
time; the phone buffers ~375 ms before keying up, so it radiates about half a second after the click. The log
shows *TX started* and *TX done*. Raw-capture replays don't compress, so they need fast Wi-Fi (see the
[probe README](../RadioSignal/Remote/README.md#transmit)).

**Frequency sweep** runs on the phone. The raw firmware blocks would be about 105 Mbit/s, so the phone does the
FFTs and assembles the passes, and sends about 10 updates a second: the display trace, the peak candidates
and each pass's burst events. That's under 1% of the raw bytes, about 1 Mbit/s for a 40 MHz span at FFT 2048.
The desktop draws the burst waterfall from those events. Not yet run on the Pixel.

Hopper detection, tracking and following are local-radio features: the desktop hides them while the phone is its
radio. The wideband *envelope* (Filter Envelope off) is necessarily
the channel's, because a channel-only link can't carry the whole band.

## Desktop view tab

**What it is:** the app has two tabs. **Probe** holds the controls, status and log. **Desktop view** shows the paired
desktop's own UI in a WebView (`DesktopView`), starting at its oscilloscope, at the same address the probe link
uses. The phone draws nothing itself: you see what the desktop makes of the signal the phone is sending, and
can tune, decode and record from there.
- **The page stays loaded** between tab switches. It follows the pairing: it reloads for a new desktop and is
  dropped on *Forget this desktop*.
- **Layout:** the desktop UI lays itself out for the phone's width. Pinch to zoom.
- **Other sites:** links to other sites open in the phone's browser.
- **Back:** goes back through the desktop's pages, then to the Probe tab, then out of the app. On Android 13+
  this uses a back callback, because Android 16 with this target SDK uses predictive back and no longer calls
  `OnBackPressed`.

**Trust works like the link's:**
- **Through Cloudflare:** a publicly trusted certificate passes as usual.
- **On the LAN:** the desktop's self-signed certificate passes only for the desktop's host, and when its key
  matches the pin from pairing (Android 10+), or when *Ignore certificate trust* is on.
- **Anything else** shows the same scan-or-ignore message.
- **Unreachable desktop:** a desktop that can't be reached, or a proxy error (502 when the desktop is down),
  shows a message. Tap it to retry.

**Through Cloudflare Access:** WARP's device posture lets the WebView through like the probe link. If Access
asks to sign in instead, note that Google sign-in refuses to run inside WebViews: use a policy that admits the
WARP device.

**Measured on the Pixel 9,** over the LAN HTTPS endpoint through `adb reverse`:
- The oscilloscope loaded through the pinned key and updated live.
- With the phone streaming, it showed "HackRF One (probe) Connected".
- Back went from View to Probe, then out of the app.

## Outbox

**Full Raw** on the desktop, with this phone as the probe, records the whole band here. The link can't carry
it live: 8 MSPS is 128 Mbit/s. The recording waits in the app's private storage and uploads into the desktop's
Captures when the desktop isn't streaming from the phone. It's deleted here once the desktop has confirmed it.
See the [Outbox section](../RadioSignal/Remote/README.md#outbox-full-rate-recordings) of the probe README.
- **Recording outbox cap (GB)**, under Settings: the most the outbox may hold. Leave it empty for half the free space.
- **The outbox line** shows what's staged and the upload's progress. The notification shows it too, and the
  service stays up until an upload finishes.
- **Uploads also run with the app open and no link,** for recordings staged earlier.

Full rate is 16 MB/s at 8 MSPS (about 1 GB a minute) and 40 MB/s at 20 MSPS. If storage falls behind, the
dropped bytes are counted and shown on the desktop.

**Measured on the Pixel 9** (8 MSPS, LAN HTTPS endpoint through `adb reverse`):
- **Recording:** 23.1 s gave 369,623,040 bytes, exactly 8 MSPS × 2 bytes, with 0 bytes dropped. The live
  channel kept streaming meanwhile (ring 0%, 0 dropped).
- **Upload:** it started once streaming stopped and filed the recording in Captures within about 15 s,
  checked by SHA-256. The phone's copy was then deleted.

## Background streaming

**What keeps it running:** once the probe starts, it keeps going with the screen off or the app's screen
closed.
- **The probe's state lives in the process, not the screen.** `ProbeRuntime` owns the radio, the link and the
  log, and a reopened screen shows them.
- **A foreground service keeps that process alive:** `ProbeService`, of type `connectedDevice` (the radio on
  USB).
- **Its notification** shows the link and has a **Stop** button. On Android 13+ the app asks once to show
  notifications. Without that permission the service still runs, but its notification appears only in Android's
  list of active apps, not the shade.
- **While it runs, it holds three locks:**
  - a partial wake lock, so the CPU keeps channelizing with the screen off
  - a high-performance Wi-Fi lock, so Wi-Fi stays out of power save, which adds latency and cuts throughput
  - a low-latency Wi-Fi lock (Android 10+), which only works with the screen on and the app in front
- **It ends with the probe:** *Stop probe*, the notification's Stop, the desktop revoking the phone, or 5 minutes with
  no radio plugged in.
- **Unplugging the radio** doesn't end the links: the desktop shows the phone connected with no radio, and a radio
  plugged back in carries on. The service sees both even with the screen closed, and the notification counts the 5
  minutes down.
- **Background running**, under Settings, opens Android's own prompt (*Allow*) to exempt the app from battery
  optimization; the first start asks too. You decide there. Without the exemption the probe still ran through a forced Doze in testing, but with it
  Android won't slow the app down.

**Measured on the Pixel 9** (8 MSPS, M = 16, over the LAN HTTPS endpoint through `adb reverse`):

| | Link |
|---|---|
| Screen on | 16.0–16.4 Mbit/s, 0 overruns, 0 dropped |
| Screen off, 60 s | 16.0–16.4 Mbit/s every 2 s (31 reports), desktop ring 0–2%, 0 dropped |
| Forced Doze (`dumpsys deviceidle force-idle`), 60 s | unchanged (30 reports), without the battery exemption |
| Screen recreated (`am start` with clear-task) | unchanged; the new screen shows "Streaming to SEVEN" and the log |

With `adb reverse`, the phone's traffic goes to localhost and travels inside adb's own connection. Doze's
network rules for apps (foreground services are exempt from them) are therefore best confirmed again over
real Wi-Fi or cellular.

## Tests

The tests are in the **Developer** card, hidden until you tap the version under Settings seven times. They answer three
questions on the phone itself, and help with diagnosing the answers:

1. **Can the radio be opened through Android's USB permission flow?** It uses the patched
   libhackrf's `hackrf_open_by_fd` through `HackRfDevice.OpenFromFileDescriptor`, or the patched librtlsdr through
   `RtlSdrDevice.OpenFromFileDescriptor`.
2. **Does USB keep up?** *RX 10/20 MSPS* (HackRF) or *RTL 2.4/3.2 MSPS* streams for 10 s at 915 MHz and reports:
   - MB/s against the expected rate (sample rate × 2 bytes)
   - host drops (the app fell behind)
   - firmware shortfalls (USB didn't drain the HackRF fast enough)
3. **Does the CPU keep up?**
   - *RX + channel* also runs the probe's `StreamingChannelizer` (shift + FIR + decimate by 16, 200 kHz
     channel, 150 kHz offset) on ~50 ms reads, and reports what share of real time that took.
   - *DSP benchmark* runs the desktop's 1 s / 20 MSPS benchmark, an interleaved A/B of the one-shot filter
     against `StreamingChannelizer` on chunked input, and a single-core scalar vs Vector128 (NEON)
     comparison. It needs no HackRF.
4. **Diagnostics**:
   - The *Soak* buttons run one channelizer variant for ~8 s, so `simpleperf` can sample it on its own. The
     manifest is `profileable`:
     `adb shell simpleperf record --app com.radiosignal.probe -e cpu-clock --duration 4 -o /data/local/tmp/perf.data`
   - *Copy speeds* compares copy methods. On the Pixel 9, `Array.Copy` runs at ~20 GB/s and every span copy at
     ~1.1 GB/s, so hot sample paths use arrays on Android.

Measure on Release builds only. A debuggable build runs the DSP about 10× slower.

## Shared code

The app references the **`RadioSignal` class library**, the same one RadioSignalUI uses, so there is one copy of
every piece of code and nothing to keep in sync by hand. What the phone uses today:

| From `RadioSignal/` | Role on the phone |
|---|---|
| `Hardware/` (HackRF and RTL-SDR devices and streams, their library bindings, ring buffer, `IRadioDevice`) | drives the radio |
| `Dsp/` (`StreamingChannelizer`, `DecimatingFirFilter`, `SimdKernels`, `FftProcessor`, ...) | channelizer and wideband spectrum |
| `ListeningPost/`, `Adsb/` | demodulating stations and decoding aircraft on the phone |
| `Remote/` (`ProbeSession`, `ProbeUplink`, `ProbeServer`, `ProbeOutbox`, ...) | the probe link and the outbox (the desktop side is `RemoteProbeRadio.cs`) |

The rest of the library (pipeline, captures, decoders) is there but unused. Keep the library platform-neutral: AnyCPU, and any OS-specific call behind an
`OperatingSystem` check (as `RadioPipeline` does for the Windows timer resolution). The library's console entry
points (`--benchmark`, `--self-test`) moved to `RadioSignal.Cli`. The Windows DLLs (`hackrf.dll`, `rtlsdr.dll`, `libusb-1.0.dll`, `pthreadVC3.dll`) are
for desktop outputs only. The APK carries the Android `.so` builds from `native/android`. The app sees the
library's internals (`InternalsVisibleTo`) for its diagnostics and kernel benchmarks.

This project is in `RadioSignal.sln`, so building the solution needs the Android workload (Visual Studio's
Android / .NET MAUI workload, or `dotnet workload install android`). The tests and the desktop projects build on
their own without it. See
[RadioSignal/Remote/README.md](../RadioSignal/Remote/README.md) for the probe protocol and
[docs/android-probe-notes.md](../docs/android-probe-notes.md) for what was tried, measured and decided.

## Runtime: CoreCLR (Mono available)

The app targets .NET 11 and builds on **CoreCLR** (experimental on Android in .NET 10, with warning XA1040; the
build no longer warns on .NET 11). Add
`-p:UseMonoRuntime=true` to get the default Mono runtime instead. Pixel 9, Release builds:

| | Mono | CoreCLR |
|---|---|---|
| Shifted FIR, 1 s of 20 MSPS, all cores | 203 ms | 79 ms |
| Shifted FIR kernel, one core (NEON) | 482 ms | 179 ms |
| 8-bit → float conversion, 1 s of 20 MSPS | 56 ms | 10 ms |
| Span copy of samples | 1.1 GB/s | 35 GB/s |
| Live RX 20 MSPS + channelizing | 55% of real time | 39% of real time |

**Re-measured on .NET 11** (2026-11-13, Pixel 9, Android 17, Release, CoreCLR):

| | .NET 10 | .NET 11 |
|---|---|---|
| Shifted FIR, 1 s of 20 MSPS, all cores | 79 ms | 81 ms |
| Shifted FIR kernel, one core (NEON) | 179 ms | 178 ms |
| 8-bit → float conversion, 1 s of 20 MSPS | 10 ms | 6.7 ms |
| Span copy of samples | 35 GB/s | 37 GB/s |
| RX 10 / 20 MSPS | 99.9%, 0 drops | 99.9%, 0 drops, 0 shortfalls |
| Live RX 20 MSPS + channelizing | 39% of real time | 37% of real time |
| Live RX 10 MSPS + channelizing | — | 27% of real time |
| Live RX 20 MSPS, Listening Post packed band, 5 stations | — | 60% of real time, 50.5 Mbit/s link |
| Live RX 20 MSPS, Listening Post packed band, 25 stations | — | 70% of real time, 249 Mbit/s link |

The packed band (*RX 20 + packed* buttons) costs mostly its forward FFT. Each station adds only about half a
percent. *Packed benchmark* splits the cost on 1 s of 20 MSPS with no radio: conversion 10 ms, bank 192 ms with no
channels, 199 ms with 5, 302 ms with 25, and encoding 6–27 ms. Live it takes about 2.7 times as long. That's the
same ratio as the channelizer (81 ms benchmarked, 37% live), so it's most likely the cores and clock the phone
gives a streaming thread, not the work itself.

Spreading the bank over the cores was tried and was slower on the Pixel. Each 4096-point transform takes about
21 µs, too little to hand to another core. With 25 channels, spreading them over the cores took 390–435 ms against
about 300 ms on one core. On a Raspberry Pi 3 it is the other way round: spreading is ~3× faster. So the packer now
picks per machine (`BandPacker.PickParallelism`): it times a run of blocks on one core, then a run spread over
2 pieces per core, keeps spreading only if it takes at most 80% of one core's time, and times both again when the
channels change and about once a minute. *Packed benchmark* now prints one core, spread and the pick for each line.

**2026-12-18, Pixel 9 with the RTL-SDR** (raw logs:
[docs/benchmarks/pixel9-2026-12-18-parallel-split.txt](../docs/benchmarks/pixel9-2026-12-18-parallel-split.txt)).
Before the change, live packed band at 2.4 MSPS: 37–39% of real time with 5 stations, 39–41% with 10; *Packed
benchmark* bank 18 / 32 / 101 ms (0 / 5 / 25 ch) at 2.4 MSPS, 178–181 / 204–205 / 305–306 ms at 20 MSPS. A first
version that timed the two ways call by call often picked spreading on the Pixel when one core was ~2× faster
(0 channels at 2.4 MSPS: 34 ms against 18), because a one-core call right after a spread one ran slow. Runs of each
way fixed most of it. The final version:

| Pixel 9, RTL-SDR | One core (before) | Picked per machine (now) |
|---|---|---|
| Live packed band at 2.4 MSPS, 5 stations | 37–39% of real time | 27.5–37% (spread twice, one core once) |
| Live packed band at 2.4 MSPS, 10 stations | 39–41% | 35.6–41% (spread twice, one core once) |
| *Packed benchmark* bank, 2.4 MSPS, 0 / 5 / 25 ch | 18 / 32 / 101 ms | 20–35 / 33–34 / 74–101 ms |
| *Packed benchmark* bank, 20 MSPS, 0 / 5 / 25 ch | 178–181 / 204–205 / 305–306 ms | 98–189 / 103–105 / 133–137 ms |

So the Pixel is no slower, and at 20 MSPS it is often faster: spread over 16 pieces the bank sometimes takes half
as long as on one core, sometimes longer (94–262 ms between runs, the phone's clocks), and the pick follows. One
of 12 benchmark picks went the wrong way (0 channels at 2.4 MSPS: 35 ms against 15).

### RTL-SDR beside the HackRF

**Measured 2026-12-17**: Pixel 9, Android 17, .NET 11.0.1 Release, CoreCLR, screen on, probe stopped, phone on
wireless adb. The radio is a Nooelec NESDR SMArt v5 (R820T tuner, librtlsdr = rtl-sdr-blog 1.4.1 opened by fd). The
same tests as above: 10 s per run, 915 MHz for RX and channelizing, 98 MHz for the packed band. Ranges are over 2–3
runs. The packed bank is sized for ~5 kHz bins, as the Listening Post sizes an FM band: 4096 points at 20 MSPS and
1024 at 2.4 MSPS.

| | HackRF One (from above) | NESDR SMArt v5 |
|---|---|---|
| Opened by fd | yes | yes, in ~1.2 s |
| Highest rate tested | 20 MSPS | 3.2 MSPS (2.4 is the stable limit) |
| RX throughput | 99.9% at 10 and 20 MSPS, 0 drops, 0 shortfalls | 99.7–99.8% at 2.4, 2.88 and 3.2 MSPS, 0 drops |
| Live RX + channelizing (200 kHz channel) | 37% at 20 MSPS, 27% at 10 MSPS (M=16) | 10–11.5% at 2.4 MSPS, 13% at 3.2 MSPS (M=8) |
| Live packed band, 5 stations | 60% at 20 MSPS, 50.5 Mbit/s link | 36–37% at 2.4 MSPS, 48 Mbit/s link |
| Live packed band, 10 stations | — | 39% at 2.4 MSPS, 96 Mbit/s link |
| Live packed band, 25 stations | 70% at 20 MSPS, 249 Mbit/s link | — (2 MHz of band holds ~10 stations) |
| *Packed benchmark*, no radio, per 1 s of signal | conversion 17 ms, bank 186 / 201 / 294 ms (0 / 5 / 25 ch), encode 69–77 ms (re-run today) | conversion 2 ms, bank 17 / 33 / 112 ms, encode 16–77 ms |

What it shows:

- **USB is not a constraint.** 2.4 MSPS is only 4.8 MB/s, and the ring never rose above 0%. At 3.2 MSPS every byte
  arrived too. The RTL2832 can lose samples inside the dongle above 2.4 MSPS, which a byte count can't see, so the
  probe still offers 2.4 as the stable rate.
- **The live share of real time doesn't scale down with the sample rate.** At 2.4 MSPS the work is ~8× smaller
  than at 20 MSPS. The no-radio benchmark agrees: ~51 ms per second of signal for 5 stations. But live it takes
  36%, about 7× the benchmark, against ~2.7× for the HackRF. The channelizer does the same: ~1% expected from the
  20 MSPS benchmark, 10% live. Most likely, with so little to do, the phone runs the streaming thread on its slower cores and
  clocks, and a ~50 ms burst of work is mostly ramp-up. So read the RTL-SDR percentages as a light load on a
  slow core, not as headroom used up. Absolute phone load is the better number to watch (`adb logcat -s RSProbe`
  "Pump over 5 s" lines while the probe streams).
- **The link is sized by stations, not by the band.** Each 200 kHz station goes out as ~300 kHz of samples
  (~9.6 Mbit/s, the same at either radio's rate), so 5 stations already need more than the raw 2.4 MSPS band (38 Mbit/s as 8-bit I/Q).

The same tests on a Raspberry Pi 3 B, with both radios, are in the
[probe host's README](../RadioSignalProbe.Host/README.md#benchmarks-raspberry-pi-3-b). The test code is shared
(`RadioSignal/Diagnostics/ProbeBenchmarks.cs`), and the Pi runs it with `radiosignal-probe bench`.

The RTL-SDR has its own buttons in the Developer card (*RTL 2.4 MSPS*, *RTL 3.2 MSPS*, *RTL 2.4 + channel*,
*RTL 2.4 + packed 5*). All the RX tests now use whichever radio is connected. Over adb, with the probe stopped:

```powershell
adb shell am start -n com.radiosignal.probe/crc64e62c811f35a00627.MainActivity --es devtool rx --ef rate 2.4 --ez channel true
adb shell am start -n com.radiosignal.probe/crc64e62c811f35a00627.MainActivity --es devtool packed --ef rate 2.4 --ei channels 5
adb shell am start -n com.radiosignal.probe/crc64e62c811f35a00627.MainActivity --es devtool packedbench --ef rate 2.4
adb logcat -s RSProbe
```

## Build

```powershell
.\native\android\build-android.ps1 -HackrfSource C:\Users\Mark\Downloads\hackrf-2026.01.3   # once
dotnet build RadioSignalProbe -c Release
```

Or in Visual Studio: pick **RadioSignalProbe** as the startup project, the phone in the device list (connected
over wireless adb, see [Install](#install)), and run. Build Solution builds the APK too; untick
RadioSignalProbe in Configuration Manager if that's too slow while working on the desktop.

- **JDK 21:** .NET for Android (the .NET 11 workload, 37.2) needs it. Android Studio's bundled `jbr` is JDK 25,
  which the build rejects (XA0030). The project uses `C:\Program Files\Android\openjdk\jdk-21.0.8` when it is there.
  For another JDK 21, pass `-p:JavaSdkDirectory=...`.
- **Worktrees:** the `.so` files are build outputs, so a fresh worktree has none. Build them there, or pass the
  main checkout's: `-p:NativeLibDir=<checkout>\native\android\out\arm64-v8a\`.

The APK is `bin\Release\net11.0-android\com.radiosignal.probe-Signed.apk`, signed with the debug key.

## Release

The app has its own version, `<ApplicationDisplayVersion>` in `RadioSignalProbe.csproj` (major.minor.patch, minor and
patch below 100). Bump it when the app changes. A push to the default branch with a version that has no release yet
publishes `android-probe-v<version>` with the signed APK (`.github/workflows/android-probe-release.yml`). Pull requests
that touch the app get an APK too, signed with a debug key, in the run's artifacts.

**The signing key, once.** Android only installs an update signed with the same key as the installed app, so keep the
file and its password backed up: without them, everyone has to uninstall to get the next version.

```powershell
& (Get-Item 'C:\Program Files\Android\openjdk\jdk-21*\bin\keytool.exe' | Select-Object -Last 1) -genkeypair -keystore "$HOME\radiosignal-probe.keystore" -storetype PKCS12 -alias radiosignal-probe -keyalg RSA -keysize 4096 -validity 10000 -dname "CN=Radio Signal Probe"
[Convert]::ToBase64String([IO.File]::ReadAllBytes("$HOME\radiosignal-probe.keystore")) | Set-Clipboard
```

`keytool` asks for a password. In the GitHub repository, under Settings > Secrets and variables > Actions, add:

- `ANDROID_KEYSTORE_BASE64`: what the second command put on the clipboard
- `ANDROID_KEYSTORE_PASSWORD`: the password

**From a debug build to a release:** the keys differ, so uninstall the app first, then pair again.

**Native libraries:** the workflow takes them from the `native-android` release it names, checked by SHA-256. After
pushing a new `native-android` tag, update `NATIVE_TAG` and `NATIVE_SHA256` there.

## Install

The radio takes the phone's only USB port, so use wireless debugging:

1. On the phone: Settings > System > Developer options > **Wireless debugging** > on, then **Pair device with
   pairing code**.
2. `adb pair <ip>:<pairing-port> <code>`, then `adb connect <ip>:<port>`. The connect port is the one shown on
   the Wireless debugging screen itself, not the pairing port.
3. `adb install -r bin\Release\net11.0-android\com.radiosignal.probe-Signed.apk`

Or copy the APK to the phone and open it (allow installs from that app).

## Use

Plug in the radio. Android offers to open **Radio Signal Probe**: allow it, and tick *always* if you want.
The app opens the radio on its own. Then tap **Start probe**, or the tests in the Developer card (see [Tests](#tests)). To watch the log from the PC:

```powershell
adb logcat -s RSProbe
```
