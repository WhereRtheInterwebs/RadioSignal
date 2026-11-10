# Remote probe

The probe makes the radio portable without making a second system. The HackRF is plugged into a phone; the
desktop app (RadioSignalUI) stays the only place where processing, the UI and captures live.

```
 phone (RadioSignalProbeTest)                       desktop (RadioSignalUI)
                                  WebSocket, phone dials
                                  wss://<desktop>/probe/stream
 ┌──────────────────────────────┐ ─────────────► ┌──────────────────────────────────────┐
 │ HackRF ─► ProbeSession       │ ◄── tuning ─── │ RemoteProbeRadio (IRadioDevice,      │
 │   raw I/Q (e.g. 8 MSPS)      │                │   IChannelizingRadio)                │
 │   ├─ StreamingChannelizer ───┼─ channel ────► │   └─► RadioPipeline live reader      │
 │   │   (offset, bw, M)        │   16-bit I/Q   │        (pre-filtered channel path)   │
 │   └─ FftProcessor (512) ─────┼─ spectrum ───► │        └─► oscilloscope, decoders,   │
 │                              │   ~10 per s    │            captures                  │
 └──────────────────────────────┘                └──────────────────────────────────────┘
```

| File | Side | What it is |
|---|---|---|
| `ProbeProtocol.cs` | both | wire format and `ProbeConnection`: framed messages over a TCP socket or a WebSocket |
| `ProbeSession.cs` | phone | serves any `IRadioDevice` over one connection; channelizes and computes the spectrum on the phone |
| `ProbeUplink.cs` | phone | dials the desktop's WebSocket endpoint and keeps the link up (reconnects with backoff) |
| `ProbeServer.cs` | phone | the direct mode: a TCP listener on the LAN that the desktop dials |
| `RemoteProbeRadio.cs` | desktop | `IRadioDevice` + `IChannelizingRadio` that the pipeline drives like a local HackRF |
| `RadioSignalUI/Services/ProbeEndpoint.cs` | desktop | maps `/probe/stream` and hands each link to `RadioPipeline.AcceptProbeAsync` |

## Connecting

The phone dials the desktop, on the same address as the desktop UI. A phone on cellular or behind NAT can't
accept connections, but it can always dial out. And whatever publishes the UI (Cloudflare Tunnel, a reverse
proxy, the LAN) carries the probe link too, because it's a WebSocket on the same host.

- **Phone:** in the probe app, enter the desktop's address as used in the browser, tap *Connect HackRF*, then
  *Connect to desktop*. `ProbeUplink.EndpointFromAddress` turns `radio.example.com` into
  `wss://radio.example.com/probe/stream`, and `http://192.168.1.20:5206` into `ws://…` (a LAN desktop without
  TLS).
- **Desktop:** nothing to do. When the desktop has no radio, or another probe, the phone becomes its radio at
  once, and Home shows *HackRF One (probe)*. When a local HackRF is in use, the phone waits, and Home offers *Use
  probe*.

The link stays up on its own:
- **Phone:** if the link drops or the desktop can't be reached, the phone retries after 1 s, doubling to 30 s.
  The delay resets once a link has stayed up for 30 s.
- **Both sides:** a WebSocket ping every 15 s finds a dead link within about 30 s, and stops idle proxies
  (Cloudflare closes after 100 s idle) from dropping a probe that isn't streaming.
- **Desktop:** a phone that redials replaces its stale link. A lost link stops the phone's stream and turns the
  RF amplifier off.
- **Disconnecting on the desktop:** with Home's ✕, a phone that redials waits under *Use probe* rather than
  taking the radio back.

**Direct mode (development):** *Serve on LAN* on the phone opens a TCP listener on port 5317. Home's *Probe*
button dials it by `host[:port]` (`RadioPipeline.ConnectProbeAsync`). Both modes run the same `ProbeSession` and
the same protocol.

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

One connection. Every message is `u32 bodyLength` (little-endian), `u8 type`, then the body. Strings are
`u16 length` + UTF-8.
- **WebSocket:** each message is one binary WebSocket message. Large ones are sent in 64 KB fragments, so no
  proxy sees a huge frame.
- **TCP (direct mode):** messages follow each other on the stream.

Who dialed doesn't change the roles. The desktop always sends `ClientHello` first, and the phone answers.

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
- **No authentication yet:** pairing and device tokens come next. Until then, anyone who can reach the desktop's
  `/probe/stream` can offer it a probe, and anyone who can reach the phone's LAN listener can drive its radio.
  Remotely, Cloudflare Access in front of the desktop limits who can reach it.
- **Foreground only:** the phone app must stay open. Screen-off streaming needs an Android foreground service.

## Planned (plan A)

- **Store-and-forward outbox:** the phone records locally whenever it streams or the link drops, and sends the
  recordings to the desktop's Captures when it reconnects, deleting them only after the desktop confirms.
  The phone only holds captures in transit; the desktop stays the one library.
- **One app on the phone:** a *View* tab in the probe app that opens the desktop's oscilloscope.
- **Pairing:** a QR code on the desktop and a device token on the phone, required on `/probe/stream`. The phone
  remembers the desktop, with *Forget server*. On the desktop, a *Probes* page lists paired phones, each with
  *Revoke*.
- **HTTPS on the LAN:** a self-signed certificate on the desktop, whose key the QR code pins, with an option on
  the phone to ignore certificate trust. Remotely, Cloudflare terminates TLS with a public certificate, and the
  phone's WARP client gets past Access and the edge rate limits.
- **Background streaming:** an Android foreground service, so streaming carries on with the screen off.
- *Done:* the connection direction is reversed. The phone dials a WebSocket on the desktop's own address,
  replacing the earlier plan of Tailscale for the stream.
