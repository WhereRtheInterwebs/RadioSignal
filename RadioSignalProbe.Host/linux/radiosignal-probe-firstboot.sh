#!/bin/sh
# First boot of a flashed probe image: give the board its own name, so desktops can tell probes apart (the probe's
# name is the host name). Only renames the image's default name, so a name set through Raspberry Pi Imager
# (cloud-init) wins. The device id isn't made here: the probe makes it in its data folder on its first run.
DEFAULT=raspberrypi
[ "$(cat /etc/hostname 2>/dev/null)" = "$DEFAULT" ] || exit 0

# The end of the board's serial number where it has one (it stays the same when the card is flashed
# again), else of this install's machine id
SUFFIX=""
for f in /sys/firmware/devicetree/base/serial-number /proc/device-tree/serial-number; do
    if [ -r "$f" ]; then
        SUFFIX="$(tr -cd '0-9a-fA-F' < "$f" | tail -c 4 | tr 'A-F' 'a-f')"
        break
    fi
done
[ ${#SUFFIX} -eq 4 ] || SUFFIX="$(tr -cd '0-9a-f' < /etc/machine-id | tail -c 4)"
[ ${#SUFFIX} -eq 4 ] || SUFFIX="$(od -An -N2 -tx1 /dev/urandom | tr -d ' \n')"

NAME="rs-probe-$SUFFIX"
echo "$NAME" > /etc/hostname
sed -i "s/^127\.0\.1\.1[[:space:]].*/127.0.1.1\t$NAME/" /etc/hosts
grep -q '^127\.0\.1\.1' /etc/hosts || printf '127.0.1.1\t%s\n' "$NAME" >> /etc/hosts
hostname "$NAME"
echo "This probe is $NAME"
