# Remote probe

The probe makes the radio portable without making a second system. The HackRF is plugged into a phone; the
desktop app (RadioSignalUI) stays the only place where processing, the UI and captures live.

```
 phone (RadioSignalProbeTest)                       desktop (RadioSignalUI)
 ┌──────────────────────────────┐   TCP 5317     ┌──────────────────────────────────────┐
 │ HackRF ─► ProbeServer        │ ◄── tuning ─── │ RemoteProbeRadio (IRadioDevice,      │
 │   raw I/Q (e.g. 8 MSPS)      │                │   IChannelizingRadio)                │
 │   ├─ StreamingChannelizer ───┼─ channel ────► │   └─► RadioPipeline live reader      │
 │   │   (offset, bw, M)        │   16-bit I/Q   │        (pre-filtered channel path)   │
 │   └─ FftProcessor (512) ─────┼─ spectrum ───► │        └─► oscilloscope, decoders,   │
 │                              │   ~10 per s    │            captures                  │
 └──────────────────────────────┘                └──────────────────────────────────────┘
```

| File | Side | What it is |
|---|---|---|
| `ProbeProtocol.cs` | both | wire format and `ProbeConnection` (framed messages over a socket) |
| `ProbeServer.cs` | phone | serves any `IRadioDevice`; channelizes and computes the spectrum on the phone |
| `RemoteProbeRadio.cs` | desktop | `IRadioDevice` + `IChannelizingRadio` that the pipeline drives like a local HackRF |

## Connecting

- **Phone:** in the probe app, tap *Connect HackRF*, then *Serve to desktop*. It logs its address.
- **Desktop:** in the Home top bar, click *Probe*, enter `host[:port]` (default port 5317) and press Enter.
  `RadioPipeline.ConnectProbeAsync` connects and replaces a local radio. The radio shows as *HackRF One (probe)*.

One desktop at a time: a new connection replaces the current one, so a restarted desktop reconnects at once.
A lost connection stops the phone's stream and turns the RF amplifier off.

## Only the channel crosses the network

The desktop sends the channel it wants (`SetChannel`: offset, bandwidth, decimation M) before each frame. The
phone filters to it and sends:

- **Channel blocks:** ~50 ms each, 16-bit I/Q at rate/M. Each block is tagged with its centre, rate,
  bandwidth and M, so a retune can't mislabel samples.
- **Spectrum frames:** a 512-bin wideband spectrum over the full rate, about 10 a second (≈4 KB each).

| 8 MSPS, M = 16 (desktop defaults) | Rate |
|---|---|
| Raw I/Q (what a full-bandwidth link would carry) | 128 Mbit/s |
| Probe link, measured on a Pixel 9 over home Wi-Fi | **16 Mbit/s** (12.7%) |

On the desktop, the live reader recognizes a channelizing radio:
- it sizes frames at 1/M of the samples, so a frame still covers the same air time
- it reads float samples (`IChannelizedRxStream.ReadSamples`)
- it processes each frame as an already-filtered channel (`RadioPipeline.ChannelizedLiveSettings`, the same
  `PrefilteredBandwidthKHz` path that channelized snapshot files use)
- it draws the wideband chart from the phone's spectrum

### Why 16-bit

Filtering a narrow channel out of a wide band removes most of the noise: 200 kHz out of 8 MHz is about 16 dB
down, which puts the channel's noise far below one 8-bit step. The first version sent the channel as 8-bit,
like filtered recordings, and the desktop read a noise floor of −40 dB instead of about +2 dB: rounding had
erased the noise and anything weak with it. Adding gain doesn't help, because strong signals then clip. The
channel now travels as 16-bit (128 counts per 8-bit step) and is processed as floats.
`RemoteProbeTests.ChannelKeepsItsNoiseFloor_SameAsProcessingTheRawBandLocally` guards this: it fails on 8-bit
(−11 vs +13.5 dB) and passes on 16-bit (within 1.5 dB).

## Wire format

One TCP connection. Every message is `u32 bodyLength` (little-endian), `u8 type`, then the body. Strings are
`u16 length` + UTF-8.

| Type | Direction | Body |
|---|---|---|
| 1 `ClientHello` | desktop → phone | u32 magic `RSPB`, u16 version |
| 2 `ServerHello` | phone → desktop | magic, version, name, description, u8 supportsSweep, u8 supportsTransmit |
| 3 `Request` | desktop → phone | u32 id, u8 op, f64 a, f64 b, i32 c |
| 4 `Response` | phone → desktop | u32 id, u8 status (Ok / OutOfRange / Failed / Unsupported), message |
| 5 `Channel` | phone → desktop | u8 format, f64 centreMHz, f64 rateMHz, f64 bandwidthKHz, i32 M, i64 droppedTransfers, f32 ringFill, samples |
| 6 `Spectrum` | phone → desktop | f64 centreMHz, f64 rateMHz, u16 bins, bins × (f32 powerDb, f32 peakDb) |
| 7 `RxEnded` | phone → desktop | reason (the phone's radio stopped, e.g. unplugged) |

Request ops: set carrier, sample rate, filter bandwidth, LNA, VGA, TX VGA, amp, channel; start RX; stop RX.
Desktop setters wait for the response, so errors keep their meaning: `OutOfRange` becomes
`ArgumentOutOfRangeException` (the pipeline ignores it), and anything else, including a lost link, becomes
`IOException` (the pipeline disconnects the radio). Sample formats: `Cs16` (what the probe sends) and `Cs8`
(accepted). Bodies over 16 MB are rejected.

## Limits today

- **Not over the link:** frequency sweep, transmit and hopper following. `SupportsSweep` and
  `SupportsTransmit` are false, so TX falls back to loopback and the sweep reports it's unavailable. Network
  arrival times don't give air time, so there's no transfer log for following a hopper.
- **Wideband envelope:** with *Filter Envelope* off, the envelope is the channel's. A channel-only link can't
  carry the whole band.
- **No authentication:** anyone who can reach the port can drive the radio. Serve on a network you trust.
- **Foreground only:** the phone app must stay open. Screen-off streaming needs an Android foreground service.

## Planned (plan A)

- **Store-and-forward outbox:** the phone records locally whenever it streams or the link drops, and sends the
  recordings to the desktop's Captures when it reconnects, deleting them only after the desktop confirms.
  The phone only holds captures in transit; the desktop stays the one library.
- **One app on the phone:** a *View* tab in the probe app that opens the desktop's oscilloscope.
- **Reach beyond home Wi-Fi: use Tailscale for the probe stream.** Raw TCP works over it unchanged, the path
  is direct WireGuard, and only your tailnet can reach it. Cloudflare's public edge only carries HTTP(S) and
  WebSockets (raw TCP needs software on the connecting side, or the paid Spectrum product), so using it would
  need a WebSocket transport, Cloudflare Access for authentication, and reconnects for edge restarts. It
  would also mean a sustained 8–16 Mbit/s stream on Cloudflare, which its terms may not allow, so check
  them first. Cloudflare remains the right fit for reaching the Blazor UI from the phone's browser, and for
  the outbox's HTTPS uploads.
- **Reverse the connection direction** (the desktop listens, the phone dials out): a phone on cellular can't
  accept incoming connections. This is needed for any transport.
