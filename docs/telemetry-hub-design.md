# Telemetry Hub: a background listener for digital signals

Status: **built**, all six phases. The questions the first draft left open were settled on 2026-12-29; see
[Decisions](#decisions). What differs from the design, and what is still untried, is in [As built](#as-built).

## Goals

- Listen on chosen frequencies for digital packets, unattended, on whatever radio is spare. Two uses set the bar: a
  weather station that sends about every 30 seconds, and a remote whose button may be pressed at any time.
- Work with **decoded fields**, not raw hex: "Outdoor temperature 4.2 °C", "Fan remote: Light".
- Tell devices that share a protocol apart, and remember each one's name and field layout.
- Keep a log of the readings, and pass them on: call a URL, or publish them over MQTT.
- Start and stop by hand. While started, keep running with no page open, and after the app restarts.

### Not goals

- Finding or working out unknown signals. The Oscilloscope and Packet Analyzer do that; Telemetry Hub links to them.
- Rolling codes (KeeLoq). The serial can identify the remote, but the encrypted part is not decoded.
- Frequency hoppers, in the first versions.

## What existed already

As of the first draft; everything in the last column has been built since.

| Need | Already in the code | Missing |
|---|---|---|
| Decode pulses into packets | `ProtocolDecoderEngine.Analyze` | Limiting it to chosen protocols |
| Fields with scaling and units | `PacketDissectorEngine.Dissect` | – |
| Several layouts per protocol | `ProtocolSignature.FieldLayouts` | Choosing one by who sent the packet |
| Many channels from one stream | `FftChannelBank` | – |
| Bands split over radios | `CoveragePlanner` | A version not tied to Listening Post options |
| Radios shared by priority | `RadioScheduler` | A level below Background |
| Pause and resume | The Listening Post and Sky Watch loops | – |
| A log | `PacketHistoryManager`, which merges equal packets and lives in memory | A log on disk with one entry per event |
| Webhooks | `TelecommandWebhookService`, **incoming** only | Outgoing calls |
| MQTT | – | All of it |

## Terms

- **Watch**: what to listen for: a frequency or band, and the protocols to accept there.
- **Burst**: one stretch of signal between two silences. It usually holds the same packet several times.
- **Event**: what one burst (or one held button) meant: a device, its field values, a time, and a repeat count.
- **Device**: a known transmitter: a protocol, a layout, the field values that identify it, and a name.

## How it fits together

```
radio ─► channel bank ─► burst finder ─► decoder ─► event grouping ─► device match ─► log ─► webhooks, MQTT
         (per segment)   (per channel)                                     │
                                                                           └─► inbox, when no device matches
```

The receiver (up to event grouping) goes in `RadioSignal/TelemetryHub/`, with no UI dependency, so it can be tested on
recordings. The service, storage, webhooks and MQTT go in `RadioSignalUI/Services/TelemetryHub/`: one singleton, shared by
every page.

## Radios

### A priority below Background

Telemetry Hub would hold a radio for days. A request only takes a radio from a holder with a *lower* priority, so at
Background it would keep the only radio from the Listening Post and Sky Watch for good. It gets a level of its own:

```
Interactive   Oscilloscope, sweeps
Transmit      transmissions
Background    Listening Post, Sky Watch
Monitor       Telemetry Hub, and Sky Watch logging with no page open   (new)
```

What changes:

- `RadioPriority.Monitor`, below `Background`.
- The hold after a transmission (`ResumeDelay`) checks for exactly `Background`; it must cover `Monitor` too.
- `RadioPipeline.OpenRawRxAsync` always asks at Background; it needs a priority argument.
- The Radio Manager's priority names, timeline colour and legend need the new level.
- The Radio Manager's **Make main** refuses a radio that is in use. With Telemetry Hub on it, that would be always, so it
  must ask Telemetry Hub to give the radio back first.

The other side of this: a Listening Post left running keeps the radio, and Telemetry Hub waits. The page says so.

### Hold the radio, no timed windows

Telemetry Hub keeps its radio until something more important wants it. Taking a radio only around an expected
transmission was considered and set aside:

- A button press has no schedule, so any watch for remotes needs the radio all the time.
- A 4 s window every 30 s would free about 87 % of a radio, but whatever borrowed it would be interrupted twice a
  minute.
- One RTL-SDR can cover a whole band, so holding a radio is cheap.

It could return later for one case: two watches too far apart for the only radio to hear together.

The interval is still learned for each device, for the "overdue" warning below.

### Placing watches on radios

- Watches close enough together share a radio. A segment is a centre, a rate and the channels in it.
- An RTL-SDR at 2.4 MSPS has about 1.92 MHz of clean bandwidth, so one covers all of 433.05–434.79 MHz (1.74 MHz).
- **Keep the centre off likely signals.** The middle of that band is 433.92 MHz, exactly where most devices send and
  where a receiver has its DC spike. There is about 90 kHz to spare on each side, so the centre moves by up to that
  much. For a single-frequency watch the centre sits well to one side.
- When a radio is taken, the segment asks again for **any** radio that fits, not only the one it had.
- With too few radios, watches are served in the order listed and the rest show "No radio free". Nothing rotates.
- Pins, disabled radios and ppm corrections apply as they do for every other tool.
- A remote probe serves a segment if it can pack a band: it sends just the watches' channels (`OpenPackedRxAsync`), since
  the raw band doesn't fit the link.

## Receiver

1. **Channels.** Each segment feeds an `FftChannelBank`. A single-frequency watch is one channel, 200 kHz wide by
   default. A band is a row of such channels overlapping by half, because cheap transmitters are often tens of kHz off.
2. **Burst finder.** Each channel tracks its noise floor and marks where the power rises above it. A burst ends after a
   silence longer than the longest sync gap of the accepted protocols (15 ms for the AcuRite 606TX), with a floor of
   about 30 ms. It keeps some noise on both sides, which the slicer needs to set its threshold. A lone click is not a
   burst: at least 1 ms must be above the noise. What is heard on ten or more channels at once, 1 MHz or more apart and
   about as strong on each, is interference and is not decoded, unless it stands out on a channel.
3. **Decoder.** The *whole* burst goes to the slicer and `ProtocolDecoderEngine`. The Oscilloscope instead decodes
   fixed frames (1,000,000 samples, 125 ms at 8 MSPS) on their own, so a packet across two frames can be lost. That is
   acceptable on a live display, but not for a sensor that sends twice a minute.
4. **Length cap.** A long burst is decoded in overlapping pieces: a first one after 0.4 s, so a held button shows at once,
   then 1.5 s pieces that overlap by 0.5 s. A channel that stays on for more than 5 s is shown as "Busy" instead of
   filling memory.
5. **One result per transmission.** Overlapping channels can hear the same burst; the strongest copy wins.

Between bursts the decoder does nothing, so the steady cost is the channel bank and the power tracking. A wide band's
splitting is spread over several cores (one per 2.5 MSPS, at most 8 and at most half of them): 129 channels at 20 MSPS took
one core 27-40 ms of every 50 ms, and take eight 6 ms.

### Decoder changes

- **An accepted-protocol list for `Analyze`.** Filtering afterwards is not enough: when two protocols read the same
  bits, the decoder keeps only one, which may be the one the watch did not ask for.
- **Registered protocols only.** Guessed decodes must be dropped, and `IsKnownSignature` can't tell them apart: the
  generic Manchester decoder sets it too, and so does generic NRZ when it finds a sync word. With an accepted list,
  `Analyze` skips its generic decoders altogether.
- **Layout checksums.** The decoder checks the protocol's own checksum. A layout's checksum is only evaluated by
  `Dissect`, so device matching must reject packets that fail it.

## Events

Repeats of a packet are one event. Later packets are new events even when nothing changed: the same temperature
30 seconds later is a new reading.

- Equal packets less than 500 ms apart belong to one event. A held button is one event, with a repeat count and a
  duration.
- An event is reported as soon as it is **trusted**, not when it ends, so a button acts at once. The repeat count and
  duration are filled in afterwards.

When an event is trusted:

| Packet | Rule |
|---|---|
| Has a checksum, and it is valid | One copy is enough |
| No checksum, known device | Two copies, adjustable per device |
| No checksum, unknown device | Two copies to reach the inbox; it is never passed on |

Protocols without a checksum are short and simple, and noise does decode as them now and then.

## Devices

### Matching

A layout can't be looked up by address alone, because the layout says where the address *is*. So a device stores all
three: the protocol, the layout, and the values of its identity fields.

```json
{
  "id": "b1f0…",
  "name": "Living room fan",
  "protocol": "Generic 12-bit",
  "layout": "Fan remote",
  "identity": { "Address": "19" },
  "keep": ["Button"],
  "minCopies": 2
}
```

For each packet, every device of that protocol reads its identity fields with its own layout. The device whose values
match is the sender.

- Identity is stored as **field values**, not bit positions. Correcting a layout in Protocol Studio then carries over,
  as it does for Telecommand devices.
- If two devices match, the one with more identity bits wins. If they tie, both are shown as a conflict and the
  event is not passed on.
- If a layout is renamed or deleted, its devices show "Layout missing" and stop matching. They do not fall back to the
  protocol's own fields, which would log wrong values.
- A layout says nothing today about which fields are the identity. The first version guesses from names (Address, ID,
  Serial, Channel) and lets the user change it. An "identifies the device" flag on the field can follow.

### Inbox

A trusted packet that matches no device goes to the inbox. The first one from a new sender puts a count on the Inbox and
on the Home card, once per sender rather than once per packet. This is only for packets that a registered protocol
decodes; finding other signals stays with the Oscilloscope.

**Grouping.** An unknown sender has no confirmed layout, and grouping by exact bits would give a weather station a new
entry with every change of temperature. So the inbox groups by the likely identity fields of the protocol's layouts:

- The first layout that has any, and whose checksum passes, is used. The protocol's own fields are tried first.
- With no such layout, packets are grouped by exact bits.

The entry shows how it was grouped, since it is a guess until the sender is added as a device.

**Adding a sender as a device:**

1. Pick a layout. Each candidate shows this packet's values, and layouts whose checksum fails are ruled out.
2. Confirm the identity fields. A preview shows which inbox packets the device would claim.
3. Name it and switch on the fields to use.

**Ignoring a sender** you don't care about, such as a neighbour's sensor, ends its alerts, log entries and stored
signal, and deletes the signal already kept. It can cover:

- this sender (the same identity fields), which is the default;
- only this exact packet;
- every unknown sender of this protocol on this watch. Named devices are still heard.

Ignored senders are listed in the settings, where each can be brought back.

**Seeing what it was.** The latest burst of each unknown sender is kept as raw I/Q, and the next one replaces it. "Open
in Packet Analyzer" shows it as a waveform. Naming or ignoring the sender deletes it, and a total size limit drops the
oldest first. A setting, **Keep signals of unknown senders**, turns this off. It is on by default; with it off, the
inbox still alerts and shows the decoded bits.

### Sensors that change their ID

The AcuRite 606TX picks a new ID when it powers on, so changing its battery makes it look like a new device. When a
known device goes silent and an unknown one with the same protocol and layout appears, the inbox offers **"This is
Outdoor sensor"**, which updates the identity and keeps the name, history, webhooks and MQTT topics. It is
never automatic: the new one could be a neighbour's.

### Telecommand devices

A `.device` file already holds a layout and shared fields such as the address. It can be imported as a device here.
The two stay separate afterwards: one describes what we send, the other what we hear.

## Log

SQLite, which the UI project already uses, at `%LocalAppData%\RadioSignal\telemetry-hub.db`. Watches, devices,
webhooks and the MQTT connection are settings and go in `telemetry-hub.json` beside it.

- **Events**: time (UTC), device, protocol, bits, copies, duration, frequency, signal strength, radio.
- **Values**: one row per kept field: the number, the text shown, and the unit.
- **Coverage**: when each watch was and wasn't listening, and why.

The packet's bits are always stored, so a layout corrected later can recompute old values. That is an explicit action,
because it rewrites history.

Coverage keeps the log honest: "no packets from 14:02 to 14:10" means something different when the Oscilloscope had
the radio.

Events of named devices are kept for 90 days and inbox entries for 7 days, both adjustable. A device sending every 30
seconds makes 2,880 events a day, so about 260,000 in 90 days.

### Overdue

For a device that sends regularly, the usual interval is learned from its events, ignoring gaps in coverage. After
four missed intervals it is marked "Overdue", which can fire a webhook and is published over MQTT.
Time not spent listening never counts.

## Webhooks

A webhook belongs to a device and has a trigger, a method, a URL, optional headers and an optional body.

**Triggers:** every event; a kept field changed; a field equals a value (Button = Light); a number crosses a threshold,
with a margin so it doesn't flap; overdue, and heard again. Each has an optional minimum time between calls.

**Placeholders** use double braces, because JSON bodies are full of single ones:

| Placeholder | Example |
|---|---|
| `{{Temperature}}` | `4.2` (enums and on/off fields give their label) |
| `{{Temperature.text}}` | `4.2 °C` |
| `{{Temperature.raw}}` | `542` |
| `{{device}}`, `{{time}}`, `{{eventId}}` | `Outdoor sensor`, `2026-12-29T14:02:11Z`, … |

Values are escaped for where they land: URL-encoded in a URL, JSON-escaped in a JSON body. An unknown placeholder is an
error when saving, not an empty string when sending.

**Delivery:**

- Calls run on their own queue and never hold up the receiver.
- Timeout 10 s. Network errors, 429 and 5xx are retried three times with growing pauses; other 4xx are not.
- A call older than 5 minutes is dropped, so an outage doesn't end in a flood of old button presses.
- Retries can deliver twice. `{{eventId}}` lets the receiver notice.
- Redirects are not followed.
- The page shows each webhook's last calls and a **Test** button that sends the latest event.

## MQTT

One connection to a broker, set up in the settings: address, port, TLS, user and password. Each device then has a switch
to publish it.

- **State:** one JSON message per event with the kept fields, on `radiosignal/telemetry-hub/<device id>/state`. The id
  stays the same when a device is renamed or its sensor changes its ID.
- **Retained or not:** sensor readings are retained, so a subscriber that connects later gets the last one. Button
  presses are not, or a restart of the subscriber would replay the last press. A device is marked as a sensor or a
  remote for this.
- **Home Assistant discovery**, optional: a retained message describes each kept field, so the device appears there by
  itself. Numbers become sensors with their unit, on/off fields binary sensors, and remotes events. Removing a device or
  switching it off clears those messages.
- **Availability:** a sensor is offline while it is Overdue, and every device is offline while Telemetry Hub is stopped or
  the connection is lost. A short pause for another tool does not count, so entities don't flicker.
- **When the broker is away:** the latest reading of each sensor is sent on reconnecting. Button presses from meanwhile
  are dropped.

The client library is MQTTnet.

## Safety

These apply to webhooks and MQTT alike.

- **Our own transmissions.** With two radios, one can hear the other send a Telecommand button. If that fires a webhook
  that presses the button again, it loops. Events that overlap one of our transmit leases are logged as "sent by us"
  and are not passed on.
- **Anyone can send a fixed code.** The page warns that such devices shouldn't open doors or disarm alarms.
- **Secrets.** Webhook tokens and the MQTT password are stored in plain text in the settings file, and masked on the
  page and in logs.

## Page

`/telemetry-hub`, laid out like the other tools:

- **Top bar:** Start/Stop, and the state in words: "Listening on RTL-SDR 1", "Paused: Oscilloscope has the radio".
- **Devices:** a card each, with the kept values large, when it was last heard, and an Overdue mark.
- **Inbox:** unknown senders, with a count.
- **Timeline:** the log as a picture, the time not listened for shaded. Compact, the default, has everything on one line,
  colored by device; Rows has a row for each device and each protocol of unknown senders. Clicking a mark or dragging over a time narrows the log to it.
- **Log:** filtered by device and time, with coverage gaps drawn in, and CSV export.
- **Settings**, a card on the right that collapses to a rail like the Packet Analyzer's: watches, webhooks, MQTT, ignored senders, how long to keep things.

Start and Stop belong to the service. Closing the last page does not stop it, unlike the Listening Post, which stops
unless it is recording. If it was running when the app closed, it starts again with the app.

## Phases

Each can be merged and is useful alone.

1. **Receive and log.** The Monitor priority, the burst receiver, one or more single-frequency watches, events, the log,
   Start/Stop, and a plain page showing each protocol's own fields.
   *Done when the weather station is logged overnight, with gaps explained.*
2. **Devices.** Matching, the inbox with ignoring and kept signals, choosing layouts, kept fields,
   "This is …", and import from `.device`.
   *Done when two remotes with one protocol and different layouts are told apart.*
3. **Webhooks.** Triggers, placeholders, delivery, and the guard against our own transmissions.
4. **MQTT.** Publishing, Home Assistant discovery, availability. It reuses the queue and guard from phase 3.
   *Done when the weather station and a remote appear in Home Assistant by themselves.*
5. **Bands and overdue.** Whole-band watches, several segments, learned intervals. Overdue is added to webhooks and MQTT.
6. **Probes.**

### Testing

- **Receiver:** packets synthesized from known signatures (`SynthesizeTimingsForSignature`), with noise and frequency
  error added, cut at every offset so none is lost on a buffer boundary. Then saved captures.
- **False decodes:** hours of pure noise through the receiver, counting events. This checks the trust rules.
- **Scheduler:** Monitor gives way to Background, and gets a radio back afterwards.
- **Matching, grouping, ignoring, webhooks, MQTT:** plain unit tests with a fake clock, HTTP handler and MQTT client.
- **On a real radio:** the weather station overnight, and a remote pressed 50 times, counting what was caught.

## Risks

- **Gain.** A remote in the same room and a weather station outside differ greatly in strength. Each
  radio has its own gain in each watch, set by hand, and the page warns on clipping. An automatic setting is harder than in Sky Watch, because there is too
  little traffic to judge by.
- **Load.** The cost of a full band of overlapping channels on one RTL-SDR is an estimate until measured in phase 5.
- **Weak FSK signals.** Finding bursts by power alone may miss signals that a filter matched to them would catch.

## Decisions

Settled with the user on 2026-12-29:

1. **Name:** Packet Watch at first; renamed to Telemetry Hub on 2026-12-30.
2. **Priority:** the Listening Post and Sky Watch always win. With one radio, leaving either running stops Telemetry Hub,
   and its page says why.
3. **Restart:** if it was running when the app closed, it starts again with the app.
4. **Oscilloscope packets:** not logged. The log shows a gap while the Oscilloscope has the radio.
5. **Retention:** 90 days for named devices, 7 days for the inbox, both adjustable.
6. **Unknown senders:** alert that something is there and let the user see what it was, with a way to ignore a sender and
   a setting to keep no signals.
7. **MQTT:** wanted as well as webhooks. Building it after webhooks is this document's choice.

## As built

The receiver is in `RadioSignal/TelemetryHub/`, and the service, log, webhooks and MQTT in
`RadioSignalUI/Services/TelemetryHub/`. The page is `/telemetry-hub`. Settings are in `telemetry-hub.json`, the log in
`telemetry-hub.db` and the kept signals in `telemetry-hub-signals/`, under `%LocalAppData%\RadioSignal` or
`TelemetryHub:DataDirectory`.

It was called Packet Watch until 2026-12-30. Files under the old name (`packet-watch.*`) are renamed at the first start,
or at a later one if another running app has them open. `/packet-watch` leads to the new page. The MQTT topics
moved from `radiosignal/packet-watch/…` too: the retained ones are cleared from the broker at the first connection.

To try it without a radio, run with `--TelemetryHub:Simulate=true`: two weather stations and a remote, made up as radio
samples and heard by the real receiver, with a log of their own.

Learned on real radios on 2026-12-29 (a HackRF and two RTL-SDRs, a few minutes):

- **A gain is always set.** A stream opened without one keeps what the radio's last user chose. On a HackRF that was 0
  dB: its samples never changed, and the rounding noise looked like a busy channel. Until one is set, a radio gets
  24 + 20 dB if it is a HackRF and 32 dB if it is an RTL-SDR (which clipped at 44 dB). The page says when a gain is too low to hear
  anything.
- **Gain belongs to a radio in a watch** (`WatchSpec.Gains`), and is set live from the watch's status line. Watches that
  share a radio are set together. The noise floor is learned anew after a change, or a higher gain would look busy for
  minutes. A gain saved before this, one for all radios (`WatchSpec.Gain`), is used until a radio has its own.
- **Busy** is judged only after the first second. Only pieces of something that never stops are skipped. A packet sent
  while the noise is high is still decoded.
- A sender near 433.99 MHz, about every 50 s, is decoded as a Hormann HSM remote whose bits change. It is
  probably a sensor with no protocol here. "Ignore all unknown Hormann HSM" silences it.

The inbox lists senders by when they appeared, not when last heard, so that rows don't move under the mouse.

Not tried yet:

- A remote probe, on real hardware or through a test.
- Home Assistant. MQTT itself is tested against a real broker inside the test process.
- A whole night, a remote pressed 50 times, and the load of a full band on one RTL-SDR.
