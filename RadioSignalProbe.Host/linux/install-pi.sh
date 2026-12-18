#!/bin/sh
# Installs the RadioSignal probe as a headless service: on a Raspberry Pi with Raspberry Pi OS Lite (64-bit), or any
# Debian-family board with systemd, NetworkManager and BlueZ. Run it on the board, as root, from the published folder:
#
#   sudo sh linux/install-pi.sh [--name "Attic probe"] [--wifi-country US] [--setup-code | --no-setup-code]
#                               [--update-signer probe-update-signer.pem]
#
# build-pi-image.sh runs it with --image inside the image it builds: it then starts nothing and leaves the board's
# name, device id and setup to its first boot.
#
# It installs libhackrf, librtlsdr, BlueZ and NetworkManager; keeps the kernel's DVB-T driver off RTL-SDR dongles;
# creates the radiosignal-probe user (plugdev for the HackRF or RTL-SDR, bluetooth for the setup service, netdev for
# Wi-Fi); copies the probe to /opt/radiosignal-probe; lets that user change Wi-Fi through a polkit rule; installs the
# root helper that takes updates from the paired desktop over the LAN; and starts the service. Run it again to update
# by hand.
#
# Bluetooth setup is open by default: while unpaired, anyone in range can set the probe up from a Probes page.
# --setup-code makes an 8-digit code the desktop must enter (printed at the end); --no-setup-code drops it again.
# Without either, an update keeps whatever the probe had. The Wi-Fi country can also be set later, over Bluetooth.
# Updates are installed only when signed by the update key the paired desktop handed over when it paired.
# --update-signer fixes one desktop's key instead (its probe-update-signer.pem), whatever the probe is paired with.
set -eu

NAME=""
COUNTRY=""
CODE_CHANGE=""
IMAGE=""
SIGNER=""
while [ $# -gt 0 ]; do
    case "$1" in
        --name) NAME="$2"; shift 2 ;;
        --wifi-country) COUNTRY="$2"; shift 2 ;;
        --setup-code) CODE_CHANGE=new; shift ;;
        --no-setup-code) CODE_CHANGE=off; shift ;;
        --image) IMAGE=1; shift ;;
        --update-signer) SIGNER="$2"; shift 2 ;;
        -h|--help) sed -n '2,21p' "$0"; exit 0 ;;
        *) echo "Unknown option $1" >&2; exit 2 ;;
    esac
done

if [ -n "$IMAGE" ] && [ -n "$NAME$COUNTRY$CODE_CHANGE" ]; then
    echo "--image makes one image for many boards: give each its name, country and setup code after it boots." >&2
    exit 2
fi

if [ -n "$SIGNER" ] && ! grep -q 'BEGIN PUBLIC KEY' "$SIGNER" 2>/dev/null; then
    echo "--update-signer needs the desktop's probe-update-signer.pem (a PUBLIC KEY file): $SIGNER isn't one." >&2
    exit 2
fi

if [ "$(id -u)" -ne 0 ]; then
    echo "Run this as root: sudo sh $0" >&2
    exit 1
fi

SRC="$(cd "$(dirname "$0")/.." && pwd)"
DEST=/opt/radiosignal-probe
USER_NAME=radiosignal-probe
DATA=/var/lib/radiosignal-probe

if [ ! -f "$SRC/radiosignal-probe" ]; then
    echo "No radiosignal-probe in $SRC: run this from the published linux-arm64 (or linux-x64) folder." >&2
    exit 1
fi
case "$(uname -m)" in
    aarch64|x86_64) ;;
    *) echo "This board runs a $(uname -m) system. The probe is published for 64-bit (linux-arm64 / linux-x64): use the 64-bit Raspberry Pi OS." >&2; exit 1 ;;
esac

echo "== Packages"
export DEBIAN_FRONTEND=noninteractive
apt-get update -q
# rtl-sdr brings whichever librtlsdr the release has (librtlsdr0 on Bookworm, librtlsdr2 on Trixie)
apt-get install -y -q libhackrf0 hackrf rtl-sdr bluez network-manager iw

echo "== User $USER_NAME"
for group in plugdev bluetooth netdev; do
    getent group "$group" >/dev/null || groupadd --system "$group"
done
if id "$USER_NAME" >/dev/null 2>&1; then
    usermod -a -G plugdev,bluetooth,netdev "$USER_NAME"
else
    useradd --system --no-create-home --shell /usr/sbin/nologin --groups plugdev,bluetooth,netdev "$USER_NAME"
fi
install -d -o "$USER_NAME" -g "$USER_NAME" -m 0700 "$DATA"

echo "== Files in $DEST"
systemctl stop radiosignal-probe 2>/dev/null || true
mkdir -p "$DEST"
cp -r "$SRC"/. "$DEST"/
chmod 0755 "$DEST/radiosignal-probe"

