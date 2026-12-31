# RadioSignal (library)

Everything under the user interface: radio drivers, signal processing, decoding, transmitting, captures and the probe
link. [`RadioSignalUI`](../RadioSignalUI/README.md), both probes ([Android](../RadioSignalProbe/README.md),
[Windows and Linux](../RadioSignalProbe.Host/README.md)), `RadioSignal.Cli` and the tests all reference this one copy.

## Folders

| Folder | What's in it |
|---|---|
| `Hardware` | `IRadioDevice` and its HackRF and RTL-SDR drivers, the native library bindings, and the ring buffer samples arrive in |
| `Radios` | Several radios at once: `RadioRegistry` (what is open), `RadioScheduler` (who gets which), `RadioPipelines` (one pipeline each), saved profiles, calibration |
| `Dsp` | Filters, FFTs, channelizers, FM and narrowband demodulators, RDS, the envelope slicer, frequency-hopping analysis |
| `Protocols` | Decoding packets, taking them apart, checksums, and the saved protocols with their history |
| `Transmit` | Timings to samples, mixing transmissions, and where they go: a radio, a loopback or a simulated clock |
| `Capture` | Recordings on disk and their details, replay, and synthesized test bursts |
| `ListeningPost` | Finding and demodulating every station in a band |
| `Adsb` | Aircraft: Mode S and ADS-B on 1090 MHz, UAT on 978 MHz, tracking, and a simulator |
| `TelemetryHub` | Finding and decoding packets on many channels unattended |
| `Remote` | The probe link, both ends: pairing, encryption, updates. It has [its own README](Remote/README.md) |
| `Diagnostics` | The benchmarks both probes run |
| `Models` | Chart data |

[`RadioPipeline`](RadioPipeline.cs) ties these together for one radio: it tunes, receives, sweeps, decodes and transmits.
Most tools work through it. [`SavedWork`](SavedWork.cs) says where the user's own files go; never save beside the program.

## Rules

- **Keep it platform-neutral.** It targets `net10.0` and runs on Windows, Linux and Android. Put anything specific to one
  behind an `OperatingSystem` check.
- **Ask for radios, don't open them.** Tools go through `RadioScheduler`, so that a more urgent one can take over and the
  others resume. See [Several radios at once](../docs/multi-radio-architecture.md).
- **It is always optimized, in Debug too** (`<Optimize>true</Optimize>`). Unoptimized loops run about 3–5 times slower and
  lose samples at 20 MSPS. The cost is that stepping through this project in a debugger is less exact.
- **A change here can mean a new probe version.** Both probes include this library, `Remote` and `Hardware` above all.
  See [Versions](../RadioSignalProbe.Host/README.md#versions).

## Adding things

**A radio:** implement [`IRadioDevice`](Hardware/IRadioDevice.cs), describe what it can do with `RadioCapabilities`, and
open it in `RadioPipelines.OpenLocalRadios`.

**A protocol:** the easy way is the Packet Analyzer, which saves it with a history. The ones that ship are in
`Protocols/protocols.json`. `protocols.json` beside the project file is a copy of it, there so that the default protocols
are backed up in GitHub; keep the two the same. A user's edited protocol, which has a higher version, wins over the shipped
one, so raise the version of a shipped protocol to replace edits.

## Native libraries

| Platform | HackRF and RTL-SDR libraries |
|---|---|
| Windows (x64) | Included here: `hackrf.dll`, `rtlsdr.dll`, `libusb-1.0.dll`, `pthreadVC3.dll`, copied beside the program |
| Linux | From the distribution: `libhackrf0` and `rtl-sdr` |
| Android | Built from source with patches: [`native/android`](../native/android/README.md) |

Their licences are in [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md).

## Test and benchmark

```powershell
dotnet test RadioSignal.Tests
```

```powershell
dotnet run -c Release --project RadioSignal.Cli -- --self-test
```

[`RadioSignal.Cli`](../RadioSignal.Cli/README.md) also takes `--benchmark` (one oscilloscope frame) and `--benchmark-channel-bank` (the Listening Post's
channel splitter).
