# Third-party notices

RadioSignal itself is licensed under the GNU General Public License, version 3 or later: see [`LICENSE`](LICENSE). It
includes or loads the third-party components below, each under its own license. Full license texts are in [`licenses/`](licenses/) or next to the
component, as noted.

## Native libraries shipped as binaries

| Component | Version | License | Where | Source |
|---|---|---|---|---|
| libhackrf | 2026.01.3 | BSD-3-Clause | `RadioSignal/hackrf.dll`; Android `libhackrf.so` (patched, see below) | https://github.com/greatscottgadgets/hackrf |
| libusb | 1.0.30 (Windows DLL), 1.0.29 (Android build) | LGPL-2.1-or-later | `RadioSignal/libusb-1.0.dll`; Android `libusb1.0.so` | https://github.com/libusb/libusb |
| pthreads4w (`pthreadVC3.dll`) | 3.0.0 | Apache-2.0 | `RadioSignal/pthreadVC3.dll` | https://sourceforge.net/projects/pthreads4w/ |
| librtlsdr (rtl-sdr-blog fork) | V1.4.1 | GPL-2.0-or-later | `RadioSignal/rtlsdr.dll` (libusb linked in statically); Android `librtlsdr.so` (patched, see below) | https://github.com/rtlsdrblog/rtl-sdr-blog |
| libopus | 1.5.2 | BSD-3-Clause | Android `libopus.so` (built from the xiph.org release, unmodified) | https://opus-codec.org/ |
| LAME MP3 encoder | via NAudio.Lame 2.1.0 | LGPL-2.0-or-later | native encoder DLLs in the NuGet package, copied at build | https://lame.sourceforge.io/ |

License texts: [libhackrf](licenses/libhackrf-BSD-3-Clause.txt), [libusb](licenses/libusb-LGPL-2.1.txt),
[pthreads4w](licenses/pthreads4w-Apache-2.0.txt) ([notice](licenses/pthreads4w-NOTICE.txt)), [LAME](licenses/lame-LGPL-2.0.txt), [libopus](licenses/libopus-BSD-3-Clause.txt),
[librtlsdr](licenses/librtlsdr-GPL-2.0.txt).

### Modified libhackrf (Android)

The Android `libhackrf.so` is built from HackRF 2026.01.3 with
[`native/android/hackrf-open-by-fd.patch`](native/android/hackrf-open-by-fd.patch) applied, via
[`native/android/build-android.ps1`](native/android/build-android.ps1). The patch is released under the same
BSD-3-Clause terms as libhackrf. It is a modified version, not the upstream release; the library reports itself as
`2026.01.3+android-fd`.

### Modified librtlsdr (Android)

The Android `librtlsdr.so` is built from rtl-sdr-blog V1.4.1 with
[`native/android/rtlsdr-open-by-fd.patch`](native/android/rtlsdr-open-by-fd.patch) applied (it adds
`rtlsdr_open_by_fd`), via [`native/android/build-android.ps1`](native/android/build-android.ps1). The patch is
released under the same GPL-2.0-or-later terms as librtlsdr; the corresponding source is that release plus the
patch. The Windows `rtlsdr.dll` is the unmodified binary from the V1.4.1 release.

### Replacing the LGPL libraries (libusb, LAME)

libusb and LAME are LGPL. RadioSignal loads them dynamically as separate files, unmodified, so you can replace
them with your own build of the same library:

- Windows: replace `libusb-1.0.dll` next to the executable.
- Android: replace `libusb1.0.so` in the APK's `lib/<abi>/` folder, then re-sign the APK.

