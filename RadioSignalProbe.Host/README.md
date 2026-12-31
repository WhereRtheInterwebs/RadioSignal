# RadioSignal probe for Windows and Linux

`radiosignal-probe` does the same job as the Android probe app, on a PC, a Linux box or a Raspberry Pi. It streams a
HackRF or an RTL-SDR to a paired RadioSignal desktop. It reuses the probe code in `RadioSignal/Remote`:

- it dials the desktop, trying its LAN address first and then its public one;
- it listens on LAN port 5317 so the desktop can dial in (and on 5318 and up for a second radio and more);
- it keeps the outbox of full-rate recordings and uploads them when the desktop isn't streaming.

The main differences from the phone app: it opens the radio directly instead of through Android's USB permission, it
has no screen, and you pair it with a command instead of a QR scan.

## Build

Ready-made builds for Windows, Linux and the Raspberry Pi are on the
[releases page](https://github.com/WhereRtheInterwebs/RadioSignal/releases), and the desktop's Probes page links to them. To
build it yourself, self-contained, so the machine needs no .NET runtime:

```powershell
dotnet publish RadioSignalProbe.Host -c Release -r win-x64 --self-contained -o publish/probe-win-x64
dotnet publish RadioSignalProbe.Host -c Release -r linux-x64 --self-contained -o publish/probe-linux-x64
dotnet publish RadioSignalProbe.Host -c Release -r linux-arm64 --self-contained -o publish/probe-linux-arm64
```

The Windows build includes `hackrf.dll`, `libusb-1.0.dll` and `rtlsdr.dll`. On Linux, install libhackrf and librtlsdr
from the distribution.

It serves every radio plugged in, each as a radio of its own on the desktop: a board with a HackRF and an RTL-SDR
shows both on the Probes page, and tools can use them at the same time. Each radio has its own links: the first
listens on LAN port 5317, the second on 5318, and so on. USB is checked every
5 seconds. A radio that is unplugged leaves its link up, and one plugged in later takes a link that has no radio at once. When
every link has one already, the probe restarts to give the new radio a link of its own, once nothing is streaming.
`--serial` serves only the radios whose serial ends with what it's given. The outbox of full-rate recordings goes with
the first radio only.

## Pair

### From the desktop, by typing its code (on the LAN)

This works like the phone app's "a desktop found this phone" flow.

1. Start the probe. It listens on LAN port 5317 while it isn't paired, and its log shows its LAN address.
2. On the desktop's **Probes** page, choose **Add a probe › PC › On this network** (or **Raspberry Pi**), enter that
   address and click **Call the PC**. The desktop finds the probe unpaired, shows a 6-digit code and waits for the
   probe. The probe's log says which desktop wants to pair.
3. Type the code into the probe:
   - **In a terminal** (`radiosignal-probe run`): type the 6 digits and press Enter.
   - **As a service**: run `radiosignal-probe pair 554586` as the service's account (see below). The command gives
     the code to the running service, or answers the desktop itself if no service is running.

The two sides then pair over the LAN within a few seconds.

The code never crosses the network. Both sides run SPAKE2, a password-authenticated key exchange keyed by the code,
so someone else on the LAN gets at most one guess. The probe drops a code after one try, and the desktop's code dies
after 5 wrong ones. The desktop's address and certificate pin come over the link that the exchange authenticated.

### With the pairing link

1. On the desktop, open **Probes › Add a probe › PC › Somewhere else**, check the address the PC reaches
   this desktop at, and click **Show pairing code**.
2. Click **Copy pairing command**.
3. Run the copied command on the probe machine. Use the same account the service runs as, because the pairing lives
   in the service's data folder:

   - **Windows**: an administrator prompt (the data is in `%ProgramData%\RadioSignalProbe`).
   - **Linux**: `sudo -u radiosignal-probe /opt/radiosignal-probe/radiosignal-probe pair "<link>"`.

If the probe can't reach the desktop's address, `pair "<link>"` waits up to 5 minutes while the desktop finishes pairing over
the LAN. That only works while the service isn't running, because the service holds LAN port 5317.

A running service picks up a new pairing within a few seconds. `unpair` forgets the desktop and tells it, and
`status` shows the pairing, the LAN address and the radios.

Options: `--name` sets the name desktops show (the default is the computer's name). `--serial` serves only the HackRF or
RTL-SDR whose serial ends with it. `--data` uses another data folder. Each can also be set through an environment variable:
`RADIOSIGNAL_PROBE_NAME`, `RADIOSIGNAL_PROBE_SERIAL` and `RADIOSIGNAL_PROBE_DATA`.

## Run

Run it in a terminal with `radiosignal-probe`. Press Ctrl+C to stop.

### As a Windows service

1. Install the WinUSB driver for the HackRF with Zadig. If the desktop app already uses this HackRF locally, it's
   already installed.
2. From an administrator prompt:

   ```powershell
   sc.exe create RadioSignalProbe binPath= "C:\RadioSignalProbe\radiosignal-probe.exe run" start= delayed-auto
   ```

   ```powershell
   sc.exe start RadioSignalProbe
   ```

The service runs as LocalSystem and logs to the Windows Application event log. Allow TCP 5317 in
Windows Firewall so the desktop can dial in (5317–5318 with two radios):

```powershell
New-NetFirewallRule -DisplayName "RadioSignal probe" -Direction Inbound -Protocol TCP -LocalPort 5317-5318 -Action Allow -Profile Private
```

### As a systemd service (Linux, Raspberry Pi)

```sh
sudo apt install libhackrf0 rtl-sdr    # bring the udev rules that give the plugdev group the radios
sudo useradd --system --no-create-home --groups plugdev radiosignal-probe
sudo cp -r publish/probe-linux-arm64 /opt/radiosignal-probe
sudo cp /opt/radiosignal-probe/radiosignal-probe.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now radiosignal-probe
journalctl -u radiosignal-probe -f
```

The data is in `/var/lib/radiosignal-probe`.

If the HackRF isn't accessible to `plugdev` on your distribution, add `/etc/udev/rules.d/53-hackrf.rules` and replug
the HackRF:

```
ATTR{idVendor}=="1d50", ATTR{idProduct}=="6089", SYMLINK+="hackrf-one-%k", MODE="660", GROUP="plugdev"
```

On a Raspberry Pi 3 or another board on 2.4 GHz Wi-Fi, the link carries about 40 Mbit/s (measured, see
[Benchmarks](#benchmarks-raspberry-pi-3-b)). Keep the desktop's rate low there: it streams the filtered channel, not
the raw band. Power the board properly: a Pi 3 on a weak supply, or with a HackRF on its own USB ports, runs at half speed.

## Raspberry Pi with no screen: set up over Bluetooth

A board with no keyboard or screen gets its Wi-Fi and its pairing over Bluetooth LE, from the desktop's Probes page
in Chrome or Edge on any device near it (a PC with Bluetooth, or an Android phone that opens the desktop's page).

### Flash the probe image (no SSH needed)

The quickest way: build an image with the probe already installed, and flash it to every board's card.

1. Build it on Windows, with Docker Desktop running:

   ```powershell
   .\RadioSignalProbe.Host\image\build-pi-image.ps1
   ```

   It publishes the probe for linux-arm64, downloads the newest official **Raspberry Pi OS Lite (64-bit)** (kept in
   `publish\pi-image\cache`, checked against its SHA-256), installs the probe into it with `linux/install-pi.sh
   --image`, and writes `publish\pi-image\radiosignal-probe-<date>-arm64-lite.img.xz`. It takes about 10 minutes.
   `-Base <url of an .img.xz>` starts from a given release instead of the newest. On Linux, run
   `image/build-pi-image.sh` as root directly (it needs arm64 binfmt, which Docker Desktop has).
2. Flash it with Raspberry Pi Imager (**Choose OS › Use custom**, and **No** to OS customisation) or any card writer.
3. Put the card in the board and power it on. The first boot takes a minute or two (it grows the file system to fill
   the card). Then it advertises **RS Probe** over Bluetooth: carry on with *Set up* below.

What the image does on its own, so the board needs nothing typed into it:

- **Bluetooth and Wi-Fi on.** Raspberry Pi OS starts its radios soft-blocked, and keeps Wi-Fi off until a Wi-Fi
  country is set. `radiosignal-probe-radios.service` turns both on at every boot. Until it has a country, the Wi-Fi
  uses the world domain (2.4 GHz channels 1-11). The Probes page sends the country with the first network.
- **Its own name.** On first boot each board renames itself `rs-probe-xxxx`, from the end of its serial number
  (`radiosignal-probe-firstboot.service`), and that's the name desktops show. Its device id, SSH host keys and machine
  id are all made on the board, not in the image.
- **Updates from its desktop.** `radiosignal-probe-update.path` installs new probe builds the paired desktop sends
  (see *Update a probe* below), so a fix doesn't mean flashing the card again.
- **No login prompt and no user.** The image has no account and SSH off. To get in for debugging, set a user and SSH
  in Imager's OS customisation when you flash (it writes cloud-init's `user-data` on the boot partition), or plug
  in a screen and keyboard and add one. A name set in Imager replaces `rs-probe-xxxx`.

### Or install over SSH (once per board)

1. Flash **Raspberry Pi OS Lite (64-bit)** with Raspberry Pi Imager. For the install, turn on SSH and either plug in
   Ethernet or give Imager a Wi-Fi network.
2. On the desktop, publish for 64-bit ARM and copy it over:

   ```powershell
   dotnet publish RadioSignalProbe.Host -c Release -r linux-arm64 --self-contained -o publish/probe-linux-arm64
   ```

   ```powershell
   scp -r publish/probe-linux-arm64 pi@raspberrypi.local:radiosignal-probe
   ```

3. On the Pi:

   ```sh
   cd radiosignal-probe && sudo sh linux/install-pi.sh --name "Attic probe" --wifi-country US
   ```

   It installs libhackrf, librtlsdr, BlueZ and NetworkManager, keeps the DVB-T TV driver off RTL-SDR dongles,
   creates the service's user, lets it change Wi-Fi (a polkit rule),
   turns Bluetooth and Wi-Fi on at every boot (`radiosignal-probe-radios.service`), and starts the service. Running
   the script again updates the probe by hand; after this, the Probes page updates it (*Update a probe*
   below). `--wifi-country` is optional: the Probes page sets it too.

   Bluetooth setup is **open** by default: while the probe is unpaired, anyone in range can set it up, with no code.
   To require one, add `--setup-code`: the script prints an 8-digit code for the board's label
   (`sudo -u radiosignal-probe /opt/radiosignal-probe/radiosignal-probe setup-code` shows it again, `setup-code off`
   drops it). See *How it's secured* for what open setup gives away.

### Set up

1. On the desktop's **Probes** page, choose **Add a probe › Raspberry Pi**, say where it will be, click **Find a probe** and pick
   **RS Probe** in the browser's list. The page connects (a few seconds on a Pi 3: the key exchange is slow on its
   CPU). A probe with a setup code asks for it first.
2. **Wi-Fi**: **Scan**, pick the network, type its password, check the Wi-Fi country in the small box (it starts as
   the probe's country, or this desktop's region when the probe has none), **Add**. The eye in the password box
   shows it for 15 seconds. Add as many as you like; the one added last wins when several are in range. The probe joins
   the network at once if it has no Wi-Fi yet.
3. **Pair with this desktop**. A network still typed in the form is added first (the button says so). The probe
   dials this desktop: at its LAN address, or for **Somewhere else** the one under **It reaches this desktop at**. If it can't reach that (the page is on `localhost`, or the address is
   behind Cloudflare Access), the page dials the probe on the LAN instead, as soon as the probe reports its address.

The probe then shows under **Paired devices** and streams once a radio is plugged in. Later, **Find a probe** on the
same desktop opens it straight away: add or forget networks, click a saved one to change its password, or **Unpair**
it (it can then be set up again, by this or another desktop). While the probe is connected, the **Wi-Fi** button on its
row changes its networks over the probe link, with no Bluetooth.

**Revoke** on the Probes page tells a connected probe to forget the desktop. It doesn't reach one that isn't connected, so the probe still thinks it's paired. The
desktop keeps that probe's pairing key for this: the next **Find a probe** on that probe unpairs it, then carries on
with setup.

### Update a probe (no reflash, no SSH)

A paired Linux probe takes new probe software from its desktop, over the link it has or the LAN. It keeps everything in
`/var/lib/radiosignal-probe` (its device id, pairing, Wi-Fi country, outbox), its Wi-Fi networks and its name.

1. The desktop downloads released builds by itself (see [Versions](#versions)). To send one of your own, build the bundle:

   ```powershell
   .\RadioSignalProbe.Host\image\build-probe-update.ps1
   ```

   It publishes the probe for linux-arm64 (`-Runtime linux-x64` for a PC), stamps it with the probe's version as a
   local build (`1.0.0-dev.202612181530+e553d35`, see [Versions](#versions)), and writes
   `publish\probe-update\radiosignal-probe-linux-arm64.tar.gz` with a `.json` manifest. The desktop looks there (set
   `Probe:UpdateFolder` for another folder).
2. On the **Probes** page, click **Update** on the probe's row, which is there when a newer build is. The desktop sends the
   bundle (about 40 MB: well under a minute on a Pi 3's Wi-Fi). With no newer build known the button is **Check version**: it
   shows what the probe runs, and lets you send an older build or the same one again.
3. The probe installs it and restarts. The row follows along, and ends with *Updated: it runs …*, or says why not.

What happens on the board: the probe service (unprivileged, read-only system) only stages the bundle in
`/var/lib/radiosignal-probe/update`. `radiosignal-probe-update.path` sees it and starts the root helper
(`linux/radiosignal-probe-update.sh`), which:

- checks the bundle with the installed probe binary: size, SHA-256, runtime (linux-arm64), and the desktop's signature;
- unpacks it beside the install and runs `radiosignal-probe version` to see it runs on this board;
- swaps it into `/opt/radiosignal-probe` (the old one stays in `/opt/radiosignal-probe.previous`), refreshes the units,
  and restarts the probe;
- waits up to 2 minutes for the new version to say it started (and still run 10 s later). If it doesn't, it puts the
  previous version back and restarts that. The Probes page then says *didn't start, so the probe went back to …*.

An update works without a radio plugged in and beside a stream (the stream drops while the probe restarts, and the page
dials it again after). It goes over the link the probe has, LAN or not; a probe with no link is dialed on the LAN, unless
it is set to *WAN only*. An update replaces the probe and its units only, not Debian packages: a build that needs a new package takes
`install-pi.sh` or a new image.

### Versions

The probe has a version of its own, apart from the desktop's: `<Version>` in `RadioSignalProbe.Host.csproj`. Bump it
when the probe changes (this project, or what it uses from `RadioSignal/Remote` and `RadioSignal/Hardware`), and only
then: desktop-only changes never need a probe release.

- **Releases.** When the default branch has a version with no `probe-v<version>` release yet,
  `.github/workflows/probe-release.yml` publishes one: the linux-arm64 and linux-x64 bundles with their manifests, a Windows zip,
  then a ready-to-flash Raspberry Pi image. On a pull request it fails when the probe changed but the version didn't,
  and warns when the shared code it uses changed.
- **The desktop fetches them.** It reads the repository's releases a little after it starts and when the Probes page opens (at most hourly; Check now any time)
  (`Probe:ReleaseRepo`, default `WhereRtheInterwebs/RadioSignal`; `Probe:CheckReleases=false` turns it off), and
  downloads a runtime's bundle, checked against its manifest's SHA-256, only when a paired probe on that runtime runs
  an older version. It keeps them in `%LOCALAPPDATA%\RadioSignal\probe-releases` and offers whichever is newer, the
  release or a local build, signed with its own update key as before.
- **Local builds** (`build-probe-update.ps1`, `build-pi-image.ps1`) are pre-releases of the csproj version, stamped
  with the UTC build time and commit: `1.0.0-dev.202612181530+e553d35`. They rank below `1.0.0` and above `0.9.x`, so
  bump the version when you start a probe change and your builds show as updates. `-Release` stamps the version exactly.
- Builds from before probe versions (`2026.1214.1530+e553d35`) rank below every numbered version.

The Probes page compares them (`RadioSignal.Remote.ProbeVersion`): a newer bundle shows as `1.0.0 → 1.1.0` with an
**Update** button.

**A board flashed before LAN updates** (the image from before this feature) has no update helper: flash the current
image once, or run `install-pi.sh` on it. The Probes page says so when you click **Check version**.

How updates are secured:

- **Only the paired desktop gets in.** An update goes over the paired probe link, or over a LAN link of its own with the
  same handshake, keyed by the pairing's LAN key, and encrypted. Anyone else on the LAN is turned away before anything is
  sent.
- **Only the paired desktop's builds are installed.** The desktop signs each bundle with its own update key (ECDSA
  P-256, `%LOCALAPPDATA%\RadioSignal\probe-update-key.pem`, made the first time it pairs a probe), and hands the
  public half to the probe when it pairs, over the pairing's authenticated link. The probe keeps it with the pairing;
  the root helper installs only bundles signed by that key. Pairing with another desktop moves updates to it, and an
  unpaired probe takes none. A probe paired by a desktop older than LAN updates has no key: pair it again.
- **The trade-off:** the pairing file belongs to the probe's own account, so code that had already taken over the
  probe service could put its own key there and get root through an "update". That account already owns the radio
  and the network; for a board that must hold the line, fix the key in the image instead
  (`build-pi-image.ps1 -UpdateSigner <pem>`, or `install-pi.sh --update-signer <pem>`, with the desktop's
  `probe-update-signer.pem`). It then takes updates from that key only, whatever it is paired with.

### How it's secured

The Bluetooth link itself isn't encrypted or bonded, so nothing on the board needs pairing with a phone or PC. The
security is in the messages instead, the same way as typed-code pairing over the LAN:

- **Every session is encrypted.** The desktop and the probe run a SPAKE2 key exchange, and everything after it (Wi-Fi
  passwords, the pairing invite) is sealed with AES-GCM under its keys. Someone who only listens learns nothing.
- **Open setup (the default) proves nobody's identity.** While a probe is unpaired, anyone in range can set it up
  before you do. And a device that pretends to be "RS Probe" would get the Wi-Fi password you type for it. Set up
  new probes where that's unlikely, or use a setup code.
- **With a setup code**, the exchange is keyed by it, with key confirmation. The code never crosses the air.
  Someone pretending to be either side gets one guess per try. After 5 wrong tries, each next try waits 30 s, then
  1 minute, doubling up to 15 minutes.
- **Once paired, only the paired desktop gets in**, with the LAN key from its pairing. The code (or open setup) works
  again only after unpairing.
- The browser only carries bytes. The exchange and the encryption run on the desktop server, so a phone's browser
  never sees the Wi-Fi password in clear either.

Not covered yet: someone with the SD card can read the pairing (and the setup code). And a probe whose desktop is
gone for good (reinstalled, or its probe list deleted) stays paired with it: run `radiosignal-probe unpair` on the
board, or flash it again.

### What the board needs

The probe only depends on systemd, NetworkManager (Wi-Fi) and BlueZ (Bluetooth), so other boards running Debian or
Armbian work the same way (use `--hci` if the adapter isn't hci0). `--no-bluetooth`, or `RADIOSIGNAL_PROBE_BLUETOOTH=0`
in the unit, turns the setup service off.

## Benchmarks: Raspberry Pi 3 B

`radiosignal-probe bench` runs the Android app's developer tests (`RadioSignal/Diagnostics/ProbeBenchmarks.cs`,
shared by both), so a board's numbers compare directly with a phone's. The radios must be free, so stop the service
first. Each test prints the SoC temperature, the clock cpufreq asked for, and on a Pi whether the supply is low.

```sh
sudo systemctl stop radiosignal-probe
/opt/radiosignal-probe/radiosignal-probe bench all > bench.log    # ~6 min on a Pi 3, CPU tests then each radio
/opt/radiosignal-probe/radiosignal-probe bench rx hackrf 2.4 channel    # or one test: dsp, fft, copy, packedbench [MSPS],
                                                                       # rx hackrf|rtl <MSPS> [channel], packed hackrf|rtl <MSPS> <channels>
sudo systemctl start radiosignal-probe
```

The flashed image has no user and SSH off. To get a shell without reflashing (and keep the pairing), put the card in
a PC and add a one-shot `firstrun.sh` to the boot partition, started by appending
`systemd.run=/boot/firmware/firstrun.sh systemd.run_success_action=reboot systemd.unit=kernel-command-line.target`
to `cmdline.txt`. The script creates a user with an SSH key, runs `systemctl enable ssh`, strips those arguments
from `cmdline.txt` and deletes itself. Editing the cloud-init `user-data` doesn't work on a board that has
already booted: the `instance_id` in Raspberry Pi OS's `meta-data` isn't the `instance-id` key that cloud-init
reads, so changing it doesn't make cloud-init run again.

**Measured 2026-12-18** on a Raspberry Pi 3 Model B v1.2 (4× Cortex-A53 at 1.2 GHz, 1 GB), Raspberry Pi OS trixie
64-bit, kernel 6.18, .NET 10.0.16 self-contained, libhackrf 2024.02.1. HackRF One (firmware 2026.01.3) and Nooelec NESDR
SMArt v5 (R820T) on a powered USB hub, Pi on a proper supply: no under-voltage during the run, 39–47 °C, no thermal
throttling. Same tests as the Pixel 9 (10 s per RX run, 915 MHz for RX and channelizing, 98 MHz for the packed band).
Raw logs: [docs/benchmarks/pi3b-2026-12-18.txt](../docs/benchmarks/pi3b-2026-12-18.txt).

| | Pixel 9 ([numbers](../RadioSignalProbe/README.md)) | Pi 3 B, HackRF One | Pi 3 B, NESDR SMArt v5 |
|---|---|---|---|
| RX throughput, no DSP | 99.9% at 10 / 20 MSPS (HackRF); 99.7% at 2.4 / 3.2 (RTL) | 99.8% at 2.4, 99.9% at 10, 100% at 20 MSPS, 0 host drops (21 firmware shortfalls at 20) | 99.5% at 2.4, 99.6% at 3.2 MSPS, 0 drops |
| Live RX + channelizing (200 kHz channel) | 10–11.5% at 2.4 (RTL), 27% at 10, 37% at 20 MSPS | **24%** at 2.4 MSPS (M=8); at 10 and 20 MSPS it can't keep up (98%, 77% / 36% of bytes kept) | **25%** at 2.4, **32%** at 3.2 MSPS |
| Live packed band, 5 stations | 27.5–37% at 2.4 (RTL; was 37–39% on one core), 60% at 20 MSPS (before the change) | **54.5%** at 2.4 MSPS, 99.6% of bytes kept (was 99%, 96% kept, on one core); 10 and 20 MSPS still can't keep up | **56%** at 2.4 MSPS, 99.4% kept (was 99%, 96% kept) |
| Live packed band, 10 stations | 35.6–41% at 2.4 (RTL; was 39–41%) | **80%** at 2.4 MSPS, 99.5% kept | **80%** at 2.4 MSPS, 98.4% kept (was 65% kept) |
| *Packed benchmark* at 2.4 MSPS, per 1 s of signal | conversion 2 ms, bank 17 / 33 / 112 ms (0 / 5 / 25 ch) | conversion 18 ms, bank 167 / 270 / 671 ms spread over 8 pieces (one core: 505 / 875 / 2380 ms), encode 140 / 636 ms (5 / 25 ch) | (same CPU) |
| *DSP benchmark*, 1 s of 20 MSPS | convert 6.7 ms, shifted FIR 81 ms (all cores), kernel 178 ms (one core) | convert 126 ms, shifted FIR 2136 ms, kernel: scalar 11828 ms, Vector128 6293 ms | (same CPU) |
| Copy, one thread | 37 GB/s (span), 20 GB/s (`Array.Copy`) | 1.3 GB/s by every method | |
| Wi-Fi to the desktop (2.4 GHz ch 1, −50 dBm, 130 Mbit/s link rate) | — | 37–41 Mbit/s, three 10 s TCP runs from the Pi | |

What it shows:

- **USB keeps up; the CPU is the limit.** Even 20 MSPS from the HackRF arrives whole when nothing else runs. The
  Pi 3's USB 2.0 port is shared with its Ethernet chip, and a few firmware shortfalls at 20 MSPS are the only sign of it.
- **The probe's job, one channelized stream, fits at 2.4–3.2 MSPS with room to spare**, on either radio:
  a quarter to a third of all four cores. The cost is close to linear in the sample rate (~10% per MSPS), so 10 MSPS
  doesn't fit. Keep a Pi 3 at the RTL-SDR's rates, even with a HackRF.
- **The Listening Post's packed band fits a Pi 3 at 2.4 MSPS: 5 stations easily, 10 just.** At first it didn't
  (99% of real time for 5 stations, bytes lost): the bank ran on one core, which was faster on the Pixel, and one
  A53 core can't do it in real time. On the Pi spreading is ~3× faster (the *FFT sizes* split at 4096 points: 607% of
  real time on one core, 193% over 8 pieces). Now the packer picks per machine (`BandPacker.PickParallelism`: it
  times a run of blocks each way and keeps spreading only at ≤ 80% of one core's time); the Pi picks 8 pieces every
  time. The live test still encodes on the same thread; the probe itself encodes on a second one, so it has more room.
  Raw logs: [docs/benchmarks/pi3b-2026-12-18-parallel-split.txt](../docs/benchmarks/pi3b-2026-12-18-parallel-split.txt).
- **Vector128 (NEON) is the right shifted-FIR kernel on the A53 too.** The first run's kernel test said scalar was
  ~7% faster (5930 vs 6330 ms), but that was the test, not the core: it called the kernel through a delegate on
  tiered code, where profile-guided optimization specialized the lone scalar loop ~3× beyond what it does inside the
  FIR (16662 ms with `DOTNET_TieredPGO=0`). Forcing scalar into the real shifted FIR made it **78% slower** (3817 vs
  2142 ms, all cores). The test now times both kernels inlined and fully optimized, as the FIR runs them: scalar
  11828 ms, Vector128 6293 ms.
- **PGO slows the probe's channelizer on the Pi by about a quarter.** Turning it off (`DOTNET_TieredPGO=0`),
  alternating runs with it on, supply ok throughout:

  | Pi 3 B, HackRF One | PGO on | PGO off |
  |---|---|---|
  | Live RX 2.4 MSPS + channelizing (200 kHz) | 27.9–29.1% of real time | **21.5–22.3%** |
  | Live packed band at 2.4 MSPS, 5 stations | 54.3–54.9% | 52.2–52.5% |
  | Live packed band at 2.4 MSPS, 10 stations | 81.5% (one run 92%) | 80.0–80.6% |
  | Shifted FIR, 1 s of 20 MSPS, all cores | 2136–2140 ms | 1754–1757 ms |
  | Streaming channelizer, 256 KB / 2 MB blocks | 2454–2463 / 2307–2312 ms | 2041–2079 / 1936–1940 ms |
  | Real-tap FIR; shifted-FIR kernel alone | 951–954 ms; 6294 ms | 953 ms; 6293 ms |

  Only the shifted FIR gains, by 16–18%: the kernel timed alone is the same either way, so it's how PGO compiles
  the FIR's loop around it, not the kernel. The packed band barely changes (its FFTs gain nothing). On the Pixel 9
  it makes no difference: shifted FIR 76.0–77.9 ms with PGO off against 75.5–76.6 ms on, chunked 100–104 against
  99–109 ms (three runs each; raw logs in
  [docs/benchmarks/pixel9-2026-12-18-parallel-split.txt](../docs/benchmarks/pixel9-2026-12-18-parallel-split.txt)).
  The RTL-SDR wasn't on the Pi for these runs. So the service unit (`radiosignal-probe.service`) now sets
  `DOTNET_TieredPGO=0`; boards get it with their next install or LAN update, which copy the unit. It applies to every
  Linux install that uses the unit (x64 too, unmeasured there), not to Windows or to `bench` run by hand (prefix
  `DOTNET_TieredPGO=0` to match the service).
- **The Wi-Fi carries a channelized stream easily** (one 200 kHz station is ~9.6 Mbit/s), but not the raw band:
  2.4 MSPS as 8-bit I/Q is 38.4 Mbit/s, right at the link's limit, and a 5-station packed band would need 46 Mbit/s.
- The Pi is ~20–35× slower than the Pixel 9 core for core, much more than the clock alone (1.2 vs 3.1 GHz) would
  suggest: the A53 is an in-order core with narrow NEON, and its LPDDR2 memory is ~25× slower to copy.

### Under-voltage halves the Pi 3

The first run, with the HackRF and the RTL-SDR on the Pi's own USB ports and the board on a weaker supply, came out
almost exactly 2× slower on every CPU test. The firmware had pulled the ARM clock to **600 MHz**:
`vcgencmd get_throttled` said `0x50005` (under-voltage now, throttled now, and both since boot), and the kernel logged
`hwmon hwmon1: Undervoltage detected!` 21 s after boot and every few minutes after. cpufreq kept reporting
1200 MHz throughout, so the usual clock readings don't show it. Raw logs:
[docs/benchmarks/pi3b-2026-12-18-undervoltage.txt](../docs/benchmarks/pi3b-2026-12-18-undervoltage.txt).

| At 600 MHz (under-voltage) | At 1.2 GHz (proper power) |
|---|---|
| shifted FIR, 1 s of 20 MSPS: 4131 ms | 2128 ms |
| live channelizing at 2.4 MSPS: 38–39% (HackRF and RTL-SDR) | 24–25% |
| live channelizing at 3.2 MSPS (RTL-SDR): 66% | 32% |
| packed band at 2.4 MSPS, 5 stations: 51% (HackRF) / 49% (RTL) of bytes kept | 96% |
| copy: 0.9 GB/s | 1.3 GB/s |

USB throughput was unaffected (RX alone still arrived 99.4–100%), so a probe on weak power still streams one
channel at 2.4 MSPS. It just has half the headroom, and a Pi that browns out further reboots or corrupts its card.
What fixed it: the Pi on a higher-current supply (the official 5.1 V 2.5 A one is the reference) and both radios on a
powered USB hub. A HackRF alone can draw ~500 mA, close to what a Pi 3 can give all four ports together. Even then the
kernel logged two short dips at power-on, while the hub and radios came up, and none after.

To check a Pi: `bench` marks every line with `UNDER-VOLTAGE` from the board's supply monitor
(`/sys/class/hwmon/*/in0_lcrit_alarm` of `rpi_volt`, readable without root). By hand: `sudo vcgencmd get_throttled`
(bit 0: under-voltage now, bit 2: throttled now, bits 16 and 18: since boot) and `sudo dmesg | grep -i voltage`.

The probe watches it too, so it isn't missed again: `run` polls that alarm every 2 s, logs when under-voltage starts
and ends, and tells the desktop within ~2 s (the DeviceStatus message, with no battery). While it lasts, the desktop's
Probes page and the home page's radio status say *"Under-voltage: the board slows to half speed. Use a 5.1 V 2.5 A
supply and put radios on a powered hub."*, and a notice pops up on whatever page is open (at most every 10 minutes for a probe). Once the alarm has been
off for 10 s it turns into a quieter *"Had under-voltage since 14:02 (3 times)"* note, which stays until the probe
restarts or you click **Dismiss** (that desktop forgets the dismissal when it restarts; a new event shows the full
warning again). Boards without `rpi_volt` (a PC, other boards) report nothing, and older desktops ignore the flags.

## Security

The pairing file holds the device token.

- **Windows**: it is encrypted with DPAPI's machine scope, so a copy on another computer is useless. Any
  administrator on this machine can read it.
- **Linux**: it is readable only by the service's user (mode 0600, in a 0700 folder).

## Known gaps

- **Battery and charging state**: not reported, unlike the phone app.
- **Bluetooth setup**: Linux only (BlueZ). It isn't offered by the Windows probe, or the Android app, which has a
  screen. The browser has to be Chrome or Edge: Firefox and Safari have no Web Bluetooth, and neither has the
  desktop's app window.
