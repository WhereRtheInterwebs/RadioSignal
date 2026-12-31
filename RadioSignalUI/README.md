# RadioSignalUI

The app itself: a Blazor Server site (.NET 10) that drives the radios on this computer, and on any paired
[probes](../RadioSignalProbe.Host/README.md), and shows them in a browser. The radio drivers, signal processing and
decoding are in the [`RadioSignal`](../RadioSignal/README.md) library. This project is the pages, and the services that
keep working when no page is open.

![The Oscilloscope](Screenshots/RF%20Oscilloscope%20%26%20Decoder.png)

## Run

```powershell
dotnet run --project RadioSignalUI --launch-profile http
```

Then open <http://localhost:5206>. It opens every HackRF and RTL-SDR it finds. With none plugged in it still starts, and
the Oscilloscope can work on simulated signals.

| Profile | Address | Opens |
|---|---|---|
| `http` | `http://localhost:5206` | the browser |
| `https` | `https://localhost:7028` and `http://localhost:5206` | the browser |
| `app` | `http://localhost:5206` | a Chrome or Edge window with no tabs or address bar |
| `claude`, `claude-app` | `http://localhost:5306` | nothing, or an app window; for a second copy beside your own |

[`RadioSignalDesktop`](../RadioSignalDesktop/README.md) shows the same site in a Windows app window.

**Radio drivers.** On Windows the DLLs are included, but each radio needs the WinUSB driver (install it with Zadig). On
Linux, install `libhackrf0` and `rtl-sdr`; saving MP3s also needs `libmp3lame0`.

**There is no sign-in.** Anyone who can reach the address can use everything, transmitting included. The profiles listen on
this computer only. To reach it from elsewhere, put something that checks who is asking in front of it, such as a VPN or
an access proxy.

## Pages

| Page | Address | What it does |
|---|---|---|
| RF Oscilloscope & Decoder | `/oscilloscope` | Live spectrum, waveform and packet decoding; frequency sweeps, recording and replay |
| Packet Analyzer | `/packet-analyzer` | Takes packets apart field by field, compares signals, and edits protocols |
| Telecommand Studio | `/telecommand` | Builds virtual remotes and transmits from them |
| Telecommand Deck | `/telecommand-deck` | The remotes as a control surface, for touch, keyboard or controller |
| Listening Post | `/listening-post` | Finds every station in a band and plays any of them |
| Sky Watch | `/sky-watch` | Live map of the aircraft around you, with a log to go back through |
| Telemetry Hub | `/telemetry-hub` | Logs weather stations, remotes and other digital packets unattended; webhooks and MQTT |
| Frequency Directory | `/frequency-directory` | What a frequency is for and who is licensed on it nearby (US) |
| RF Calculator | `/rf-calculator` | Antennas, path loss, horizon, and signal through a floor plan |
| Radio Manager | `/radios` | Every radio, what is using it, and its name, antenna, pinning and correction |
| Probes | `/probes` | Adds and updates remote probes |
| Capture Vault | `/capture-vault` | Saved recordings and files, with earlier versions |

## Settings

Everything here is optional. Set them in `appsettings.json`, as environment variables (`Probe__LanHttpsUrl`), or on the
command line:

```powershell
dotnet run --project RadioSignalUI --launch-profile http -- --Radios:OpenAllAtStartup=false
```

| Setting | Default | What it does |
|---|---|---|
| `Radios:OpenAllAtStartup` | `true` | `false` opens only the main radio, leaving the others for other programs |
| `Radios:ProfilesFile` | `radios.json` | Where each radio's name, antenna, pinning and correction are kept |
| `SavedWork:Directory` | the data folder | Where captures, recordings, remotes, devices, floor plans and protocols are kept |
| `AppWindow` | `false` | Opens the site in an app window at startup |
| `AppWindow:Browser` | Chrome, then Edge | The browser for that window |
| `TelemetryHub:Simulate` | `false` | Runs Telemetry Hub on made-up packets, with a log of its own |
| `TelemetryHub:DataDirectory` | the data folder | Where Telemetry Hub keeps its settings and log |
| `SkyWatch:LogFile` | `sky-watch.db` | Sky Watch's log |
| `FrequencyInfo:DataDirectory` | `fcc` | FCC and FAA files for the Frequency Directory |
| `AircraftInfo:DataDirectory` | `aircraft` | Aircraft registry and lookups for Sky Watch |
| `MapTiles:DataDirectory` | `map-tiles` | Map tiles kept for offline use |
| `MapTiles:Contact` | this repository's address | Contact given to OpenStreetMap when fetching tiles |

For probes:

| Setting | Default | What it does |
|---|---|---|
| `Probe:ScanLanAtStartup` | `true` | Calls paired probes on the LAN once at startup |
| `Probe:DevicesFile` | `probe-devices.json` | The paired probes |
| `Probe:LanHttpsUrl` | off | An HTTPS address for phones on the LAN, such as `https://*:7443`, with this desktop's own certificate |
| `Probe:TlsCertificateFile` | `probe-tls.pfx` | That certificate, made on first use |
| `Probe:CheckReleases` | `true` | Looks for new probe software on GitHub |
| `Probe:ReleaseRepo` | `WhereRtheInterwebs/RadioSignal` | The repository to look in; empty turns it off |
| `Probe:ReleaseApi` | GitHub's API | The API address to ask |
| `Probe:ReleaseFolder` | `probe-releases` | Downloaded probe software |
| `Probe:UpdateFolder` | `publish\probe-update` in a checkout, else `probe-update` | Probe software you built yourself |
| `Probe:UpdateKeyFile` | `probe-update-key.pem` | The key that signs probe updates |

## Where your data is

Everything is in **`%LOCALAPPDATA%\RadioSignal`** (`~/.local/share/RadioSignal` on Linux), shared by every build and worktree
on the computer:

- **Your work:** `Captures`, `Audio Library` (Listening Post recordings), `Remotes` and `Devices` (from the Telecommand
  Studio), `FloorPlans`, and `Protocols` (your protocol edits and their history). `SavedWork:Directory` moves these.
- **Settings, logs, pairings and downloaded data:** the files and folders named in the tables above.

## How it's put together

| Folder | What's in it |
|---|---|
| `Components/Pages` | One component per page |
| `Components/<page name>` | The parts of the larger pages |
| `Services` | What outlives a page: receivers, logs, probe links, webhooks, lookups |
| `wwwroot/js` | Canvas drawing, audio playback, maps and Web Bluetooth |

- [`Program.cs`](Program.cs) registers every service, does the startup work, and maps the addresses that aren't pages.
- Receivers (`ListeningPostHub`, `AdsbService`, `TelemetryHubService`) are singletons, shared by every open page. Most of
  the state behind a page being edited is scoped to its browser tab.
- Tools ask `RadioScheduler` for a radio rather than opening one, so several can run at once. See
  [Several radios at once](../docs/multi-radio-architecture.md).
- Probes connect to the same address as the pages. See the [probe protocol](../RadioSignal/Remote/README.md).
- [Telemetry Hub's design](../docs/telemetry-hub-design.md) has its own document.
