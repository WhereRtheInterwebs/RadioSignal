#!/bin/bash
# Builds a ready-to-flash Raspberry Pi OS Lite (64-bit) image with the RadioSignal probe installed. Run as root on a
# Linux machine (or a privileged container) that can run arm64 binaries (binfmt with qemu, "F" flag), from the repo:
#
#   build-pi-image.sh --probe publish/probe-linux-arm64 --out publish/pi-image [--base URL-of-.img.xz]
#                     [--update-signer probe-update-signer.pem]
#
# On Windows, build-pi-image.ps1 publishes the probe and runs this in Docker. The steps:
#   1. download the official Raspberry Pi OS Lite arm64 image (the newest, or --base) and check its SHA-256;
#   2. grow its root file system so the probe and its packages fit;
#   3. chroot into it and run linux/install-pi.sh --image: libhackrf, librtlsdr, BlueZ, NetworkManager, the service and its
#      helpers (radios on at boot, Wi-Fi country from the Bluetooth setup, the board's own name on first boot, LAN
#      updates from the paired desktop, signed with its key, or --update-signer's key when it's given);
#   4. check that nothing board-specific is baked in (machine id, SSH host keys, the probe's device id, pairing);
#   5. compress it to radiosignal-probe-<date>-arm64-lite.img.xz, with a .sha256 beside it.
set -euo pipefail

PROBE=""
OUT=""
BASE_URL="https://downloads.raspberrypi.com/raspios_lite_arm64_latest"
GROW_MB=1024
SIGNER=""
while [ $# -gt 0 ]; do
    case "$1" in
        --probe) PROBE="$2"; shift 2 ;;
        --out) OUT="$2"; shift 2 ;;
        --base) BASE_URL="$2"; shift 2 ;;
        --update-signer) SIGNER="$2"; shift 2 ;;
        -h|--help) sed -n '2,17p' "$0"; exit 0 ;;
        *) echo "Unknown option $1" >&2; exit 2 ;;
    esac
done
[ -n "$PROBE" ] && [ -n "$OUT" ] || { echo "Usage: $0 --probe <published linux-arm64 folder> --out <folder>" >&2; exit 2; }
[ -x "$PROBE/radiosignal-probe" ] || [ -f "$PROBE/radiosignal-probe" ] || { echo "No radiosignal-probe in $PROBE" >&2; exit 1; }
[ "$(id -u)" -eq 0 ] || { echo "Run as root (loop devices, chroot)." >&2; exit 1; }

need() { command -v "$1" >/dev/null 2>&1; }
if ! need xz || ! need sfdisk || ! need resize2fs || ! need curl || ! need losetup || ! need zerofree; then
    echo "== Build tools"
    apt-get update -qq
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq xz-utils fdisk e2fsprogs zerofree curl ca-certificates mount >/dev/null
fi
if [ ! -e /proc/sys/fs/binfmt_misc/register ]; then
    mount -t binfmt_misc binfmt_misc /proc/sys/fs/binfmt_misc || true
