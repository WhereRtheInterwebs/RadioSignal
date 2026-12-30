// Sky Watch's scrubber: the bar under the map that goes back through the log (SkyWatchLog.cs). It draws how busy the
// sky was, and tells the page which moment to show (ReplaySeek), whether to play on from there (ReplayPlay) or to go
// back to live (GoLive). The page answers through skyWatch.frame, which passes on the moment on the map to at().
(function () {
    const MIN = 60000, HOUR = 60 * MIN, DAY = 24 * HOUR;
    const RANGES = [[15 * MIN, '15 min'], [HOUR, '1 hour'], [6 * HOUR, '6 hours'], [DAY, '24 hours'], [7 * DAY, '7 days'], [0, 'All']];
    const SPEEDS = [1, 2, 5, 10, 30, 60, 120];
    const TICKS = [MIN, 2 * MIN, 5 * MIN, 10 * MIN, 15 * MIN, 30 * MIN, HOUR, 2 * HOUR, 3 * HOUR, 6 * HOUR, 12 * HOUR, DAY, 2 * DAY, 7 * DAY, 14 * DAY, 30 * DAY];

    let root = null, dotNet = null, ui = {}, timer = 0, resizer = null;
    let clockOff = 0;           // the server's clock minus this browser's
    let span = HOUR;            // how much time the bar covers, 0 for everything
    let end = null;             // its right-hand end, or null to follow the present
    let data = null;            // the last Timeline answer
    let asked = 0, loadedAt = 0;
    let shown = null;           // the moment on the map, or null for live
    let playing = false, speed = 10;
    let dragging = false, resume = false, hoverX = null;
    let waitFor = null;         // { ms } asked for ('live' too) and not yet on the map: older frames are ignored till then
    let seekTimer = 0, seekNext = null, seekSent = 0;

    const now = () => Date.now() + clockOff;
    const call = (name, ...args) => dotNet ? dotNet.invokeMethodAsync(name, ...args).catch(() => { }) : Promise.resolve();
    const width = () => span || (data ? data.to - data.from : HOUR);
    const windowEnd = () => end ?? now();
    const windowStart = () => windowEnd() - width();
    const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));

    function dateText(ms) {
        const d = new Date(ms), today = new Date(now()).toDateString() === d.toDateString();
        const time = d.toLocaleTimeString();
        return today ? time : `${d.toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' })}, ${time}`;
    }
    // What a datetime-local input takes: local time, to the second
    function inputValue(ms) {
        const d = new Date(ms);
        return new Date(ms - d.getTimezoneOffset() * MIN).toISOString().slice(0, 19);
    }

    // ---- moving in time ---------------------------------------------------------------------------------------

    function seek(ms) {
        shown = clamp(ms, data?.first ?? 0, now());
        waitFor = { ms: shown, at: performance.now() };
        // The bar holds still while in the past, and moves only to keep the moment on it
        if (end == null) end = now();
        if (shown < windowStart() || shown > end) { end = Math.min(now(), shown + width() / 2); load(); }
        seekNext = shown;
        // At most a dozen a second while dragging; the last one always goes
        if (!seekTimer) seekTimer = setTimeout(sendSeek, Math.max(0, 80 - (performance.now() - seekSent)));
        update();
    }

    function sendSeek() {
        seekTimer = 0;
        if (seekNext == null) return;
        seekSent = performance.now();
        call('ReplaySeek', seekNext);
        seekNext = null;
    }

    function setPlaying(on) {
        playing = on;
        call('ReplayPlay', on, speed);
        update();
    }

    function live() {
        clearTimeout(seekTimer);
        seekTimer = 0; seekNext = null;
        shown = null; playing = false; end = null;
        waitFor = { ms: null, at: performance.now() };
        call('GoLive');
        load();
        update();
    }

    function play() {
        // Playing from live has nowhere to go: start a little way back
        if (shown == null) seek(Math.max(now() - 10 * MIN, windowStart()));
        setPlaying(!playing);
    }

    function page(direction) {
        const w = width();
        end = Math.min(now(), windowEnd() + direction * w / 2);
        if (data?.first != null) end = Math.max(end, Math.min(now(), data.first + w));
        if (now() - end < 1000 && shown == null) end = null;
        load();
        update();
    }

    function setRange(ms) {
        span = ms;
        try { localStorage.setItem('skyWatch.timelineSpan', String(ms)); } catch { }
        end = shown == null || !ms ? null : Math.min(now(), shown + ms / 2);
        load();
        update();
    }

    // ---- the log's outline ------------------------------------------------------------------------------------

    function load() {
        if (!dotNet) return;
        const mine = ++asked;
        loadedAt = performance.now();
        const slots = Math.max(60, Math.round((ui.canvas.clientWidth || 600) / 3));
        dotNet.invokeMethodAsync('Timeline', end, span, slots).then(r => {
            if (mine !== asked || !root) return;
            data = r;
            clockOff = r.now - Date.now();
            update();
        }).catch(() => { });
    }

    function draw() {
        const c = ui.canvas, w = c.clientWidth, h = c.clientHeight, dpr = window.devicePixelRatio || 1;
        if (!w || !h) return;
        if (c.width !== Math.round(w * dpr) || c.height !== Math.round(h * dpr)) { c.width = Math.round(w * dpr); c.height = Math.round(h * dpr); }
        const g = c.getContext('2d');
        g.setTransform(dpr, 0, 0, dpr, 0, 0);
        g.clearRect(0, 0, w, h);
        const from = windowStart(), to = windowEnd(), x = ms => (ms - from) / (to - from) * w;
        const base = h - 13;
        if (data) {
            const n = data.counts.length, slot = (data.to - data.from) / n, most = Math.max(5, ...data.counts);
            for (let i = 0; i < n; i++) {
                if (data.counts[i] < 0) continue;   // not receiving: left dark
                const x0 = x(data.from + i * slot), x1 = x(data.from + (i + 1) * slot);
                g.fillStyle = 'rgba(56, 189, 248, 0.12)';
                g.fillRect(x0, 0, x1 - x0 + 0.5, base);
                const bar = data.counts[i] / most * (base - 3);
                g.fillStyle = 'rgba(56, 189, 248, 0.6)';
                g.fillRect(x0, base - bar, Math.max(1, x1 - x0 - 0.5), bar);
            }
            g.fillStyle = '#ef4444';
            for (const i of data.emergencies) g.fillRect(x(data.from + i * slot), 0, Math.max(2, slot / (to - from) * w), 4);
        }
        // Round local times, as many as fit
        const step = TICKS.find(t => t / (to - from) * w >= 64) || TICKS[TICKS.length - 1];
        const zone = new Date(from).getTimezoneOffset() * MIN;
        g.font = '10px system-ui, sans-serif';
        g.textAlign = 'center';
        g.textBaseline = 'alphabetic';
        for (let t = Math.ceil((from - zone) / step) * step + zone; t <= to; t += step) {
            const d = new Date(t), at = x(t);
            const text = step >= DAY || (d.getHours() === 0 && d.getMinutes() === 0)
                ? d.toLocaleDateString(undefined, { month: 'short', day: 'numeric' })
                : d.toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
            g.fillStyle = '#334155';
            g.fillRect(at, 0, 1, base);
            if (at < 24 || at > w - 24) continue;
            g.fillStyle = '#94a3b8';
            g.fillText(text, at, h - 2);
        }
        const head = shown == null ? w - 1 : x(shown);
        if (head >= 0 && head <= w) {
            g.fillStyle = shown == null ? '#22c55e' : '#fbbf24';
            g.fillRect(clamp(head - 1, 0, w - 2), 0, 2, base);
            g.beginPath();
            g.arc(clamp(head, 5, w - 5), 5, 4.5, 0, 7);
            g.fill();
        }
    }

    function update() {
        if (!root) return;
        const replay = shown != null;
        root.classList.toggle('replay', replay);
        ui.live.setAttribute('aria-pressed', String(!replay));
        ui.live.title = replay ? 'Back to live' : 'Showing live traffic';
        ui.play.innerHTML = `<i class="bi ${playing ? 'bi-pause-fill' : 'bi-play-fill'}"></i>`;
        ui.play.title = playing ? 'Pause (Space)' : replay ? 'Play from here (Space)' : 'Replay the last 10 minutes';
        ui.play.setAttribute('aria-label', ui.play.title);
        const at = shown ?? now();
        if (document.activeElement !== ui.time) ui.time.value = inputValue(at);
        ui.later.disabled = end == null || now() - end < 1000;
        ui.earlier.disabled = !span || (data?.first != null && windowStart() <= data.first);
        const note = !data ? '' : data.error ? 'Log unavailable' : data.off ? 'Log is off' : data.simulated ? 'Simulated' : '';
        ui.note.textContent = note;
        ui.note.hidden = !note;
        ui.note.title = data?.error || (data?.off ? 'New traffic is not logged. Turn it on in Settings' : 'The log of simulated traffic, kept apart from real traffic');
        ui.track.setAttribute('aria-valuemin', String(Math.round(windowStart())));
        ui.track.setAttribute('aria-valuemax', String(Math.round(windowEnd())));
        ui.track.setAttribute('aria-valuenow', String(Math.round(at)));
        ui.track.setAttribute('aria-valuetext', replay ? dateText(at) : 'Live');
        draw();
        tip();
    }

    function tip() {
        const w = ui.canvas.clientWidth;
        ui.tip.hidden = hoverX == null;
        if (hoverX == null) return;
        const ms = windowStart() + hoverX / w * width();
        let what = '';
        if (data) {
            const n = data.counts.length, i = Math.floor((ms - data.from) / (data.to - data.from) * n);
            const c = data.counts[clamp(i, 0, n - 1)];
            what = c < 0 ? ' · not receiving' : ` · ${c} aircraft`;
            if (data.emergencies.includes(i)) what += ' · emergency';
        }
        ui.tip.textContent = dateText(ms) + what;
        const half = ui.tip.offsetWidth / 2;
        ui.tip.style.left = clamp(hoverX, half, Math.max(half, w - half)) + 'px';
    }

    // ---- input ------------------------------------------------------------------------------------------------

    function pointerX(e) {
        const r = ui.canvas.getBoundingClientRect();
        return clamp(e.clientX - r.left, 0, r.width);
    }
    const timeAt = x => windowStart() + x / Math.max(1, ui.canvas.clientWidth) * width();

    function onDown(e) {
        if (e.button !== 0) return;
        ui.track.setPointerCapture(e.pointerId);
        dragging = true;
        resume = playing;
        if (playing) setPlaying(false);
        hoverX = pointerX(e);
        seek(timeAt(hoverX));
    }
    function onMove(e) {
        hoverX = pointerX(e);
        if (dragging) seek(timeAt(hoverX)); else tip();
    }
    function onUp(e) {
        if (!dragging) return;
        dragging = false;
        if (e.pointerType !== 'mouse') hoverX = null;
        // Let go at the right-hand end of a bar that reaches the present: live
        const px = width() / Math.max(1, ui.canvas.clientWidth);
        if (now() - shown < Math.max(2000, 4 * px)) { live(); return; }
        if (resume) setPlaying(true);
        update();
    }

    function onKey(e) {
        const step = e.shiftKey ? MIN : 10000, from = shown ?? now();
        if (e.key === 'ArrowLeft' || e.key === 'ArrowDown') seek(from - step);
        else if (e.key === 'ArrowRight' || e.key === 'ArrowUp') { if (shown == null || from + step >= now()) live(); else seek(from + step); }
        else if (e.key === 'PageUp') seek(from - width() / 10);
        else if (e.key === 'PageDown') { if (shown == null || from + width() / 10 >= now()) live(); else seek(from + width() / 10); }
        else if (e.key === 'Home') seek(windowStart());
        else if (e.key === 'End') live();
        else if (e.key === ' ') play();
        else return;
        e.preventDefault();
    }

    function onTime() {
        const ms = new Date(ui.time.value).getTime();
        if (isNaN(ms)) return;
        if (ms >= now()) live(); else seek(ms);
    }

    function build() {
        const option = ([v, text], chosen) => `<option value="${v}"${v === chosen ? ' selected' : ''}>${text}</option>`;
        root.innerHTML = '<button type="button" class="sw-tl-btn sw-tl-live"><span class="sw-tl-dot"></span>Live</button>'
            + '<button type="button" class="sw-tl-btn sw-tl-play"></button>'
            + `<select class="sw-tl-speed" title="Replay speed" aria-label="Replay speed">${SPEEDS.map(s => option([s, s + '×'], speed)).join('')}</select>`
            + '<input type="datetime-local" step="1" class="sw-tl-time" title="The moment on the map. Change it to go there" aria-label="Moment on the map" />'
            + '<button type="button" class="sw-tl-btn sw-tl-earlier" title="Earlier" aria-label="Earlier">‹</button>'
            + '<div class="sw-tl-track" role="slider" tabindex="0" aria-label="Go back in time" title=""><canvas></canvas><div class="sw-tl-tip" hidden></div></div>'
            + '<button type="button" class="sw-tl-btn sw-tl-later" title="Later" aria-label="Later">›</button>'
            + `<select class="sw-tl-range" title="How much time the bar covers" aria-label="How much time the bar covers">${RANGES.map(r => option(r, span)).join('')}</select>`
            + '<span class="sw-tl-note" hidden></span>';
        const q = s => root.querySelector(s);
        ui = {
            live: q('.sw-tl-live'), play: q('.sw-tl-play'), speed: q('.sw-tl-speed'), time: q('.sw-tl-time'), earlier: q('.sw-tl-earlier'),
            later: q('.sw-tl-later'), track: q('.sw-tl-track'), canvas: q('canvas'), tip: q('.sw-tl-tip'), range: q('.sw-tl-range'), note: q('.sw-tl-note'),
        };
        ui.live.onclick = live;
        ui.play.onclick = play;
        ui.speed.onchange = () => { speed = Number(ui.speed.value); if (playing) setPlaying(true); };
        ui.range.onchange = () => setRange(Number(ui.range.value));
        ui.time.onchange = onTime;
        ui.earlier.onclick = () => page(-1);
        ui.later.onclick = () => page(1);
        ui.track.addEventListener('pointerdown', onDown);
        ui.track.addEventListener('pointermove', onMove);
        ui.track.addEventListener('pointerup', onUp);
        ui.track.addEventListener('pointercancel', onUp);
        ui.track.addEventListener('pointerleave', () => { if (!dragging) { hoverX = null; tip(); } });
        ui.track.addEventListener('keydown', onKey);
    }

    window.skyWatchTimeline = {
        init(el, dotNetRef) {
            this.dispose();
            root = el; dotNet = dotNetRef;
            const saved = Number(localStorage.getItem('skyWatch.timelineSpan') ?? HOUR);
            span = RANGES.some(r => r[0] === saved) ? saved : HOUR;
            build();
            resizer = new ResizeObserver(draw);
            resizer.observe(ui.canvas);
            load();
            timer = setInterval(() => {
                // The present moves on; its newest minutes are asked for again now and then
                if (performance.now() - loadedAt > 10000 && !dragging) load();
                else if (shown == null) update();
            }, 1000);
        },

        /** The moment now on the map, or null for live. */
        at(ms) {
            if (!root || dragging) return;
            if (waitFor) {
                const there = waitFor.ms == null ? ms == null : ms != null && ms >= waitFor.ms;
                if (!there && performance.now() - waitFor.at < 1500) return;
                waitFor = null;
            }
            if (ms == null) {
                if (shown == null) return;
                // Playing caught up with the present
                shown = null; playing = false; end = null;
                load();
            } else {
                shown = ms;
                if (end == null) end = now();
                if (shown > end || shown < windowStart()) { end = Math.min(now(), shown + width() * 0.9); load(); }
            }
            update();
        },

        /** Asks for the log's outline again. */
        refresh() { if (root) load(); },

        /** For tests and debugging. */
        state() { return { shown, playing, speed, span, end, data }; },

        dispose() {
            clearInterval(timer);
            clearTimeout(seekTimer);
            if (resizer) resizer.disconnect();
            if (root) root.innerHTML = '';
            root = dotNet = data = shown = end = resizer = waitFor = seekNext = hoverX = null;
            timer = seekTimer = 0; playing = dragging = resume = false; ui = {}; asked++;
        },
    };
})();
