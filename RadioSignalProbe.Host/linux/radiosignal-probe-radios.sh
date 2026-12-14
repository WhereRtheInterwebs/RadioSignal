#!/bin/sh
# Turns the probe's radios on and applies its Wi-Fi country, as root. Run by radiosignal-probe-radios.service at boot,
# and again by radiosignal-probe-country.path when the Bluetooth setup saves a country.
#
# Raspberry Pi OS starts every radio soft-blocked (rfkill default_state=0) and restores the saved state, but it only
# ships a saved "unblocked" for some boards' Bluetooth (not the Pi 3 B's), and it keeps NetworkManager's Wi-Fi off
# until a country is set. With no country the kernel uses the world domain, which still allows 2.4 GHz channels 1-11,
# so the probe can scan and join before it is told its country. Uses only sysfs, NetworkManager and iw.
DATA=/var/lib/radiosignal-probe

unblock() {
    for dev in /sys/class/rfkill/rfkill*; do
        [ -e "$dev/type" ] || continue
        case "$(cat "$dev/type")" in
            bluetooth|wlan)
                [ "$(cat "$dev/soft")" = 0 ] || echo 0 > "$dev/soft"
                ;;
        esac
    done
}

# The Bluetooth adapter can register a few seconds into boot (on a Pi it sits on a UART)
i=0
while ! ls /sys/class/rfkill/*/type >/dev/null 2>&1 || ! grep -qx bluetooth /sys/class/rfkill/*/type 2>/dev/null; do
    i=$((i + 1))
    [ $i -le 20 ] || break
    sleep 1
done
unblock
# systemd-rfkill restores a saved state as each device appears: check again once it has had a chance
sleep 2
unblock

if command -v nmcli >/dev/null 2>&1; then
    nmcli radio wifi on 2>/dev/null || true
fi

if [ -f "$DATA/wifi-country" ]; then
    COUNTRY="$(tr -cd 'A-Z' < "$DATA/wifi-country" | cut -c1-2)"
    if [ ${#COUNTRY} -eq 2 ] && command -v iw >/dev/null 2>&1; then
        iw reg set "$COUNTRY" && echo "Wi-Fi country $COUNTRY"
    fi
fi
exit 0
