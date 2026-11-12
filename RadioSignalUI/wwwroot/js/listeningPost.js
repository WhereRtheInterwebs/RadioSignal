// Listening Post page: draws the band spectrum, the waterfall and each station's scrolling waveform from the
// packed frames the server sends (ListeningPostService.FrameReady), and plays the stations the user listens to
// from the audio socket through an AudioWorklet mixer (listeningPostWorklet.js).
window.listeningPost = (function () {
    const BAND_HEIGHT_KEY = 'listeningPost.bandHeight';
    // Spectrum bytes are dB = value / 3 − 40 (ListeningPostService)
    const BYTES_PER_DB = 3;
    const SPECTRUM_SPAN_DB = 70, SPECTRUM_BELOW_FLOOR_DB = 8;
    const WATERFALL_SPAN_DB = 50, WATERFALL_BELOW_FLOOR_DB = 3;

    let root = null, band = null, spectrum = null, waterfall = null, overlay = null;
    let dotnet = null;              // the page, for the channel card
    let favorites = new Set();      // kHz starred (kept on the server)
    let card = null;                // { khz, pinned } while the channel card is shown
    let hideTimer = null;
    let centerMHz = 98, spanMHz = 20;
    let waves = new Map();          // kHz -> waveform canvas
    let listening = new Set();      // kHz the user listens to
    let stations = [];              // last frame's stations: { khz, active }
    let floor = null;               // smoothed noise floor, in spectrum byte units
    let lastPoints = null;          // last frame's spectrum, to redraw on a resize
    let resizeObserver = null;
    let cleanup = [];
    let audio = null, audioStarting = null;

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
    function hue(khz) { return Math.floor(Math.floor(khz / 100) * 137.508 % 360); }
    // Full while listened to, muted while muted (the row's --lp-full and --lp-muted)
    function color(khz, alpha) {
        const a = alpha === undefined ? 1 : alpha;
        return listening.has(khz) ? `hsla(${hue(khz)}, 90%, 62%, ${a})` : `hsla(${hue(khz)}, 24%, 40%, ${a})`;
    }

    function sizeAll() {
        if (!root) return;
        // The spectrum and its overlay are redrawn whole: redraw them straight away at the new size
        if (sizeCanvas(spectrum) && lastPoints) drawSpectrum(lastPoints);
        if (sizeCanvas(overlay)) drawOverlay();
        // One waterfall pixel per spectrum point across; CSS stretches it to the band's width
        sizeCanvas(waterfall, 1024, 'top');
        for (const canvas of waves.values()) sizeCanvas(canvas, 0, 'right');
    }

    function findWaves() {
        waves = new Map();
        for (const canvas of root.querySelectorAll('canvas[data-khz]')) {
            waves.set(parseInt(canvas.dataset.khz, 10), canvas);
            sizeCanvas(canvas, 0, 'right');
            if (resizeObserver) resizeObserver.observe(canvas);
        }
    }

    function init(rootElement, centerFrequencyMHz, sampleRateMHz, page) {
        dispose();
        root = rootElement;
        dotnet = page || null;
        centerMHz = centerFrequencyMHz;
        spanMHz = sampleRateMHz;
        band = root.querySelector('.lp-band');
        spectrum = root.querySelector('.lp-spectrum');
        waterfall = root.querySelector('.lp-waterfall');
        overlay = root.querySelector('.lp-overlay');
        floor = null;
        lastPoints = null;
        stations = [];

        const saved = parseInt(localStorage.getItem(BAND_HEIGHT_KEY) || '', 10);
        if (saved >= 80) band.style.height = saved + 'px';

        resizeObserver = new ResizeObserver(sizeAll);
        resizeObserver.observe(spectrum);
        resizeObserver.observe(waterfall);
        resizeObserver.observe(band);
        findWaves();
        sizeAll();

        // Splitter between the band and the station rows
        const splitter = root.querySelector('.lp-splitter');
        const onDown = (e) => {
            e.preventDefault();
            const startY = e.clientY, startHeight = band.getBoundingClientRect().height;
            const onMove = (m) => {
                const max = root.getBoundingClientRect().height - 160;
                band.style.height = Math.max(80, Math.min(max, startHeight + m.clientY - startY)) + 'px';
            };
            const onUp = () => {
                document.removeEventListener('pointermove', onMove);
                document.removeEventListener('pointerup', onUp);
                localStorage.setItem(BAND_HEIGHT_KEY, Math.round(band.getBoundingClientRect().height));
            };
            document.addEventListener('pointermove', onMove);
            document.addEventListener('pointerup', onUp);
        };
        splitter.addEventListener('pointerdown', onDown);
        cleanup.push(() => splitter.removeEventListener('pointerdown', onDown));

        // Browsers only start audio from a user gesture, and Blazor's click handler runs after a round trip to
        // the server: start (or resume) the audio right in the press on a listen button
        const onPress = (e) => {
            if (e.target.closest && e.target.closest('.lp-listen, .lp-solo')) startAudio();
        };
        root.addEventListener('pointerdown', onPress, true);
        cleanup.push(() => root.removeEventListener('pointerdown', onPress, true));

        initCard();
    }

    // ---- The channel card ----
    // Hovering a channel on the band shows its card beside it; moving onto the card keeps it open so its buttons can
    // be used. Clicking a channel pins the card until it is closed, Escape is pressed or somewhere else is clicked.

    const HIDE_DELAY_MS = 300, CARD_WIDTH = 260, CARD_GAP = 14;

    function mhzToFraction(mhz) { return (mhz - (centerMHz - spanMHz / 2)) / spanMHz; }

    /** The station under a point on the band: within its 200 kHz channel, or 6 pixels of it on a narrow display. */
    function stationAt(clientX) {
        const rect = band.getBoundingClientRect();
        if (rect.width <= 0) return null;
        const mhz = (centerMHz - spanMHz / 2) + (clientX - rect.left) / rect.width * spanMHz;
        const reach = Math.max(0.1, 6 / rect.width * spanMHz);
        let best = null, bestDistance = Infinity;
        for (const s of stations) {
            const d = Math.abs(s.khz / 1000 - mhz);
            if (d <= reach && d < bestDistance) { best = s; bestDistance = d; }
        }
        return best;
    }

    function showCard(khz, pinned) {
        clearTimeout(hideTimer);
        hideTimer = null;
        if (card && card.khz === khz && card.pinned === pinned) return;
        if (card && card.pinned && !pinned) return; // a pinned card stays until closed
        card = { khz: khz, pinned: pinned };
        // Beside the channel, on whichever side has room, so the channel stays in view
        const rect = band.getBoundingClientRect();
        const x = mhzToFraction(khz / 1000) * rect.width;
        let left = x + CARD_GAP + CARD_WIDTH <= rect.width ? x + CARD_GAP : x - CARD_GAP - CARD_WIDTH;
        left = Math.max(4, Math.min(rect.width - CARD_WIDTH - 4, left));
        callPage('ShowCard', khz, left, pinned);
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

    function initCard() {
        const onMove = (e) => {
            const s = stationAt(e.clientX);
            band.style.cursor = s ? 'pointer' : '';
            if (s) showCard(s.khz, false); else hideSoon();
        };
        const onLeave = (e) => { band.style.cursor = ''; if (!inCard(e.relatedTarget)) hideSoon(); };
        const onClick = (e) => {
            const s = stationAt(e.clientX);
            if (!s) { hideCard(); return; }
            // Clicking another channel while one is pinned moves the pin to it
            if (card && card.pinned && card.khz !== s.khz) card = null;
            showCard(s.khz, true);
        };
        // Over the card the hide is called off; leaving it (other than back onto the band) hides it
        const onOver = (e) => { if (inCard(e.target)) { clearTimeout(hideTimer); hideTimer = null; } };
        const onOut = (e) => { if (inCard(e.target) && !inCard(e.relatedTarget) && !band.contains(e.relatedTarget)) hideSoon(); };
        const onCardClick = (e) => { if (e.target.closest && e.target.closest('.lp-card-close')) hideCard(); };
        const onDocDown = (e) => { if (card && card.pinned && !inCard(e.target) && !band.contains(e.target)) hideCard(); };
        const onKey = (e) => { if (e.key === 'Escape') hideCard(); };

        band.addEventListener('pointermove', onMove);
        band.addEventListener('pointerleave', onLeave);
        band.addEventListener('click', onClick);
        root.addEventListener('pointerover', onOver);
        root.addEventListener('pointerout', onOut);
        root.addEventListener('click', onCardClick);
        document.addEventListener('pointerdown', onDocDown);
        document.addEventListener('keydown', onKey);
        cleanup.push(() => {
            band.removeEventListener('pointermove', onMove);
            band.removeEventListener('pointerleave', onLeave);
            band.removeEventListener('click', onClick);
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

    function setFavorites(khzList) {
        favorites = new Set(khzList || []);
    }

    // ---- Drawing ----

    function noiseFloor(points) {
        const sorted = Uint8Array.from(points).sort();
        const now = sorted[Math.floor(sorted.length * 0.15)];
        floor = floor === null ? now : floor + (now - floor) * 0.1;
        return floor;
    }

    function drawSpectrum(points) {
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

        // Frequency grid, every 2 MHz
        ctx.font = (10 * dpr) + 'px system-ui, sans-serif';
        ctx.textAlign = 'center';
        ctx.textBaseline = 'bottom';
        const first = Math.ceil((centerMHz - spanMHz / 2) / 2) * 2;
        for (let mhz = first; mhz <= centerMHz + spanMHz / 2; mhz += 2) {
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
        for (const s of stations) {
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
            if (favorites.has(s.khz)) drawStar(ctx, x, 1 + size * 1.4 + 7 * dpr, 5 * dpr, true);
        }
        // Favourites not found just now: an outlined star where they will be
        for (const khz of favorites) {
            if (found.has(khz)) continue;
            const mhz = khz / 1000;
            if (mhz < centerMHz - spanMHz / 2 || mhz > centerMHz + spanMHz / 2) continue;
            drawStar(ctx, xOfMHz(mhz), 7 * dpr, 5 * dpr, false);
        }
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

    // Each station's 200 kHz channel as a coloured bar down the waterfall: full colour while listened to, muted
    // while muted, grey while off the air; brighter for the station whose card is open
    function drawOverlay() {
        const ctx = overlay.getContext('2d');
        const w = overlay.width, h = overlay.height;
        ctx.clearRect(0, 0, w, h);
        const dpr = window.devicePixelRatio || 1;
        const top = Math.round(spectrum.offsetHeight * dpr);
        const line = Math.max(1, Math.round(dpr));
        for (const s of stations) {
            const center = mhzToFraction(s.khz / 1000) * w;
            const width = Math.max(6 * dpr, 0.2 / spanMHz * w);
            const left = Math.round(center - width / 2), right = Math.round(center + width / 2);
            const shown = card && card.khz === s.khz;
            ctx.fillStyle = !s.active ? 'rgba(71, 85, 105, 0.12)' : color(s.khz, shown ? 0.32 : listening.has(s.khz) ? 0.2 : 0.13);
            ctx.fillRect(left, top, right - left, h - top);
            ctx.fillStyle = !s.active ? 'rgba(100, 116, 139, 0.45)' : color(s.khz, shown ? 1 : 0.8);
            ctx.fillRect(left, top, line, h - top);
            ctx.fillRect(right - line, top, line, h - top);
            // A solid tab across the top of the bar
            ctx.fillRect(left, top, right - left, Math.round(3 * dpr));
        }
    }

    function drawWaterfall(points) {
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
        const mid = h / 2;
        const full = color(khz);
        let style = null;
        for (let c = Math.max(0, n - Math.ceil(w / colWidth)); c < n; c++) {
            const i = q.head + c;
            const has = i < q.min.length;
            const active = has ? q.active[i] : q.lastActive;
            const min = has ? q.min[i] : 0, max = has ? q.max[i] : 0;
            const want = active ? full : '#334155';
            if (want !== style) ctx.fillStyle = style = want;
            const top = mid - max * mid, bottom = mid - min * mid;
            ctx.fillRect(w - (n - c) * colWidth, top, colWidth, Math.max(1, bottom - top));
        }
    }

    // ---- Pacing ----
    // Frames arrive about every 50 ms but unevenly (anywhere from 40 to 90 ms apart), and drawing each one as it lands
    // makes the waveforms jump 5 columns at a time on an irregular beat. Instead every frame is queued, and the
    // display plays the queue out at a steady 100 columns a second on the browser's animation clock, a few columns
    // behind the newest so the jitter is absorbed: the waveforms scroll a pixel or two per screen refresh, and the
    // spectrum and waterfall step with them. The play-out speed leans gently towards keeping that buffer.

    const COLUMNS_PER_SECOND = 100;
    const TARGET_BACKLOG = 8;       // columns held back: 80 ms, enough for most of the arrival jitter
    const MAX_BACKLOG = 40;         // further behind than this (a hidden tab, a stall): skip ahead
    let received = 0;               // columns that have arrived (per station; every station gets the same count)
    let played = 0;                 // play-out position, in columns (fractional)
    let drawn = 0;                  // whole columns drawn so far
    let lastTick = null, rafId = 0;
    let pendingFrames = [];         // { end, points, stations }: applied once play-out reaches end
    let queues = new Map();         // kHz -> { min, max, active, head, lastActive }: columns not yet drawn

    function resetPacing() {
        if (rafId) cancelAnimationFrame(rafId);
        rafId = 0;
        lastTick = null;
        received = played = drawn = 0;
        pendingFrames = [];
        queues = new Map();
    }

    // One packed frame: version, uint16 point count, spectrum bytes, uint16 station count, then per station
    // uint32 kHz, active byte, column count byte and that many (min, max) signed-byte pairs
    function frame(bytes) {
        if (!root || !bytes || bytes.length < 5 || bytes[0] !== 1) return;
        const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        const pointCount = view.getUint16(1, true);
        const points = bytes.slice(3, 3 + pointCount);
        let at = 3 + pointCount;
        const stationCount = view.getUint16(at, true);
        at += 2;

        const seen = [];
        let frameColumns = 0;
        for (let s = 0; s < stationCount; s++) {
            const khz = view.getUint32(at, true), active = bytes[at + 4] === 1, columns = bytes[at + 5];
            seen.push({ khz: khz, active: active });
            let q = queues.get(khz);
            if (!q) {
                // A new station starts level with the others: silence up to where they are
                q = { min: [], max: [], active: [], head: 0, lastActive: active };
                for (let c = drawn; c < received; c++) { q.min.push(0); q.max.push(0); q.active.push(active); }
                queues.set(khz, q);
            }
            for (let c = 0; c < columns; c++) {
                q.min.push(view.getInt8(at + 6 + 2 * c) / 127);
                q.max.push(view.getInt8(at + 7 + 2 * c) / 127);
                q.active.push(active);
            }
            q.lastActive = active;
            frameColumns = Math.max(frameColumns, columns);
            at += 6 + 2 * columns;
        }
        received += frameColumns || 5;
        pendingFrames.push({ end: received, points: points, stations: seen });
        // A hidden tab gets no animation frames: keep only the last few seconds for when it comes back
        if (pendingFrames.length > 100) pendingFrames.splice(0, pendingFrames.length - 100);
        if (received - drawn > 1000) {
            const skip = received - TARGET_BACKLOG - drawn;
            for (const q of queues.values()) {
                q.head += skip;
                q.min = q.min.slice(q.head); q.max = q.max.slice(q.head); q.active = q.active.slice(q.head); q.head = 0;
            }
            drawn += skip;
            played = Math.max(played, drawn);
        }
        if (!rafId) rafId = requestAnimationFrame(tick);
    }

    function tick(now) {
        rafId = 0;
        if (!root) return;
        const dt = lastTick === null ? 0 : Math.min(0.1, (now - lastTick) / 1000);
        lastTick = now;

        let backlog = received - played;
        if (backlog > MAX_BACKLOG) {
            played = received - TARGET_BACKLOG;
            backlog = TARGET_BACKLOG;
        }
        const lean = Math.max(0.5, Math.min(2, 1 + 0.5 * (backlog - TARGET_BACKLOG) / TARGET_BACKLOG));
        played = Math.min(received, played + dt * COLUMNS_PER_SECOND * lean);

        // Spectrum and waterfall: every frame play-out has reached, a waterfall row each, the spectrum of the last
        let latest = null;
        while (pendingFrames.length && pendingFrames[0].end <= played) {
            latest = pendingFrames.shift();
            noiseFloor(latest.points);
            drawWaterfall(latest.points);
        }
        if (latest) {
            stations = latest.stations;
            const present = new Set();
            let missing = false;
            for (const s of stations) {
                present.add(s.khz);
                if (!waves.has(s.khz) || !waves.get(s.khz).isConnected) missing = true;
            }
            if (missing) findWaves(); // a row was added since the last frame
            for (const khz of queues.keys()) if (!present.has(khz)) queues.delete(khz);
            lastPoints = latest.points;
            drawSpectrum(latest.points);
        }
        drawOverlay();

        // Waveforms: the whole columns play-out has passed since the last tick
        const n = Math.floor(played) - drawn;
        if (n > 0) {
            drawn += n;
            for (const [khz, q] of queues) {
                const canvas = waves.get(khz);
                if (canvas) drawWave(canvas, khz, q, n);
                q.head += n;
                if (q.head >= q.min.length) {
                    q.min = []; q.max = []; q.active = []; q.head = 0;
                } else if (q.head > 256) {
                    q.min = q.min.slice(q.head); q.max = q.max.slice(q.head); q.active = q.active.slice(q.head); q.head = 0;
                }
            }
        }

        if (played < received || pendingFrames.length) rafId = requestAnimationFrame(tick);
        else lastTick = null; // idle until the next frame
    }

    // ---- Audio ----

    function startAudio() {
        if (audio) {
            if (audio.context.state === 'suspended') audio.context.resume();
            return Promise.resolve(audio);
        }
        if (audioStarting) return audioStarting;
        audioStarting = (async function () {
            const context = new AudioContext({ sampleRate: 48000, latencyHint: 'interactive' });
            await context.audioWorklet.addModule('js/listeningPostWorklet.js');
            const mixer = new AudioWorkletNode(context, 'listening-post-mixer', { numberOfInputs: 0, outputChannelCount: [2] });
            mixer.connect(context.destination);

            const scheme = location.protocol === 'https:' ? 'wss://' : 'ws://';
            const socket = new WebSocket(scheme + location.host + '/listening-post/audio');
            socket.binaryType = 'arraybuffer';
            socket.onopen = () => {
                for (const khz of listening) socket.send('listen ' + khz);
            };
            socket.onmessage = (e) => {
                const khz = new DataView(e.data).getInt32(0, true);
                if (!listening.has(khz)) return;
                // Interleaved left, right
                const pcm = new Int16Array(e.data, 4);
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
                mixer.port.postMessage({ khz: khz, left: left, right: right }, [left.buffer, right.buffer]);
            };
            audio = { context: context, mixer: mixer, socket: socket, received: 0, peak: 0, difference: 0 };
            return audio;
        })();
        audioStarting.catch((err) => console.error('Listening Post audio failed to start', err)).finally(() => { audioStarting = null; });
        return audioStarting;
    }

    async function setListen(khz, on) {
        if (on) listening.add(khz); else listening.delete(khz);
        if (!on && !audio) return;
        const a = await startAudio();
        if (a.socket.readyState === WebSocket.OPEN) a.socket.send((on ? 'listen ' : 'mute ') + khz);
        if (!on) a.mixer.port.postMessage({ remove: khz });
    }

    function stopAudio() {
        listening = new Set();
        if (!audio) return;
        try { audio.socket.close(); } catch (e) { }
        try { audio.context.close(); } catch (e) { }
        audio = null;
    }

    // What is playing, for checking the page from the outside
    function audioState() {
        return audio
            ? { context: audio.context.state, sampleRate: audio.context.sampleRate, socket: audio.socket.readyState,
                received: audio.received, peak: audio.peak, difference: audio.difference, listening: Array.from(listening) }
            : { context: 'none', listening: Array.from(listening) };
    }

    function dispose() {
        for (const undo of cleanup) undo();
        cleanup = [];
        if (resizeObserver) resizeObserver.disconnect();
        resizeObserver = null;
        stopAudio();
        resetPacing();
        root = null;
        dotnet = null;
        waves = new Map();
    }

    // Small per-browser preferences (whether the Audio Library pane is open)
    function getPref(key) {
        try { return localStorage.getItem('listeningPost.' + key); } catch (e) { return null; }
    }

    function setPref(key, value) {
        try { localStorage.setItem('listeningPost.' + key, value); } catch (e) { }
    }

    return { getPref: getPref, setPref: setPref, setFavorites: setFavorites, init: init, frame: frame, setListen: setListen, stopAudio: stopAudio, audioState: audioState, dispose: dispose };
})();
