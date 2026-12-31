# Multi-radio architecture (Level5)

Status: all six phases are built. The sections up to "Hardware notes" record the design agreed for supporting several
radios at once; the "Phase … so far" sections describe what was built, and where it differs, they are right.

## Goals

- Several radios at once: local HackRFs, cheap RTL-SDRs (receive only), several Android or SBC probes, and a
  simulated radio. Each radio runs its own independent pipeline. There are **no combined FFTs** across radios.
- Pin a radio to a frequency band, for example when a specific antenna is attached.
- Tools ask a **resource scheduler** for a radio and never talk to a radio directly.
- Priorities: real-time analysis (Oscilloscope) > transmit > passive listening (Listening Post).
- Lower-priority work **pauses and resumes gracefully** instead of stopping.
- The Probes card on Home grows into a **Radio Manager** for every radio and probe.

## Where we start (Level4/Level5 tip, 296d670)

`RadioPipeline` is a DI singleton that owns one `device`, plus one `TxRxLock` semaphore that hands the radio out in
FIFO order with no way to interrupt the holder. The Listening Post holds a lease indefinitely, so a transmission
waits behind it. Tuning (frequency, rate, gains, `DsoSettings`) lives on the pipeline, and leases restore it
afterwards (`EndRawRx`). One `_availableProbe` is swapped in as *the* device. Simulation is the `device == null`
branch. Frequency correction (`TuningCorrection`) is global and only the Listening Post applies it.

## Building blocks

### Radio registry and hosts

- `RadioRegistry` holds one `RadioHost` per radio: local HackRFs (by serial), RTL-SDRs, each probe, and the
  simulated radio. Plug and unplug events come from discovery and from the OS later.
- `RadioHost` owns its `IRadioDevice`: opening, health, reconnecting, the amplifier-off safety rules and disposal.
  It also carries the radio's identity and the user's `RadioProfile`.
- A stable `RadioId`: `hackrf:<serial>`, `rtlsdr:<serial or usb path>`, `probe:<device id>`, `sim`.

### Capabilities

Each radio reports what it can do: receive and transmit ranges, minimum and maximum sample rate, the usable fraction
of the sample rate, a DC keep-out zone, sweep, transmit, channelizing, band packing, and a link budget for probes.
The scheduler and the Listening Post coverage planner match against these instead of type checks.

### Radio profile (user configuration, persisted)

Each profile holds a display name, an enabled flag, and the frequency correction: ppm, its source
(FM / loopback / manual) and when it was measured. It also lists **antenna profiles**, each with:

- the frequency ranges it covers;
- a pin mode:
  - **hard**: the radio only accepts jobs inside those ranges;
  - **soft**: it prefers jobs inside them;
  - **none**;
- and a *TX allowed* flag.

"Auto" radio selection follows these profiles. There is **no per-tool radio picker**: tools show which radio they
got and why they are paused.

### Resource scheduler

Tools submit long-lived **jobs**. The scheduler binds and unbinds radios (**leases**) over a job's lifetime:

```csharp
var job = scheduler.Submit(new RadioRequest { Priority = Priority.Interactive, Needs = ..., Preemptible = true });
job.Bound   += lease  => Start(lease);          // a radio was handed over
job.Unbound += reason => PauseKeepState(reason); // preempted, or the radio was lost
```

Placement rules, in order:

1. If an idle radio fits, use it. Never interrupt a job when a free radio fits.
2. Otherwise interrupt the lowest-priority job that can be interrupted on a radio that fits.
3. Otherwise put the request in a queue, ordered by priority and then arrival time.

Tie-break between radios that fit:

1. A radio pinned to the band wins.
2. Otherwise the cheapest radio that can do the job, so an RTL takes receive work and keeps the HackRF free.
3. Otherwise a radio already tuned nearby.

Transmit rules:

- **A keyed transmission always finishes.** A looping transmission can be interrupted between repeats.
- Queued transmissions run back to back while a **batch budget of about 2 s** lasts. The budget only matters when an
  Interactive job is waiting. Background jobs wait until the TX queue is empty, then resume after a delay of about
  300 ms, so a burst of button presses doesn't restart streams repeatedly.
- Later, a **TX mixer**: transmissions that fit within one sample bandwidth are frequency-shifted, summed and scaled
  by 1/N. They must share TX gain and amplifier settings.
