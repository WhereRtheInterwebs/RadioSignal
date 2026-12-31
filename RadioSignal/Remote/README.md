# Remote probe

The probe makes the radio portable without making a second system. The radio, a HackRF or an RTL-SDR, is plugged into
a phone (or a PC or Raspberry Pi running [`RadioSignalProbe.Host`](../../RadioSignalProbe.Host/README.md), which uses
the same code); the desktop app (RadioSignalUI) stays the only place where processing, the UI and captures live. Below,
"the phone" means either kind of probe unless it says otherwise.

```
 phone (RadioSignalProbe)                       desktop (RadioSignalUI)
                                  WebSocket, phone dials
                                  wss://<desktop>/probe/stream
 ┌──────────────────────────────┐ ─────────────► ┌──────────────────────────────────────┐
 │ radio ─► ProbeSession        │ ◄── tuning ─── │ RemoteProbeRadio (IRadioDevice,      │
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
| `ProbeSession.cs` | phone | serves any `IRadioDevice` over one connection; channelizes and computes the spectrum on the phone; runs and assembles the frequency sweep |
| `ProbeSweepUpdate.cs` | both | one sweep update: display trace, peak candidates, and each pass's burst events (see *Sweep* below) |
| `ProbeUplink.cs` | phone | dials the desktop's WebSocket endpoint and keeps the link up (reconnects with backoff) |
| `ProbeServer.cs` | phone | the LAN listener the paired desktop dials (runs beside the uplink) |
| `ProbeLanSecurity.cs` | both | the paired LAN handshake (LAN key + ECDH) and the AES-GCM sealed link after it |
| `RadioSignalUI/Services/ProbeLanDialer.cs` | desktop | dials paired phones on the LAN: once at startup, and from the Probes page |
| `RemoteProbeRadio.cs` | desktop | `IRadioDevice` + `IChannelizingRadio` that the pipeline drives like a local HackRF |
| `ProbeOutbox.cs` | phone | full-rate recordings staged on the phone, the cap, and the resumable upload |
| `ProbeOutboxReceiver.cs` | desktop | puts uploads back together, checks them, and files them in Captures |
| `ProbeTransmitter.cs` | phone | one transmission: queues the desktop's samples, keys up once enough are buffered, reports progress |
| `ProbeAddress.cs` | phone | the desktop's address as typed → its stream and pairing URLs |
| `ProbeTrust.cs` | both | the key pin and certificate check (phone); the desktop's self-signed LAN certificate |
| `RadioSignalUI/Services/ProbeLanHttps.cs` | desktop | the optional LAN HTTPS endpoint (`Probe:LanHttpsUrl`), keeping the profile's URLs |
| `ProbeSetup.cs` | both | setting up a headless probe over Bluetooth LE: the GATT layout, SPAKE2 on the setup code (or the LAN key once paired), sealed Wi-Fi and pairing requests (see `RadioSignalProbe.Host/README.md`) |
| `ProbePairing.cs` | both | the invite (QR), the pairing client (phone), and `ProbeDeviceRegistry`, the paired phones (desktop) |
| `RadioSignalUI/Services/ProbeEndpoint.cs` | desktop | maps `/probe/pair`, `/probe/unpair` and `/probe/stream`; checks tokens; `ProbeLinks` tracks the live links |
| `RadioSignalUI/Components/Pages/Probes.razor` | desktop | the Probes page: *Add a probe* (pairing code and QR, Bluetooth setup), paired probes, updates, *Disconnect*, *Revoke* |
| `RadioSignalProbe/DesktopPairingStore.cs` | phone | the pairing, encrypted with a Keystore key |

## Connecting

The phone dials the desktop, on the same address as the desktop UI. A phone on cellular or behind NAT can't
accept connections, but it can always dial out. And whatever publishes the UI (Cloudflare Tunnel, a reverse
proxy, the LAN) carries the probe link too, because it's a WebSocket on the same host.

- **Pair once:** on the desktop, open *Probes* > *Add a probe* > *Phone*, then say where the phone is.
  - *On this network*: open the probe app, type the phone's IP address and click *Call the phone*. The desktop
    dials it, then shows the code; on the phone, tap *Scan QR code*.
  - *Somewhere else*: check the address the phone reaches this desktop at and click *Show pairing code*. On the
    phone, tap *Scan QR code*, or type the address and tap *Pair with code*.

  A Raspberry Pi or a PC on this network works the same way, with a code to type instead of one to scan
  ([RadioSignalProbe.Host](../../RadioSignalProbe.Host/README.md#pair)). See [Pairing](#pairing).
- **Phone:** tap *Connect* on the Radio card, then *Start probe*. The probe starts by itself right after pairing.
  `ProbeAddress` turns the stored address into the stream URL: `radio.example.com` becomes
  `wss://radio.example.com/probe/stream`, and `http://192.168.1.20:5206` becomes `ws://…` (a LAN desktop
  without TLS).