Corresponding source for the libusb binaries is the upstream release for the version in the table above
(https://github.com/libusb/libusb/releases). libusb is not modified. The Android build script downloads the
1.0.29 tarball and verifies its hash.

## NuGet packages (managed code, restored at build)

| Package | License |
|---|---|
| MathNet.Numerics 5.0.0, MathNet.Filtering 0.7.0 | MIT — [text](licenses/MathNet-MIT.txt) |
| NAudio.WinMM 2.3.0, NAudio.Lame 2.1.0 (wrapper) | MIT — [text](licenses/NAudio-MIT.txt) |
| NLayer 3.0.1 (managed MP3 decoder) | MIT |
| QRCoder 1.6.0 | MIT — [text](licenses/QRCoder-MIT.txt) |
| Concentus 2.2.3 (managed Opus codec: the probe codes stations' audio, the desktop decodes it) | BSD-3-Clause — [text](licenses/Concentus-BSD-3-Clause.txt) |
| Microsoft.Data.Sqlite 10.0.14 | MIT (Microsoft) |
| MQTTnet 5.2.0.1603 (Telemetry Hub publishes to an MQTT broker with it) | MIT — [text](licenses/MQTTnet-MIT.txt) |
| Microsoft.Web.WebView2 1.0.4314.35 | BSD-3-Clause (Microsoft) — [text](licenses/WebView2-BSD-3-Clause.txt) |
| ZXing.Net 0.16.11 (the Android probe reads pairing QR codes with it) | Apache-2.0 — [text](licenses/ZXing.Net-Apache-2.0.txt) |
| Tmds.DBus.Protocol 0.95.2 (the Linux probe: Bluetooth and Wi-Fi setup) | MIT — [text](licenses/Tmds.DBus-MIT.txt) |
| .NET runtime and Microsoft.Extensions / System packages (included in self-contained builds, such as the probe downloads) | MIT — [text](licenses/dotnet-MIT.txt), [its own third-party notices](licenses/dotnet-THIRD-PARTY-NOTICES.txt) |

Test-only packages (xunit, coverlet, Microsoft.NET.Test.Sdk, MQTTnet.Server) are not shipped.

## Web assets bundled in `RadioSignalUI/wwwroot`

| Asset | License | Notes |
|---|---|---|
| Leaflet | BSD-2-Clause | [`wwwroot/lib/leaflet/LICENSE`](RadioSignalUI/wwwroot/lib/leaflet/LICENSE) |
| RNNoise (WebAssembly build) | BSD-3-Clause (RNNoise) and Apache-2.0 (WASM wrapper) | [`wwwroot/lib/rnnoise/LICENSE`](RadioSignalUI/wwwroot/lib/rnnoise/LICENSE). RNNoise is Copyright (c) 2017 Jean-Marc Valin, Mozilla, Xiph.Org Foundation and Jitsi. Add its BSD-3 text here if the build you vendored does not carry it. |
| Bootstrap 5.1.0 CSS | MIT | Copyright 2011-2021 The Bootstrap Authors |
| Bootstrap Icons | MIT | loaded from a CDN at run time, not redistributed |

## Data fetched at run time (not redistributed in this repository)

The app downloads or queries these on the user's machine; their terms apply to that use, and none of the data is
committed here.

| Source | Used for | Terms |
|---|---|---|
| OpenStreetMap tiles (`tile.openstreetmap.org`) | Map backgrounds, cached locally after first view | ODbL data, with required attribution "© OpenStreetMap contributors". Subject to the OSM tile usage policy (see the checklist below). |
| FAA Releasable Aircraft Registry | Aircraft owner and type | US government public data |
| FCC ULS database | Licensee lookups | US government public data |
| FCC AM, FM and TV queries (`transition.fcc.gov`) | Broadcast stations near a place | US government public data |
| FAA airport frequencies (`nfdc.faa.gov`) | Airport and air traffic frequencies | US government public data |
| OpenSky Network aircraft database | Aircraft type codes | OpenSky data terms; check them before redistributing any copy |
| hexdb.io, adsbdb.com, Planespotters.net | Aircraft, route, airport and photo lookups | Per-service terms; photos belong to their photographers and must be credited and linked back |

## Things to re-check before a public release

- librtlsdr is GPL-2.0-or-later. RadioSignal's GPL-3.0-or-later license is compatible with it, but every release that
  includes `rtlsdr.dll` or `librtlsdr.so` must come with the license texts and access to the exact matching source: this
  repository at the release's tag, and librtlsdr's source (with the patch, for Android).
- The app fetches tiles from `tile.openstreetmap.org` as they are viewed and caches them locally. That is
  allowed by the OSM tile usage policy as long as it sends a valid identifying User-Agent, honours cache headers,
  shows the attribution, and never bulk-pre-downloads. Check those four points; for wider public use, move to a
  tile provider you have an agreement with.
- If any of the downloaded data above is ever bundled into the repository or a release, add its license and
  attribution here.
