#!/bin/sh
# Installs the RadioSignal probe as a headless service: on a Raspberry Pi with Raspberry Pi OS Lite (64-bit), or any
# Debian-family board with systemd, NetworkManager and BlueZ. Run it on the board, as root, from the published folder:
#
#   sudo sh linux/install-pi.sh [--name "Attic probe"] [--wifi-country US] [--setup-code | --no-setup-code]
#
# It installs libhackrf, BlueZ and NetworkManager; creates the radiosignal-probe user (plugdev for the HackRF,
# bluetooth for the setup service, netdev for Wi-Fi); copies the probe to /opt/radiosignal-probe; lets that user
# change Wi-Fi through a polkit rule; and starts the service. Run it again to update.
#
# Bluetooth setup is open by default: while unpaired, anyone in range can set the probe up from a Probes page.
# --setup-code makes an 8-digit code the desktop must enter (printed at the end); --no-setup-code drops it again.
# Without either, an update keeps whatever the probe had.
set -eu

NAME=""
COUNTRY=""
CODE_CHANGE=""
while [ $# -gt 0 ]; do
    case "$1" in
        --name) NAME="$2"; shift 2 ;;
        --wifi-country) COUNTRY="$2"; shift 2 ;;
        --setup-code) CODE_CHANGE=new; shift ;;
        --no-setup-code) CODE_CHANGE=off; shift ;;
        -h|--help) sed -n '2,13p' "$0"; exit 0 ;;
        *) echo "Unknown option $1" >&2; exit 2 ;;
    esac
done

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
apt-get install -y -q libhackrf0 hackrf bluez network-manager rfkill

echo "== Radios on"
if [ -n "$COUNTRY" ]; then
    if command -v raspi-config >/dev/null 2>&1; then
        raspi-config nonint do_wifi_country "$COUNTRY"
    else
        iw reg set "$COUNTRY" || true
    fi
fi
# Raspberry Pi OS ships with Bluetooth soft-blocked. systemd-rfkill keeps the unblocked state across reboots.
rfkill unblock wifi
rfkill unblock bluetooth
systemctl enable --now bluetooth
systemctl enable --now NetworkManager
if command -v raspi-config >/dev/null 2>&1 && [ -z "$COUNTRY" ] && [ -z "$(raspi-config nonint get_wifi_country 2>/dev/null)" ]; then
    echo "   Note: no Wi-Fi country is set, so the Pi's Wi-Fi stays off. Run this again with --wifi-country XX (e.g. US, GB)."
fi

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

# The HackRF for plugdev, in case the distribution's package doesn't say so
if [ ! -f /etc/udev/rules.d/53-hackrf.rules ] && ! grep -rqs 6089 /lib/udev/rules.d/ /usr/lib/udev/rules.d/; then
    echo 'ATTR{idVendor}=="1d50", ATTR{idProduct}=="6089", SYMLINK+="hackrf-one-%k", MODE="660", GROUP="plugdev"' > /etc/udev/rules.d/53-hackrf.rules
    udevadm control --reload-rules && udevadm trigger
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
mkdir -p /etc/systemd/system/radiosignal-probe.service.d
if [ -n "$NAME" ]; then
    printf '[Service]\nEnvironment="RADIOSIGNAL_PROBE_NAME=%s"\n' "$NAME" > /etc/systemd/system/radiosignal-probe.service.d/name.conf
fi
systemctl daemon-reload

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