- Receive jobs within a few MHz of an active transmission are marked *contaminated*, so the Listening Post doesn't
  log our own transmission as a station.

**Gang leases**: one job may need several radios at once (calibration). It takes all of them together or none, which
avoids deadlock.

**Sharing one radio** between tools is deferred. If it is added, it will be a read-only *tap* on another job's
sample stream: locked tuning, no priority, and paused when its owner pauses. Hosts should be able to send the same
sample blocks to several readers, so taps stay cheap to add.

### Listening Post coverage

- A band declares **what to cover**: its span and optional channel clusters. Its current sample rate becomes only the
  preferred rate when one wide radio covers the whole band.
- A **coverage planner** splits a band into **segments**, one radio each. It prefers one wide radio, then several
  narrow ones, then partial coverage with visible gaps. Starred stations and recent activity decide what to cover
  first.
- Each segment has its own pipeline, its own `ListeningPostEngine` and **its own FFT strip**, labeled with its radio.
  A band ruler shows coverage and gaps. Only the station list spans segments: neighbouring segments overlap
  slightly, and a station belongs to the segment whose centre is nearest.
- A session is a set of bands, so **several bands at once** come for free.
- Each segment is a background-priority job. A transmission pauses only the segment on that radio. Coverage is
  re-planned only when a radio joins or leaves, or the bands change.

### Calibration

The HackRF transmits a plain tone (unmodulated carrier) at a frequency allowed on both antennas, at minimum gain with
the amplifier off. The RTL tunes about 100 kHz away and measures the tone with a long FFT, interpolating the peak.

- The result is the RTL's ppm **relative to the HackRF**.
- Adding the HackRF's ppm from FM broadcast (`TuningErrorEstimator`) gives the absolute value.
- Measuring at two frequencies confirms the error scales as ppm rather than being a fixed offset.
- It runs as a gang-lease job and can re-run in the background while radios are idle.

Frequency correction moves onto each radio and applies to **every** tool, including transmit.

### Radio Manager (replaces the Probes card)

- Every radio: USB, probes (pairing and trust move here), and the simulated radio. Each shows its status, current
  job, queue, antennas and pins, ppm, link speed, and live data rate and drops.
- A scheduler timeline showing who held which radio and who was interrupted.
- **USB topology**: the controller, hub chain and port of each local radio. libusb port paths are matched to Windows
  `DEVPKEY_Device_LocationPaths`, with `CM_Get_Parent` for names. It shows MB/s added up per controller and hub, and
  warns on a shared hub (one 480 Mbps link) or a shared older USB 2 (EHCI) controller. Plug and unplug come from
  `CM_Register_Notification`.
  - A **bandwidth test** runs the selected radios together for about 10 s and reports drops.
  - Probes report their own topology (a Pi 3 B shares one USB 2 link with its Ethernet).

## Hardware notes

- HackRF is half-duplex: transmitting on a HackRF requires taking it away from whatever it was receiving.
- RTL-SDR:
  - about 2.4 MSPS stable, 24–1766 MHz, receive only, no hardware sweep;
  - its samples are unsigned 8-bit, converted to signed 8-bit (subtract 128) in the driver so nothing downstream
    changes;
  - duplicate serials (`00000001`) are common, so identify it by USB path and suggest `rtl_eeprom`.
- A HackRF at 20 MSPS is about 40 MB/s, the practical limit of one USB 2 link.

## Phase 2 so far

- `RadioScheduler` (`RadioSignal/Radios/RadioScheduler.cs`) implements the placement rules, preemption, the TX batch
  budget and the resume delay above. Since then it has a fourth priority, Monitor, below Background: Telemetry Hub, and
  Sky Watch logging with no page open. Tools hold a `RadioLease` and watch `PreemptRequested`. Preemption is
  cooperative: the scheduler asks, and the holder gives the radio back.
- `RadioPipeline` asks the scheduler before every session in place of the old `TxRxLock`, pinned to its own radio:
  - Oscilloscope live stream and sweep: Interactive.
  - Transmissions: Transmit. A loop may be stopped after a full pass.
  - Listening Post raw and packed leases: Background, preemptible.
  - With no radio connected, a local lock keeps simulated sessions one at a time as before.
