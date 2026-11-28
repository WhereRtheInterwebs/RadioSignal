// The Frequency Directory map: OpenStreetMap tiles (Leaflet, bundled in lib/leaflet) with every site from the
// offline data around the saved location (GET /api/frequency-map). A site's popup lists its frequencies as
// frequency badges: resting the pointer on one opens the Frequency Directory card (freqCard.js), clicking one
// looks it up on the page. Tiles load only as the map is browsed, and the browser caches them.
(function () {
    const COLORS = { aviation: '#fbbf24', licence: '#4ade80', broadcast: '#f472b6' };
    const NAMES = { aviation: 'Aviation (FAA)', licence: 'Licences (FCC)', broadcast: 'Broadcast (FCC)' };

    let map = null, dotNet = null, layers = {}, control = null, home = null, rings = null;
    let markers = [];   // { site, marker, kind }
    let highlighted = false;

    // 118.7, 462.5625, 0.365 (an NDB): no trailing zeros, at most 0.1 kHz
    function fmtMHz(mhz) {
        const text = String(parseFloat(mhz.toFixed(4)));
        return text.includes('.') ? text : text + '.0';
    }

    function radiusFor(site) {
        return Math.min(9, 3.5 + Math.log2(Math.max(1, site.count)) * 0.9);
    }

    function popupFor(site) {
        const root = document.createElement('div');
        root.className = 'fm-pop';
        const title = document.createElement('div');
        title.className = 'fm-pop-title';
        title.style.setProperty('--fm-color', COLORS[site.kind]);
        title.textContent = site.name;
        root.appendChild(title);
        const sub = [site.sub, site.place].filter(x => x && x !== site.name).join(' · ');
        if (sub) {
            const el = document.createElement('div');
            el.className = 'fm-pop-sub';
            el.textContent = sub;
            root.appendChild(el);
        }
        const where = document.createElement('div');
        where.className = 'fm-pop-where';
        const power = site.powerW == null ? '' : site.powerW >= 1000 ? ` · ${(site.powerW / 1000).toFixed(1)} kW` : ` · ${Math.round(site.powerW)} W`;
        where.textContent = `${NAMES[site.kind]} · ${site.km} km ${site.dir}${power}`;
        root.appendChild(where);

        const list = document.createElement('div');
        list.className = 'fm-pop-list';
        for (const f of site.freqs) {
            const row = document.createElement('div');
            row.className = 'fm-pop-row';
            const freq = document.createElement('button');
            freq.type = 'button';
            freq.className = 'fm-pop-freq';
            freq.textContent = fmtMHz(f.mHz);
            freq.dataset.freqMhz = String(f.mHz);
            freq.dataset.freqBw = String(f.bwKHz);
            freq.dataset.freqLabel = f.label;
            if (f.call) freq.dataset.freqCall = f.call;
            freq.title = '';
            freq.addEventListener('click', () => {
                if (dotNet) dotNet.invokeMethodAsync('LookupFromMap', f.mHz, f.bwKHz).catch(() => { });
            });
            const label = document.createElement('span');
            label.className = 'fm-pop-label';
            label.textContent = f.label;
            row.append(freq, label);
            list.appendChild(row);
        }
        root.appendChild(list);
        if (site.count > site.freqs.length) {
            const more = document.createElement('div');
            more.className = 'fm-pop-more';
            more.textContent = `…and ${site.count - site.freqs.length} more`;
            root.appendChild(more);
        }
        return root;
    }

    function clear() {
        for (const g of Object.values(layers)) g.clearLayers();
        if (rings) rings.clearLayers();
        markers = [];
    }

    function draw(data) {
        clear();
        const center = [data.lat, data.lon];
        home.setLatLng(center);
        // Search radii, so a dot's absence outside them isn't mistaken for "nothing there"
        const ringStyle = (color) => ({ color, weight: 1, opacity: 0.5, fill: false, dashArray: '4 6', interactive: false });
        L.circle(center, { radius: data.aviationKm * 1000, ...ringStyle(COLORS.aviation) }).addTo(rings);
        L.circle(center, { radius: data.licenceKm * 1000, ...ringStyle(COLORS.licence) }).addTo(rings);
        L.circle(center, { radius: data.broadcastKm * 1000, ...ringStyle(COLORS.broadcast) }).addTo(rings);

        const counts = { aviation: 0, licence: 0, broadcast: 0 };
        // Biggest first, so small sites stay clickable on top
        const sites = [...data.sites].sort((a, b) => b.count - a.count);
        for (const site of sites) {
            const marker = L.circleMarker([site.lat, site.lon], {
                radius: radiusFor(site),
                color: '#0b1220',
                weight: 1,
                fillColor: COLORS[site.kind],
                fillOpacity: 0.85,
            });
            marker.bindPopup(() => popupFor(site), { maxWidth: 320, minWidth: 220, className: 'fm-popup', autoPanPadding: [16, 16] });
            marker.bindTooltip(`${site.name} · ${site.count} freq${site.count === 1 ? '' : 's'}`, { direction: 'top', offset: [0, -6], className: 'fm-tip' });
            marker.addTo(layers[site.kind]);
            markers.push({ site, marker });
            counts[site.kind]++;
        }
        // The layer switcher says how many sites each source has
        if (control) control.remove();
        const overlays = {};
        for (const kind of Object.keys(layers))
            overlays[`<span class="fm-key" style="--fm-color:${COLORS[kind]}"></span>${NAMES[kind]} (${counts[kind]})`] = layers[kind];
        control = L.control.layers(null, overlays, { collapsed: true, position: 'topright' }).addTo(map);
        highlighted = false;
        return { sites: data.sites.length, ...counts, notes: data.notes };
    }

    // Brings forward the sites that pass the test, dims the rest, and zooms to show them with home
    function emphasise(test) {
        if (!map) return 0;
        map.closePopup(); // it would cover the sites being shown
        const hits = [];
        for (const { site, marker } of markers) {
            const hit = test(site);
            marker.setStyle(hit
                ? { fillOpacity: 1, color: '#f8fafc', weight: 2 }
                : { fillOpacity: 0.35, color: '#0b1220', weight: 1 });
            marker.setRadius(hit ? radiusFor(site) + 2 : radiusFor(site));
            if (hit) { marker.bringToFront(); hits.push(marker.getLatLng()); }
        }
        highlighted = true;
        if (hits.length > 0) {
            hits.push(home.getLatLng());
            map.fitBounds(L.latLngBounds(hits), { padding: [36, 36], maxZoom: 11 });
        }
        return hits.length;
    }

    async function load() {
        const response = await fetch('api/frequency-map', { cache: 'no-store' });
        if (!response.ok) return { sites: 0, aviation: 0, licence: 0, broadcast: 0, notes: [await response.text()] };
        const data = await response.json();
        const result = draw(data);
        if (!map._fmFitted) {
            map.setView([data.lat, data.lon], 8); // about 200 km across: the whole search area
            map._fmFitted = true;
        }
        return result;
    }

    // Esc leaves the full-page map
    function onEsc(e) {
        if (e.key === 'Escape' && dotNet) dotNet.invokeMethodAsync('ExitMapFull');
    }

    window.frequencyMap = {
        async init(el, ref) {
            if (map) this.dispose();
            dotNet = ref;
            document.addEventListener('keydown', onEsc);
            // The wheel scrolls the page until the map is clicked (then it zooms, until the pointer leaves), so
            // scrolling past the map doesn't zoom it
            map = L.map(el, { preferCanvas: true, zoomControl: true, worldCopyJump: true, scrollWheelZoom: false });
            map.on('click', () => map.scrollWheelZoom.enable());
            map.on('mouseout', () => map.scrollWheelZoom.disable());
            // Right click (long press on touch): offer to move "home" to that spot
            map.on('contextmenu', e => {
                const at = e.latlng.wrap();
                const box = document.createElement('div');
                const text = document.createElement('div');
                text.textContent = `${at.lat.toFixed(5)}, ${at.lng.toFixed(5)}`;
                const btn = document.createElement('button');
                btn.type = 'button';
                btn.className = 'btn btn-sm btn-info mt-1';
                btn.textContent = "I'm here";
                btn.onclick = () => {
                    map.closePopup();
                    if (dotNet) dotNet.invokeMethodAsync('SetHomeFromMap', at.lat, at.lng);
                };
                box.append(text, btn);
                L.popup().setLatLng(e.latlng).setContent(box).openOn(map);
            });
            // OpenStreetMap tiles through the app's offline cache (MapTileCache.cs)
            L.tileLayer('/map-tiles/osm/{z}/{x}/{y}.png', {
                maxZoom: 19,
                attribution: '&copy; <a href="https://www.openstreetmap.org/copyright" target="_blank">OpenStreetMap</a> contributors',
            }).addTo(map);
            for (const kind of Object.keys(COLORS)) layers[kind] = L.layerGroup().addTo(map);
            rings = L.layerGroup().addTo(map);
            // Own pane (and canvas) above the site dots so "you are here" is never hidden behind them
            map.createPane('homePane').style.zIndex = 650;
            home = L.circleMarker([0, 0], { pane: 'homePane', renderer: L.canvas({ pane: 'homePane' }), radius: 7, color: '#f8fafc', weight: 2, fillColor: '#ef4444', fillOpacity: 1, interactive: false }).addTo(map);
            map.setView([39.5, -98.35], 4);
            return await load();
        },

        /** Fetches the sites again (after the location or the data changed). */
        async reload() {
            if (!map) return null;
            map._fmFitted = false;
            return await load();
        },

        /**
         * Brings forward the sites that have something on this frequency (within half the width, at least 2.5 kHz),
         * dims the rest and zooms to show them. Returns how many there are.
         */
        /**
         * Brings forward the sites that have something on this frequency (within half the width, at least 2.5 kHz),
         * dims the rest and zooms to show them. Returns how many there are.
         */
        highlight(mhz, bwKHz) {
            const tol = Math.max(2.5, bwKHz / 2) / 1000;
            return emphasise(site => (site.allMHz || site.freqs.map(f => f.mHz)).some(f => Math.abs(f - mhz) <= tol));
        },

        /**
         * The same for the sites at these points ([lat, lon] pairs, e.g. where a call sign transmits). Sites are
         * grouped to about 100 m (broadcast towers), so a point matches within about 150 m.
         */
        highlightSites(points) {
            return emphasise(site => points.some(([lat, lon]) => Math.abs(site.lat - lat) < 0.0015 && Math.abs(site.lon - lon) < 0.0015));
        },

        clearHighlight() {
            if (!map || !highlighted) return;
            for (const { site, marker } of markers) {
                marker.setStyle({ fillOpacity: 0.85, color: '#0b1220', weight: 1 });
                marker.setRadius(radiusFor(site));
            }
            highlighted = false;
        },

        /** For debugging: where the map is looking. */
        view() { return map ? { center: map.getCenter(), zoom: map.getZoom(), size: map.getSize() } : null; },

        /** The card's container changed size (e.g. the window). */
        resize() { setTimeout(() => { if (map) map.invalidateSize(); }, 50); },

        dispose() {
            document.removeEventListener('keydown', onEsc);
            if (map) map.remove();
            map = null; dotNet = null; layers = {}; control = null; home = null; rings = null; markers = [];
        },
    };
})();
