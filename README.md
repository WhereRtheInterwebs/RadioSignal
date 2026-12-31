# RadioSignal

Software-defined radio tools for hobbyists, for HackRF and RTL-SDR radios. The app runs on your PC and opens in a
browser or its own window. It can also use radios attached to remote probes: an Android phone, a Raspberry Pi, or
another PC.

| Project | What it is |
|---|---|
| [`RadioSignalUI`](RadioSignalUI) | The app: oscilloscope, packet analyzer, listening post, aircraft tracking and more |
| [`RadioSignalDesktop`](RadioSignalDesktop) | Windows app window for it |
| [`RadioSignal`](RadioSignal) | The library underneath: radio drivers, signal processing and decoding |
| [`RadioSignalProbe`](RadioSignalProbe/README.md) | Probe app for Android |
| [`RadioSignalProbe.Host`](RadioSignalProbe.Host/README.md) | Probe service for Raspberry Pi, Linux and Windows |

To run it from source, with the .NET 10 SDK:

```powershell
dotnet run --project RadioSignalUI --launch-profile http
```

## License

Copyright (C) 2026 WhereRtheInterwebs

RadioSignal is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later
version (`GPL-3.0-or-later`).

It is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See [LICENSE](LICENSE) for the full terms.

The third-party components it includes or loads keep their own licenses, listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