- The Listening Post pauses when preempted. It keeps its engine, stations and recordings, shows "Paused: …", and
  reopens the band on the same tuning when the radio is free. This was verified on a HackRF: the Oscilloscope took the
  radio and the Listening Post resumed after.

- **Per-radio pipelines** (`RadioPipelines`):
  - The main pipeline keeps whatever radio it has attached, and the Oscilloscope, sweeps and transmissions use it.
  - Every other radio gets its own `RadioPipeline.ForRadio` on first use, starting from the main pipeline's gains.
    Disposing it hands the radio back open, and it goes away when its radio leaves the registry.
  - At startup every local HackRF and RTL-SDR is opened into the registry (`Radios:OpenAllAtStartup=false` turns this
    off). A radio another program holds is skipped.
- **The Listening Post picks its first radio** with `RadioScheduler.Place` (the user can add, move and remove radios after,
  see phase 4): one wide enough for the band (the band's sample
  rate) and allowed on it, a free one before interrupting anyone, and one the main pipeline doesn't use before the one
  it does. So with two HackRFs, transmitting or using the Oscilloscope doesn't pause listening. Its page's gain
  controls follow the radio it uses.

Still to do in phase 2:

- The Oscilloscope and sweeps still use the main pipeline only. Placing them needs their UI state to follow the chosen
  pipeline. Transmissions can go out on another free radio (see "Phase 6 and transmit routing").

## Phase 3 so far (several probes)

- Every connected phone is a radio of its own in the registry. A new phone becomes the main radio only when asked,
  when it is the same phone redialing, or when there is no radio at all. It no longer replaces another probe in use.
- **Disconnecting**: the Probes page's Disconnect marks the probe held (`ProbeDeviceRegistry.SetHeld`, kept with the
  pairing) and closes its links, which ends any session on them. Its redials are refused and it isn't dialed until
  Connect. (Parking a radio in the registry, the first version, is gone.)
- The scheduler ranks a radio on this computer before a remote probe (after band pins). The Listening Post can use
  any probe that packs a band, on that probe's own pipeline.
- The Probes page shows each probe as the main radio, in use by a tool (the lease owner), connected, connected with no
  radio plugged in, or disconnected.

## Phase 4 so far (Listening Post coverage)

- `CoveragePlanner` splits a band over radios too narrow for it:
  - A radio that samples as fast as the band asks takes it whole, exactly as defined (the usual case with a HackRF).
  - Otherwise, starting with the widest radio, each takes a run of neighbouring channels that fits its clean span
    (rate × usable fraction). It is tuned halfway between two of its channels, so its DC spike lands on none, and keeps
    the band's FFT bin width. Leftover channels are gaps.
  - `ListeningPostOptions.With` gives a segment its own tuning and exactly its channels.
- `ListeningPostService` splits a band only when none of the band's radios is wide enough; a local radio that takes it whole
  runs as a single segment. Only a probe, which packs the band, runs without segments, and it can't take part in a
  split. Each segment opens its radio through that radio's own pipeline and runs its own engine on its own channels, so
  no station is found twice. Each pauses and resumes on its own, and learns its radio's FM correction on its own.
- **Radios per band**: a band starts on one radio, and the user adds others with *+ Radio*, drags them between bands, or
  takes them off. They join and leave while the band plays, and dragging a segment retunes it. A band left with no radio
  stays open and silent.
  - The first segment drives the frames to the page. The spectrum is taken point by point from the segment whose
    channels it lies among, with nothing averaged across radios.
  - A ruler over the spectrum labels each radio's stretch, dashed while paused, and hatches what is not covered.
- Tested with three fake RTL-SDRs on FM: three segments and a gap, frames flowing, every lease released on stop.
  The one-HackRF path is unchanged, checked live: 15 FM stations.

- **Several bands at once** (`ListeningPostHub`):
  - Each band is a Listening Post session of its own (radios, engine, stations and recordings), shown as a stacked panel.
    Bands are chosen in the band picker, and any can be closed while another stays open.
  - One browser audio connection plays every band: the hub attaches it to every session. Since the mixer is keyed by
    kHz, a band that overlaps one already open can't be added.
  - A radio is in one band at a time. When every radio that could listen is on another band, an added band says so and
    waits for one to be given to it. Checked live: FM on the HackRF on top, Airband on simulated air below.