- **Desktop:** nothing to do. The phone's radio joins the Radio Manager (`/radios`), where any tool can be given it. When
  the desktop has no radio at all (and simulator mode wasn't chosen), it also becomes the main radio, the one the
  Oscilloscope and transmissions use; a phone that redials gets that place back. Otherwise the main radio stays as it
  is, another probe included, until you click *Make main* in the Radio Manager.
- **No radio plugged in:** the probe links all the same (`ProbeNoRadio`; its hello says "radio i of 0"), so the
  Probes page shows it *Connected, no radio plugged in*, with its battery. The desktop never takes that link as a
  radio.
- **Plugging radios in and out:** each link serves a `ProbeRadioSlot`. Unplugging the radio swaps a `ProbeNoRadio`
  into the slot, and plugging one in swaps it in; the links stay up. The probe stops what ran on the old radio and
  sends `RadioChanged`, and the desktop moves that same link between its radios and the radio-less links (the
  radio in use falls back to Sim first). The phone swaps as soon as Android reports the USB change; a
  Linux/Windows probe checks USB every 5 s (a radio missing twice in a row counts as unplugged, streaming or not).
  Only a radio plugged in when every link already has one restarts a Linux/Windows probe, to give it a link of its
  own, and not in the middle of a stream. When a stream on a probe radio fails because the probe itself ended it
  (`RxEnded`, `TxEnded`, `RadioChanged`), the desktop lets that radio go but keeps the link: the radio stays in the
  Radio Manager for the next session, and the main radio takes it back after 2 s. Only a link that went quiet is
  closed for a stream error, so the probe redials.

The link stays up on its own:
- **Phone:** if the link drops or the desktop can't be reached, the phone retries after 1 s, doubling to 30 s.
  The delay resets once a link has stayed up for 30 s.
- **Both sides:** a WebSocket ping every 15 s finds a dead link within about 30 s, and stops idle proxies
  (Cloudflare closes after 100 s idle) from dropping a probe that isn't streaming.
- **Desktop:** a phone that redials replaces its stale link. A lost link stops the phone's stream and turns the
  RF amplifier off.
- **Disconnecting on the desktop:** *Disconnect* on the Probes page closes the phone's links and keeps it out: its redials
  get 409 with `X-RadioSignal-Probe: held`, and LAN scans skip it, until you click *Connect*. This is kept with the
  pairing, so it lasts across restarts.

**The desktop dials the phone on the LAN too.** While the probe runs, the phone also listens on port 5317
(`ProbeServer` with the pairing's `ProbeLanIdentity`). The desktop dials it once at startup
(`Probe:ScanLanAtStartup=false` turns that off), and from the Probes page: on opening, on *Scan LAN*, on a phone's
*Connect*, or by the IP address typed under *Add a probe* (`ProbeLanDialer`, `RemoteProbeRadio.ConnectLan`). Both sides prove they hold the LAN key from pairing and the link is encrypted
(`ProbeLanSecurity`); a phone that isn't paired says so, and the page shows the pairing code. When the LAN link
starts, the phone's uplink steps aside (`ProbeUplink.Suspend`), and it dials again when the LAN link ends: the
LAN wins. The phone reports its LAN listener on every uplink (`X-RadioSignal-Probe-Lan`), the desktop answers
with its own LAN HTTPS address (`X-RadioSignal-Desktop-Lan`), and the uplink tries that before the public
address. Each paired phone has a mode on the Probes page: *Auto*, *LAN only* or *WAN only*; the desktop refuses
an uplink that arrives the other way with 409 (a LAN uplink is one with no proxy headers from a private address), as it
does one from a phone that was disconnected.
All links run the same `ProbeSession` and the same protocol.

## Pairing

A phone links to a desktop only with a device token, which it gets once by pairing (`ProbePairing.cs`).

1. **The desktop shows an invite:** a QR code holding
   `rsprobe://pair?v=1&a=<address>&c=<code>&s=<serverId>&n=<desktop name>&k=<key pin>&p=<one-time secret>` (`k` only
   when the desktop has a certificate of its own), or the address and a 6-digit code to type. The code works once, lasts 5 minutes, and dies after 5 wrong tries. A reload or a second tab shows
   the same code, because the registry holds it.
2. **The phone pairs:** it POSTs `{code, deviceId, deviceName, lanAddress}` to `/probe/pair`. The device id is created once
   and kept when the phone forgets a desktop, so pairing again replaces its old entry. From a QR code, the
   phone also checks that the desktop answering is the one that showed it (`serverId`). A phone that can't reach the
   address pairs over the LAN link the desktop dials instead: with the QR code's secret `p` (`ProbeLanPairing`), or with
   the typed code through SPAKE2, so the code itself never crosses the network.
3. **The desktop answers** with a random 256-bit token, a LAN key for the phone's listener, and the public half of its
   update key (a Linux probe installs only updates signed by it). It keeps only the token's SHA-256, in
   `%LOCALAPPDATA%\RadioSignal\probe-devices.json` (`ProbeDeviceRegistry`). Every build and checkout on the
   machine shares that file; `Probe:DevicesFile` overrides it.
4. **The phone keeps the pairing** (address, desktop id and name, token, keys), encrypted with an AES-GCM key in the
   Android Keystore (`DesktopPairingStore`). It sends the token as `Authorization: Bearer` on `/probe/stream`.

| Endpoint | Auth | Does |
|---|---|---|
| `POST /probe/pair` | the code | `{code, deviceId, deviceName, lanAddress}` → `{token, serverId, serverName, keyPin, lanKey, lanAddress, updateSigner}`, or 400 `{error}` |
| `POST /probe/unpair` | Bearer | the phone's *Forget this desktop*: the desktop drops it |
| `/probe/stream` | Bearer | the probe link (WebSocket) |

**When a token is refused:** an unknown or revoked token gets 401 with `X-RadioSignal-Probe: unpaired`. The
header tells it apart from a proxy's refusal, such as Cloudflare Access asking to sign in. On it, the phone
stops redialing and drops the pairing.

**Revoking:** *Revoke* on the Probes page tells a connected phone over its link (`Revoked`, op 22), so it drops the
pairing, and closes the link at once (`ProbeLinks`). Pairing the same
phone again does the same to its old token's link.

**Scanning:** the phone reads the code itself (`ScanActivity`, with ZXing.Net), so it asks for the camera the first
time. Without the camera, type the address and code. Frames never leave the phone. The app also opens `rsprobe://pair`
links, so a QR code scanned with the camera app works too.

## Trust: one address, two paths

The same hostname can reach the desktop two ways:
- **Away from home:** through Cloudflare, which presents a public certificate. WARP gets the phone past Access
  and the edge rate limits.
- **On the LAN:** straight to the desktop (split DNS, or an IP), which presents its own self-signed certificate.

The phone accepts the connection if either holds (`ProbeTrust.Validator`):
- the certificate is publicly trusted for the hostname, or
- its public key matches the **pin** from pairing: base64url SHA-256 of the SubjectPublicKeyInfo.

The phone gets the pin from the QR code's `k`. Or, when pairing by code through a trusted connection, from the
pairing answer's `keyPin`. So a phone paired through Cloudflare can later reach the desktop directly too.
Pinning the key rather than the certificate means a renewed certificate with the same key still passes.

**The desktop's LAN endpoint** is off by default. Turn it on with `Probe:LanHttpsUrl`, e.g. in
`appsettings.json` (`"Probe": { "LanHttpsUrl": "https://*:7443" }`) or as `--Probe:LanHttpsUrl=https://*:7443`
(`ProbeLanHttps`).
- **The certificate:** ECDSA P-256, valid for 20 years. It's made once in `%LOCALAPPDATA%\RadioSignal\probe-tls.pfx`
  (`Probe:TlsCertificateFile` overrides it) and its key never changes, so phones never need pairing again.
- **The other ports stay as they were:** adding an endpoint in code makes Kestrel ignore the profile's `urls`, so
  `ProbeLanHttps` binds them again. You'll see Kestrel's "Overriding address(es)" warning; that's expected.
  Endpoints from the `Kestrel:Endpoints` config section aren't combined with it.
- **No redirect to it:** the browser's HTTPS redirect never points at the LAN port, whose certificate browsers
  would warn about. Only a profile's own HTTPS port gets the redirect.
- **The Probes page:** with the endpoint on, it suggests the LAN addresses and shows the key that the QR code
  carries.
- **The firewall:** Windows asks to allow the port the first time it listens on every interface.

**Ignore certificate trust** (a phone setting, saved with the paired desktop) accepts any certificate. The link
stays encrypted, but someone in the middle could pose as the desktop and take the device token. The app warns
before turning it on. It's for a desktop whose QR code can't be scanned. Pairing this way takes the pin from the
desktop's answer.

**When the link fails:** a refused certificate says what to do: scan the QR code, or ignore trust. An HTTP error
in place of the upgrade gets a plain explanation. For example, Cloudflare's 502 when the desktop is down reads
"the proxy in front of the desktop can't reach it (is the desktop running?)".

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

## Packed band: the Listening Post over a probe

The Listening Post listens to a whole band, which the link can't carry (20 MSPS is 320 Mbit/s raw). So the
phone *packs* the band: it drops the noise between the stations and sends only the stations, side by side. The
desktop puts each one back at its own frequency and demodulates it as if it had the whole band.

How it works:
1. **Start:** `StartPackedRx` (op 14, `a` = FFT size, 4096) instead of `StartRx`. The phone runs a
   `BandPacker`: the same `FftChannelBank` the Listening Post uses locally, with the same power spectrum
   (`BandPowerAccumulator`).
2. **Search:** about every 100 ms the phone sends the band's power spectrum at full resolution (4096 bins,
   0.01 dB steps, ≈8 KB). The desktop's `StationDetector` searches it exactly as it searches a local band.
3. **Ask:** each station the desktop finds (and each voice channel it's listening for) is added to the list it
   sends with `SetPackedChannels` (op 15). Each entry is an id (the raster index), offset, bandwidth and FFT
   bins, so both ends agree on the channel's rate.
4. **Send:** every ~50 ms block, a `PackedBlock` (type 9) carries the samples of each channel asked for. They
   are scaled to their own peak in each block, so weak and strong stations both keep their noise floor and
   neither clips.
5. **Demodulate:** `ListeningPostEngine.RunPacked` feeds each station its samples. Stereo, RDS, recording, the
   noise remover and tuning calibration all work as on a local radio.

The link then carries what's on the air, not the band:

| Band | Per station | Example |
|---|---|---|
| FM broadcast, 20 MSPS | 64 bins, 312.5 kSPS, ≈10 Mbit/s | 5 stations: 51 Mbit/s measured, against 320 Mbit/s raw |
| Voice bands | ≈1 Mbit/s per channel | 20 channels: ≈20 Mbit/s, against 128 Mbit/s raw at 8 MSPS |

The page shows the link rate while the band is packed. `PackedBandTests` checks that the packed engine finds the
same stations as the local one, with the same audio and spectrum, and that over a loopback probe only the
stations cross the network.

### Stations demodulated on the phone (Opus)

Even packed, the FM band is ~10 Mbit/s per station: 18 stations in a city is ~180 Mbit/s. A probe new enough
(`supportsPackedAudio` in the hello) demodulates the stations itself and sends their audio as Opus, so the same
city band is about 3 Mbit/s, most of it the spectrum.

How it differs from the packed band above:
1. **Ask:** the desktop's channel request carries an audio spec (`PackedAudio`: mode, rate, deviation, audio
   bandwidth, de-emphasis, bitrate) after the bins. An older probe would skip such entries, but is never sent them.
2. **Settings:** what the desktop decides per station (squelch on, listed, stereo on, stereo blend, on the air)
   goes with `SetPackedAudioControls` (op 21) whenever it changes.
3. **Demodulate and code:** the phone runs each station's `StationDemodulator`, the same code the desktop runs
   locally, in parallel. It codes the audio in 20 ms Opus packets (`PackedAudioEncoder`: Concentus, which uses native
   libopus where it finds it, as in the Android app, and its own C# encoder elsewhere): 128 kbit/s stereo for broadcast FM, 32 kbit/s mono for voice and AM.
4. **Send:** each `PackedBlock` gets an audio section after the I/Q channels. Per station it carries the audio
   sample count, the Opus packets, the RDS groups received, and what the demodulator measured: carrier offset,
   stereo and its width, noise density, noise index, squelch, RDS sync, and the waveform (below).
5. **Play:** the desktop decodes into a queue and gives each block exactly as many samples as the phone's
   demodulator made (`RemoteStationAudio`). The station keeps the band's timing for the meters, recordings and
   playback, ~20 ms behind. RDS groups go through `RdsDecoder.ProcessGroup`, so the name, radio text and a
   recording's raw groups are as if decoded here.

Everything the page does with a station still works: stereo, RDS, recording (MP3 from the decoded Opus, one extra
lossy pass at a bitrate where it isn't audible), the noise remover (on the desktop, from the reported noise
density), tuning calibration (from the reported carrier offsets), auto-squelch and voice channels listed only once
heard.

**Only what is heard is coded.** Opus is most of the phone's work, so the phone codes a station only while a page
is listening to it or it is recording (`StationControl.WantAudio`, control flag 16). Every station still sends its
waveform, computed from the demodulator's audio on the phone (`WaveformPeaks`: 5 columns of left and right
min/max, 20 bytes a block), with its measurements and RDS. Its row and meter look the same either way. Unmuting a
station starts its audio after about a packet's buffering. A desktop asks for peaks with flag 32; one from before
sends neither flag and gets audio for every station, as before.

| Measured | Link |
|---|---|
| Loopback probe, 8 MHz slice, 2 FM stations | 0.25 MB in 3 s, 0.5% of the raw band (21.6% with I/Q) |
| Opus coding cost (Concentus, complexity 5) | ~1/58 of a desktop core per stereo station |

`PackedAudioTests` checks that probe-demodulated stations sound and read as the local engine's: tones within 5%,
stereo, RDS name, noise density and carrier offset; that voice channels are listed only once heard; and the
loopback link above.

### Keeping up on the phone

A dropped transfer means the HackRF's buffer on the phone overflowed. That happens when the packed pump spends
longer on a block than the buffer covers, whether the phone is slow (screen off, thermal limits) or a send is
waiting on Wi-Fi. So the pump:
- **Never waits on the link.** Blocks go to `ProbeSendQueue`, which sends on its own thread. It holds up to 2 s of
  air; past that the oldest blocks are dropped and counted, so a long stall leaves a gap, not growing delay.
- **Has a bigger buffer:** 64 MB for a packed band, ~1.6 s at 20 MSPS (16 MB, 0.4 s, otherwise).
- **Reports on itself** about once a second (`PumpStatus`, type 24): its processing load (average and worst
  block), how busy the link was, the queue's depth and blocks dropped. The Listening Post shows it as
  *phone N%* beside the link rate, in amber when the phone is above 85% or the link is falling behind. Above
  100% the phone itself can't keep up; a growing queue with a low load is the link.

The phone holds both Wi-Fi locks: *low latency* only applies with the screen on and the app in front, so *high
performance* is held too for the screen-off case, on the Android versions that still honour it.

Not yet:
- **Every station found is demodulated.** Only the ones heard are coded, but the rest still cost the phone their
  demodulation, and the link their waveform and measurements.
- **An older probe app** sends I/Q as before; update the phone to get audio. A probe swapped mid-session for an
  older one (after a pause) isn't detected until the Listening Post restarts.

## Outbox: full-rate recordings

The link carries only the channel, so the two recording modes split:
- **Filtered Channel:** recorded on the desktop, from the channel the phone streams, as before.
- **Full Raw:** recorded on the phone, because the desktop never has the band. It's labelled *Full Raw on the
  phone*. The desktop refuses a local full-rate recording with a probe in use: its samples are the channel,
  and before this change such a file was the channel mislabelled as the full band.

How a full-rate recording goes:
1. **Start:** *Record Disk* sends `StartRecording` (op 11, with the capture name). The phone records what its
   HackRF delivers, losslessly, as `.cs8`, through the same `RawCaptureRecorder` the desktop uses, into its
   outbox (`ProbeOutbox`, the app's private storage). It keeps streaming the channel, so the desktop goes on
   showing the signal.
2. **While recording:** the record panel and the top bar show *on the phone*. The desktop asks the phone once
   a second (op 13) for bytes, bytes dropped (the phone's storage fell behind) and room left.
3. **Stop:** *Stop & Keep* (op 12) stages the recording. *Discard* deletes it.
4. **If the phone stops it:** at the cap, the phone tells the desktop (`RecordingEnded`). If the link drops
   mid-recording, the phone stops and keeps what it has.
5. **Upload:** when the desktop isn't streaming from the phone, the phone uploads, oldest first, in 8 MB chunks
   (Cloudflare limits requests to 100 MB). Interrupted uploads resume.
6. **Filing:** the desktop checks the size and SHA-256, then files the recording in Captures as
   `<name>_<time>.cs8` with its sidecar, and the oscilloscope says it arrived. The phone deletes its copy only
   after that confirmation, so the desktop stays the one library.

**The cap** is set in the app: *Recording outbox cap (GB)* under Settings, empty for the default of half the free space, worked out
when a recording starts. Recordings stop exactly at the cap. One that would start with no room for a second of
samples is refused, with a message on the desktop.

**A recording interrupted** by the app dying keeps its samples. It's staged on the next start, marked
*interrupted*.

| Endpoint (Bearer) | Does |
|---|---|
| `GET /probe/outbox/{id}` | `{received, fileName}`: how much the desktop has, and the file once filed |
| `PUT /probe/outbox/{id}?offset=N` | the next chunk (≤ 16 MB); 409 with `{received}` if `N` isn't where the desktop is |
| `POST /probe/outbox/{id}/complete` | `{sha256, size, requestedName, sidecar}` → `{fileName}`; 422 if damaged (it's sent again) |

Partial uploads wait in `Captures/.incoming`, one per phone and recording.

## Transmit

Every page that transmits (Oscilloscope, Packet Analyzer, Telecommand Studio and Deck) goes through
`RadioPipeline`, which hands its samples to the radio's TX stream. With a probe in use, that stream is
`RemoteProbeRadio`'s, so the transmission goes out of the phone's HackRF with no change to the pages. The TX badge
reads *Probe* instead of *HackRF*.

1. **Start:** `StartTx` (op 16) stops RX on the phone and prepares its radio. Nothing is radiated yet.
2. **Samples:** the desktop sends them as `TxData`, 256 KB of 8 MSPS I/Q at a time, deflated when that saves at
   least 10%. OOK and FSK bursts are mostly silence and repeating tones, so they shrink 10–100×; the test burst
   crosses the link at under a tenth of its size.
3. **Keying up:** the phone queues the samples and starts its radio once 6 MB (~375 ms) are buffered, or on a
   drain (`TxIdle`), or at the end, whichever is first. A link stall shorter than that never reaches the air.
4. **Pacing:** every ~20 ms the phone reports how much it has radiated (`TxStatus`), with any underruns. The
   desktop's queue depth is everything not yet radiated, here, in flight and on the phone, so the pipeline's
   rules hold as on a local HackRF:
   - *drain before retune:* a multi-frequency sequence retunes the phone only once the air is quiet
   - *stop on release:* cancelling stops within the queue depth, 8 MB (~0.5 s) for a probe against 4 MB locally
5. **Stop:** `StopTx` (op 17) lets the phone send what's queued, flush and turn the amplifier off; it's answered
   then, with the last underruns.

On a paired LAN link the samples are sealed like every other frame; compressing first keeps that cheap.

If the link drops mid-transmission, the phone stops at once (its radio's ring, ≤0.5 s, still goes out) and the
desktop's transmission fails rather than hang. A phone that can't transmit doesn't offer it, and the desktop uses
loopback as before.

## Sweep: assembled on the phone

The firmware sweep sends one 16 KB block per tuning, about 810 a second: **~105 Mbit/s**. That fits neither
Cloudflare nor most Wi-Fi, so the phone does the sweep's own work, and the desktop draws the burst waterfall.

| Step | Where | Code |
|---|---|---|
| FFT per block, passes, noise floor, max-hold, duty cycle, burst events per pass, peak candidates | phone | `SweepSpectrumAssembler(analyzeHops: false)` in `ProbeSession.SweepPump` |
| Burst waterfall, peak selection | desktop | `SweepHopAnalysis` (detection off) in `RadioPipeline.StreamProbeSweepAsync` |

**Hopper features are local only.** With a probe as the radio, `RadioPipeline.HopperFeaturesAvailable` is false:
hopper detection, tracking while tuned and *Follow hopper* read as off (the user's choice is kept for the next local
radio), and the Oscilloscope hides their controls. Following needs the raw band, sample-exact air times and
retunes timed to ~1 ms, and the link gives the desktop none of them. Running it on the phone would work, but the
feature is too niche to carry over the link.

About 10 times a second the phone sends a `SweepUpdate` (`ProbeSweepUpdate.cs`). Each one holds:
- the display trace: 4096 points of 0.01 dB, the max since the previous update;
- up to 256 peak candidates;
- every pass completed since the last update, with its burst events (at most 48 per pass).

That's under 1% of the raw blocks: `ProbeSweepTests` measures 0.9%, about 1 Mbit/s for a 40 MHz span at
FFT 2048. The same test checks that the split finds the same hopper and the same tagged peaks as a local sweep
(the analysis code is shared, even though the probe path leaves detection off).

- **Falling behind:** if the desktop falls behind, the waiting update absorbs the next. The traces are
  max-merged and the passes appended, so no pass's events are lost and nothing queues up.
- **One stream at a time:** a sweep stops RX and any outbox recording, and `StopRx` stops the sweep.
- **Max-hold reset:** clears the desktop's waterfall and asks the phone to clear its max-hold
  (`ResetSweepMaxHold`).
- **Clocks:** burst times are the phone's clock.

## ADS-B: decoded on the phone

Raw IQ for 1090 MHz is 2.4 MSPS or more, at least **38 Mbit/s** of 8-bit samples (64+ as 16-bit). Like the sweep,
the work moves to the phone, and only what it finds crosses the link: **a few kbit/s**.

- **Starting:** `StartAdsbRx` (c = link: 1 for 1090 MHz, 2 for 978 MHz UAT; the amp flag 1 << 20) starts decoding
  at the tuning already set. `StopRx` stops it, like any stream.
- **On the phone:** the phone runs the same demodulator Sky Watch uses locally (`ModeSDemodulator` or
  `UatDemodulator`, from the shared library), in `ProbeSession.PumpAdsb`.
- **Batches:** about 20 times a second it sends an `AdsbBatch` (`AdsbBatchCodec` in `Adsb/AdsbRemote.cs`) holding:
  - every message that passed its checks, already corrected, with its time and signal level;
  - the block's samples, clipped samples, syncs and noise floor, so the desktop's gain finder steers the phone's
    radio exactly as it does a local one.
- **Re-checked on the desktop:** the desktop parses the bytes again (`ModeSDecoder.FromCorrected`,
  `UatFrame.Parse`) rather than trusting the phone's reading.
- **Replies to radar** (DF4/5/20/21) carry their address only in their parity:
  - the phone accepts them for addresses it heard in an all-call or extended squitter in the last minute;
  - the desktop's tracker keeps only those it also tracks.
- **Clocks:** message times are the phone's stream clock. `AdsbBatch.MoveToClock` puts them on the desktop's,
  counting link latency (tens of ms) as air time.
- **In Sky Watch:** a probe counts as a radio (`AdsbService`). It is placed after the local radios, can take either
  link, and runs at 2.4 MSPS (1090) or 2.083 MSPS (UAT) to spare the phone's CPU.
- **Older probes:** they send no `supportsAdsb` flag (the seventh capability byte in `ServerHello`), so Sky Watch
  leaves them alone.

## Wire format

One connection. Every message is `u32 bodyLength` (little-endian), `u8 type`, then the body. Strings are
`u16 length` + UTF-8.
- **WebSocket:** each message is one binary WebSocket message. Large ones are sent in 64 KB fragments, so no
  proxy sees a huge frame.
- **TCP (the desktop dials the phone):** after the LAN handshake (`LanHello`, `LanReply`, `LanConfirm`, see
  `ProbeLanSecurity`), every message travels inside a `Sealed` message: AES-256-GCM over the whole frame.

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
| 8 `RecordingEnded` | phone → desktop | reason (the outbox recording stopped on the phone's side, e.g. its cap) |
| 9 `PackedBlock` | phone → desktop | i64 dropped, f32 ringFill, f64 centreMHz, f64 rateMHz, u32 inputSamples, u16 fftSize, u16 powerBlocks, [fftSize × u16 power], u16 channels, per channel: u16 id, u32 count, f32 scale, count × (i16, i16), then (stations asked for as audio) u16 n, per station: u16 id, u32 audioSamples, u8 flags, 5 × f32 measurements, u16 groups, [flag 16: u8 columns, columns × 4 bytes of waveform], groups × 9 bytes, u16 packets × (u16 length, Opus) — see `PackedBlockCodec` |
| 10–12 `LanHello`, `LanReply`, `LanConfirm` | both | the paired LAN handshake (layouts in `ProbeLanSecurity.cs`) |
| 13 `Sealed` | both | one whole message, AES-256-GCM, on a LAN link |
| 14–16 `LanPairHello`, `LanPairOffer`, `LanPairDone` | both | pairing over the LAN link (`ProbeLanPairing.cs`) |
| 17 `DeviceStatus` | phone → desktop | i8 battery % (−1 none), u8 charging, u8 power flags, u16 under-voltage events, u32 seconds since the first; on a change and every ~30 s |
| 18 `TxData` | desktop → phone | u8 codec (0 raw, 1 deflate), u32 rawLength, samples (8-bit I/Q at the TX rate) |
| 19 `TxIdle` | desktop → phone | u8 idleExpected, in order with the samples |
| 20 `TxStatus` | phone → desktop | i64 bytesRadiated, u16 n, n × (i64 atByte, i64 bytes) underruns; ~every 20 ms |
| 21 `TxEnded` | phone → desktop | reason (the transmission failed on the phone, e.g. unplugged) |
| 22 `SweepUpdate` | phone → desktop | one `ProbeSweepUpdate` (layout in `ProbeSweepUpdate.cs`) |
| 23 `AdsbBatch` | phone → desktop | decoded messages and the block's signal figures (`AdsbBatchCodec`) |
| 24 `PumpStatus` | phone → desktop | f32 load, f32 peakLoad, f32 sendBusy, f32 queueSeconds, i64 droppedBlocks; ~1 a second while packed |
| 25 `LanCodeHello` | desktop → phone | opens pairing by typed code (SPAKE2, `ProbeLanSecurity.cs`) |
| 26 `LanUpdateHello` | desktop → probe | opens a LAN link for a software update only |
| 27–31 `UpdateInfo`, `UpdateBegin`, `UpdateData`, `UpdateCommit`, `UpdateReply` | both | a software update: what the probe runs, the signed offer, the bundle, the outcome (`ProbeUpdate*.cs`) |
| 32 `RadioChanged` | phone → desktop | the link's radio was plugged in, swapped or unplugged |
| 33 `UpdateQuery` | desktop → probe | asks for `UpdateInfo` over the probe link |
| 34, 35 `SetupRequest`, `SetupReply` | both | Wi-Fi setup over the probe link (`ProbeSetup.cs`) |

`ServerHello` from newer phones adds `u8 supportsOutbox`, `u8 supportsPacking`, `u8 supportsLinkTransmit` and
`u8 supportsProbeSweep`, `u8 supportsAdsb` and `u8 supportsPackedAudio`, and a `Request` may end with `string text`. Older readers ignore them. A desktop that
doesn't see `supportsPacking` doesn't offer the Listening Post on that probe. The original `supportsTransmit` and
`supportsSweep` bytes stay 0, so a desktop from before transmit or sweep over the link keeps using loopback, or
reports no sweep, rather than trying and failing (the original sweep flag means the raw firmware sweep).

After the radio description and its index and count (and, when the count is 0, `u8 links`), a newer probe ends `ServerHello` with what it is
(`ProbeAbout`): `u16 length`, then `string platform` (`android`, `linux`, `windows`), `string version`,
`string runtime` (the RID an update bundle must match; empty on a phone), `string model`, and `u8 flags` (1 installs
updates, 2 sets up Wi-Fi). The length lets a later probe add fields. The desktop keeps it with the pairing, so the
Probes page knows a phone from a Pi, shows the version, and offers Update only where a newer build fits.

Request ops: set carrier, sample rate, filter bandwidth, LNA, VGA, TX VGA, amp, channel; start RX; stop RX
(also stops a sweep); start recording (text: name), stop recording (`c` = 1 discards), recording status; start
packed RX (`a` = FFT size); set packed channels (text: `id:offsetHz:bandwidthHz:bins` joined by `;`); start TX
(`a` = rate, `b` = bytes to buffer before keying up, `c` = amp); stop TX (answered once the last sample has left
the radio); start sweep (op 18: `a`/`b` = start/stop MHz, `c` = FFT size, plus bit 20 for the amp); reset sweep
max-hold (op 19); set packed audio controls (op 21, text: `id:flags:blend` joined by `;`, flags: squelch 1, listed 2,
stereo 4, on the air 8, want audio 16, want peaks 32); start ADS-B (op 20, `c` = link and amp flag, see *ADS-B*); revoked (op 22);
power an RTL-SDR down when idle (op 23, `c` = 1 on, 0 off). A packed channel entry may end with `:audio` (`PackedAudio.Format`): the phone demodulates it.
Desktop setters wait for the response, so errors keep their meaning: `OutOfRange` becomes
`ArgumentOutOfRangeException` (the pipeline ignores it), and anything else, including a lost link, becomes
`IOException` (the pipeline disconnects the radio). Sample formats: `Cs16` (what the probe sends) and `Cs8`
(accepted). Bodies over 16 MB are rejected.

## Limits today

- **Local only:** hopper detection, tracking and following are hidden with a probe (see *Sweep*). The sweep
  itself is over the link, assembled on the phone, but hasn't been run on the Pixel yet.
- **Transmit needs a fast link for raw replay:** OOK and FSK deflate 10–100×, but replaying a raw capture is
  noise-like and needs close to the full 128 Mbit/s (8 MSPS). That works on good Wi-Fi, not through Cloudflare or
  cellular: the phone then runs dry and the gaps show as underruns in the TX summary.
- **Wideband envelope:** with *Filter Envelope* off, the envelope is the channel's. A channel-only link can't
  carry the whole band.
- **LAN key at rest:** the desktop keeps each phone's LAN key as is in `probe-devices.json` (the handshake needs
  it), so that file admits its holder to the phones' LAN listeners. A phone paired before LAN links has no key:
  pair it again.
- **Plain `http://` desktops:** a desktop paired at an `http://` address gets the token in clear. Use the LAN
  HTTPS endpoint or the public hostname instead.
- **After the phone app's process is killed:** the probe doesn't restart by itself. The radio's USB connection belongs to
  the process, so start it again from the app. A foreground service is rarely killed, but force-stop and
  low-memory kills can still end it.

## Planned (plan A)

- *Done:*
  - One app on the phone: the *Desktop view* tab shows the desktop's oscilloscope (see
    [RadioSignalProbe/README.md](../../RadioSignalProbe/README.md#desktop-view-tab)).
  - The connection direction is reversed: the phone dials a WebSocket on the desktop's own address, replacing
    the earlier plan of Tailscale for the stream.
  - Pairing, device tokens, *Forget this desktop* and *Revoke* are in (see [Pairing](#pairing)).
  - HTTPS on the LAN with a pinned key, and *Ignore certificate trust*, are in (see [Trust](#trust-one-address-two-paths)).
  - The outbox: full-rate recordings are made on the phone and uploaded into Captures (see [Outbox](#outbox-full-rate-recordings)).
  - Background streaming: the probe runs in a foreground service, with the screen off or the app closed (see
    [RadioSignalProbe/README.md](../../RadioSignalProbe/README.md#background-streaming)).
