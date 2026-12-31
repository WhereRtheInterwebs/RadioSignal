# RadioSignal.Cli

A small console program for checking and timing the [`RadioSignal`](../RadioSignal/README.md) library without the web
app. It is a developer tool: to use a radio, run [`RadioSignalUI`](../RadioSignalUI/README.md).

It never transmits, and works on signals it makes up itself, so no radio is needed. With no option it only prints its usage.

## Run it

```powershell
dotnet run -c Release --project RadioSignal.Cli -- --self-test
```

| Option | What it does |
|---|---|
| `--self-test` | Makes up signals (CAME, Princeton, Nice FLO, EV1527 and plain noise), decodes them, and tries saving, loading and replaying captures |
| `--benchmark` | Times the Oscilloscope's processing of one capture, at decimation 16 and 1 |
| `--benchmark-channel-bank` | Times the Listening Post: splitting a 20 MSPS band into channels, and the whole engine with 10, 40 and 100 stations |

Use `-c Release` for the benchmarks.

- **The self-test prints what it decoded; it doesn't judge it.** Compare the hex, not the name: the CAME signal comes back
  as `Holtek HT12E`, and EV1527 as `SMC5326`, with the right bits. For pass or fail, run
  `dotnet test RadioSignal.Tests`.
- **`--self-test` and `--benchmark` open a HackRF if one is plugged in**, though they don't use it. Another program can't
  open it until they finish. `--benchmark-channel-bank` never touches the radio.
- **The self-test's captures go in a temporary folder**, deleted at the end, not with your own.
