// Sky Watch: the live ADS-B / Mode S map. The server sends binary frames of what changed (SkyWatchFramePacker.cs)
// about four times a second. This keeps one marker and one trail per aircraft and moves them in place, ages the
// aircraft that didn't change on the browser's own clock, and draws the aircraft list and the detail card from the
// same state, so the whole picture costs one message per frame.
(function () {
    const F = { HasPosition: 1, OnGround: 2, Emergency: 4, Alert: 8, HasAdsb: 16, NonIcao: 32, Rebroadcast: 64, Gnss: 128, Heading: 256, On1090: 512, OnUat: 1024, Military: 2048 };
    const NM = 1852;
    const STALE_S = 20;          // a position this old is drawn faded
    const SECTORS = 72;          // coverage: 5° sectors
    const PLANE = '<svg viewBox="0 0 24 24" width="100%" height="100%"><path d="M12 2c.7 0 1.2.6 1.2 1.4v5.4l7.6 4.4v2l-7.6-2.3v4.6l2.2 1.7v1.6L12 19.9l-3.4.9v-1.6l2.2-1.7v-4.6l-7.6 2.3v-2l7.6-4.4V3.4C10.8 2.6 11.3 2 12 2z"/></svg>';

    // Seen from above, nose up: cabin, tail boom with fin and tail rotor, and four main rotor blades
    const HELI = '<svg viewBox="0 0 24 24" width="100%" height="100%">'
        + '<path d="M12 4.2c1.9 0 3 1.9 3 4.6 0 2.5-.9 4.2-2.2 4.9l-.3 6h1.9v1.4h-1.9v1h-1v-1H9.6v-1.4h1.9l-.3-6C9.9 13 9 11.3 9 8.8c0-2.7 1.1-4.6 3-4.6z"/>'
        + '<g transform="rotate(45 12 9)"><rect x="1.5" y="8.35" width="21" height="1.3" rx=".6"/><rect x="11.35" y="-1.5" width="1.3" height="21" rx=".6"/></g></svg>';
    // ICAO type designators of the common helicopters, for a registry that gives a type but not the kind of aircraft
    const HELI_TYPES = new Set(('A109 A119 A129 A139 A149 A169 A189 ALO2 ALO3 AS32 AS3B AS50 AS55 AS65 B06 B06T B105 B212 B214 B222 B230 B407 B412 '
        + 'B427 B429 B430 B47G B47J B505 BK17 EC20 EC25 EC30 EC35 EC45 EC55 EC75 EH10 EN28 EN48 EXPL G2CA GAZL H12T H160 H269 H46 H47 H500 H53 H53S H60 H64 '
        + 'HUCO KA27 KA32 KA50 KA52 KMAX LAMA LYNX MI2 MI24 MI26 MI8 NH90 PUMA R22 R44 R66 S61 S61R S64 S76 S92 TIGR UH1 UH12 UH1Y').split(' '));

    let map = null, dotNet = null, listEl = null, detailEl = null, countEl = null, alertEl = null;
    let trafficLayer = null, trailLayer = null, ringLayer = null, coverageLayer = null, estLayer = null, refMarker = null, trailRenderer = null;
    const alerted = new Set();          // aircraft whose emergency has been announced
    const airports = new Map();         // "lat,lon" rounded -> nearest airport (or null), from the page
    const airportPending = new Set();
    const regInfo = new Map();          // ICAO address -> who the aircraft is (registries on the server), or null
    const regPending = new Set();
    let regAsked = 0;
    let filter = '';                    // the page's search text, upper case: the list shows only aircraft that match
    const online = new Map();           // "key|callsign" -> online lookups for a selected aircraft (route, identity), or null
    const onlinePending = new Set();
    const onlineTypes = new Map();      // ICAO address -> type designator an online lookup gave
    const photos = new Map();           // hex -> { src, link, by } from Planespotters, or null
    const photoPending = new Set();
    let estDrawn = null;                // key + radius of the estimated-range ring on the map
    let baseTitle = document.title;
    let ref = null, refEstimated = true;
    const planes = new Map();   // key -> { a, marker, trail, points, at }
    let full = false, fullEl = null;    // the full screen map, and its button
    let bodyEl = null, splitterEl = null, splitter = null, sideWidth = null, mapSize = null;
    let selected = null, follow = false, fitted = false, centered = false;
    let sort = { by: 'dist', desc: false };
    let prefs = { labels: true, trails: 'all', coverage: true, rings: true, alerts: true, units: 'nm', bearing: 0 };
    // Rotation: the compass direction at the top of the screen (0 = north up). See setupRotation.
    let rotWrap = null, sizeRotated = false, compassEl = null, ctxEl = null, rotGesture = null;
    let coverage = new Float64Array(SECTORS);
    let listDirty = true, lastList = 0, raf = 0, tick = 0;
    let replayAt = null;        // showing the log at this moment (Unix ms), or null for live

    // ---- helpers ----------------------------------------------------------------------------------------------
    function loadPrefs() {
        try { Object.assign(prefs, JSON.parse(localStorage.getItem('skyWatch.prefs') || '{}')); } catch { }
    }
    function savePrefs() { try { localStorage.setItem('skyWatch.prefs', JSON.stringify(prefs)); } catch { } }

    function coverageKey() { return ref ? `skyWatch.coverage.${ref.lat.toFixed(2)},${ref.lng.toFixed(2)}` : null; }
    function loadCoverage() {
        coverage = new Float64Array(SECTORS);
        const key = coverageKey();
        if (!key) return;
        try {
            const saved = JSON.parse(localStorage.getItem(key) || 'null');
            if (Array.isArray(saved) && saved.length === SECTORS) coverage = Float64Array.from(saved);
        } catch { }
    }
    let coverageSaved = 0;
    function saveCoverage() {
        const key = coverageKey();
        if (!key || refEstimated || performance.now() - coverageSaved < 10000) return;
        coverageSaved = performance.now();
        try { localStorage.setItem(key, JSON.stringify(Array.from(coverage, v => Math.round(v * 10) / 10))); } catch { }
    }

    function distNm(lat1, lon1, lat2, lon2) {
        const r = Math.PI / 180, dLat = (lat2 - lat1) * r, dLon = (lon2 - lon1) * r;
        const a = Math.sin(dLat / 2) ** 2 + Math.cos(lat1 * r) * Math.cos(lat2 * r) * Math.sin(dLon / 2) ** 2;
        return 2 * 3440.065 * Math.asin(Math.min(1, Math.sqrt(a)));
    }
    function bearing(lat1, lon1, lat2, lon2) {
        const r = Math.PI / 180, p1 = lat1 * r, p2 = lat2 * r, dl = (lon2 - lon1) * r;
        const y = Math.sin(dl) * Math.cos(p2), x = Math.cos(p1) * Math.sin(p2) - Math.sin(p1) * Math.cos(p2) * Math.cos(dl);
        return (Math.atan2(y, x) / r + 360) % 360;
    }
    function compass(deg) { return ['N', 'NE', 'E', 'SE', 'S', 'SW', 'W', 'NW'][Math.round(deg / 45) % 8]; }

    // Altitude colour: orange low, through green and cyan, to violet at 40,000 ft; grey on the ground
    function altColor(a) {
        if (a.flags & F.OnGround) return '#94a3b8';
        if (a.alt == null) return '#cbd5e1';
        const t = Math.max(0, Math.min(1, a.alt / 40000));
        return `hsl(${Math.round(25 + t * 255)}, 85%, ${Math.round(58 - t * 6)}%)`;
    }

    function hex(key) { return (key & 0xFFFFFF).toString(16).toUpperCase().padStart(6, '0'); }
    // Non-ICAO (anonymous / TIS-B track) keys have bit 24 set: their number says nothing about the aircraft
    function info(a) { return (a.flags & F.NonIcao) || a.key > 0xFFFFFF ? null : regInfo.get(a.key) || null; }
    function name(a) { const r = info(a); return a.callsign || (r && r.reg) || hex(a.key); }
    // Live, an aircraft ages on this browser's clock between frames; in a replay time moves only with the frames
    function sinceFrame(p) { return replayAt != null ? 0 : (performance.now() - p.at) / 1000; }
    function seen(p) { return sinceFrame(p) + p.a.seenAgo; }
    function posAge(p) { return isNaN(p.a.posAge) ? NaN : sinceFrame(p) + p.a.posAge; }
    function fmt(v, digits = 0) { return v == null || isNaN(v) ? '—' : v.toLocaleString(undefined, { maximumFractionDigits: digits, minimumFractionDigits: digits }); }
    // Units: nautical (NM, kt) or statute (mi, mph). Altitude stays in feet either way.
    const MI_PER_NM = 1.150779;
    function statute() { return prefs.units === 'mi'; }
    function dist(nm) { return nm == null || isNaN(nm) ? nm : statute() ? nm * MI_PER_NM : nm; }
    function distUnit() { return statute() ? 'mi' : 'NM'; }
    function speed(kt) { return kt == null || isNaN(kt) ? kt : statute() ? kt * MI_PER_NM : kt; }
    function speedUnit() { return statute() ? 'mph' : 'kt'; }
    function squawkText(sq) { return sq == null ? '—' : String(sq).padStart(4, '0'); }
    function emergencyName(sq) { return sq === 7500 ? 'Hijack' : sq === 7600 ? 'Radio failure' : sq === 7700 ? 'Emergency' : null; }

    // ---- frame decoding ---------------------------------------------------------------------------------------
    function decode(bytes) {
        const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        let o = 0;
        const version = dv.getUint8(o++);
        if (version !== 1) return null;
        const flags = dv.getUint8(o++);
        const refLat = dv.getFloat64(o, true); o += 8;
        const refLon = dv.getFloat64(o, true); o += 8;
        const removed = [];
        let n = dv.getUint16(o, true); o += 2;
        for (let k = 0; k < n; k++) { removed.push(dv.getUint32(o, true)); o += 4; }
        const changed = [];
        n = dv.getUint16(o, true); o += 2;
        const text = (len) => {
            let s = '';
            for (let k = 0; k < len; k++) s += String.fromCharCode(dv.getUint8(o + k));
            o += len;
            return s.trim();
        };
        for (let k = 0; k < n; k++) {
            const a = {};
            a.key = dv.getUint32(o, true); o += 4;
            a.flags = dv.getUint16(o, true); o += 2;
            a.lat = dv.getFloat32(o, true); o += 4;
            a.lon = dv.getFloat32(o, true); o += 4;
            a.posAge = dv.getFloat32(o, true); o += 4;
            a.seenAgo = dv.getFloat32(o, true); o += 4;
            const alt = dv.getInt32(o, true); o += 4; a.alt = alt === -2147483648 ? null : alt;
            const vr = dv.getInt16(o, true); o += 2; a.vr = vr === -32768 ? null : vr;
            const gs = dv.getUint16(o, true); o += 2; a.gs = gs === 0xFFFF ? null : gs / 10;
            const trk = dv.getUint16(o, true); o += 2; a.trk = trk === 0xFFFF ? null : trk / 100;
            const sq = dv.getUint16(o, true); o += 2; a.squawk = sq === 0xFFFF ? null : sq;
            const sig = dv.getInt8(o); o += 1; a.signal = sig === -128 ? null : sig;
            a.category = text(2) || null;
            a.callsign = text(8) || null;
            a.messages = dv.getUint32(o, true); o += 4;
            const est = dv.getFloat32(o, true); o += 4; a.estNm = isNaN(est) ? null : est;
            const pts = dv.getUint16(o, true); o += 2;
            a.trail = [];
            for (let p = 0; p < pts; p++) {
                const lat = dv.getFloat32(o, true), lon = dv.getFloat32(o + 4, true), h = dv.getInt16(o + 8, true);
                a.trail.push([lat, lon, h === -32768 ? null : h * 100]);
                o += 10;
            }
            changed.push(a);
        }
        return { estimated: (flags & 1) !== 0, full: (flags & 2) !== 0, simulated: (flags & 4) !== 0, refLat, refLon, removed, changed };
    }

    // ---- map objects ------------------------------------------------------------------------------------------
    function setReference(lat, lon, estimated) {
        if (lat == null || isNaN(lat)) return;
        const moved = !ref || Math.abs(ref.lat - lat) > 0.01 || Math.abs(ref.lng - lon) > 0.01;
        const nowFixed = refEstimated && !estimated;
        ref = L.latLng(lat, lon);
        refEstimated = estimated;
        refMarker.setLatLng(ref);
        // A plain title rather than a Leaflet tooltip, so it reads upright on a rotated map
        const homeEl = refMarker.getElement();
        if (homeEl) {
            homeEl.classList.toggle('sw-home-fixed', !estimated);
            homeEl.title = estimated ? 'Receiver position estimated from the traffic. Right-click the map where the antenna is: "I\'m here".' : 'Receiver (Home)';
        }
        if (moved || nowFixed) { loadCoverage(); drawRings(); drawCoverage(); }
        if (!fitted && !centered && !estimated) { map.setView(ref, 8); centered = true; }
    }

    function drawRings() {
        ringLayer.clearLayers();
        if (!ref || !prefs.rings) return;
        for (const nm of [25, 50, 100, 150, 200]) {
            L.circle(ref, { radius: nm * (statute() ? 1609.344 : NM), color: '#38bdf8', weight: 1, opacity: 0.28, fill: false, dashArray: '3 7', interactive: false }).addTo(ringLayer);
            const top = L.latLng(ref.lat + nm / (statute() ? 60 * MI_PER_NM : 60), ref.lng);
            L.marker(top, { interactive: false, icon: L.divIcon({ className: 'sw-ring-label', html: `<span class="sw-unrot">${nm} ${distUnit()}</span>`, iconSize: [48, 14], iconAnchor: [24, 7] }) }).addTo(ringLayer);
        }
    }

    function drawCoverage() {
        coverageLayer.clearLayers();
        if (!ref || !prefs.coverage) return;
        // One wedge per direction heard from, out to the farthest aircraft there; directions not heard from yet are
        // left empty rather than drawn at zero (which would make spokes)
        const at = (deg, d) => {
            const b = deg * Math.PI / 180;
            return [ref.lat + d / 60 * Math.cos(b), ref.lng + d / 60 * Math.sin(b) / Math.cos(ref.lat * Math.PI / 180)];
        };
        const wedges = [], arcs = [];
        const step = 360 / SECTORS;
        for (let s = 0; s < SECTORS; s++) {
            const d = coverage[s];
            if (!(d > 0)) continue;
            const a0 = at(s * step, d), a1 = at((s + 0.5) * step, d), a2 = at((s + 1) * step, d);
            wedges.push([[[ref.lat, ref.lng], a0, a1, a2]]);
            arcs.push([a0, a1, a2]);
        }
        if (wedges.length === 0) return;
        L.polygon(wedges, { stroke: false, fillColor: '#22d3ee', fillOpacity: 0.07, interactive: false, renderer: trailRenderer }).addTo(coverageLayer);
        L.polyline(arcs, { color: '#22d3ee', weight: 1.2, opacity: 0.6, interactive: false, renderer: trailRenderer }).addTo(coverageLayer);
    }

    function noteCoverage(a) {
        if (!ref || refEstimated || !(a.flags & F.HasPosition)) return false;
        const d = distNm(ref.lat, ref.lng, a.lat, a.lon);
        if (d > 450) return false;
        const s = Math.floor(bearing(ref.lat, ref.lng, a.lat, a.lon) / (360 / SECTORS)) % SECTORS;
        if (d > coverage[s]) { coverage[s] = d; return true; }
        return false;
    }

    // Whether to draw a helicopter. A registry that says what kind of aircraft it is wins, since some transponders are
    // set to the wrong category; otherwise its type designator or the category it broadcasts (A7: rotorcraft) will do.
    // Anything unknown is drawn as an airplane.
    function isHelicopter(a) {
        const r = info(a);
        const kind = (r && r.kind) || '';
        if (/^(Rotorcraft|Helicopter|Gyroplane)/.test(kind)) return true;
        if (/^(Fixed wing|Landplane|Seaplane|Amphibian)/.test(kind)) return false;
        const type = (r && r.type) || onlineTypes.get(a.key) || '';
        return a.category === 'A7' || HELI_TYPES.has(type.toUpperCase());
    }

    function makeMarker(p) {
        // The label sits in the icon, turned back against the map's rotation so it always reads upright
        const icon = L.divIcon({ className: 'sw-plane', html: `<div class="sw-plane-body"></div><div class="sw-unrot"><span class="sw-plane-label"></span></div>`, iconSize: [32, 32], iconAnchor: [16, 16] });
        const m = L.marker([p.a.lat, p.a.lon], { icon, keyboard: false, riseOnHover: true });
        m.on('click', () => select(p.a.key, false));
        m.addTo(trafficLayer);
        p.marker = m;
        p.heli = null;      // styleMarker draws the shape
        styleMarker(p);
    }

    function styleMarker(p) {
        const el = p.marker && p.marker.getElement();
        if (!el) return;
        const body = el.firstChild;
        const a = p.a;
        const heli = isHelicopter(a);
        if (p.heli !== heli) { p.heli = heli; body.innerHTML = heli ? HELI : PLANE; }
        body.style.transform = `rotate(${a.trk ?? 0}deg)`;
        body.style.color = (a.flags & F.Emergency) ? '#ef4444' : altColor(a);
        el.classList.toggle('sw-emergency', (a.flags & F.Emergency) !== 0);
        el.classList.toggle('sw-selected', a.key === selected);
        el.classList.toggle('sw-stale', posAge(p) > STALE_S);
        el.classList.toggle('sw-ground', (a.flags & F.OnGround) !== 0);
        const label = name(a) + (a.alt != null && !(a.flags & F.OnGround) ? ` · ${Math.round(a.alt / 100).toString().padStart(3, '0')}` : '');
        const labelEl = el.querySelector('.sw-plane-label');
        if (labelEl) {
            labelEl.hidden = !prefs.labels;
            if (prefs.labels && labelEl.textContent !== label) labelEl.textContent = label;
        }
    }

    function trailVisible(p) { return prefs.trails === 'all' || (prefs.trails === 'selected' && p.a.key === selected); }

    function updateTrail(p) {
        const line = p.points.map(q => [q[0], q[1]]);
        // Logged positions can be 10 s apart: the trail still reaches the aircraft
        if (replayAt != null && (p.a.flags & F.HasPosition)) line.push([p.a.lat, p.a.lon]);
        if (!p.trail) {
            p.trail = L.polyline(line, { color: altColor(p.a), weight: 1.6, opacity: 0.65, interactive: false, renderer: trailRenderer });
        } else {
            p.trail.setLatLngs(line);
            p.trail.setStyle({ color: (p.a.flags & F.Emergency) ? '#ef4444' : altColor(p.a), weight: p.a.key === selected ? 2.6 : 1.6, opacity: p.a.key === selected ? 0.95 : 0.6 });
        }
        const show = trailVisible(p) && p.points.length > 1;
        if (show && !trailLayer.hasLayer(p.trail)) p.trail.addTo(trailLayer);
        if (!show && trailLayer.hasLayer(p.trail)) trailLayer.removeLayer(p.trail);
    }

    function remove(key) {
        const p = planes.get(key);
        if (!p) return;
        if (p.marker) trafficLayer.removeLayer(p.marker);
        if (p.trail) trailLayer.removeLayer(p.trail);
        planes.delete(key);
        // In a replay the selection waits for the aircraft to come back: scrubbing passes in and out of its flight
        if (selected === key) { if (replayAt == null) { selected = null; follow = false; } renderDetail(); }
    }

    function apply(frame) {
        setReference(frame.refLat, frame.refLon, frame.estimated);
        if (frame.full) {
            const here = new Map(frame.changed.map(a => [a.key, a]));
            for (const [key, p] of [...planes]) {
                if (!here.has(key)) { remove(key); continue; }
                p.points = [];
                if (p.marker && !(here.get(key).flags & F.HasPosition)) {
                    trafficLayer.removeLayer(p.marker);
                    p.marker = null;
                    if (p.trail) { trailLayer.removeLayer(p.trail); p.trail = null; }
                }
            }
        }
        for (const key of frame.removed) remove(key);
        let coverageGrew = false;
        for (const a of frame.changed) {
            let p = planes.get(a.key);
            if (!p) { p = { a, marker: null, trail: null, points: [], at: 0 }; planes.set(a.key, p); }
            p.a = a;
            p.at = performance.now();
            for (const q of a.trail) p.points.push(q);
            if (p.points.length > 600) p.points.splice(0, p.points.length - 600);
            if (a.flags & F.HasPosition) {
                if (!p.marker) makeMarker(p);
                else { p.marker.setLatLng([a.lat, a.lon]); styleMarker(p); }
                if (a.trail.length || p.trail) updateTrail(p);
                // Only real traffic says what the antenna sees
                if (!frame.simulated && replayAt == null && noteCoverage(a)) coverageGrew = true;
            }
        }
        if (coverageGrew) { drawCoverage(); saveCoverage(); }
        if (replayAt == null) for (const a of frame.changed)
            if ((a.flags & F.Emergency) && !alerted.has(a.key)) announce(a);
        drawEstimate();
        if (!fitted) fit();
        if (follow && selected != null) {
            const p = planes.get(selected);
            if (p && (p.a.flags & F.HasPosition)) map.panTo([p.a.lat, p.a.lon], { animate: true, duration: 0.5 });
        }
        listDirty = true;
    }

    function fit() {
        const pts = [];
        for (const p of planes.values()) if (p.a.flags & F.HasPosition) pts.push([p.a.lat, p.a.lon]);
        if (pts.length < 3) return;
        if (ref) pts.push([ref.lat, ref.lng]);
        map.fitBounds(L.latLngBounds(pts), { padding: fitPadding(), maxZoom: 9 });
        fitted = true;
    }

    // ---- rotation ---------------------------------------------------------------------------------------------
    // Leaflet can't rotate, so the panes go in a square wrapper as big as the map's diagonal, turned with CSS
    // about the map's centre. The map is told its size is that square, so it loads tiles for every corner a
    // rotation can show, and mouse positions and drags are turned back into the square's frame. Controls stay
    // in the unrotated container; labels in the panes turn back against the rotation (.sw-unrot).

    function rotVec(x, y, deg) {
        const t = deg * Math.PI / 180, c = Math.cos(t), s = Math.sin(t);
        return L.point(x * c - y * s, x * s + y * c);
    }

    function setupRotation(mapEl) {
        rotWrap = document.createElement('div');
        rotWrap.className = 'sw-rotate';
        mapEl.insertBefore(rotWrap, map._mapPane);
        rotWrap.appendChild(map._mapPane);
        const baseGetSize = map.getSize;
        map.getSize = function () {
            // A rotation that starts or ends changes the size only when Leaflet re-measures (invalidateSize)
            if (this._sizeChanged || !this._size) sizeRotated = prefs.bearing !== 0;
            const s = baseGetSize.call(this);
            if (!sizeRotated) return s;
            const d = Math.ceil(Math.hypot(s.x, s.y));
            return L.point(d, d);
        };
        map.mouseEventToContainerPoint = function (e) {
            const r = this._container.getBoundingClientRect(), s = this.getSize();
            const v = rotVec(e.clientX - (r.left + r.width / 2), e.clientY - (r.top + r.height / 2), sizeRotated ? prefs.bearing : 0);
            return L.point(s.x / 2 + v.x, s.y / 2 + v.y);
        };
        // Dragging moves the panes by the mouse's movement: on a rotated map, by that movement turned back
        const drag = map.dragging && map.dragging._draggable;
        if (drag) drag.on('predrag', () => {
            if (!sizeRotated || !drag._lastEvent || !drag._startPoint) return;
            const ev = drag._lastEvent.touches && drag._lastEvent.touches.length === 1 ? drag._lastEvent.touches[0] : drag._lastEvent;
            drag._newPos = drag._startPos.add(rotVec(ev.clientX - drag._startPoint.x, ev.clientY - drag._startPoint.y, prefs.bearing));
        });
        map.on('resize', layoutRotation);

        // Ctrl (or Alt) and drag on the map turns it about the centre
        mapEl.addEventListener('mousedown', onRotateDown, true);

        const Compass = L.Control.extend({
            options: { position: 'topleft' },
            onAdd() {
                const bar = L.DomUtil.create('div', 'leaflet-bar sw-compass');
                const a = L.DomUtil.create('a', '', bar);
                a.href = '#';
                a.role = 'button';
                a.title = 'North up. Drag this, or Ctrl+drag the map, to rotate; arrow keys here turn it 15°';
                a.setAttribute('aria-label', 'Map rotation: click for north up');
                a.innerHTML = '<svg viewBox="0 0 24 24" width="18" height="18"><path d="M12 2l4 10h-8z" fill="#ef4444"/><path d="M12 22l-4-10h8z" fill="#94a3b8"/></svg>';
                L.DomEvent.disableClickPropagation(bar);
                L.DomEvent.on(a, 'click', e => { L.DomEvent.preventDefault(e); if (!a._dragged) setBearing(0, true); a._dragged = false; });
                L.DomEvent.on(a, 'keydown', e => {
                    if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
                        L.DomEvent.preventDefault(e);
                        setBearing(prefs.bearing + (e.key === 'ArrowLeft' ? -15 : 15), true);
                    }
                });
                // A link drags itself (its URL, ghosted) unless told not to: the drag here is the rotation
                a.draggable = false;
                a.addEventListener('dragstart', e => e.preventDefault());
                a.addEventListener('pointerdown', e => {
                    if (e.button !== 0) return;
                    e.preventDefault();
                    a.setPointerCapture?.(e.pointerId);
                    const r = a.getBoundingClientRect();
                    startRotate(e, r.left + r.width / 2, r.top + r.height / 2, () => { a._dragged = true; });
                });
                compassEl = a;
                return bar;
            },
        });
        new Compass().addTo(map);
        layoutRotation();
    }

    function onRotateDown(e) {
        if (e.button !== 0 || !(e.ctrlKey || e.altKey)) return;
        // Ahead of Leaflet's own drag, which would pan
        e.stopPropagation();
        e.preventDefault();
        const r = map.getContainer().getBoundingClientRect();
        startRotate(e, r.left + r.width / 2, r.top + r.height / 2);
    }

    // Turning follows the pointer's angle about a centre (the map's, or the compass's)
    function startRotate(e, cx, cy, onMoved) {
        const angle = ev => Math.atan2(ev.clientY - cy, ev.clientX - cx) * 180 / Math.PI;
        rotGesture = { start: angle(e), bearing: prefs.bearing, x: e.clientX, y: e.clientY, moved: false };
        const move = ev => {
            if (!rotGesture) return;
            if (!rotGesture.moved && Math.abs(ev.clientX - rotGesture.x) + Math.abs(ev.clientY - rotGesture.y) < 4) return;
            if (!rotGesture.moved) { rotGesture.moved = true; if (onMoved) onMoved(); document.body.classList.add('sw-rotating'); }
            setBearing(rotGesture.bearing - (angle(ev) - rotGesture.start), false);
        };
        const up = () => {
            document.removeEventListener('pointermove', move);
            document.removeEventListener('pointerup', up);
            document.removeEventListener('pointercancel', up);
            document.body.classList.remove('sw-rotating');
            if (rotGesture && rotGesture.moved) {
                // Close to north is north
                const b = prefs.bearing;
                setBearing(Math.min(b, 360 - b) < 4 ? 0 : b, true);
            }
            rotGesture = null;
        };
        document.addEventListener('pointermove', move);
        document.addEventListener('pointerup', up);
        document.addEventListener('pointercancel', up);
    }

    function setBearing(deg, save) {
        if (!map) return;
        const b = Math.round((((deg % 360) + 360) % 360) * 10) / 10;
        const b0 = b === 360 ? 0 : b;
        const was = prefs.bearing;
        prefs.bearing = b0;
        // Starting or ending a rotation changes the size the map thinks it has: re-measure, keeping the centre
        if ((was !== 0) !== (b0 !== 0)) {
            closeCtx();
            map.invalidateSize({ pan: true });
        }
        layoutRotation();
        if (save) savePrefs();
    }

    function layoutRotation() {
        if (!map || !rotWrap) return;
        const c = map.getContainer(), s = map.getSize();
        rotWrap.style.width = s.x + 'px';
        rotWrap.style.height = s.y + 'px';
        rotWrap.style.left = Math.round((c.clientWidth - s.x) / 2) + 'px';
        rotWrap.style.top = Math.round((c.clientHeight - s.y) / 2) + 'px';
        rotWrap.style.transform = sizeRotated ? `rotate(${-prefs.bearing}deg)` : '';
        c.style.setProperty('--sw-unrotate', `${sizeRotated ? prefs.bearing : 0}deg`);
        // Box zoom draws in the unrotated container: only north up
        if (map.boxZoom) { if (sizeRotated) map.boxZoom.disable(); else map.boxZoom.enable(); }
        if (compassEl) {
            compassEl.firstChild.style.transform = `rotate(${-prefs.bearing}deg)`;
            compassEl.classList.toggle('sw-compass-on', prefs.bearing !== 0);
            compassEl.title = prefs.bearing === 0
                ? 'North up. Drag this, or Ctrl+drag the map, to rotate; arrow keys here turn it 15°'
                : `${Math.round(prefs.bearing)}° at the top. Click for north up; drag to rotate`;
        }
    }

    // fitBounds fills the map's square; on a rotated map only a square inside the visible area is sure to be seen
    function fitPadding() {
        if (!sizeRotated) return [40, 40];
        const c = map.getContainer(), s = map.getSize(), t = prefs.bearing * Math.PI / 180;
        const side = Math.min(c.clientWidth, c.clientHeight) / (Math.abs(Math.cos(t)) + Math.abs(Math.sin(t)));
        const pad = Math.max(40, (s.x - side) / 2 + 30);
        return [pad, pad];
    }

    // ---- right-click menu -------------------------------------------------------------------------------------
    // Drawn over the map rather than in Leaflet's popup pane, so it stays upright when the map is rotated.

    function closeCtx() { if (ctxEl) { ctxEl.remove(); ctxEl = null; } }

    function placeCtx(x, y) {
        if (!ctxEl) return;
        const wrap = ctxEl.parentElement, w = ctxEl.offsetWidth, h = ctxEl.offsetHeight;
        ctxEl.style.left = Math.max(4, Math.min(x - w / 2, wrap.clientWidth - w - 4)) + 'px';
        ctxEl.style.top = Math.max(4, y - h - 10 >= 4 ? y - h - 10 : Math.min(y + 10, wrap.clientHeight - h - 4)) + 'px';
    }

    function openCtx(e) {
        closeCtx();
        const at = e.latlng.wrap();
        const wrap = map.getContainer().parentElement;
        const wr = wrap.getBoundingClientRect();
        const x = e.originalEvent.clientX - wr.left, y = e.originalEvent.clientY - wr.top;
        const box = document.createElement('div');
        box.className = 'sw-ctx sw-ctx-menu';
        const close = document.createElement('button');
        close.type = 'button';
        close.className = 'sw-ctx-close';
        close.title = 'Close';
        close.textContent = '✕';
        close.onclick = closeCtx;
        box.appendChild(close);
        const apEl = document.createElement('div');
        box.appendChild(apEl);
        const pos = document.createElement('div');
        pos.className = 'sw-ctx-pos';
        pos.textContent = `${at.lat.toFixed(5)}, ${at.lng.toFixed(5)}`;
        box.appendChild(pos);
        if (dotNet) {
            // About 60 px around the click, at this zoom: right-clicking on or next to an airport finds it
            const px = map.latLngToContainerPoint(e.latlng);
            const km = map.containerPointToLatLng(px.add([60, 0])).distanceTo(e.latlng) / 1000;
            apEl.innerHTML = '<div class="sw-d-airport-head sw-ctx-wait">Looking for an airport…</div>';
            dotNet.invokeMethodAsync('AirportAt', at.lat, at.lng, Math.max(km, 2))
                .then(r => {
                    apEl.innerHTML = r ? airportHtml(r) : '';
                    apEl.classList.toggle('sw-ctx-ap', !!r);
                    if (ctxEl === box) placeCtx(x, y);
                })
                .catch(() => { apEl.innerHTML = ''; });
        }
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'btn btn-sm btn-info mt-1';
        btn.textContent = "I'm here";
        btn.title = 'Make this the receiver position (Home): distances, range rings and coverage are measured from it';
        btn.onclick = () => { closeCtx(); if (dotNet) dotNet.invokeMethodAsync('SetHomeFromMap', at.lat, at.lng); };
        box.appendChild(btn);
        box.addEventListener('contextmenu', ev => ev.stopPropagation());
        wrap.appendChild(box);
        ctxEl = box;
        placeCtx(x, y);
    }

    // ---- alerts -----------------------------------------------------------------------------------------------
    // An emergency squawk (7500, 7600, 7700) or declared emergency: a banner over the map until dismissed, a chime,
    // and the tab title flagged, once per aircraft.

    function announce(a) {
        alerted.add(a.key);
        if (!prefs.alerts || !alertEl) return;
        const what = emergencyName(a.squawk) || 'Emergency';
        const row = document.createElement('div');
        row.className = 'sw-alert';
        row.dataset.key = a.key;
        row.innerHTML = `<i class="bi bi-exclamation-triangle-fill"></i> <b>${escapeHtml(name(a))}</b> ${what}`
            + `${a.squawk != null ? ' · squawk ' + squawkText(a.squawk) : ''}${a.alt != null ? ' · ' + fmt(a.alt) + ' ft' : ''}`
            + `<button type="button" class="sw-alert-close" title="Dismiss">✕</button>`;
        row.addEventListener('click', e => {
            if (e.target.closest('.sw-alert-close')) { row.remove(); updateTitle(); return; }
            select(a.key, true);
        });
        alertEl.appendChild(row);
        updateTitle();
        chime();
    }

    function updateTitle() {
        const n = alertEl ? alertEl.children.length : 0;
        document.title = n > 0 ? `⚠ ${n} emergency · ${baseTitle}` : baseTitle;
    }

    function chime() {
        try {
            const ctx = new (window.AudioContext || window.webkitAudioContext)();
            const t = ctx.currentTime;
            for (const [i, f] of [[0, 880], [1, 660], [2, 880]]) {
                const o = ctx.createOscillator(), g = ctx.createGain();
                o.frequency.value = f;
                g.gain.setValueAtTime(0.0001, t + i * 0.22);
                g.gain.exponentialRampToValueAtTime(0.25, t + i * 0.22 + 0.02);
                g.gain.exponentialRampToValueAtTime(0.0001, t + i * 0.22 + 0.2);
                o.connect(g).connect(ctx.destination);
                o.start(t + i * 0.22);
                o.stop(t + i * 0.22 + 0.21);
            }
            setTimeout(() => ctx.close(), 1200);
        } catch { /* no audio until the page has been clicked: the banner still shows */ }
    }

    // ---- estimated range of the selected Mode S-only aircraft ------------------------------------------------
    // It sends no position, but its signal says roughly how far it is (calibrated on the aircraft that do): a
    // dashed ring at the estimate between faint rings at ±40%, the spread of transponder power.

    function drawEstimate() {
        const p = selected == null ? null : planes.get(selected);
        const est = p && !(p.a.flags & F.HasPosition) ? p.a.estNm : null;
        const want = est != null && ref ? `${selected}:${Math.round(est)}` : null;
        if (want === estDrawn) return;
        estDrawn = want;
        estLayer.clearLayers();
        if (!want) return;
        const style = { color: '#a78bfa', weight: 1.5, fill: false, interactive: false };
        L.circle(ref, { radius: est * 0.7 * NM, ...style, opacity: 0.35, weight: 1 }).addTo(estLayer);
        L.circle(ref, { radius: est * 1.4 * NM, ...style, opacity: 0.35, weight: 1 }).addTo(estLayer);
        L.circle(ref, { radius: est * NM, ...style, opacity: 0.9, dashArray: '6 6' }).addTo(estLayer);
        L.marker(L.latLng(ref.lat - est / 60, ref.lng), {
            interactive: false,
            icon: L.divIcon({ className: 'sw-est-label', html: `<span class="sw-unrot">${escapeHtml(name(p.a))} ~${Math.round(dist(est))} ${distUnit()}</span>`, iconSize: [120, 14], iconAnchor: [60, -2] }),
        }).addTo(estLayer);
    }

    // ---- nearest airport for a low aircraft -------------------------------------------------------------------

    function airportFor(a) {
        if (!dotNet || !(a.flags & F.HasPosition)) return undefined;
        if (!((a.flags & F.OnGround) || (a.alt != null && a.alt < 6000))) return undefined;
        const key = `${a.lat.toFixed(2)},${a.lon.toFixed(2)}`;
        if (airports.has(key)) return airports.get(key);
        if (!airportPending.has(key)) {
            airportPending.add(key);
            dotNet.invokeMethodAsync('NearbyAirport', a.lat, a.lon)
                .then(r => { airports.set(key, r); airportPending.delete(key); renderDetail(); })
                .catch(() => { airports.set(key, null); airportPending.delete(key); });
        }
        return undefined;
    }

    function airportHtml(ap) {
        if (!ap) return '';
        let html = `<div class="sw-d-airport"><div class="sw-d-airport-head"><i class="bi bi-broadcast-pin"></i> ${escapeHtml(ap.name)} · ${fmt(dist(ap.distanceNm), 1)} ${distUnit()}</div>`;
        for (const f of ap.frequencies) {
            html += `<div class="sw-d-freq"><span data-freq-mhz="${f.mHz}" data-freq-bw="25" data-freq-label="${escapeHtml(ap.name + ' ' + f.use)}">${f.mHz.toFixed(3).replace(/0+$/, '').replace(/\.$/, '.0')}</span>`
                + `<span>${escapeHtml(f.use)}</span>`
                + `<a href="listening-post?band=air&listen=${f.kHz}" target="_blank" title="Open the Listening Post on airband with ${f.mHz} MHz unmuted">Listen</a></div>`;
        }
        return html + '</div>';
    }

    // ---- who each aircraft is (FAA registry, BaseStation) ----------------------------------------------------

    function requestInfo() {
        if (!dotNet || regPending.size > 0 || performance.now() - regAsked < 1000) return;
        const keys = [];
        for (const p of planes.values()) {
            const a = p.a;
            if ((a.flags & F.NonIcao) || a.key > 0xFFFFFF || regInfo.has(a.key)) continue;
            keys.push(a.key);
            if (keys.length >= 200) break;
        }
        if (keys.length === 0) return;
        regAsked = performance.now();
        keys.forEach(k => regPending.add(k));
        dotNet.invokeMethodAsync('AircraftInfo', keys)
            .then(list => {
                for (const k of keys) regInfo.set(k, null);
                for (const r of list || []) regInfo.set(r.key, r);
                listDirty = true;
                restyleAll();
                renderDetail();
            })
            .catch(() => { })
            .finally(() => keys.forEach(k => regPending.delete(k)));
    }

    // ---- online lookups for the selected aircraft (route, photo, who it is) -------------------------------------

    function onlineFor(a) {
        if (!dotNet) return undefined;
        const icao = !(a.flags & F.NonIcao) && a.key <= 0xFFFFFF;
        if (!icao && !a.callsign) return null;
        const k = `${a.key}|${a.callsign || ''}`;
        if (online.has(k)) return online.get(k);
        if (!onlinePending.has(k)) {
            onlinePending.add(k);
            dotNet.invokeMethodAsync('OnlineDetail', icao ? a.key : 0xFFFFFFFF, a.callsign || null)
                .then(r => {
                    online.set(k, r);
                    if (icao && r && r.aircraft && r.aircraft.type) {
                        onlineTypes.set(a.key, r.aircraft.type);
                        const p = planes.get(a.key);
                        if (p) styleMarker(p);
                    }
                    renderDetail();
                })
                .catch(() => online.set(k, null))
                .finally(() => onlinePending.delete(k));
        }
        return undefined;
    }

    // Planespotters asks programs on servers for a contact address; this browser's own request needs none
    function photoFor(a, od, reg) {
        if (!od || !od.photos || (a.flags & F.NonIcao) || a.key > 0xFFFFFF) return null;
        const h = hex(a.key);
        if (photos.has(h)) return photos.get(h);
        if (!photoPending.has(h)) {
            photoPending.add(h);
            const first = j => {
                const ph = j && j.photos && j.photos[0];
                return ph ? { src: (ph.thumbnail_large || ph.thumbnail).src, link: ph.link, by: ph.photographer } : null;
            };
            const get = path => fetch('https://api.planespotters.net/pub/photos/' + path).then(r => r.ok ? r.json() : null).then(first);
            get('hex/' + h)
                .then(ph => ph || (reg ? get('reg/' + encodeURIComponent(reg)) : null))
                .then(ph => { photos.set(h, ph); renderDetail(); })
                .catch(() => photos.set(h, null))
                .finally(() => photoPending.delete(h));
        }
        return null;
    }

    function photoHtml(ph) {
        if (!ph) return '';
        return `<a class="sw-d-photo" href="${escapeHtml(ph.link)}" target="_blank" rel="noopener" title="Open this photo on Planespotters.net">`
            + `<img src="${escapeHtml(ph.src)}" alt="" loading="lazy" /></a>`
            + `<div class="sw-d-credit">© ${escapeHtml(ph.by || 'unknown')} · <a href="${escapeHtml(ph.link)}" target="_blank" rel="noopener">Planespotters.net</a></div>`;
    }

    // Who it is: the local registries, with an online database filling in when they don't know the aircraft
    function identity(a, od) {
        const r = info(a);
        const o = od && od.aircraft;
        if (!o || (r && r.sources)) return r;
        const merged = { ...(r || {}) };
        for (const f of ['reg', 'aircraft', 'type', 'owner', 'operator', 'country'])
            if (o[f]) merged[f] = o[f];
        if (o.reg) merged.regComputed = false;
        merged.sources = o.sources;
        merged.online = true;
        return merged;
    }

    // Distance (NM) from a point to the route's great-circle legs: far off them, the route isn't this flight's
    function offRouteNm(lat, lon, stops) {
        const R = 3440.065, rad = Math.PI / 180;
        let best = Infinity;
        for (let i = 0; i + 1 < stops.length; i++) {
            const s = stops[i], e = stops[i + 1];
            if (s.latitude == null || e.latitude == null) return null;
            const d13 = distNm(s.latitude, s.longitude, lat, lon) / R, d12 = distNm(s.latitude, s.longitude, e.latitude, e.longitude) / R;
            const t13 = bearing(s.latitude, s.longitude, lat, lon) * rad, t12 = bearing(s.latitude, s.longitude, e.latitude, e.longitude) * rad;
            const xt = Math.asin(Math.sin(d13) * Math.sin(t13 - t12));
            const at = Math.acos(Math.max(-1, Math.min(1, Math.cos(d13) / Math.cos(xt))));
            const along = Math.cos(t13 - t12) >= 0 && at <= d12;
            best = Math.min(best, along ? Math.abs(xt) * R : Math.min(d13 * R, distNm(e.latitude, e.longitude, lat, lon)));
        }
        return best;
    }

    function routeRows(a, od, row) {
        if (!od || !od.route || od.route.length < 2) return '';
        const stops = od.route;
        const code = s => escapeHtml(s.iata || s.icao);
        const where = s => [s.name, s.city, s.country].filter(Boolean).join(', ');
        const title = stops.map(s => `${s.icao}${where(s) ? ': ' + where(s) : ''}`).join('\n')
            + `\nUsual route for ${od.callsign} from ${od.routeSource}${od.routeAsOfMs ? ', last seen ' + new Date(od.routeAsOfMs).toLocaleDateString() : ''}: airlines change and reuse flight numbers`;
        let note = '';
        if ((a.flags & F.HasPosition) && !(a.flags & F.OnGround)) {
            const off = offRouteNm(a.lat, a.lon, stops);
            const last = stops[stops.length - 1];
            if (off != null && off > 150)
                note = ` <span class="sw-d-warn" title="It is ${Math.round(dist(off))} ${distUnit()} from this route: the database is probably wrong or out of date for this flight">· off route</span>`;
            else if (last.latitude != null)
                note = ` <span class="sw-dim">· ${fmt(dist(distNm(a.lat, a.lon, last.latitude, last.longitude)))} ${distUnit()} to go</span>`;
        }
        const old = od.routeAsOfMs && Date.now() - od.routeAsOfMs > 365 * 864e5 ? ` <span class="sw-dim">(${new Date(od.routeAsOfMs).getFullYear()})</span>` : '';
        return row('Route', `<span title="${escapeHtml(title)}">${stops.map(code).join(' → ')}</span>${old}${note}`)
            + (od.airline ? row('Airline', escapeHtml(od.airline + (od.flightIata && od.flightIata !== od.callsign ? ` · ${od.flightIata}` : ''))) : '');
    }

    function identityRows(a, row, od) {
        const r = identity(a, od);
        if (!r) return '';
        const regTitle = r.regComputed ? 'Worked out from its US transponder address (the FAA N-number rule): not in your registries' : 'From ' + r.sources;
        const via = r.online ? ` <span class="sw-dim" title="Not in your registries: from ${escapeHtml(r.sources)}">· ${escapeHtml(r.sources)}</span>` : '';
        return (r.reg ? row('Registration', `<span title="${escapeHtml(regTitle)}">${escapeHtml(r.reg)}${r.regComputed ? ' <span class="sw-dim">(from address)</span>' : ''}</span>${via}`) : '')
            + (r.aircraft ? row('Aircraft', escapeHtml(r.aircraft)) : '')
            + (r.kind || r.year ? row('Kind', escapeHtml([r.kind, r.year ? 'built ' + r.year : null].filter(Boolean).join(' · '))) : '')
            + (r.owner ? row('Owner', `<span title="${escapeHtml(r.place || '')}">${escapeHtml(r.owner)}</span>`) : '')
            + (r.operator ? row('Operator', escapeHtml(r.operator)) : '')
            + (r.country ? row('Country', escapeHtml(r.country)) : '');
    }

    // Search: callsign, address, registration, type, make and model, owner, operator or squawk contains the text
    function matches(a) {
        if (!filter) return true;
        const r = info(a);
        const text = [name(a), a.callsign, hex(a.key), a.squawk != null ? squawkText(a.squawk) : null,
            r && r.reg, r && r.type, r && r.aircraft, r && r.owner, r && r.operator].filter(Boolean).join('\n').toUpperCase();
        return text.includes(filter) || text.replace(/-/g, '').includes(filter.replace(/-/g, ''));
    }

    // The list cell's tooltip: registration, aircraft and operator or owner, when the registries know them
    function flightTitle(a) {
        const r = info(a);
        return [hex(a.key), r && r.reg, r && (r.type || r.aircraft), r && (r.operator || r.owner)].filter(Boolean).join(' · ');
    }

    // ---- selection, list and detail ---------------------------------------------------------------------------
    function select(key, pan) {
        const was = selected;
        selected = selected === key && !pan ? null : key;
        follow = false;
        for (const k of [was, selected]) {
            const p = k == null ? null : planes.get(k);
            if (p) { styleMarker(p); if (p.trail || p.points.length > 1) updateTrail(p); }
        }
        const p = selected == null ? null : planes.get(selected);
        if (pan && p && (p.a.flags & F.HasPosition)) map.panTo([p.a.lat, p.a.lon]);
        listDirty = true;
        renderDetail();
        drawEstimate();
    }

    function rowsSorted() {
        const rows = [...planes.values()].map(p => {
            const a = p.a;
            const hasPos = (a.flags & F.HasPosition) !== 0;
            const dist = hasPos && ref ? distNm(ref.lat, ref.lng, a.lat, a.lon) : null;
            return {
                p, a, dist,
                // Sorting by distance places the estimated ones among the rest
                sortDist: dist ?? a.estNm,
                seen: seen(p),
            };
        });
        const key = sort.by, dir = sort.desc ? -1 : 1;
        const val = r => key === 'flight' ? name(r.a) : key === 'alt' ? r.a.alt : key === 'gs' ? r.a.gs : key === 'dist' ? r.sortDist
            : key === 'squawk' ? r.a.squawk : key === 'signal' ? r.a.signal : key === 'seen' ? r.seen : r.a.messages;
        rows.sort((x, y) => {
            // Emergencies first, always
            const ex = (x.a.flags & F.Emergency) ? 0 : 1, ey = (y.a.flags & F.Emergency) ? 0 : 1;
            if (ex !== ey) return ex - ey;
            const vx = val(x), vy = val(y);
            if (vx == null && vy == null) return 0;
            if (vx == null) return 1;
            if (vy == null) return -1;
            return (typeof vx === 'string' ? vx.localeCompare(vy) : vx - vy) * dir;
        });
        return rows;
    }

    const cols = () => [['flight', 'Flight'], ['alt', 'Alt ft'], ['gs', statute() ? 'Mph' : 'Kt'], ['dist', distUnit()], ['squawk', 'Sqk'], ['signal', 'dB'], ['seen', 'Seen']];

    function renderList() {
        if (!listEl) return;
        const all = rowsSorted();
        const rows = filter ? all.filter(r => matches(r.a)) : all;
        const withPos = all.filter(r => r.a.flags & F.HasPosition).length;
        if (countEl) countEl.textContent = filter ? `${rows.length} of ${all.length} match` : `${all.length} · ${withPos} on the map`;
        let html = '<table class="sw-table"><thead><tr>';
        for (const [k, label] of cols())
            html += `<th data-sort="${k}" class="${sort.by === k ? (sort.desc ? 'desc' : 'asc') : ''}">${label}</th>`;
        html += '</tr></thead><tbody>';
        for (const r of rows) {
            const a = r.a;
            const cls = [a.key === selected ? 'sel' : '', (a.flags & F.Emergency) ? 'emerg' : '', (a.flags & F.HasPosition) ? '' : 'nopos', r.seen > 30 ? 'old' : ''].join(' ');
            const alt = (a.flags & F.OnGround) ? 'GND' : fmt(a.alt);
            const vr = a.vr == null || Math.abs(a.vr) < 256 ? '' : a.vr > 0 ? '<span class="sw-up">▲</span>' : '<span class="sw-down">▼</span>';
            const tag = ((a.flags & F.OnUat) ? `<span class="sw-tag uat" title="${(a.flags & F.On1090) ? 'Heard on both 978 MHz UAT and 1090 MHz' : 'Heard on 978 MHz UAT only: invisible to 1090 MHz receivers'}">UAT</span>` : '')
                + ((a.flags & F.HasAdsb) ? '' : '<span class="sw-tag" title="Mode S only: no ADS-B position, known from replies to radar">S</span>')
                + ((a.flags & F.Military) ? '<span class="sw-tag mil" title="Its address is in a block allocated to military aircraft">MIL</span>' : '');
            html += `<tr data-key="${a.key}" class="${cls}">`
                + `<td class="sw-flight" title="${escapeHtml(flightTitle(a))}"><span class="sw-swatch" style="background:${(a.flags & F.Emergency) ? '#ef4444' : altColor(a)}"></span>${escapeHtml(name(a))}${tag}</td>`
                + `<td>${alt}${vr}</td><td>${fmt(speed(a.gs))}</td><td>${r.dist != null ? fmt(dist(r.dist)) : a.estNm != null ? `<span class="sw-est" title="Estimated from its signal strength: it sends no position">~${fmt(dist(a.estNm))}</span>` : '<span class="sw-dim">—</span>'}</td>`
                + `<td class="${(a.flags & F.Emergency) ? 'sw-emerg-text' : ''}">${squawkText(a.squawk)}</td><td>${a.signal ?? '—'}</td><td>${Math.round(r.seen)}s</td></tr>`;
        }
        html += '</tbody></table>';
        if (rows.length === 0) html += filter && all.length > 0
            ? '<div class="sw-empty">No aircraft in the sky matches.</div>'
            : replayAt != null ? '<div class="sw-empty">No aircraft were heard at this time.</div>'
            : '<div class="sw-empty">Listening… aircraft appear here as they are heard.</div>';
        listEl.innerHTML = html;
    }

    function escapeHtml(s) { return String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }

    function renderDetail() {
        if (!detailEl) return;
        const p = selected == null ? null : planes.get(selected);
        if (!p) { detailEl.hidden = true; detailEl.innerHTML = ''; return; }
        const a = p.a;
        const hasPos = (a.flags & F.HasPosition) !== 0;
        const d = hasPos && ref ? distNm(ref.lat, ref.lng, a.lat, a.lon) : null;
        const b = hasPos && ref ? bearing(ref.lat, ref.lng, a.lat, a.lon) : null;
        const em = emergencyName(a.squawk) || ((a.flags & F.Emergency) ? 'Emergency' : null);
        const link = (a.flags & F.OnUat) && (a.flags & F.On1090) ? ' · 978 + 1090' : (a.flags & F.OnUat) ? ' · 978 UAT' : '';
        const kind = ((a.flags & F.Rebroadcast) ? 'Rebroadcast by a ground station (TIS-B / ADS-R)' : (a.flags & F.NonIcao) ? 'ADS-B, anonymous address' : (a.flags & F.HasAdsb) ? 'ADS-B' : 'Mode S only (no position broadcast)') + link;
        const row = (k, v) => `<div class="sw-d-row"><span>${k}</span><span>${v}</span></div>`;
        const od = onlineFor(a);
        const ident = identity(a, od);
        const photo = photoFor(a, od, ident && ident.reg);
        detailEl.hidden = false;
        detailEl.innerHTML =
            `<div class="sw-d-head" style="--sw-color:${em ? '#ef4444' : altColor(a)}">`
            + `<div><div class="sw-d-title">${escapeHtml(name(a))}</div><div class="sw-d-sub">${hex(a.key)}${ident && ident.reg && a.callsign ? ' · ' + escapeHtml(ident.reg) : ''}${ident && ident.type ? ' · ' + escapeHtml(ident.type) : ''}${a.category ? ' · ' + a.category : ''} · ${kind}</div></div>`
            + `<button type="button" class="sw-d-close" title="Close" data-act="close">✕</button></div>`
            + (em ? `<div class="sw-d-emerg">${em}${a.squawk != null ? ' · squawk ' + squawkText(a.squawk) : ''}</div>` : '')
            + photoHtml(photo)
            + '<div class="sw-d-grid">'
            + routeRows(a, od, row)
            + identityRows(a, row, od)
            + row('Altitude', (a.flags & F.OnGround) ? 'On the ground' : a.alt == null ? '—' : `${fmt(a.alt)} ft${(a.flags & F.Gnss) ? ' (GNSS)' : ''}`)
            + row('Vertical', a.vr == null ? '—' : `${a.vr > 0 ? '+' : ''}${fmt(a.vr)} ft/min`)
            + row('Speed', a.gs == null ? '—' : `${fmt(speed(a.gs))} ${speedUnit()}`)
            + row((a.flags & F.Heading) ? 'Heading' : 'Track', a.trk == null ? '—' : `${fmt(a.trk)}°`)
            + row('Squawk', squawkText(a.squawk))
            + row('Position', hasPos ? `${a.lat.toFixed(4)}, ${a.lon.toFixed(4)}` : '—')
            + row('From you', d != null ? `${fmt(dist(d), 1)} ${distUnit()} ${compass(b)} (${fmt(b)}°)`
                : a.estNm != null ? `<span title="Estimated from signal strength, calibrated on the aircraft that send positions: good to about ±40%">~${fmt(dist(a.estNm))} ${distUnit()} (by signal)</span>` : '—')
            + ((a.flags & F.Military) ? row('Address', '<span class="sw-mil-text">Military block</span>') : '')
            + row('Signal', a.signal == null ? '—' : `${a.signal} dBFS`)
            + row('Messages', fmt(a.messages))
            + row('Last heard', `${Math.round(seen(p))} s ${replayAt != null ? 'before' : 'ago'}${hasPos && posAge(p) > STALE_S ? ' · position ' + Math.round(posAge(p)) + ' s old' : ''}`)
            + '</div>'
            + airportHtml(airportFor(a))
            + (hasPos ? `<div class="sw-d-actions"><button type="button" class="btn btn-sm ${follow ? 'btn-info' : 'btn-outline-info'}" data-act="follow">${follow ? 'Following' : 'Follow'}</button></div>` : '');
    }

    // Lists and ages are redrawn on the animation clock, at most twice a second
    function loop(now) {
        raf = requestAnimationFrame(loop);
        if (now - lastList < 500) return;
        lastList = now;
        if (listDirty || ++tick % 2 === 0) { renderList(); listDirty = false; }
        if (selected != null) renderDetail();
        requestInfo();
        // Faded positions age on the browser's clock
        for (const p of planes.values()) {
            const el = p.marker && p.marker.getElement();
            if (el) el.classList.toggle('sw-stale', posAge(p) > STALE_S);
        }
    }

    function onListClick(e) {
        const th = e.target.closest('th[data-sort]');
        if (th) {
            const by = th.dataset.sort;
            sort = sort.by === by ? { by, desc: !sort.desc } : { by, desc: by === 'signal' || by === 'alt' || by === 'gs' };
            renderList();
            return;
        }
        const tr = e.target.closest('tr[data-key]');
        if (tr) select(Number(tr.dataset.key), true);
    }

    function onDetailClick(e) {
        const act = e.target.closest('[data-act]')?.dataset.act;
        if (act === 'close') select(selected, false);
        if (act === 'follow') {
            follow = !follow;
            const p = planes.get(selected);
            if (follow && p) map.panTo([p.a.lat, p.a.lon]);
            renderDetail();
        }
    }

    function onKey(e) {
        if (e.key === 'Escape' && ctxEl) { closeCtx(); return; }
        if (e.key === 'Escape' && selected != null) { select(selected, false); return; }
        if (e.key === 'Escape' && full) setFull(false);
    }

    // ---- the page around the map: full screen, the drag bar, phone width ----------------------------------------

    /**
     * The map over the whole window (body.sw-full in SkyWatch.razor.css), and the window over the whole screen where
     * the browser allows it (an iPhone doesn't). Asked for straight from the click: browsers refuse it any later.
     */
    function setFull(on) {
        if (on === full) return;
        full = on;
        document.body.classList.toggle('sw-full', on);
        if (fullEl) {
            fullEl.firstChild.className = `bi ${on ? 'bi-fullscreen-exit' : 'bi-fullscreen'}`;
            fullEl.title = on ? 'Exit full screen (Esc)' : 'Full screen map';
            fullEl.setAttribute('aria-label', fullEl.title);
            fullEl.setAttribute('aria-pressed', String(on));
        }
        if (on) {
            try {
                // Left again before the browser got there: undo it
                document.documentElement.requestFullscreen?.()?.then(() => { if (!full) leaveFullscreen(); }, () => { });
            } catch { }
        } else leaveFullscreen();
    }

    function leaveFullscreen() {
        if (document.fullscreenElement) document.exitFullscreen().catch(() => { });
    }

    // Esc in the browser's own full screen never reaches onKey
    function onFullscreenChange() { if (!document.fullscreenElement) setFull(false); }

    function addFullControl() {
        const Full = L.Control.extend({
            options: { position: 'topleft' },
            onAdd() {
                const bar = L.DomUtil.create('div', 'leaflet-bar');
                const a = L.DomUtil.create('a', '', bar);
                a.href = '#';
                a.role = 'button';
                a.title = 'Full screen map';
                a.setAttribute('aria-label', a.title);
                a.setAttribute('aria-pressed', 'false');
                a.innerHTML = '<i class="bi bi-fullscreen"></i>';
                L.DomEvent.disableClickPropagation(bar);
                L.DomEvent.on(a, 'click', e => { L.DomEvent.preventDefault(e); setFull(!full); });
                fullEl = a;
                return bar;
            },
        });
        new Full().addTo(map);
    }

    const SIDE_VAR = '--sw-side-width', SIDE_DEFAULT = 360, SIDE_MIN = 280, SIDE_MAX = 720;
    const phoneQuery = matchMedia('(max-width: 900px)');   // as in SkyWatch.razor.css

    function loadLayout() {
        try { return JSON.parse(localStorage.getItem('skyWatch.layout') || '{}') || {}; } catch { return {}; }
    }
    function storeLayout(changes) {
        try { localStorage.setItem('skyWatch.layout', JSON.stringify({ ...loadLayout(), ...changes })); } catch { }
    }

    function onPhoneChange() { if (dotNet) dotNet.invokeMethodAsync('PhoneLayoutChanged', phoneQuery.matches).catch(() => { }); }

    function onSplitterKey(e) {
        if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
        e.preventDefault();
        const w = parseInt(bodyEl.style.getPropertyValue(SIDE_VAR), 10) || SIDE_DEFAULT;
        bodyEl.style.setProperty(SIDE_VAR, `${Math.max(SIDE_MIN, Math.min(SIDE_MAX, w + (e.key === 'ArrowLeft' ? 20 : -20)))}px`);
    }

    /** The map's box changed, whatever moved it: Leaflet only notices the window. Also keeps a dragged width. */
    function onMapResized() {
        if (map) map.invalidateSize();
        const w = bodyEl && parseInt(bodyEl.style.getPropertyValue(SIDE_VAR), 10);
        if (w && w !== sideWidth) { sideWidth = w; storeLayout({ width: w }); }
    }

    function restyleAll() {
        for (const p of planes.values()) {
            styleMarker(p);
            if (p.trail || p.points.length > 1) updateTrail(p);
        }
    }

    window.skyWatch = {
        init(mapEl, list, detail, count, ref0, est0, dotNetRef) {
            if (map) this.dispose();
            loadPrefs();
            dotNet = dotNetRef; listEl = list; detailEl = detail; countEl = count;
            // No worldCopyJump: it adjusts drags in a way the rotation's drag correction would undo
            map = L.map(mapEl, { zoomControl: true, worldCopyJump: false, preferCanvas: false });
            // OpenStreetMap tiles through the app's offline cache (MapTileCache.cs)
            L.tileLayer('/map-tiles/osm/{z}/{x}/{y}.png', {
                maxZoom: 18,
                attribution: '&copy; <a href="https://www.openstreetmap.org/copyright" target="_blank">OpenStreetMap</a> contributors',
            }).addTo(map);
            trailRenderer = L.canvas({ padding: 0.3 });
            coverageLayer = L.layerGroup().addTo(map);
            ringLayer = L.layerGroup().addTo(map);
            estLayer = L.layerGroup().addTo(map);
            alertEl = document.createElement('div');
            alertEl.className = 'sw-alerts';
            mapEl.parentElement.appendChild(alertEl);
            baseTitle = document.title;
            trailLayer = L.layerGroup().addTo(map);
            trafficLayer = L.layerGroup().addTo(map);
            map.createPane('swHome').style.zIndex = 640;
            refMarker = L.marker([0, 0], { pane: 'swHome', keyboard: false, icon: L.divIcon({ className: 'sw-home', iconSize: [14, 14], iconAnchor: [7, 7] }) });
            refMarker.addTo(map);
            map.setView([39.5, -98.35], 4);
            setupRotation(mapEl);
            addFullControl();
            if (prefs.bearing) { const b = prefs.bearing; prefs.bearing = 0; setBearing(b, false); }
            if (ref0 && ref0.length === 2) setReference(ref0[0], ref0[1], est0);
            map.on('contextmenu', openCtx);
            map.on('movestart zoomstart click', closeCtx);
            list.addEventListener('click', onListClick);
            detail.addEventListener('click', onDetailClick);
            document.addEventListener('keydown', onKey);
            document.addEventListener('fullscreenchange', onFullscreenChange);
            raf = requestAnimationFrame(loop);
            return prefs;
        },

        /** Hooks up the drag bar and the phone width; returns which cards this browser had open (LayoutPrefs). */
        initLayout(body, bar) {
            const saved = loadLayout();
            bodyEl = body; splitterEl = bar;
            sideWidth = saved.width || null;
            if (sideWidth) body.style.setProperty(SIDE_VAR, `${sideWidth}px`);
            splitter = window.packetAnalyzer.initRightSplitter(bar, body, SIDE_DEFAULT, SIDE_MIN, SIDE_MAX, SIDE_VAR);
            bar.addEventListener('keydown', onSplitterKey);
            phoneQuery.addEventListener('change', onPhoneChange);
            mapSize = new ResizeObserver(onMapResized);
            mapSize.observe(map.getContainer());
            return {
                phone: phoneQuery.matches, aircraft: saved.aircraft ?? true, receivers: saved.receivers ?? true,
                collapsed: saved.collapsed ?? false, phoneCard: saved.phoneCard ?? 'aircraft',
            };
        },

        saveLayout(p) {
            storeLayout({ aircraft: p.aircraft, receivers: p.receivers, collapsed: p.collapsed, phoneCard: p.phoneCard });
        },

        /**
         * One packed frame from SkyWatchFramePacker: live, or the log as it was at `at` (Unix ms). In a replay with
         * nothing changed there are no bytes, only the time.
         */
        frame(bytes, at) {
            if (!map) return;
            replayAt = at ?? null;
            map.getContainer().parentElement.classList.toggle('sw-replaying', replayAt != null);
            const f = bytes && decode(bytes);
            if (f) apply(f);
            // Back to live, and the aircraft picked in the replay is gone by now
            if (replayAt == null && selected != null && !planes.has(selected)) { selected = null; follow = false; renderDetail(); }
            window.skyWatchTimeline.at(replayAt);
        },

        /** Map options from the page's toggles: labels (bool), trails ('all' | 'selected' | 'none'), coverage, rings. */
        setPrefs(p) {
            Object.assign(prefs, p);
            savePrefs();
            restyleAll();
            drawRings();
            drawCoverage();
            estDrawn = null;
            drawEstimate();
            renderList();
            renderDetail();
            return prefs;
        },

        /** Forgets the coverage drawn for this receiver position. */
        clearCoverage() {
            coverage = new Float64Array(SECTORS);
            const key = coverageKey();
            if (key) try { localStorage.removeItem(key); } catch { }
            drawCoverage();
        },

        /**
         * Shows only the aircraft whose callsign, address, registration, type, owner, operator or squawk contains the
         * text ('' shows all). Returns the ICAO addresses that match now, so the page can leave them out of its
         * registry results.
         */
        setFilter(text) {
            filter = String(text || '').trim().toUpperCase();
            renderList();
            listDirty = false;
            return filter ? [...planes.values()].map(p => p.a).filter(a => matches(a) && !(a.flags & F.NonIcao) && a.key <= 0xFFFFFF).map(a => a.key) : [];
        },

        /** The aircraft registries changed: look every aircraft up again. */
        /** Online lookups or photos were turned on or off: ask about the selected aircraft again. */
        clearOnlineInfo() {
            online.clear();
            onlineTypes.clear();
            photos.clear();
            renderDetail();
        },

        clearAircraftInfo() {
            regInfo.clear();
            regAsked = 0;
            listDirty = true;
        },

        /** Turns the map so this compass direction is at the top (0 = north up). */
        setBearing(deg) { setBearing(Number(deg) || 0, true); return prefs.bearing; },

        /** Zooms to show every aircraft with a position. */
        fitAll() { fitted = false; fit(); },

        resize() { setTimeout(() => { if (map) map.invalidateSize(); }, 50); },

        /** For tests and debugging: what is on the map. */
        state() {
            return {
                aircraft: planes.size, markers: [...planes.values()].filter(p => p.marker).length, selected, replayAt, ref: ref && [ref.lat, ref.lng], refEstimated, zoom: map && map.getZoom(), bearing: prefs.bearing, center: map && map.getCenter(),
                trails: [...planes.values()].slice(0, 3).map(p => ({ name: name(p.a), now: [p.a.lat, p.a.lon], first: p.points.slice(0, 3) })),
            };
        },

        dispose() {
            cancelAnimationFrame(raf);
            document.removeEventListener('keydown', onKey);
            setFull(false);
            document.removeEventListener('fullscreenchange', onFullscreenChange);
            phoneQuery.removeEventListener('change', onPhoneChange);
            if (splitterEl) splitterEl.removeEventListener('keydown', onSplitterKey);
            if (splitter) splitter.dispose();
            if (mapSize) mapSize.disconnect();
            bodyEl = splitterEl = splitter = sideWidth = mapSize = fullEl = null;
            if (listEl) listEl.removeEventListener('click', onListClick);
            if (detailEl) detailEl.removeEventListener('click', onDetailClick);
            closeCtx();
            if (map) { map.getContainer().removeEventListener('mousedown', onRotateDown, true); map.remove(); }
            rotWrap = null; compassEl = null; sizeRotated = false; rotGesture = null;
            if (alertEl) alertEl.remove();
            document.title = baseTitle;
            alerted.clear(); airports.clear(); airportPending.clear(); regInfo.clear(); regPending.clear(); regAsked = 0; filter = '';
            online.clear(); onlinePending.clear(); photos.clear(); photoPending.clear(); estDrawn = null;
            map = null; dotNet = null; listEl = detailEl = countEl = alertEl = null; planes.clear();
            selected = null; follow = false; fitted = false; centered = false; ref = null; refEstimated = true; replayAt = null;
        },
    };
})();
