# RadioSignal probe for Windows and Linux

`radiosignal-probe` does the same job as the Android probe app, on a PC, a Linux box or a Raspberry Pi. It streams a
HackRF to a paired RadioSignal desktop. It reuses the probe code in `RadioSignal/Remote`:

- it dials the desktop, trying its LAN address first and then its public one;
- it listens on LAN port 5317 so the desktop can dial in;
- it keeps the outbox of full-rate recordings and uploads them when the desktop isn't streaming.

The only differences from the phone app: it opens the HackRF directly instead of through Android's USB permission, it
has no screen, and you pair it with a command instead of a QR scan.

## Build

Self-contained, so the machine needs no .NET runtime:

```powershell
dotnet publish RadioSignalProbe.Host -c Release -r win-x64 --self-contained -o publish/probe-win-x64
dotnet publish RadioSignalProbe.Host -c Release -r linux-x64 --self-contained -o publish/probe-linux-x64
dotnet publish RadioSignalProbe.Host -c Release -r linux-arm64 --self-contained -o publish/probe-linux-arm64
```

The Windows build includes `hackrf.dll` and `libusb-1.0.dll`. On Linux, install libhackrf from the distribution.

## Pair

### From the desktop, by typing its code (on the LAN)

This works like the phone app's "a desktop found this phone" flow.

1. Start the probe. It listens on LAN port 5317 while it isn't paired, and its log shows its LAN address.
2. On the desktop's **Probes** page, under **Connect to a phone on the LAN**, enter that address and click
   **Connect**. The desktop finds the probe unpaired, shows a 6-digit code and waits for the probe. The probe's log
   says which desktop wants to pair.
3. Type the code into the probe:
   - **In a terminal** (`radiosignal-probe run`): type the 6 digits and press Enter.
   - **As a service**: run `radiosignal-probe pair 554586` as the service's account (see below). The command gives
     the code to the running service, or answers the desktop itself if no service is running.

The two sides then pair over the LAN within a few seconds.

The code never crosses the network. Both sides run SPAKE2, a password-authenticated key exchange keyed by the code,
so someone else on the LAN gets at most one guess. The probe drops a code after one try, and the desktop's code dies
after 5 wrong ones. The desktop's address and certificate pin come over the link that the exchange authenticated.

### With the pairing link

1. On the desktop, open **Probes › Pair a phone** and show the code.
2. Click **Copy pairing command**.
3. Run the copied command on the probe machine. Use the same account the service runs as, because the pairing lives
   in the service's data folder:

   - **Windows**: an administrator prompt (the data is in `%ProgramData%\RadioSignalProbe`).
   - **Linux**: `sudo -u radiosignal-probe /opt/radiosignal-probe/radiosignal-probe pair "<link>"`.

If the probe can't reach the desktop's address, `pair "<link>"` waits up to 5 minutes while the desktop finishes pairing over
the LAN. That only works while the service isn't running, because the service holds LAN port 5317.

A running service picks up a new pairing within a few seconds. `unpair` forgets the desktop and tells it, and
`status` shows the pairing, the LAN address and the HackRF.

Options: `--name` sets the name desktops show (the default is the computer's name). `--serial` picks one HackRF by the
end of its serial number. `--data` uses another data folder. Each can also be set through an environment variable:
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
Windows Firewall so the desktop can dial in:

```powershell
New-NetFirewallRule -DisplayName "RadioSignal probe" -Direction Inbound -Protocol TCP -LocalPort 5317 -Action Allow -Profile Private
```

### As a systemd service (Linux, Raspberry Pi)

```sh
sudo apt install libhackrf0            # brings the udev rule that gives the plugdev group the HackRF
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

On a Raspberry Pi 3 or another board on 2.4 GHz Wi-Fi, the link carries about 20-30 Mbit/s. Keep the desktop's rate
low there: it streams channelized audio, not raw I/Q.

## Security

The pairing file holds the device token.

- **Windows**: it is encrypted with DPAPI's machine scope, so a copy on another computer is useless. Any
  administrator on this machine can read it.
- **Linux**: it is readable only by the service's user (mode 0600, in a 0700 folder).

## Known gaps

- **Unplugging the HackRF**: the probe doesn't notice. Plug it back in and restart the service
  (`systemctl restart radiosignal-probe`, or `sc.exe stop`/`start`).
- **Battery and charging state**: not reported, unlike the phone app.
- **RTL-SDR dongles**: not used yet, although the library already has `RtlSdrDevice`.
