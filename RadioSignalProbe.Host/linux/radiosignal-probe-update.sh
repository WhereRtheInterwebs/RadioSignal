#!/bin/sh
# Installs a probe update the paired desktop sent over the LAN (see README.md, "Update a probe"). Runs as root from
# radiosignal-probe-update.service, which radiosignal-probe-update.path starts when the probe writes
# /var/lib/radiosignal-probe/update/request. The probe service itself runs unprivileged and can only stage the bundle.
#
#  1. The installed (old) probe binary checks the staged bundle: size, SHA-256, runtime, and the desktop's signature
#     against the update key the paired desktop handed over when it paired (kept with the pairing), or the image's
#     fixed key in /etc/radiosignal-probe/update-signer.pem when it was built with one).
#  2. The bundle is unpacked next to the install, then swapped in: /opt/radiosignal-probe.previous keeps the old one.
#  3. The units are refreshed from the new install, and the probe restarted. It must write its version to
#     update/running within 2 minutes and still be running 10 s later; otherwise the old install goes back.
#  4. The outcome goes to update/result.json, which the probe shows the desktop.
#
# Only /opt/radiosignal-probe and the probe's units change: /var/lib/radiosignal-probe (device id, pairing, Wi-Fi
# country, outbox) and the Wi-Fi networks stay as they are.
set -u

DATA=/var/lib/radiosignal-probe
STAGE=$DATA/update
DEST=/opt/radiosignal-probe
NEW=/opt/radiosignal-probe.new
OLD=/opt/radiosignal-probe.previous
IMAGE_KEY=/etc/radiosignal-probe/update-signer.pem
USER_NAME=radiosignal-probe
SERVICE=radiosignal-probe.service

[ -f "$STAGE/request" ] || exit 0
# Taken: the path unit doesn't fire again, and the probe reports itself busy until the result is in
mv -f "$STAGE/request" "$STAGE/request.taken"
REQUESTED="$(head -c 100 "$STAGE/request.taken" | tr -cd 'A-Za-z0-9.+_-')"

log() { echo "radiosignal-probe-update: $*"; }

json_text() { printf '%s' "$1" | tr '\n\r\t' '   ' | sed 's/\\/\\\\/g; s/"/\\"/g'; }

# finish <outcome> <version> <message>: report to the probe, clear the stage
finish() {
    tmp="$STAGE/result.json.tmp"
    printf '{"outcome":"%s","version":"%s","message":"%s","at":"%s"}\n' "$1" "$(json_text "$2")" "$(json_text "$3")" \
        "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$tmp"
    chown "$USER_NAME:$USER_NAME" "$tmp" 2>/dev/null || true
    chmod 0600 "$tmp"
    mv -f "$tmp" "$STAGE/result.json"
    rm -f "$STAGE/bundle.tar.gz" "$STAGE/update.json" "$STAGE/request.taken"
    log "$1 $2: $3"
}

# The probe's units, from an install folder (the same files install-pi.sh copies)
install_units() {
    from="$1"
    for unit in "$from/radiosignal-probe.service" "$from"/linux/radiosignal-probe-radios.service "$from"/linux/radiosignal-probe-country.path \
                "$from"/linux/radiosignal-probe-update.service "$from"/linux/radiosignal-probe-update.path; do
        [ -f "$unit" ] || continue
        cp "$unit" /etc/systemd/system/
        chmod 0644 "/etc/systemd/system/$(basename "$unit")"
    done
    systemctl daemon-reload
    systemctl enable radiosignal-probe-update.path >/dev/null 2>&1 || true
}

# Running the probe from $DEST: it says so in update/running with $1 as its version, and stays up
came_up() {
    want="$1"
    i=0
    while [ $i -lt 120 ]; do
        if [ -f "$STAGE/running" ] && [ "$(head -n 1 "$STAGE/running" | tr -cd 'A-Za-z0-9.+_-')" = "$want" ]; then
            sleep 10
            systemctl is-active --quiet "$SERVICE" && return 0
            return 1
        fi
        systemctl is-failed --quiet "$SERVICE" && return 1
        sleep 1
        i=$((i + 1))
    done
    return 1
}

# 1. Check it, with the binary that's installed now (root installed it, so it's trusted)
if [ ! -x "$DEST/radiosignal-probe" ]; then
    finish failed "$REQUESTED" "No probe installed in $DEST to check the update with."
    exit 1
fi
CHECK="$("$DEST/radiosignal-probe" verify-update "$STAGE" "$IMAGE_KEY" 2>&1)"
if [ $? -ne 0 ]; then
    finish failed "$REQUESTED" "Not installed: $(echo "$CHECK" | tail -n 1)"
    exit 1
fi
VERSION="$(echo "$CHECK" | tail -n 1 | tr -cd 'A-Za-z0-9.+_-')"
echo "$CHECK" | head -n -1 | while read -r line; do log "$line"; done

# 2. Unpack beside the install, and see that it runs on this board before swapping it in
rm -rf "$NEW"
mkdir -p "$NEW"
if ! tar -xzf "$STAGE/bundle.tar.gz" -C "$NEW" --no-same-owner --no-same-permissions; then
    rm -rf "$NEW"
    finish failed "$VERSION" "The bundle doesn't unpack (damaged, or the card is full)."
    exit 1
fi
chown -R root:root "$NEW"
chmod -R u+rwX,go+rX,go-w "$NEW"
# (a folder published on Windows has no executable bits)
chmod 0755 "$NEW/radiosignal-probe" 2>/dev/null
chmod 0755 "$NEW"/linux/*.sh 2>/dev/null
if [ ! -f "$NEW/radiosignal-probe" ] || ! RAN="$("$NEW/radiosignal-probe" version 2>&1)"; then
    rm -rf "$NEW"
    finish failed "$VERSION" "The new probe doesn't run on this board: $(echo "${RAN:-no radiosignal-probe in the bundle}" | tail -n 1)"
    exit 1
fi
log "installing $VERSION over $(cat "$STAGE/running" 2>/dev/null | head -n 1)"

# 3. Swap, restart, and wait for it
systemctl stop "$SERVICE"
rm -rf "$OLD"
mv "$DEST" "$OLD"
mv "$NEW" "$DEST"
install_units "$DEST"
rm -f "$STAGE/running"
systemctl reset-failed "$SERVICE" 2>/dev/null
systemctl start "$SERVICE"
if came_up "$VERSION"; then
    finish installed "$VERSION" "Installed and running. The previous version is kept in $OLD."
    exit 0
fi

# 4. It didn't come up: put the old one back
REASON="$(journalctl -u "$SERVICE" -n 3 --no-pager -o cat 2>/dev/null | tail -n 1)"
log "$VERSION didn't start: rolling back"
systemctl stop "$SERVICE"
rm -rf "$NEW"
mv "$DEST" "$NEW"
mv "$OLD" "$DEST"
install_units "$DEST"
rm -rf "$NEW"
systemctl reset-failed "$SERVICE" 2>/dev/null
systemctl start "$SERVICE"
finish rolled-back "$VERSION" "It didn't start, so the previous version is back.${REASON:+ Its log: $REASON}"
exit 1
