// Listening Post page: draws the band spectrum, the waterfall and each station's scrolling waveform from the
// packed frames the server sends (ListeningPostService.FrameReady), and plays the stations the user listens to
// from the audio socket through an AudioWorklet mixer (listeningPostWorklet.js).
window.listeningPost = (function () {
    const BAND_HEIGHT_KEY = 'listeningPost.bandHeight';
    // Spectrum bytes are dB = value / 3 − 40 (ListeningPostService)
    const BYTES_PER_DB = 3;
    const SPECTRUM_SPAN_DB = 70, SPECTRUM_BELOW_FLOOR_DB = 8;
    const WATERFALL_SPAN_DB = 50, WATERFALL_BELOW_FLOOR_DB = 3;

    let root = null;
    let dotnet = null;              // the page, for the channel card
    let favorites = new Set();      // kHz starred (kept on the server)
    let card = null;                // { khz, pinned } while the channel card is shown
    let hideTimer = null;
    let waves = new Map();          // kHz -> waveform canvas
    let meters = new Map();         // kHz -> { el, left, right }: the row's level meters, levels in dBFS
    let listening = new Set();      // kHz the user listens to
    let mono = new Set();           // kHz of stereo stations the user has switched to mono
    let outputId = '';              // the audio output device chosen ('' for the system default)
    let resizeObserver = null;
    let cleanup = [];
    let audio = null, audioStarting = null;

    // ---- Band displays ----
    // One per band open on the page, side by side: the page's own ('main') and any added to it. Each has its own
    // spectrum, waterfall, overlay, frequency readout, stations and frame pacing (each band's frames come on their own
    // clock). The station rows, meters and audio are shared: bands never overlap, so a kHz names one station.
    const views = new Map();        // id -> view (newView)

    function newView(id, element, centerFrequencyMHz, sampleRateMHz, channelWidthMHz) {
        return {
            id: id,
            band: element,
            spectrum: element.querySelector('.lp-spectrum'),
            waterfall: element.querySelector('.lp-waterfall'),
            overlay: element.querySelector('.lp-overlay'),
            centerMHz: centerFrequencyMHz,
            spanMHz: sampleRateMHz,
            channelMHz: channelWidthMHz || 0.2,  // one channel's width (200 kHz for FM broadcast)
            stations: [],                        // last frame's stations: { khz, active }
            floor: null,                         // smoothed noise floor, in spectrum byte units
            lastPoints: null,                    // last frame's spectrum, to redraw on a resize
            cursorLine: null, cursorLabel: null,
            cursorX: null,                       // client x, null while the pointer is off the band
            received: 0, played: 0, drawn: 0,    // pacing, in columns (see Pacing)
            pendingFrames: [],
            queues: new Map(),
            cleanup: []
        };
    }

    /** The band display covering a frequency: the one whose span holds it (bands never overlap). */
    function viewOf(khz) {
        const mhz = khz / 1000;
        for (const v of views.values()) if (Math.abs(mhz - v.centerMHz) <= v.spanMHz / 2) return v;
        return null;
    }

    function inAnyBand(target) {
        for (const v of views.values()) if (v.band.contains(target)) return true;
        return false;
    }

    // Waterfall colours: black, deep blue, cyan, yellow, white
    const palette = (function () {
        const stops = [[0, 4, 8, 20], [0.25, 12, 36, 110], [0.5, 20, 150, 200], [0.75, 240, 210, 70], [1, 255, 255, 255]];
        const lut = new Uint8ClampedArray(256 * 3);
        for (let i = 0; i < 256; i++) {
            const t = i / 255;
            let k = 0;
            while (k < stops.length - 2 && t > stops[k + 1][0]) k++;
            const a = stops[k], b = stops[k + 1];
            const u = (t - a[0]) / (b[0] - a[0]);
            for (let c = 0; c < 3; c++) lut[i * 3 + c] = a[c + 1] + (b[c + 1] - a[c + 1]) * u;
        }
        return lut;
    })();

    // Resizing a canvas wipes it, so what was drawn is copied aside first and put back afterwards, placed by
    // `keep`: 'top' keeps the newest rows at the top (waterfall), 'right' keeps the newest columns at the right
    // and stretches the height (waveforms). The ResizeObserver runs before paint, so no blank frame shows.
    let scratch = null;

    function sizeCanvas(canvas, fixedWidth, keep) {
        const dpr = window.devicePixelRatio || 1;
        const w = fixedWidth || Math.max(1, Math.round(canvas.clientWidth * dpr));
        const h = Math.max(1, Math.round(canvas.clientHeight * dpr));
        const oldW = canvas.width, oldH = canvas.height;
        if (oldW === w && oldH === h) return false;

        const copy = keep && oldW > 1 && oldH > 1;
        if (copy) {
            scratch = scratch || document.createElement('canvas');
            scratch.width = oldW;
            scratch.height = oldH;
            const s = scratch.getContext('2d');
            s.clearRect(0, 0, oldW, oldH);
            s.drawImage(canvas, 0, 0);
        }
        canvas.width = w;
        canvas.height = h;
        if (copy) {
            const ctx = canvas.getContext('2d');
            if (keep === 'top') {
                ctx.drawImage(scratch, 0, 0, oldW, oldH, 0, 0, w, oldH);
            } else if (keep === 'right') {
                const cw = Math.min(oldW, w);
                ctx.drawImage(scratch, oldW - cw, 0, cw, oldH, w - cw, 0, cw, h);
            }
        }
        return true;
    }

    // ---- Station colours ----
    // A hue per frequency, the same as ListeningPost.razor's Hue(): 100 kHz steps a golden angle apart
    const HUES = [4, 28, 48, 64, 100, 145, 175, 200, 225, 262, 295, 330];
    // Counted within the station's own band, as the page does
    function channel(khz) {
        const v = viewOf(khz);
        let n = 0;
        if (v) for (const s of v.stations) if (s.khz < khz) n++;
        return n;
    }
    function hue(khz) { return HUES[channel(khz) * 5 % HUES.length]; }
    // Full while listened to, muted while muted (the row's --lp-full and --lp-muted)
    // Saturation and lightness cycle too, the same as ListeningPost.razor's Sat() and Light()
    function sat(khz) { return 100 - (channel(khz) * 7 % 4) * 9; }
    function light(khz) { return 52 + (channel(khz) * 5 % 4) * 8; }
    function color(khz, alpha) {
        const a = alpha === undefined ? 1 : alpha;
        return listening.has(khz) ? `hsla(${hue(khz)}, ${sat(khz)}%, ${light(khz)}%, ${a})` : `hsla(${hue(khz)}, 38%, 44%, ${a})`;
    }

    function sizeView(v) {
        // The spectrum and its overlay are redrawn whole: redraw them straight away at the new size
        if (sizeCanvas(v.spectrum) && v.lastPoints) drawSpectrum(v, v.lastPoints);
        if (sizeCanvas(v.overlay)) drawOverlay(v);
        // One waterfall pixel per spectrum point across; CSS stretches it to the band's width
        sizeCanvas(v.waterfall, 1024, 'top');
    }

    function sizeAll() {
        if (!root) return;
        for (const v of views.values()) sizeView(v);
        for (const canvas of waves.values()) sizeCanvas(canvas, 0, 'right');
    }

    function findWaves() {
        waves = new Map();
        for (const canvas of root.querySelectorAll('canvas[data-khz]')) {
            waves.set(parseInt(canvas.dataset.khz, 10), canvas);
            sizeCanvas(canvas, 0, 'right');
            if (resizeObserver) resizeObserver.observe(canvas);
        }
        const old = meters;
        meters = new Map();
        for (const el of root.querySelectorAll('.lp-meter[data-khz]')) {
            const khz = parseInt(el.dataset.khz, 10);
            const was = old.get(khz);
            meters.set(khz, { el: el, left: was ? was.left : METER_FLOOR_DB, right: was ? was.right : METER_FLOOR_DB });
        }
        const masterEl = root.querySelector('.lp-meter[data-master]');
        if (masterEl) {
            masterMeter = { el: masterEl, left: masterMeter ? masterMeter.left : METER_FLOOR_DB, right: masterMeter ? masterMeter.right : METER_FLOOR_DB };
        }
    }

    function init(rootElement, centerFrequencyMHz, sampleRateMHz, page, channelWidthMHz) {
        dispose();
        root = rootElement;
        dotnet = page || null;

        // Every band display is the same height, set by the splitter (--lp-band-height)
        const saved = parseInt(localStorage.getItem(BAND_HEIGHT_KEY) || '', 10);
        if (saved >= 80) root.style.setProperty('--lp-band-height', saved + 'px');

        resizeObserver = new ResizeObserver(sizeAll);
        initCard();
        addBand('main', centerFrequencyMHz, sampleRateMHz, channelWidthMHz);
        findWaves();
        sizeAll();

        // Splitter between the bands and the station rows
        const splitter = root.querySelector('.lp-splitter');
        const onDown = (e) => {
            e.preventDefault();
            const main = views.get('main');
            if (!main) return;
            const startY = e.clientY, startHeight = main.band.getBoundingClientRect().height;
            const onMove = (m) => {
                const max = root.getBoundingClientRect().height - 160;
                root.style.setProperty('--lp-band-height', Math.max(80, Math.min(max, startHeight + m.clientY - startY)) + 'px');
            };
            const onUp = () => {
                document.removeEventListener('pointermove', onMove);
                document.removeEventListener('pointerup', onUp);
                localStorage.setItem(BAND_HEIGHT_KEY, Math.round(main.band.getBoundingClientRect().height));
            };
            document.addEventListener('pointermove', onMove);
            document.addEventListener('pointerup', onUp);
        };
        splitter.addEventListener('pointerdown', onDown);
        cleanup.push(() => splitter.removeEventListener('pointerdown', onDown));

        // A band split over radios: dragging one radio's stretch on the ruler above the band retunes that radio
        root.addEventListener('pointerdown', onCoverageDown);
        cleanup.push(() => root.removeEventListener('pointerdown', onCoverageDown));

        // The mute buttons flashing under the master mute all flash in step: a button that starts flashing later
        // (a station unmuted while the master is muted) is lined up with the document timeline, as the others are
        let syncQueued = false;
        const syncFlashes = () => {
            syncQueued = false;
            for (const a of root.getAnimations({ subtree: true })) {
                if (a.animationName && a.animationName.indexOf('lp-master-flash') === 0 && a.startTime !== 0) a.startTime = 0;
            }
        };
        const flashObserver = new MutationObserver(() => {
            if (!syncQueued) { syncQueued = true; requestAnimationFrame(syncFlashes); }
        });
        flashObserver.observe(root, { subtree: true, childList: true, attributes: true, attributeFilter: ['class', 'aria-pressed'] });
        cleanup.push(() => flashObserver.disconnect());

        // Browsers only start audio from a user gesture, and Blazor's click handler runs after a round trip to
        // the server: start (or resume) the audio right in the press on a listen button
        const onPress = (e) => {
            if (e.target.closest && e.target.closest('.lp-listen, .lp-solo')) startAudio();
        };
        root.addEventListener('pointerdown', onPress, true);
        cleanup.push(() => root.removeEventListener('pointerdown', onPress, true));

        // The output device last chosen in this browser; the page refreshes its list when devices come and go
        outputId = getPref('output') || '';
        if (canChooseOutput && navigator.mediaDevices.addEventListener) {
            const onDevices = () => callPage('OutputsChanged');
            navigator.mediaDevices.addEventListener('devicechange', onDevices);
            cleanup.push(() => navigator.mediaDevices.removeEventListener('devicechange', onDevices));
        }
    }

    /**
     * Starts drawing a band display: the page's own ('main') from init, or one added to the page, whose element is
     * the .lp-band carrying data-band="id".
     */
    function addBand(id, centerFrequencyMHz, sampleRateMHz, channelWidthMHz) {
        if (!root) return;
        removeBand(id);
        const element = id === 'main'
            ? root.querySelector('.lp-band[data-band="main"]') || root.querySelector('.lp-band')
            : root.querySelector(`.lp-band[data-band="${id}"]`);
        if (!element) return;
        const v = newView(id, element, centerFrequencyMHz, sampleRateMHz, channelWidthMHz);
        views.set(id, v);
        for (const el of [v.spectrum, v.waterfall, v.band]) resizeObserver.observe(el);
        initCursor(v);
        attachBand(v);
        sizeView(v);
    }

    /** Stops drawing a band display (the band was closed). */
    function removeBand(id) {
        const v = views.get(id);
        if (!v) return;
        for (const undo of v.cleanup) undo();
        if (resizeObserver) for (const el of [v.spectrum, v.waterfall, v.band]) resizeObserver.unobserve(el);
        views.delete(id);
        if (card && !viewOf(card.khz)) hideCard();
    }

    // ---- The channel card ----
    // Hovering a channel on the band shows its card beside it; moving onto the card keeps it open so its buttons can
    // be used. Clicking a channel pins the card until it is closed, Escape is pressed or somewhere else is clicked.

    const HIDE_DELAY_MS = 300, CARD_WIDTH = 260, CARD_GAP = 14;

    function mhzToFraction(v, mhz) { return (mhz - (v.centerMHz - v.spanMHz / 2)) / v.spanMHz; }

    /** The station under a point on a band: within its channel, or 6 pixels of it on a narrow display. */
    function stationAt(v, clientX) {
        const rect = v.band.getBoundingClientRect();
        if (rect.width <= 0) return null;
        const mhz = (v.centerMHz - v.spanMHz / 2) + (clientX - rect.left) / rect.width * v.spanMHz;
        const reach = Math.max(v.channelMHz / 2, 6 / rect.width * v.spanMHz);
        let best = null, bestDistance = Infinity;
        for (const s of v.stations) {
            const d = Math.abs(s.khz / 1000 - mhz);
            if (d <= reach && d < bestDistance) { best = s; bestDistance = d; }
        }
        return best;
    }

    // The page shows the card over the band the station is on, placed from that band's left edge
    function showCard(v, khz, pinned) {
        clearTimeout(hideTimer);
        hideTimer = null;
        if (card && card.khz === khz && card.pinned === pinned) return;
        if (card && card.pinned && !pinned) return; // a pinned card stays until closed
        card = { khz: khz, pinned: pinned };
        // Beside the channel, on whichever side has room, so the channel stays in view
        const rect = v.band.getBoundingClientRect();
        const x = mhzToFraction(v, khz / 1000) * rect.width;
        let left = x + CARD_GAP + CARD_WIDTH <= rect.width ? x + CARD_GAP : x - CARD_GAP - CARD_WIDTH;
        left = Math.max(4, Math.min(rect.width - CARD_WIDTH - 4, left));
        callPage('ShowCard', khz, left, pinned);
    }

    /**
     * Drags a radio: its stretch on a band's coverage row (.lp-coverage-part), or a radio standing by (.lp-radio-pill).
     * A ghost follows the pointer; over a band (anywhere on its column) it sits on that band's row, as wide as the
     * radio hears, reading the frequencies it would cover. On release the page is told where (DropRadio): along its
     * own band the radio is retuned there; on another band it moves there, tuned there. The cog and other buttons
     * inside are left to click.
     */
    function onCoverageDown(e) {
        if (e.button !== 0 || !e.target.closest || e.target.closest('button, input, select')) return;
        const part = e.target.closest('.lp-coverage-part[data-radio], .lp-radio-pill[data-radio]');
        if (!part || part.classList.contains('lp-coverage-paused')) return;
        const radioId = part.dataset.radio;
        const usableMHz = parseFloat(part.dataset.usableMhz) || 0;
        const homeRuler = part.classList.contains('lp-coverage-part') ? part.parentElement : null;
        const nameEl = part.querySelector('.lp-coverage-name, .lp-radio-name');
        const name = nameEl ? nameEl.textContent : '';
        e.preventDefault();
        const startX = e.clientX, startY = e.clientY;
        const partRect = part.getBoundingClientRect();
        const grabFraction = partRect.width > 0 ? (e.clientX - partRect.left) / partRect.width : 0;
        let ghost = null, target = null, lowMHz = NaN, moved = false;
        try { part.setPointerCapture(e.pointerId); } catch (err) { }

        // The band under the pointer: its whole column counts, not just the thin row
        const rulerAt = (x, y) => {
            for (const col of root.querySelectorAll('.lp-band-col')) {
                const r = col.getBoundingClientRect();
                if (x >= r.left && x <= r.right && y >= r.top && y <= r.bottom) return col.querySelector('.lp-coverage[data-band]');
            }
            return null;
        };
        const widthOn = (ruler, span, rr) => {
            if (ruler === homeRuler) return partRect.width / rr.width * span; // along its own band: as wide as it is
            return Math.min(usableMHz > 0 ? usableMHz : span, span);
        };
        const onMove = (m) => {
            if (!moved && Math.hypot(m.clientX - startX, m.clientY - startY) < 4) return;
            moved = true;
            if (!ghost) {
                ghost = document.createElement('div');
                Object.assign(ghost.style, {
                    position: 'fixed', zIndex: 1000, pointerEvents: 'none', boxSizing: 'border-box', overflow: 'visible',
                    whiteSpace: 'nowrap', font: '600 0.68rem system-ui, sans-serif', lineHeight: '18px', padding: '0 0.3rem',
                    color: '#e0f2fe', background: 'rgba(56, 189, 248, 0.35)', border: '1px solid #38bdf8', borderRadius: '3px',
                });
                document.body.appendChild(ghost);
                part.style.opacity = '0.35';
            }
            target = rulerAt(m.clientX, m.clientY);
            if (target) {
                const rr = target.getBoundingClientRect();
                const low0 = parseFloat(target.dataset.lowMhz), span = parseFloat(target.dataset.spanMhz);
                const widthMHz = widthOn(target, span, rr);
                const w = Math.max(20, widthMHz / span * rr.width);
                const left = Math.max(0, Math.min(rr.width - w, m.clientX - rr.left - grabFraction * w));
                lowMHz = low0 + left / rr.width * span;
                Object.assign(ghost.style, { left: (rr.left + left) + 'px', top: rr.top + 'px', width: w + 'px', height: rr.height + 'px' });
                ghost.textContent = name + '  ' + lowMHz.toFixed(3) + '–' + (lowMHz + widthMHz).toFixed(3) + ' MHz';
            } else {
                lowMHz = NaN;
                Object.assign(ghost.style, { left: (m.clientX - grabFraction * partRect.width) + 'px', top: (m.clientY - 9) + 'px', width: partRect.width + 'px', height: '18px' });
                ghost.textContent = name;
            }
        };
        // Listened for on the window, not the stretch: the page redraws the band as the drop lands, and a stretch
        // taken out of it mid-drag would never hear the release (the ghost was left floating)
        let ended = false;
        const onUp = (u) => {
            if (ended) return;
            ended = true;
            window.removeEventListener('pointermove', onMove, true);
            window.removeEventListener('pointerup', onUp, true);
            window.removeEventListener('pointercancel', onCancel, true);
            window.removeEventListener('keydown', onKey, true);
            let removed = false;
            const done = () => {
                if (removed) return;
                removed = true;
                if (ghost) ghost.remove();
                part.style.opacity = '';
            };
            if (u && u.type === 'pointerup' && moved) onMove(u); // where it was let go, exactly
            if (!u || !moved || !target || !(lowMHz > 0) || !dotnet) { done(); return; }
            // The ghost stays where it was dropped until the page has the radio there (or says it can't), at most 4 s
            setTimeout(done, 4000);
            try {
                Promise.resolve(dotnet.invokeMethodAsync('DropRadio', radioId, target.dataset.band, lowMHz))
                    .then(() => setTimeout(done, 400), done);
            } catch (err) { done(); }
        };
        const onCancel = () => onUp(null);
        const onKey = (k) => { if (k.key === 'Escape') onUp(null); };
        window.addEventListener('pointermove', onMove, true);
        window.addEventListener('pointerup', onUp, true);
        window.addEventListener('pointercancel', onCancel, true);
        window.addEventListener('keydown', onKey, true);
    }

    // The page may be gone (a lost connection): the card just stays as it is
    function callPage(method, ...args) {
        if (!dotnet) return;
        try { Promise.resolve(dotnet.invokeMethodAsync(method, ...args)).catch(() => { }); } catch (e) { }
    }

    function hideCard() {
        clearTimeout(hideTimer);
        hideTimer = null;
        if (!card) return;
        card = null;
        callPage('HideCard');
    }

    function hideSoon() {
        if (!card || card.pinned || hideTimer) return;
        hideTimer = setTimeout(hideCard, HIDE_DELAY_MS);
    }

    function inCard(target) { return !!(target && target.closest && target.closest('.lp-card')); }

    // The station row under the pointer: its channel is lit on the band display
    let rowHoverKhz = null;

    function drawAllOverlays() { for (const v of views.values()) drawOverlay(v); }

    // What the card needs from the whole page: the row under the pointer, the card's own hover and close, and
    // clicking elsewhere or Escape to close a pinned card
    function initCard() {
        const rowKhz = (el) => {
            const row = el && el.closest ? el.closest('[data-row-khz]') : null;
            return row ? parseInt(row.getAttribute('data-row-khz'), 10) : null;
        };
        // ...and its recording running now is lit in the Audio Library (the pane gives a live item its station's kHz)
        const linkLibrary = (k) => {
            root.querySelectorAll('.al-item.linked').forEach(el => el.classList.remove('linked'));
            if (k !== null) root.querySelectorAll(`.al-item[data-khz="${k}"]`).forEach(el => el.classList.add('linked'));
        };
        const onRowOver = (e) => { const k = rowKhz(e.target); if (k !== rowHoverKhz) { rowHoverKhz = k; drawAllOverlays(); linkLibrary(k); } };
        const onRowLeave = () => { if (rowHoverKhz !== null) { rowHoverKhz = null; drawAllOverlays(); linkLibrary(null); } };
        root.addEventListener('pointerover', onRowOver);
        root.addEventListener('pointerleave', onRowLeave);
        cleanup.push(() => {
            root.removeEventListener('pointerover', onRowOver);
            root.removeEventListener('pointerleave', onRowLeave);
            rowHoverKhz = null;
        });

        // Over the card the hide is called off; leaving it (other than back onto a band) hides it
        const onOver = (e) => { if (inCard(e.target)) { clearTimeout(hideTimer); hideTimer = null; } };
        const onOut = (e) => { if (inCard(e.target) && !inCard(e.relatedTarget) && !inAnyBand(e.relatedTarget)) hideSoon(); };
        const onCardClick = (e) => { if (e.target.closest && e.target.closest('.lp-card-close')) hideCard(); };
        const onDocDown = (e) => { if (card && card.pinned && !inCard(e.target) && !inAnyBand(e.target)) hideCard(); };
        const onKey = (e) => { if (e.key === 'Escape') hideCard(); };
        root.addEventListener('pointerover', onOver);
        root.addEventListener('pointerout', onOut);
        root.addEventListener('click', onCardClick);
        document.addEventListener('pointerdown', onDocDown);
        document.addEventListener('keydown', onKey);
        cleanup.push(() => {
            root.removeEventListener('pointerover', onOver);
            root.removeEventListener('pointerout', onOut);
            root.removeEventListener('click', onCardClick);
            document.removeEventListener('pointerdown', onDocDown);
            document.removeEventListener('keydown', onKey);
            clearTimeout(hideTimer);
            hideTimer = null;
            card = null;
        });
    }

    // One band display's pointer: the frequency readout, and the card of the channel under it (clicked: pinned)
    function attachBand(v) {
        const band = v.band;
        const onMove = (e) => {
            moveCursor(v, e.clientX);
            const s = stationAt(v, e.clientX);
            band.style.cursor = s ? 'pointer' : '';
            if (s) showCard(v, s.khz, false); else hideSoon();
        };
        const onLeave = (e) => { band.style.cursor = ''; moveCursor(v, null); if (!inCard(e.relatedTarget)) hideSoon(); };
        const onClick = (e) => {
            const s = stationAt(v, e.clientX);
            if (!s) { hideCard(); return; }
            // Clicking another channel while one is pinned moves the pin to it
            if (card && card.pinned && card.khz !== s.khz) card = null;
            showCard(v, s.khz, true);
        };
        band.addEventListener('pointermove', onMove);
        band.addEventListener('pointerleave', onLeave);
        band.addEventListener('click', onClick);
        v.cleanup.push(() => {
            band.removeEventListener('pointermove', onMove);
            band.removeEventListener('pointerleave', onLeave);
            band.removeEventListener('click', onClick);
            band.style.cursor = '';
        });
    }

    // ---- Frequency readout ----
    // A hairline under the pointer on a band, with the frequency there and how far the spectrum stands above the
    // noise floor at that point: for naming a spike that is not on any of the band's channels. The level follows the
    // spectrum while the pointer rests.

    function initCursor(v) {
        v.cursorLine = document.createElement('div');
        v.cursorLine.className = 'lp-cursor';
        v.cursorLabel = document.createElement('div');
        v.cursorLabel.className = 'lp-cursor-label';
        v.cursorLine.hidden = v.cursorLabel.hidden = true;
        v.band.append(v.cursorLine, v.cursorLabel);
        v.cleanup.push(() => {
            v.cursorLine.remove();
            v.cursorLabel.remove();
            v.cursorLine = v.cursorLabel = v.cursorX = null;
        });
    }

    function moveCursor(v, clientX) {
        v.cursorX = clientX;
        updateCursor(v);
    }

    function updateCursor(v) {
        if (!v.cursorLine) return;
        const rect = v.band.getBoundingClientRect();
        const x = v.cursorX === null ? -1 : v.cursorX - rect.left;
        if (x < 0 || x > rect.width || rect.width <= 0) {
            v.cursorLine.hidden = v.cursorLabel.hidden = true;
            return;
        }
        const mhz = (v.centerMHz - v.spanMHz / 2) + x / rect.width * v.spanMHz;
        // Three decimals (1 kHz) is finer than a pixel on any band; more would be noise
        let text = mhz.toFixed(3) + ' MHz';
        if (v.lastPoints && v.floor !== null) {
            // The highest point within 2 pixels: a narrow spike is one point, and a pixel can cover more than one
            const n = v.lastPoints.length;
            const from = Math.max(0, Math.floor((x - 2) / rect.width * n)), to = Math.min(n - 1, Math.floor((x + 2) / rect.width * n));
            let peak = 0;
            for (let i = from; i <= to; i++) peak = Math.max(peak, v.lastPoints[i]);
            const db = (peak - v.floor) / BYTES_PER_DB;
            text += ' · ' + (db >= 0 ? '+' : '') + db.toFixed(0) + ' dB';
        }
        v.cursorLabel.textContent = text;
        v.cursorLine.style.left = Math.round(x) + 'px';
        // Beside the line, on whichever side has room
        const width = v.cursorLabel.offsetWidth || 110;
        v.cursorLabel.style.left = (x + 8 + width <= rect.width ? Math.round(x + 8) : Math.round(x - 8 - width)) + 'px';
        v.cursorLine.hidden = v.cursorLabel.hidden = false;
    }

    function setFavorites(khzList) {
        favorites = new Set(khzList || []);
    }

    // ---- Drawing ----

    // The floor is taken from the points some radio hears: on a band split over narrow radios the stretches no radio
    // covers come as 0, and counting them pinned the floor at the bottom, so every signal drew at full scale (white)
    function noiseFloor(v, points) {
        const sorted = Uint8Array.from(points).filter(p => p > 0).sort();
        if (sorted.length === 0) return v.floor === null ? 0 : v.floor;
        const now = sorted[Math.floor(sorted.length * 0.15)];
        v.floor = v.floor === null ? now : v.floor + (now - v.floor) * 0.1;
        return v.floor;
    }

    function drawSpectrum(v, points) {
        const { spectrum, centerMHz, spanMHz, floor } = v;
        const ctx = spectrum.getContext('2d');
        const w = spectrum.width, h = spectrum.height;
        const dpr = window.devicePixelRatio || 1;
        ctx.fillStyle = '#0a101a';
        ctx.fillRect(0, 0, w, h);

        const low = floor - SPECTRUM_BELOW_FLOOR_DB * BYTES_PER_DB;
        const range = SPECTRUM_SPAN_DB * BYTES_PER_DB;
        const axis = Math.round(16 * dpr);
        const plot = h - axis;
        const y = (v) => plot - Math.max(0, Math.min(1, (v - low) / range)) * (plot - 2);
        const xOfMHz = (mhz) => ((mhz - (centerMHz - spanMHz / 2)) / spanMHz) * w;

        // Frequency grid: every 2 MHz across 20 MHz, finer on a narrower band (about ten lines, at round steps)
        ctx.font = (10 * dpr) + 'px system-ui, sans-serif';
        ctx.textAlign = 'center';
        ctx.textBaseline = 'bottom';
        const step = [0.05, 0.1, 0.25, 0.5, 1, 2, 5].find(s => spanMHz / s <= 12) || 5;
        const digits = step >= 1 ? 0 : step >= 0.5 || step === 0.1 ? 1 : 2;
        const first = Math.ceil((centerMHz - spanMHz / 2) / step - 1e-9);
        for (let k = first; k * step <= centerMHz + spanMHz / 2 + 1e-9; k++) {
            const mhz = Number((k * step).toFixed(digits));
            const x = Math.round(xOfMHz(mhz)) + 0.5;
            ctx.strokeStyle = 'rgba(148, 163, 184, 0.14)';
            ctx.beginPath();
            ctx.moveTo(x, 0);
            ctx.lineTo(x, plot);
            ctx.stroke();
            ctx.fillStyle = '#64748b';
            ctx.fillText(String(mhz), Math.max(12 * dpr, Math.min(w - 12 * dpr, x)), h - 1);
        }

        // The spectrum, filled underneath
        ctx.beginPath();
        ctx.moveTo(0, plot);
        for (let i = 0; i < points.length; i++) ctx.lineTo((i + 0.5) / points.length * w, y(points[i]));
        ctx.lineTo(w, plot);
        ctx.closePath();
        const fill = ctx.createLinearGradient(0, 0, 0, plot);
        fill.addColorStop(0, 'rgba(56, 189, 248, 0.55)');
        fill.addColorStop(1, 'rgba(56, 189, 248, 0.04)');
        ctx.fillStyle = fill;
        ctx.fill();
        ctx.beginPath();
        for (let i = 0; i < points.length; i++) {
            const px = (i + 0.5) / points.length * w, py = y(points[i]);
            if (i === 0) ctx.moveTo(px, py); else ctx.lineTo(px, py);
        }
        ctx.strokeStyle = '#7dd3fc';
        ctx.lineWidth = Math.max(1, dpr);
        ctx.stroke();

        // A marker over every station found, in its colour (grey while off the air), with a gold star over favourites
        const found = new Set();
        for (const s of v.stations) {
            found.add(s.khz);
            const x = xOfMHz(s.khz / 1000);
            const size = 4 * dpr;
            ctx.fillStyle = s.active ? color(s.khz) : '#475569';
            ctx.beginPath();
            ctx.moveTo(x - size, 1);
            ctx.lineTo(x + size, 1);
            ctx.lineTo(x, 1 + size * 1.4);
            ctx.closePath();
            ctx.fill();
            let below = 1 + size * 1.4;
            if (favorites.has(s.khz)) {
                drawStar(ctx, x, below + 7 * dpr, 5 * dpr, true);
                below += 12 * dpr;
            }
            // A speaker under the stations being listened to, so what is playing shows at a glance
            // (kept whole at the edges of the band)
            if (listening.has(s.khz)) {
                const sx = Math.max(7 * dpr, Math.min(w - 7 * dpr, x));
                drawSpeaker(ctx, sx, below + 8 * dpr, 5 * dpr, masterMuted ? '#64748b' : color(s.khz, 1));
            }
        }
        // Favourites not found just now: an outlined star where they will be
        for (const khz of favorites) {
            if (found.has(khz)) continue;
            const mhz = khz / 1000;
            if (mhz < centerMHz - spanMHz / 2 || mhz > centerMHz + spanMHz / 2) continue;
            drawStar(ctx, xOfMHz(mhz), 7 * dpr, 5 * dpr, false);
        }
        if (v.cursorX !== null) updateCursor(v);
    }

    // A small speaker centred on (cx, cy), r about half its height: box, cone and one sound wave. Under the master
    // mute it is drawn grey, without the wave.
    function drawSpeaker(ctx, cx, cy, r, fill) {
        const left = cx - r * 1.1;
        ctx.fillStyle = fill;
        ctx.beginPath();
        ctx.moveTo(left, cy - r * 0.4);
        ctx.lineTo(left + r * 0.55, cy - r * 0.4);
        ctx.lineTo(left + r * 1.25, cy - r);
        ctx.lineTo(left + r * 1.25, cy + r);
        ctx.lineTo(left + r * 0.55, cy + r * 0.4);
        ctx.lineTo(left, cy + r * 0.4);
        ctx.closePath();
        ctx.fill();
        if (masterMuted) return;
        ctx.strokeStyle = fill;
        ctx.lineWidth = Math.max(1, r * 0.28);
        ctx.lineCap = 'round';
        ctx.beginPath();
        ctx.arc(left + r * 1.35, cy, r * 0.75, -Math.PI / 3.2, Math.PI / 3.2);
        ctx.stroke();
        ctx.lineCap = 'butt';
    }

    function drawStar(ctx, cx, cy, r, filled) {
        ctx.beginPath();
        for (let i = 0; i < 10; i++) {
            const a = -Math.PI / 2 + i * Math.PI / 5, rr = i % 2 === 0 ? r : r * 0.45;
            const px = cx + Math.cos(a) * rr, py = cy + Math.sin(a) * rr;
            if (i === 0) ctx.moveTo(px, py); else ctx.lineTo(px, py);
        }
        ctx.closePath();
        if (filled) {
            ctx.fillStyle = '#fbbf24';
            ctx.fill();
        } else {
            ctx.strokeStyle = 'rgba(251, 191, 36, 0.75)';
            ctx.lineWidth = Math.max(1, window.devicePixelRatio || 1);
            ctx.stroke();
        }
    }

    // Each station's channel as a coloured bar down the waterfall: full colour while listened to, muted
    // while muted, grey while off the air; brighter for the station whose card is open
    function drawOverlay(v) {
        const { overlay, spectrum, channelMHz, spanMHz } = v;
        const ctx = overlay.getContext('2d');
        const w = overlay.width, h = overlay.height;
        ctx.clearRect(0, 0, w, h);
        const dpr = window.devicePixelRatio || 1;
        const top = Math.round(spectrum.offsetHeight * dpr);
        const line = Math.max(3, Math.round(3 * dpr));
        for (const s of v.stations) {
            const center = mhzToFraction(v, s.khz / 1000) * w;
            const width = Math.max(6 * dpr, channelMHz / spanMHz * w);
            const left = Math.round(center - width / 2), right = Math.round(center + width / 2);
            const hot = rowHoverKhz === s.khz;
            const shown = hot || (card && card.khz === s.khz);
            ctx.fillStyle = hot ? color(s.khz, 0.55) : !s.active ? 'rgba(71, 85, 105, 0.12)' : color(s.khz, shown ? 0.32 : listening.has(s.khz) ? 0.2 : 0.13);
            ctx.fillRect(left, top, right - left, h - top);
            ctx.fillStyle = hot ? 'rgba(255, 255, 255, 0.95)' : !s.active ? 'rgba(100, 116, 139, 0.45)' : color(s.khz, shown ? 1 : 0.8);
            const lw = hot ? line + Math.round(2 * dpr) : line;
            ctx.fillRect(left, top, lw, h - top);
            ctx.fillRect(right - lw, top, lw, h - top);
            // A solid tab across the top of the bar
            ctx.fillRect(left, top, right - left, Math.round(3 * dpr));
        }
    }

    function drawWaterfall(v, points) {
        const { waterfall, floor } = v;
        const ctx = waterfall.getContext('2d');
        const w = waterfall.width, h = waterfall.height;
        if (h > 1) ctx.drawImage(waterfall, 0, 0, w, h - 1, 0, 1, w, h - 1);
        const row = ctx.createImageData(w, 1);
        const low = floor - WATERFALL_BELOW_FLOOR_DB * BYTES_PER_DB;
        const scale = 255 / (WATERFALL_SPAN_DB * BYTES_PER_DB);
        for (let x = 0; x < w; x++) {
            const v = points[Math.min(points.length - 1, Math.floor(x * points.length / w))];
            const c = Math.max(0, Math.min(255, Math.round((v - low) * scale))) * 3;
            row.data[x * 4] = palette[c];
            row.data[x * 4 + 1] = palette[c + 1];
            row.data[x * 4 + 2] = palette[c + 2];
            row.data[x * 4 + 3] = 255;
        }
        ctx.putImageData(row, 0, 0);
    }

    // Scrolls a station's waveform left by n columns and draws the next n from its queue (silence where it has none)
    function drawWave(canvas, khz, q, n) {
        const ctx = canvas.getContext('2d');
        const w = canvas.width, h = canvas.height;
        const dpr = window.devicePixelRatio || 1;
        const colWidth = Math.max(1, Math.round(dpr));
        const shift = Math.min(w, n * colWidth);
        if (shift < w) {
            // Scroll left by replacing the pixels, not painting over them: drawn with the default source-over, every
            // column would pile up the shapes of all the columns that passed through it into a solid bar
            ctx.globalCompositeOperation = 'copy';
            ctx.drawImage(canvas, shift, 0, w - shift, h, 0, 0, w - shift, h);
            ctx.globalCompositeOperation = 'source-over';
        }
        ctx.clearRect(w - shift, 0, shift, h);
        const full = color(khz);
        // The right channel a little lighter, so the two halves of a stereo station read as a pair
        const fullRight = listening.has(khz) ? `hsl(${hue(khz)}, ${sat(khz)}%, ${Math.min(90, light(khz) + 12)}%)` : `hsl(${hue(khz)}, 38%, 54%)`;
        const forcedMono = mono.has(khz);
        const fill = (style, x, mid, half, min, max) => {
            ctx.fillStyle = style;
            const top = mid - max * half, bottom = mid - min * half;
            ctx.fillRect(x, top, colWidth, Math.max(1, bottom - top));
        };
        for (let c = Math.max(0, n - Math.ceil(w / colWidth)); c < n; c++) {
            const i = q.head + c;
            const has = i < q.lmin.length;
            const active = has ? q.active[i] : q.lastActive;
            const x = w - (n - c) * colWidth;
            if (!has) { fill(active ? full : '#334155', x, h / 2, h / 2, 0, 0); continue; }
            if (q.stereo[i] && !forcedMono) {
                // Stereo: left in the top half, right in the bottom half, with a hairline between them
                fill(active ? full : '#334155', x, h / 4, h / 4 - 0.5, q.lmin[i], q.lmax[i]);
                fill(active ? fullRight : '#334155', x, h * 3 / 4, h / 4 - 0.5, q.rmin[i], q.rmax[i]);
                fill('rgba(148, 163, 184, 0.18)', x, h / 2, 0, 0, 0);
            } else {
                // Mono (or switched to mono): what is heard, the two channels averaged
                fill(active ? full : '#334155', x, h / 2, h / 2,
                    (q.lmin[i] + q.rmin[i]) / 2, (q.lmax[i] + q.rmax[i]) / 2);
            }
        }
    }

    // ---- Level meters ----
    // Peak meters fed by the same columns as the waveforms, so they move with what is drawn: they rise at once and
    // fall back at METER_FALL_DB_PER_S. They run whether or not the station is listened to.

    const METER_FLOOR_DB = -42;     // a waveform byte's smallest step (1/127) is −42 dBFS
    const METER_FALL_DB_PER_S = 24;

    function toDb(peak) { return peak > 0 ? Math.max(METER_FLOOR_DB, 20 * Math.log10(peak)) : METER_FLOOR_DB; }

    // A station's meter follows its volume slider, and the master meter follows the master slider and mute on top:
    // each shows the level that reaches the speakers (the station's own, or the mix of the stations listened to)
    const MIX_GAIN = 0.8;           // the mixer's fixed gain (listeningPostWorklet.js)

    function stationGain(khz) {
        const v = volumes.has(khz) ? volumes.get(khz) : 100;
        return (v / 100) * (v / 100);
    }

    function masterGain() {
        return masterMuted ? 0 : (masterVolume / 100) * (masterVolume / 100);
    }

    let masterMeter = null;         // { el, left, right }: the meter in the top bar

    /** Feeds the master meter the summed peaks of the stations listened to, this tick (and the Audio Library player's). */
    function updateMasterMeter(sumLeft, sumRight, dt) {
        const m = masterMeter;
        const extLeft = externalLeft, extRight = externalRight;
        externalLeft = externalRight = 0;
        if (!m) return;
        const g = MIX_GAIN * masterGain();
        const fall = METER_FALL_DB_PER_S * dt;
        m.left = Math.max(toDb(Math.min(1, sumLeft * g + extLeft)), m.left - fall);
        m.right = Math.max(toDb(Math.min(1, sumRight * g + extRight)), m.right - fall);
        setMeter(m);
    }

    // The Audio Library player (audioLibraryPlayer.js) plays through the master volume and mute too, and its level,
    // after them, joins the master meter: added to the stations' at the next tick, or shown at once when no
    // station frames are coming
    let externalLeft = 0, externalRight = 0;

    function feedMaster(left, right) {
        externalLeft = Math.max(externalLeft, left);
        externalRight = Math.max(externalRight, right);
        if (rafId) return;
        const m = masterMeter;
        if (m) {
            m.left = Math.max(toDb(Math.min(1, externalLeft)), m.left);
            m.right = Math.max(toDb(Math.min(1, externalRight)), m.right);
            setMeter(m);
            startMeterFall();
        }
        externalLeft = externalRight = 0;
    }

    const masterListeners = new Set();

    function notifyMaster() {
        for (const fn of masterListeners) {
            try { fn(); } catch (e) { console.error(e); }
        }
    }

    /** The master volume (0..100), mute and output device, for the Audio Library player. */
    function masterState() {
        return { volume: masterVolume, muted: masterMuted, output: outputId || '' };
    }

    /** Calls fn whenever the master volume, mute or output device changes. Returns the way to stop. */
    function onMaster(fn) {
        masterListeners.add(fn);
        return () => masterListeners.delete(fn);
    }

    /** Returns the station's peaks after its volume (for the master meter), or null with no meter. */
    function updateMeter(khz, q, n, dt) {
        const m = meters.get(khz);
        if (!m) return null;
        let left = 0, right = 0;
        for (let c = 0; c < n; c++) {
            const i = q.head + c;
            if (i >= q.lmin.length || !q.active[i]) continue;
            left = Math.max(left, -q.lmin[i], q.lmax[i]);
            right = Math.max(right, -q.rmin[i], q.rmax[i]);
        }
        if (mono.has(khz)) left = right = Math.max(left, right);
        const g = stationGain(khz);
        left *= g;
        right *= g;
        const fall = METER_FALL_DB_PER_S * dt;
        m.left = Math.max(toDb(left), m.left - fall);
        m.right = Math.max(toDb(right), m.right - fall);
        setMeter(m);
        return { left: left, right: right };
    }

    // Each bar shows the share of its scale lit: --lp-l and --lp-r from 0 to 1
    function setMeter(m) {
        const span = -METER_FLOOR_DB;
        m.el.style.setProperty('--lp-l', ((m.left - METER_FLOOR_DB) / span).toFixed(3));
        m.el.style.setProperty('--lp-r', ((m.right - METER_FLOOR_DB) / span).toFixed(3));
    }

    /** Lets the meters fall back to nothing once frames stop (the radio stopped). */
    function fallMeters(dt) {
        for (const m of masterMeter ? [...meters.values(), masterMeter] : meters.values()) {
            if (m.left <= METER_FLOOR_DB && m.right <= METER_FLOOR_DB) continue;
            m.left = Math.max(METER_FLOOR_DB, m.left - METER_FALL_DB_PER_S * dt);
            m.right = Math.max(METER_FLOOR_DB, m.right - METER_FALL_DB_PER_S * dt);
            setMeter(m);
        }
    }

    // ---- Pacing ----
    /**
     * Another band on a display (the page's own by default): it moves to the band's frequencies, and the old band's
     * spectrum, waterfall, stations and card are cleared away.
     */
    function setBand(centerFrequencyMHz, sampleRateMHz, channelWidthMHz, id) {
        const v = views.get(id || 'main');
        if (!v) return;
        const channel = channelWidthMHz || 0.2;
        if (centerFrequencyMHz === v.centerMHz && sampleRateMHz === v.spanMHz && channel === v.channelMHz) return;
        if (card && viewOf(card.khz) === v) hideCard();
        v.centerMHz = centerFrequencyMHz;
        v.spanMHz = sampleRateMHz;
        v.channelMHz = channel;
        v.floor = null;
        v.lastPoints = null;
        v.stations = [];
        resetView(v);
        for (const canvas of [v.spectrum, v.waterfall, v.overlay]) {
            const ctx = canvas.getContext('2d');
            ctx.clearRect(0, 0, canvas.width, canvas.height);
        }
    }

    // Frames arrive about every 50 ms but unevenly (anywhere from 40 to 90 ms apart), and drawing each one as it lands
    // makes the waveforms jump 5 columns at a time on an irregular beat. Instead every frame is queued, and the
    // display plays the queue out at a steady 100 columns a second on the browser's animation clock, a few columns
    // behind the newest so the jitter is absorbed: the waveforms scroll a pixel or two per screen refresh, and the
    // spectrum and waterfall step with them. The play-out speed leans gently towards keeping that buffer. Each band
    // keeps its own count (its frames come on its own clock); one animation loop plays them all out.

    const COLUMNS_PER_SECOND = 100;
    const TARGET_BACKLOG = 8;       // columns held back: 80 ms, enough for most of the arrival jitter
    const MAX_BACKLOG = 40;         // further behind than this (a hidden tab, a stall): skip ahead
    // Per band (newView): received, the columns that have arrived (every station of the band gets the same count);
    // played, the play-out position (fractional); drawn, the whole columns drawn so far; pendingFrames, { end,
    // points, stations } applied once play-out reaches end; queues, kHz -> columns not yet drawn (newQueue)
    let lastTick = null, rafId = 0;

    const COLUMN_FIELDS = ['lmin', 'lmax', 'rmin', 'rmax', 'active', 'stereo'];

    function newQueue(active) {
        return { lmin: [], lmax: [], rmin: [], rmax: [], active: [], stereo: [], head: 0, lastActive: active };
    }

    /** Drops the columns before head. */
    function trimQueue(q) {
        for (const f of COLUMN_FIELDS) q[f] = q.head >= q[f].length ? [] : q[f].slice(q.head);
        q.head = 0;
    }

    function resetView(v) {
        v.received = v.played = v.drawn = 0;
        v.pendingFrames = [];
        v.queues = new Map();
    }

    function resetPacing() {
        if (rafId) cancelAnimationFrame(rafId);
        if (fallId) cancelAnimationFrame(fallId);
        rafId = fallId = 0;
        lastTick = null;
        for (const v of views.values()) resetView(v);
    }

    // One packed frame of a band (the page's own unless id says which): version (2), uint16 point count, spectrum
    // bytes, uint16 station count, then per station uint32 kHz, flags byte (1 on the air, 2 stereo), column count
    // byte and that many columns of four signed bytes: left min, left max, right min, right max
    function frame(bytes, id) {
        if (!root || !bytes || bytes.length < 5 || bytes[0] !== 2) return;
        const v = views.get(id || 'main');
        if (!v) return;
        const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        const pointCount = view.getUint16(1, true);
        const points = bytes.slice(3, 3 + pointCount);
        let at = 3 + pointCount;
        const stationCount = view.getUint16(at, true);
        at += 2;

        const seen = [];
        let frameColumns = 0;
        for (let s = 0; s < stationCount; s++) {
            const khz = view.getUint32(at, true), flags = bytes[at + 4], columns = bytes[at + 5];
            const active = (flags & 1) !== 0, stereo = (flags & 2) !== 0;
            seen.push({ khz: khz, active: active });
            let q = v.queues.get(khz);
            if (!q) {
                // A new station starts level with the others: silence up to where they are
                q = newQueue(active);
                for (let c = v.drawn; c < v.received; c++) {
                    q.lmin.push(0); q.lmax.push(0); q.rmin.push(0); q.rmax.push(0); q.active.push(active); q.stereo.push(false);
                }
                v.queues.set(khz, q);
            }
            for (let c = 0; c < columns; c++) {
                const p = at + 6 + 4 * c;
                q.lmin.push(view.getInt8(p) / 127);
                q.lmax.push(view.getInt8(p + 1) / 127);
                q.rmin.push(view.getInt8(p + 2) / 127);
                q.rmax.push(view.getInt8(p + 3) / 127);
                q.active.push(active);
                q.stereo.push(stereo);
            }
            q.lastActive = active;
            frameColumns = Math.max(frameColumns, columns);
            at += 6 + 4 * columns;
        }
        v.received += frameColumns || 5;
        v.pendingFrames.push({ end: v.received, points: points, stations: seen });
        // A hidden tab gets no animation frames: keep only the last few seconds for when it comes back
        if (v.pendingFrames.length > 100) v.pendingFrames.splice(0, v.pendingFrames.length - 100);
        if (v.received - v.drawn > 1000) {
            const skip = v.received - TARGET_BACKLOG - v.drawn;
            for (const q of v.queues.values()) {
                q.head += skip;
                trimQueue(q);
            }
            v.drawn += skip;
            v.played = Math.max(v.played, v.drawn);
        }
        if (!rafId) rafId = requestAnimationFrame(tick);
    }

    /** Plays one band out by dt seconds, adding the levels of the stations listened to into mix. True while it has more to play. */
    function tickView(v, dt, mix) {
        let backlog = v.received - v.played;
        if (backlog > MAX_BACKLOG) {
            v.played = v.received - TARGET_BACKLOG;
            backlog = TARGET_BACKLOG;
        }
        const lean = Math.max(0.5, Math.min(2, 1 + 0.5 * (backlog - TARGET_BACKLOG) / TARGET_BACKLOG));
        v.played = Math.min(v.received, v.played + dt * COLUMNS_PER_SECOND * lean);

        // Spectrum and waterfall: every frame play-out has reached, a waterfall row each, the spectrum of the last
        let latest = null;
        while (v.pendingFrames.length && v.pendingFrames[0].end <= v.played) {
            latest = v.pendingFrames.shift();
            noiseFloor(v, latest.points);
            drawWaterfall(v, latest.points);
        }
        if (latest) {
            v.stations = latest.stations;
            const present = new Set();
            let missing = false;
            for (const s of v.stations) {
                present.add(s.khz);
                if (!waves.has(s.khz) || !waves.get(s.khz).isConnected) missing = true;
                else if (!meters.has(s.khz) || !meters.get(s.khz).el.isConnected) missing = true;
            }
            if (missing) findWaves(); // a row was added since the last frame
            for (const khz of v.queues.keys()) if (!present.has(khz)) v.queues.delete(khz);
            v.lastPoints = latest.points;
            drawSpectrum(v, latest.points);
        }
        drawOverlay(v);

        // Waveforms: the whole columns play-out has passed since the last tick
        const n = Math.floor(v.played) - v.drawn;
        if (n > 0) {
            v.drawn += n;
            for (const [khz, q] of v.queues) {
                const canvas = waves.get(khz);
                if (canvas) drawWave(canvas, khz, q, n);
                const level = updateMeter(khz, q, n, n / COLUMNS_PER_SECOND);
                if (level && listening.has(khz)) {
                    mix.left += level.left;
                    mix.right += level.right;
                }
                q.head += n;
                if (q.head >= q.lmin.length || q.head > 256) trimQueue(q);
            }
        }
        return v.played < v.received || v.pendingFrames.length > 0;
    }

    function tick(now) {
        rafId = 0;
        if (!root) return;
        const dt = lastTick === null ? 0 : Math.min(0.1, (now - lastTick) / 1000);
        lastTick = now;

        // Every band plays out on the same clock; the master meter shows everything listened to, whichever band
        const mix = { left: 0, right: 0 };
        let more = false;
        for (const v of views.values()) if (tickView(v, dt, mix)) more = true;
        if (dt > 0) updateMasterMeter(mix.left, mix.right, dt);

        if (more) {
            rafId = requestAnimationFrame(tick);
        } else {
            lastTick = null; // idle until the next frame
            startMeterFall();
        }
    }

    // With no frames coming (stopped), the meters still fall back to nothing
    let fallId = 0;
    function startMeterFall() {
        if (fallId) return;
        let last = null;
        const step = (now) => {
            fallId = 0;
            if (!root || rafId) return; // frames are flowing again: tick drives the meters
            const dt = last === null ? 0 : Math.min(0.1, (now - last) / 1000);
            last = now;
            fallMeters(dt);
            let moving = false;
            for (const m of masterMeter ? [...meters.values(), masterMeter] : meters.values()) if (m.left > METER_FLOOR_DB || m.right > METER_FLOOR_DB) moving = true;
            if (moving) fallId = requestAnimationFrame(step);
        };
        fallId = requestAnimationFrame(step);
    }

    // ---- Audio ----

    let silentUrl = null;

    /** A 10 second, 8 kHz mono WAV of near-silence (a 1-bit flicker, so it is not digital zero), as a blob URL. */
    function silentClipUrl() {
        if (silentUrl) return silentUrl;
        const rate = 8000, samples = rate * 10;
        const buffer = new ArrayBuffer(44 + samples * 2);
        const v = new DataView(buffer);
        const text = (at, s) => { for (let i = 0; i < s.length; i++) v.setUint8(at + i, s.charCodeAt(i)); };
        text(0, 'RIFF'); v.setUint32(4, 36 + samples * 2, true); text(8, 'WAVE'); text(12, 'fmt ');
        v.setUint32(16, 16, true); v.setUint16(20, 1, true); v.setUint16(22, 1, true);
        v.setUint32(24, rate, true); v.setUint32(28, rate * 2, true); v.setUint16(32, 2, true); v.setUint16(34, 16, true);
        text(36, 'data'); v.setUint32(40, samples * 2, true);
        for (let i = 0; i < samples; i++) v.setInt16(44 + i * 2, i % 2 ? 1 : -1, true);
        silentUrl = URL.createObjectURL(new Blob([buffer], { type: 'audio/wav' }));
        return silentUrl;
    }

    function startAudio() {
        if (audio) {
            if (audio.context.state === 'suspended') audio.context.resume();
            return Promise.resolve(audio);
        }
        if (audioStarting) return audioStarting;
        audioStarting = (async function () {
            const context = new AudioContext({ sampleRate: 48000, latencyHint: 'interactive' });
            // The noise remover first: the mixer makes one for each station that has it on
            await context.audioWorklet.addModule('js/noiseRemover.js');
            await context.audioWorklet.addModule('js/listeningPostWorklet.js');
            const mixer = new AudioWorkletNode(context, 'listening-post-mixer', { numberOfInputs: 0, outputChannelCount: [2] });
            mixer.connect(context.destination);
            // Android only treats a page as "playing media" (notification, kept running in the background) for a
            // media element, not for Web Audio alone. So a silent looping clip plays in a hidden <audio> element
            // alongside the mix, just to hold the media session.
            let element = null;
            try {
                element = document.createElement('audio');
                element.src = silentClipUrl();
                element.loop = true;
                element.style.display = 'none';
                // Each loop is a seek back to 0, after which the browser may show the clip's own 10 s again
                const live = () => {
                    try { if (navigator.mediaSession) navigator.mediaSession.setPositionState({ duration: Infinity, playbackRate: 1, position: 0 }); } catch (e) { }
                };
                element.addEventListener('seeked', live);
                element.addEventListener('playing', live);
                document.body.appendChild(element);
            } catch (e) {
                console.warn('Listening Post: no media element for the system', e);
                element = null;
            }
            sendRnnoise(mixer.port);
            mixer.port.postMessage({ mono: Array.from(mono) });
            mixer.port.postMessage({ noise: noise });
            sendVolumes(mixer);
            sendMaster(mixer);
            mixer.port.postMessage({ muted: masterMuted });
            audio = { context: context, mixer: mixer, element: element, socket: null, received: 0, peak: 0, difference: 0 };
            if (outputId) await applyOutput(audio, outputId);

            const scheme = location.protocol === 'https:' ? 'wss://' : 'ws://';
            const socket = new WebSocket(scheme + location.host + '/listening-post/audio');
            socket.binaryType = 'arraybuffer';
            socket.onopen = () => {
                for (const khz of listening) socket.send('listen ' + khz);
            };
            socket.onmessage = (e) => {
                const view = new DataView(e.data);
                const khz = view.getInt32(0, true);
                if (!listening.has(khz)) return;
                // Broadcast FM: the noise the server measured in the multiplex, the stereo width and the de-emphasis,
                // for the Music noise remover (NaN density when there is no measurement)
                const fmNoise = { density: view.getFloat32(4, true), width: view.getFloat32(8, true), tau: view.getFloat32(12, true) };
                // Interleaved left, right
                const pcm = new Int16Array(e.data, 16);
                const frames = pcm.length >> 1;
                const left = new Float32Array(frames), right = new Float32Array(frames);
                let peak = 0, difference = 0;
                for (let i = 0; i < frames; i++) {
                    left[i] = pcm[2 * i] / 32768;
                    right[i] = pcm[2 * i + 1] / 32768;
                    peak = Math.max(peak, Math.abs(left[i]), Math.abs(right[i]));
                    difference = Math.max(difference, Math.abs(left[i] - right[i]));
                }
                audio.received += frames;
                audio.peak = peak;
                audio.difference = difference;
                mixer.port.postMessage({ khz: khz, left: left, right: right, fmNoise: fmNoise }, [left.buffer, right.buffer]);
            };
            audio.socket = socket;
            updatePlaying();
            return audio;
        })();
        audioStarting.catch((err) => console.error('Listening Post audio failed to start', err)).finally(() => { audioStarting = null; });
        return audioStarting;
    }

    /**
     * Tells the system whether this page is playing: the hidden audio element plays while any station is unmuted
     * and the master is not muted, and pauses otherwise. Android then shows the media notification and keeps the
     * page running in the background while it plays, and lets it sleep when nothing is unmuted.
     */
    function updatePlaying() {
        if (!audio || !audio.element) return;
        const playing = listening.size > 0 && !masterMuted;
        const ms = navigator.mediaSession;
        if (playing) {
            if (audio.context.state === 'suspended') audio.context.resume();
            audio.element.play().catch((e) => console.warn('Listening Post: the media element would not play', e));
            if (ms) {
                if (typeof MediaMetadata !== 'undefined') ms.metadata = new MediaMetadata({ title: 'Listening Post', artist: 'RadioSignal' });
                ms.playbackState = 'playing';
                try { ms.setActionHandler('pause', () => dotnet && dotnet.invokeMethodAsync('MasterMuteFromSystem', true)); } catch (e) { }
                try { ms.setActionHandler('play', () => dotnet && dotnet.invokeMethodAsync('MasterMuteFromSystem', false)); } catch (e) { }
                // A live stream, not the 10 s clip: an endless duration hides the progress bar, and there is nothing to seek
                for (const action of ['seekto', 'seekforward', 'seekbackward', 'previoustrack', 'nexttrack']) {
                    try { ms.setActionHandler(action, null); } catch (e) { }
                }
                try { ms.setPositionState({ duration: Infinity, playbackRate: 1, position: 0 }); } catch (e) { }
            }
        } else {
            audio.element.pause();
            if (ms) ms.playbackState = 'paused';
        }
    }

    async function setListen(khz, on) {
        if (on) listening.add(khz); else listening.delete(khz);
        if (!on && !audio) return;
        const a = await startAudio();
        updatePlaying();
        if (a.socket.readyState === WebSocket.OPEN) a.socket.send((on ? 'listen ' : 'mute ') + khz);
        if (!on) a.mixer.port.postMessage({ remove: khz });
    }

    // ---- Stereo or mono ----
    // A stereo station switched to mono plays (and draws) the average of its two channels: the sum signal alone,
    // which leaves out the noisier difference signal

    function setMono(khz, on) {
        if (on) mono.add(khz); else mono.delete(khz);
        if (audio) audio.mixer.port.postMessage({ mono: Array.from(mono) });
    }

    function setMonoList(khzList) {
        mono = new Set(khzList || []);
        if (audio) audio.mixer.port.postMessage({ mono: Array.from(mono) });
    }

    // ---- Volume ----
    // Each station has its own volume, 0..100 on the slider and squared into a gain so that it feels even

    let volumes = new Map();

    function sendVolumes(mixer) {
        mixer = mixer || (audio && audio.mixer);
        if (!mixer) return;
        mixer.port.postMessage({ volumes: Array.from(volumes, ([khz, v]) => [khz, (v / 100) * (v / 100)]) });
    }

    function setVolume(khz, volume) {
        volumes.set(khz, volume);
        sendVolumes();
    }

    let masterVolume = 100;

    function sendMaster(mixer) {
        mixer = mixer || (audio && audio.mixer);
        if (mixer) mixer.port.postMessage({ master: (masterVolume / 100) * (masterVolume / 100) });
    }

    let masterMuted = false;

    /** Master mute: silences everything without touching which stations are listened to. */
    function setMasterMute(on) {
        masterMuted = on;
        if (audio) audio.mixer.port.postMessage({ muted: on });
        updatePlaying();
        notifyMaster();
    }

    /** The overall volume, 0..100, over every station's own. */
    function setMasterVolume(volume) {
        masterVolume = volume;
        sendMaster();
        notifyMaster();
    }

    /** Replaces every volume: an array of [khz, volume] pairs. */
    function setVolumeList(pairs) {
        volumes = new Map(pairs || []);
        sendVolumes();
    }

    // ---- Audio output device ----
    // AudioContext.setSinkId picks the device. Browsers name output devices (and in Chromium list them at all) only
    // once the page has been allowed a microphone: allowOutputNames asks for that, and lets the microphone go at once.

    const canChooseOutput = typeof AudioContext !== 'undefined' && 'setSinkId' in AudioContext.prototype
        && !!(navigator.mediaDevices && navigator.mediaDevices.enumerateDevices);

    async function outputs() {
        if (!canChooseOutput) return { supported: false, named: false, devices: [] };
        let all = [];
        try { all = await navigator.mediaDevices.enumerateDevices(); } catch (e) { }
        const devices = all
            .filter((d) => d.kind === 'audiooutput' && d.deviceId && d.deviceId !== 'default' && d.deviceId !== 'communications')
            .map((d, i) => ({ id: d.deviceId, label: d.label || ('Output ' + (i + 1)) }));
        const named = all.some((d) => d.kind === 'audiooutput' && d.label);
        return { supported: true, named: named, devices: devices };
    }

    async function allowOutputNames() {
        try {
            const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
            for (const track of stream.getTracks()) track.stop();
        } catch (e) {
            console.warn('Listening Post: no permission to name audio outputs', e);
        }
        return outputs();
    }

    async function applyOutput(a, id) {
        const target = a.context;
        try {
            await target.setSinkId(id || '');
            return true;
        } catch (e) {
            // The device has gone (unplugged): play on the default instead
            console.warn('Listening Post: could not play to the chosen output', e);
            try { await target.setSinkId(''); } catch (e2) { }
            return false;
        }
    }

    /** Plays to the device with this id ('' for the system default). False when it could not be used. */
    async function setOutput(id) {
        outputId = id || '';
        setPref('output', outputId);
        notifyMaster();
        return audio ? applyOutput(audio, outputId) : true;
    }

    // ---- Noise remover ----
    // The stations whose noise remover is on, as the server keeps them per frequency: [khz, 'music' | 'voice' | 'ai',
    // 0..1]. Only what is heard is cleaned (in the mixer); recordings keep the audio as received.

    let noise = [];

    /**
     * Hands a worklet RNNoise for the Voice AI engine: fetched and compiled once per page (shared with the Audio
     * Library player), sent compiled, or as bytes where a compiled module cannot be sent. Until it arrives, or if it
     * cannot load, Voice AI works as Voice.
     */
    function sendRnnoise(port) {
        if (!window.radioSignalRnnoise) {
            window.radioSignalRnnoise = fetch('lib/rnnoise/rnnoise.wasm')
                .then((r) => r.ok ? r.arrayBuffer() : Promise.reject(new Error('HTTP ' + r.status)))
                .then((bytes) => WebAssembly.compile(bytes).then((module) => ({ module: module, bytes: bytes })))
                .catch((e) => { console.warn('RNNoise did not load; Voice AI works as Voice', e); return null; });
        }
        return window.radioSignalRnnoise.then((r) => {
            if (!r) return;
            try { port.postMessage({ rnnoise: r.module }); } catch (e) { port.postMessage({ rnnoise: r.bytes.slice(0) }); }
        });
    }

    function setNoise(list) {
        noise = (list || []).map((n) => [n.khz, n.engine, n.strength / 100]);
        if (audio) audio.mixer.port.postMessage({ noise: noise });
    }

    function stopAudio() {
        listening = new Set();
        if (!audio) return;
        try { audio.socket.close(); } catch (e) { }
        try { audio.context.close(); } catch (e) { }
        if (audio.element) { try { audio.element.pause(); audio.element.srcObject = null; audio.element.remove(); } catch (e) { } }
        if (navigator.mediaSession) {
            navigator.mediaSession.playbackState = 'none';
            navigator.mediaSession.metadata = null;
        }
        audio = null;
    }

    // What is playing, for checking the page from the outside
    function audioState() {
        return audio
            ? { context: audio.context.state, sampleRate: audio.context.sampleRate, socket: audio.socket.readyState,
                received: audio.received, peak: audio.peak, difference: audio.difference, listening: Array.from(listening),
                mono: Array.from(mono), noise: noise, sinkId: audio.context.sinkId === undefined ? null : String(audio.context.sinkId) }
            : { context: 'none', listening: Array.from(listening) };
    }

    function dispose() {
        for (const undo of cleanup) undo();
        cleanup = [];
        if (resizeObserver) resizeObserver.disconnect();
        resizeObserver = null;
        stopAudio();
        resetPacing();
        for (const id of [...views.keys()]) removeBand(id);
        root = null;
        dotnet = null;
        waves = new Map();
        meters = new Map();
        masterMeter = null;
    }

    // Small per-browser preferences (whether the Audio Library pane is open)
    function getPref(key) {
        try { return localStorage.getItem('listeningPost.' + key); } catch (e) { return null; }
    }

    function setPref(key, value) {
        try { localStorage.setItem('listeningPost.' + key, value); } catch (e) { }
    }

    return {
        getPref: getPref, setPref: setPref, setFavorites: setFavorites, init: init, setBand: setBand, addBand: addBand, removeBand: removeBand, frame: frame, setListen: setListen,
        setMono: setMono, setMonoList: setMonoList, setNoise: setNoise, sendRnnoise: sendRnnoise, setVolume: setVolume, setMasterVolume: setMasterVolume, setMasterMute: setMasterMute, setVolumeList: setVolumeList, outputs: outputs, allowOutputNames: allowOutputNames, setOutput: setOutput,
        stopAudio: stopAudio, audioState: audioState, dispose: dispose,
        masterState: masterState, onMaster: onMaster, feedMaster: feedMaster
    };
})();