# Root helpers (linux/radiosignal-probe-radios.sh and the first-boot naming) run from here
chmod 0755 "$DEST"/linux/*.sh 2>/dev/null || true

# The HackRF for plugdev, in case the distribution's package doesn't say so
if [ ! -f /etc/udev/rules.d/53-hackrf.rules ] && ! grep -rqs 6089 /lib/udev/rules.d/ /usr/lib/udev/rules.d/; then
    echo 'ATTR{idVendor}=="1d50", ATTR{idProduct}=="6089", SYMLINK+="hackrf-one-%k", MODE="660", GROUP="plugdev"' > /etc/udev/rules.d/53-hackrf.rules
    [ -n "$IMAGE" ] || { udevadm control --reload-rules && udevadm trigger; }
fi

# RTL-SDR dongles (RTL2832U: 0bda:2832 and 0bda:2838, which NooElec, RTL-SDR Blog and most others use) for plugdev
if [ ! -f /etc/udev/rules.d/53-rtl-sdr.rules ] && ! grep -rqs 2838 /lib/udev/rules.d/ /usr/lib/udev/rules.d/; then
    cat > /etc/udev/rules.d/53-rtl-sdr.rules <<'EOF'
SUBSYSTEM=="usb", ATTRS{idVendor}=="0bda", ATTRS{idProduct}=="2832", MODE="660", GROUP="plugdev"
SUBSYSTEM=="usb", ATTRS{idVendor}=="0bda", ATTRS{idProduct}=="2838", MODE="660", GROUP="plugdev"
EOF
    [ -n "$IMAGE" ] || { udevadm control --reload-rules && udevadm trigger; }
fi

# The kernel takes an RTL-SDR as a DVB-T TV tuner, and librtlsdr can't open it while that driver holds it
cat > /etc/modprobe.d/radiosignal-probe-rtl-sdr.conf <<'EOF'
# RadioSignal probe: leave RTL-SDR dongles to librtlsdr instead of the DVB-T TV driver
blacklist dvb_usb_rtl28xxu
blacklist rtl2832
blacklist rtl2830
blacklist rtl2832_sdr
EOF
if [ -z "$IMAGE" ]; then
    # Free a dongle that is already plugged in, without a reboot
    for module in rtl2832_sdr dvb_usb_rtl28xxu rtl2832 rtl2830; do
        modprobe -r "$module" 2>/dev/null || true
    done
fi

# Wi-Fi from the Bluetooth setup: NetworkManager asks polkit, which refuses a service with no login session
cat > /etc/polkit-1/rules.d/50-radiosignal-probe.rules <<'EOF'
// RadioSignal probe: its service adds, removes and joins Wi-Fi networks for the Bluetooth setup.
polkit.addRule(function (action, subject) {
    if (subject.user == "radiosignal-probe" && action.id.indexOf("org.freedesktop.NetworkManager.") == 0) {
        return polkit.Result.YES;
    }
});
EOF

echo "== Service"
cp "$DEST/radiosignal-probe.service" /etc/systemd/system/radiosignal-probe.service
# Bluetooth and Wi-Fi on at every boot, and the Wi-Fi country the Bluetooth setup saves (that takes root)
cp "$DEST/linux/radiosignal-probe-radios.service" "$DEST/linux/radiosignal-probe-country.path" /etc/systemd/system/
# Updates from the paired desktop: the probe stages them, this root helper installs them (radiosignal-probe-update.sh)
cp "$DEST/linux/radiosignal-probe-update.service" "$DEST/linux/radiosignal-probe-update.path" /etc/systemd/system/
# (a folder published on Windows has every file executable, and systemd warns about executable units)
chmod 0644 /etc/systemd/system/radiosignal-probe.service /etc/systemd/system/radiosignal-probe-radios.service /etc/systemd/system/radiosignal-probe-country.path \
    /etc/systemd/system/radiosignal-probe-update.service /etc/systemd/system/radiosignal-probe-update.path
if [ -n "$SIGNER" ]; then
    install -D -m 0644 "$SIGNER" /etc/radiosignal-probe/update-signer.pem
    echo "Updates: only from the desktop whose key is in /etc/radiosignal-probe/update-signer.pem"
fi
if [ -n "$COUNTRY" ]; then
    echo "$COUNTRY" | tr 'a-z' 'A-Z' > "$DATA/wifi-country"
    chown "$USER_NAME:$USER_NAME" "$DATA/wifi-country"
fi
mkdir -p /etc/systemd/system/radiosignal-probe.service.d
if [ -n "$NAME" ]; then
    printf '[Service]\nEnvironment="RADIOSIGNAL_PROBE_NAME=%s"\n' "$NAME" > /etc/systemd/system/radiosignal-probe.service.d/name.conf
fi
if [ -n "$IMAGE" ]; then
    # Each board names itself on its first boot, and makes its device id on the probe's first run
    cp "$DEST/linux/radiosignal-probe-firstboot.service" /etc/systemd/system/
    chmod 0644 /etc/systemd/system/radiosignal-probe-firstboot.service
    systemctl enable radiosignal-probe-firstboot.service
    systemctl enable bluetooth NetworkManager radiosignal-probe-radios.service radiosignal-probe-country.path radiosignal-probe-update.path radiosignal-probe
    # No console prompt for a user on first boot: the board is set up over Bluetooth
    systemctl mask userconfig.service 2>/dev/null || true
    rm -f "$DATA/device-id" "$DATA/pairing.dat"
    echo "Installed into the image."
    exit 0
fi

systemctl daemon-reload
systemctl enable --now bluetooth
systemctl enable --now NetworkManager
systemctl enable radiosignal-probe-radios.service radiosignal-probe-country.path radiosignal-probe-update.path
systemctl restart radiosignal-probe-radios.service
systemctl start radiosignal-probe-country.path radiosignal-probe-update.path

CODE_LINE="$(runuser -u "$USER_NAME" -- env RADIOSIGNAL_PROBE_DATA="$DATA" "$DEST/radiosignal-probe" setup-code $CODE_CHANGE | head -n 1)"

systemctl enable radiosignal-probe
systemctl restart radiosignal-probe

echo
echo "Installed. The probe runs as the radiosignal-probe service:  journalctl -u radiosignal-probe -f"
echo
echo "   $CODE_LINE"
echo
echo "On the desktop, open Probes > Set up a probe over Bluetooth (Chrome or Edge, near this board) and pick \"RS Probe\"."
echo "With a setup code, the page asks for it: keep it, a desktop needs it again whenever the probe is unpaired."
echo "To see it later: sudo -u $USER_NAME $DEST/radiosignal-probe setup-code"