fi
if [ "$(uname -m)" != aarch64 ] && ! grep -qs "flags:.*F" /proc/sys/fs/binfmt_misc/*aarch64*; then
    echo "This machine can't run arm64 binaries in a chroot: register qemu-aarch64 with binfmt (flag F)." >&2
    echo "  docker run --privileged --rm tonistiigi/binfmt --install arm64" >&2
    exit 1
fi

mkdir -p "$OUT/cache"
CACHE="$(cd "$OUT/cache" && pwd)"
OUT="$(cd "$OUT" && pwd)"

echo "== Base image"
URL="$(curl -sSIL -o /dev/null -w '%{url_effective}' "$BASE_URL")"
NAME="$(basename "$URL")"
case "$NAME" in *.img.xz) ;; *) echo "$BASE_URL isn't an .img.xz ($URL)" >&2; exit 1 ;; esac
echo "   $URL"
if [ ! -f "$CACHE/$NAME" ] || ! (cd "$CACHE" && sha256sum -c --status "$NAME.sha256" 2>/dev/null); then
    curl -sSfL -o "$CACHE/$NAME.sha256" "$URL.sha256"
    curl -sSfL -o "$CACHE/$NAME" "$URL"
    (cd "$CACHE" && sha256sum -c "$NAME.sha256")
fi

WORK="$(mktemp -d /tmp/pi-image.XXXXXX)"
ROOT="$WORK/root"
LOOP_ROOT=""
LOOP_BOOT=""
cleanup() {
    set +e
    for m in boot/firmware dev/pts dev proc sys run; do mountpoint -q "$ROOT/$m" && umount -l "$ROOT/$m"; done
    mountpoint -q "$ROOT" && umount -l "$ROOT"
    [ -n "$LOOP_BOOT" ] && losetup -d "$LOOP_BOOT"
    [ -n "$LOOP_ROOT" ] && losetup -d "$LOOP_ROOT"
    rm -rf "$WORK"
}
trap cleanup EXIT

IMG="$WORK/os.img"
echo "== Unpacking"
xz -dc "$CACHE/$NAME" > "$IMG"

echo "== Growing the root file system by $GROW_MB MB"
truncate -s +"$GROW_MB"M "$IMG"
echo ", +" | sfdisk -q --no-reread -N 2 "$IMG"
part() { sfdisk -d "$IMG" | awk -v p="$IMG$1" -F'[=,]' '$1 ~ p" " {gsub(/ /,"",$2); gsub(/ /,"",$4); print $2, $4}'; }
read -r BOOT_START BOOT_SIZE < <(part 1)
read -r ROOT_START ROOT_SIZE < <(part 2)
LOOP_ROOT="$(losetup -f --show -o $((ROOT_START * 512)) --sizelimit $((ROOT_SIZE * 512)) "$IMG")"
LOOP_BOOT="$(losetup -f --show -o $((BOOT_START * 512)) --sizelimit $((BOOT_SIZE * 512)) "$IMG")"
e2fsck -fy "$LOOP_ROOT" >/dev/null || [ $? -le 1 ]
resize2fs "$LOOP_ROOT" >/dev/null

echo "== Installing the probe"
mkdir -p "$ROOT"
mount "$LOOP_ROOT" "$ROOT"
mount "$LOOP_BOOT" "$ROOT/boot/firmware"
mount --bind /dev "$ROOT/dev"
mount --bind /dev/pts "$ROOT/dev/pts"
mount -t proc proc "$ROOT/proc"
mount -t sysfs sysfs "$ROOT/sys"
mount -t tmpfs tmpfs "$ROOT/run"

# The image's own resolv.conf (NetworkManager writes it at boot) goes back afterwards
RESOLV_SAVED=""
if [ -e "$ROOT/etc/resolv.conf" ] || [ -L "$ROOT/etc/resolv.conf" ]; then
    mv "$ROOT/etc/resolv.conf" "$WORK/resolv.conf.image"
    RESOLV_SAVED=1
fi
cp -L /etc/resolv.conf "$ROOT/etc/resolv.conf"
# No daemons start inside the chroot
printf '#!/bin/sh\nexit 101\n' > "$ROOT/usr/sbin/policy-rc.d"
chmod 0755 "$ROOT/usr/sbin/policy-rc.d"

rm -rf "$ROOT/tmp/radiosignal-probe"
cp -r "$PROBE" "$ROOT/tmp/radiosignal-probe"
if [ -n "$SIGNER" ]; then
    cp "$SIGNER" "$ROOT/tmp/radiosignal-probe/update-signer.pem"
    chroot "$ROOT" /bin/sh /tmp/radiosignal-probe/linux/install-pi.sh --image --update-signer /tmp/radiosignal-probe/update-signer.pem
else
    chroot "$ROOT" /bin/sh /tmp/radiosignal-probe/linux/install-pi.sh --image
fi
chroot "$ROOT" apt-get clean
rm -rf "$ROOT/tmp/radiosignal-probe" "$ROOT"/var/lib/apt/lists/* "$ROOT/usr/sbin/policy-rc.d" "$ROOT/etc/resolv.conf"
[ -n "$RESOLV_SAVED" ] && mv "$WORK/resolv.conf.image" "$ROOT/etc/resolv.conf"
printf 'RadioSignal probe image %s, from %s\n' "$(date -u +%Y-%m-%d)" "$NAME" > "$ROOT/etc/radiosignal-probe-image"

echo "== Checking nothing board-specific is baked in"
fail=""
[ "$(cat "$ROOT/etc/machine-id")" = uninitialized ] || fail="$fail machine-id"
ls "$ROOT"/etc/ssh/ssh_host_* >/dev/null 2>&1 && fail="$fail ssh-host-keys"
[ -e "$ROOT/var/lib/radiosignal-probe/device-id" ] && fail="$fail probe-device-id"
[ -e "$ROOT/var/lib/radiosignal-probe/pairing.dat" ] && fail="$fail probe-pairing"
[ -e "$ROOT/var/lib/radiosignal-probe/setup-code" ] && fail="$fail probe-setup-code"
[ -L "$ROOT/etc/systemd/system/multi-user.target.wants/radiosignal-probe.service" ] || fail="$fail service-not-enabled"
[ -L "$ROOT/etc/systemd/system/sysinit.target.wants/radiosignal-probe-firstboot.service" ] || fail="$fail firstboot-not-enabled"
[ -L "$ROOT/etc/systemd/system/multi-user.target.wants/radiosignal-probe-update.path" ] || fail="$fail update-helper-not-enabled"
if [ -n "$fail" ]; then
    echo "The image isn't generic:$fail" >&2
    exit 1
fi
df -h "$ROOT" | tail -n 1 | awk '{print "   root file system: " $3 " used, " $4 " free"}'

for m in boot/firmware dev/pts dev proc sys run; do umount "$ROOT/$m"; done
umount "$ROOT"
# Zero the free space so it compresses away
e2fsck -fy "$LOOP_ROOT" >/dev/null || [ $? -le 1 ]
zerofree "$LOOP_ROOT"
losetup -d "$LOOP_BOOT"; LOOP_BOOT=""
losetup -d "$LOOP_ROOT"; LOOP_ROOT=""

STAMP="$(date -u +%Y-%m-%d)"
RESULT="radiosignal-probe-$STAMP-arm64-lite.img.xz"
echo "== Compressing to $OUT/$RESULT"
xz -T0 -6 -c "$IMG" > "$OUT/$RESULT.partial"
mv "$OUT/$RESULT.partial" "$OUT/$RESULT"
(cd "$OUT" && sha256sum "$RESULT" > "$RESULT.sha256")
echo
echo "Built $OUT/$RESULT ($(du -h "$OUT/$RESULT" | cut -f1))"
echo "Flash it with Raspberry Pi Imager (Use custom, no OS customisation needed) or any card writer."