## Phase 5 so far (Radio Manager)

- `/radios` (a Home card, and linked from Probes) lists every radio in the registry. For each it shows the status
  (in use by which tool, giving it back, idle, powered down, disabled), the main radio, what the radio can do, its
  antenna and pins, and its frequency correction.
  - Actions: *Make main* (moves the Oscilloscope and transmissions to that radio), and a scan for radios plugged in since.
  - Each radio's settings: name, enabled, auto power-down (RTL-SDRs), one antenna (ranges typed as `902-928, 433.05-434.79`, pin mode, TX allowed),
    and a manual ppm correction.
- A scheduler card lists the current leases (tool, priority, radio, since) and the waiting queue, live.
- `RadioPipeline.DetachRadio` lets go of the main radio without closing it. Connecting skips disabled radios. `RadioScheduler.AskToGiveBack` asks a preemptible holder to give a radio back.

- **Per-radio correction**: every tuning of a radio is corrected by its profile's ppm (`RadioPipeline.CorrectionPpm`).
  The Listening Post learns from FM broadcast into the profile of the radio it used
  (`RadioRegistry.LearnCorrection`: blended, never over a calibration or a typed value). The old global value seeds
  the only local radio once.
- **Timeline**: the scheduler keeps its last 500 events. The Radio Manager draws the last 10 minutes, one lane per
  radio, and lists recent events.
- **USB topology** (`UsbTopology`, Windows cfgmgr32): the controller, hubs and port of each HackRF/RTL-SDR (matched by
  VID/PID and serial), live MB/s, and warnings for radios behind one hub or on one controller.
- **Bandwidth test** (`BandwidthTest`): every local radio at its full rate (2.4 MSPS for an RTL-SDR) at once for 10 s, MB/s received and
  transfers dropped. It takes its radios with `RadioScheduler.AcquireAllAsync` (several radios for one job, taken in
  id order so two such jobs can't deadlock).
- **Calibration** (`Calibration`): the reference transmits a weak carrier (minimum TX gain, amplifier off, its own
  correction applied). The target listens 100 kHz above with raw tuning, finds the tone (2^20-point FFT, interpolated
  peak, at least 20 dB clear) and gets `ppm = (offset − (tone − tuned)) / tuned`, saved as a Loopback correction. The
  scheduler checks that the reference's antenna may transmit there. It has only been tested in simulation: it needs
  two local radios.

## Phase 6 and transmit routing

- **TX mixer** (`TxMixer`, `RadioPipeline.TxMixing`, on by default):
  - A transmission waiting for its radio registers as pending if it could be mixed: plays once, one frequency, and
    sent to a real radio.
  - Whichever gets the radio first takes the waiting ones that fit: same amplifier setting, all carriers within 75 % of
    the 8 MSPS rate (±3 MHz), each at most 4 s, at most 8 in a mix.
  - It renders each to baseband as the transmit path would, shifts each to its offset from the common centre, sums them
    scaled by 1/N, and sends the result once. Every caller's task completes with it, or fails or is cancelled with it.
  - The others still queue and go alone.
- **Routing**: the main pipeline's `TxRouter` (set by `RadioPipelines`). When the main radio is busy and another local
  radio is free and may transmit there, the transmission goes to that radio's pipeline with the same TX settings. Its
  completion is reported on the main pipeline, where the pages listen. With the main radio free, nothing changes.
- Both are tested with fake radios only: mixed carriers at their offsets at half strength, and a transmission routed to
  a spare while the Oscilloscope holds the main radio. Nothing was transmitted for real.

## Phases (each can be merged and works on its own)

1. **Registry, hosts, capabilities, profiles.** `RadioPipeline` attaches to a host from the registry, and probes
   register as hosts, so several probes are visible. Behaviour is otherwise unchanged.
2. **Scheduler, jobs and leases, priorities, interrupting, the TX queue and batch budget.** Port the Listening Post
   to pause and resume, and transmit to the queue, then the Oscilloscope. Per-radio pipeline sessions.
3. **Several probes** at once as independent radios.
4. **RTL-SDR driver** and the Listening Post segment model with the coverage planner.
5. **Radio Manager page**: profiles, pins, USB topology, bandwidth test, timeline. Then calibration.
6. **TX mixer.**
