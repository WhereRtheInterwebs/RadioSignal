// The Audio Library player in Listening Post: plays a recording, draws its waveform (an overview of all of it and
// a zoomable detail view that follows the playhead), and lets it be scrubbed, selected, looped, bookmarked and cut.
//
// Playback streams the MP3 a piece at a time through Media Source Extensions instead of handing the file to an
// <audio> element: recordings are constant bit rate (every frame the same size), so any time maps to a byte offset
// and the player fetches just the frames it needs. That keeps hours-long files cheap, and lets a recording that is
// still being made keep playing as it grows instead of stopping where the file ended when it was opened.
//
// The sound goes through Web Audio: the player's own volume and mute, then the Listening Post master volume and
// mute (listeningPost.js), to the output device the page plays to; the player's level drives its meter and joins
// the master meter.
window.audioLibraryPlayer = (function () {
    'use strict';

    const COLUMNS_PER_SECOND = 100;     // peaks columns a second (RecordingPeaks.cs)
    const PEAKS_HEADER = 16;
    const AHEAD_SECONDS = 30;           // audio fetched ahead of the playhead
    const KEEP_BEHIND_SECONDS = 60;     // audio kept behind it before it is let go
    const LIVE_SECONDS = 3;             // this close to what is being recorded counts as live (and a fast speed drops to 1×)
    const CHUNK_FRAMES = 400;           // frames a fetch (about 10 s at 48 kHz)
    const DEFAULT_SPAN = 180;           // the detail view's width at first: three minutes
    const MIN_SPAN = 1, FOLLOW_AT = 0.25;
    const SILENCE_LEVEL = 0.02;         // below about −34 dBFS for SILENCE_SECONDS is silence
    const SILENCE_SECONDS = 2;
    const METER_FLOOR_DB = -42, METER_FALL_DB_PER_S = 24;
    const SPECTRO_TILE = 512;           // columns a spectrogram tile
    const SPECTRO_RATES = [100, 50, 20, 10, 5, 2, 1, 0.5];
    const SPECTRO_MAX_SPAN = 1800;      // wider than this, the spectrogram asks to be zoomed in
    const PREF = 'listeningPost.player.';

    let root = null, dotnet = null;
    let cleanup = [];
    let el = {};
    let audio = null;                   // the one <audio> element, routed through Web Audio once played
    let graph = null;                   // { ctx, gain, left, right, buf }
    let rec = null;                     // the loaded recording (see load)
    let stream = null;                  // the Media Source feeding audio
    let peaks = null;                   // { data: Int8Array, n, levels: [{ data, n }] }
    let silences = [];                  // [{ a, b }] in seconds
    let silenceScan = { at: 0, runStart: -1 };
    let events = [];                    // [{ t, e, v }]
    let view = { start: 0, span: DEFAULT_SPAN };
    let follow = true;
    let sel = null;                     // { a, b } seconds, a < b
    let stopAtSelEnd = false;
    let loop = false, skipSilence = false, spectro = false;
    let volume = 80, muted = false;
    let meter = { left: METER_FLOOR_DB, right: METER_FLOOR_DB };
    let drag = null, hoverX = -1;
    let rafId = 0, lastFrame = null;
    let statusTimer = 0, peaksBusy = false;
    let overviewCache = null;           // { canvas, n, w, h }
    let tiles = new Map();              // spectrogram tiles by "cps:index"
    let unsubscribeMaster = null;
    let lastSavedPosition = 0;

    // ---- Preferences ----

    function getPref(key, fallback) {
        try { const v = localStorage.getItem(PREF + key); return v === null ? fallback : v; } catch (e) { return fallback; }
    }

    function setPref(key, value) {
        try { localStorage.setItem(PREF + key, String(value)); } catch (e) { }
    }

    function positions() {
        try { return JSON.parse(localStorage.getItem(PREF + 'positions') || '{}') || {}; } catch (e) { return {}; }
    }

    /** Remembers where a recording was left, so it opens there next time (the 50 most recent). */
    function savePosition(force) {
        if (!rec || !audio) return;
        const now = performance.now();
        if (!force && now - lastSavedPosition < 2000) return;
        lastSavedPosition = now;
        const all = positions();
        delete all[rec.name];
        all[rec.name] = Math.round(audio.currentTime * 10) / 10;
        const names = Object.keys(all);
        for (const n of names.slice(0, Math.max(0, names.length - 50))) delete all[n];
        try { localStorage.setItem(PREF + 'positions', JSON.stringify(all)); } catch (e) { }
    }

    // ---- Formatting ----

    function clock(t, tenths) {
        if (!isFinite(t) || t < 0) t = 0;
        const total = Math.floor(t);
        const h = Math.floor(total / 3600), m = Math.floor(total / 60) % 60, s = total % 60;
        let text = h > 0 ? h + ':' + String(m).padStart(2, '0') + ':' + String(s).padStart(2, '0') : m + ':' + String(s).padStart(2, '0');
        if (tenths) text += '.' + Math.floor((t - total) * 10);
        return text;
    }

    // ---- Set-up ----

    function init(rootElement, dotnetRef) {
        dispose();
        root = rootElement;
        dotnet = dotnetRef;
        for (const node of root.querySelectorAll('[data-role]')) el[node.dataset.role] = node;

        volume = Math.max(0, Math.min(100, parseInt(getPref('volume', '80'), 10) || 0));
        muted = getPref('muted', '0') === '1';
        follow = getPref('follow', '1') === '1';
        skipSilence = getPref('skipSilence', '0') === '1';
        spectro = getPref('spectro', '0') === '1';
        if (el.volume) el.volume.value = volume;

        audio = new Audio();
        audio.preload = 'auto';
        audio.crossOrigin = 'anonymous';
        const on = (target, type, fn, opts) => { target.addEventListener(type, fn, opts); cleanup.push(() => target.removeEventListener(type, fn, opts)); };
        on(audio, 'seeking', onSeeking);
        on(audio, 'play', () => { stopAtSelEnd = stopAtSelEnd && !!sel; showState(); });
        on(audio, 'pause', () => { savePosition(true); showState(); });
        on(audio, 'ended', showState);
        on(audio, 'waiting', showState);
        on(audio, 'playing', showState);
        on(audio, 'timeupdate', () => { enforce(); if (stream) pump(stream); savePosition(false); showNow(audio.currentTime); applyNoise(); });
        on(audio, 'seeked', applyNoise);
        on(audio, 'error', () => console.warn('Audio Library player: the audio element failed', audio.error));

        on(root, 'click', onClick);
        on(root, 'input', onInput);
        on(root, 'change', onInput);
        on(document, 'keydown', onKey);
        initDetailsSplitter(on);
        for (const canvas of [el.overview, el.detail]) {
            if (!canvas) continue;
            on(canvas, 'pointerdown', onPointerDown);
            on(canvas, 'pointermove', onPointerMove);
            on(canvas, 'pointerup', onPointerUp);
            on(canvas, 'pointercancel', onPointerUp);
            on(canvas, 'pointerleave', () => { hoverX = -1; dirty(); });
        }
        if (el.detail) on(el.detail, 'wheel', onWheel, { passive: false });

        const resize = new ResizeObserver(() => { sizeCanvases(); dirty(); });
        for (const canvas of [el.overview, el.detail]) if (canvas) resize.observe(canvas);
        cleanup.push(() => resize.disconnect());

        if (window.listeningPost && window.listeningPost.onMaster) {
            unsubscribeMaster = window.listeningPost.onMaster(() => { applyGain(); applyOutput(); });
        }
        sizeCanvases();
        showState();
        showToggles();
        applyNoise();
        loopFrame();
    }

    function sizeCanvases() {
        const dpr = window.devicePixelRatio || 1;
        for (const canvas of [el.overview, el.detail]) {
            if (!canvas) continue;
            const w = Math.max(1, Math.round(canvas.clientWidth * dpr)), h = Math.max(1, Math.round(canvas.clientHeight * dpr));
            if (canvas.width !== w || canvas.height !== h) {
                canvas.width = w;
                canvas.height = h;
                if (canvas === el.overview) overviewCache = null;
            }
        }
    }

    // ---- Loading a recording ----

    /**
     * Loads a recording without playing it (unless play is true). info: { name, url, statusUrl, peaksUrl, wavUrl,
     * spectrogramUrl, tagBytes, frameBytes, samplesPerFrame, sampleRate, size, live, stereo, events }.
     */
    async function load(info, play) {
        if (!root) return;
        if (rec && rec.name === info.name) {
            setEvents(info.events);
            if (play) await playPause(true);
            return;
        }
        unload(true);
        rec = {
            name: info.name, url: info.url, statusUrl: info.statusUrl, peaksUrl: info.peaksUrl, wavUrl: info.wavUrl,
            spectrogramUrl: info.spectrogramUrl, tagBytes: info.tagBytes, frameBytes: info.frameBytes,
            frameSec: info.samplesPerFrame && info.sampleRate ? info.samplesPerFrame / info.sampleRate : 0,
            live: !!info.live, stereo: !!info.stereo, frames: 0, constant: !!(info.frameBytes && info.samplesPerFrame),
        };
        rec.frames = rec.constant ? Math.max(0, Math.floor((info.size - rec.tagBytes) / rec.frameBytes)) : 0;
        // Another recording: its own noise setting, and the remover forgets the noise it learned
        const own = info.playbackNoise;
        noiseOverride = own ? { on: !!own.on, engine: own.engine === 'voice' || own.engine === 'ai' ? own.engine : 'music', strength: Math.max(0, Math.min(100, own.strength | 0)) } : null;
        noiseSent = '';
        fmNoiseSent = '';
        if (graph && graph.noise) graph.noise.port.postMessage({ reset: true });
        setEvents(info.events);
        const resume = positions()[rec.name];
        const start = typeof resume === 'number' && resume < duration() - 1 ? resume : 0;
        view = { start: 0, span: Math.max(MIN_SPAN, Math.min(DEFAULT_SPAN, Math.max(10, duration()))) };
        follow = getPref('follow', '1') === '1';
        if (start > view.span * (1 - FOLLOW_AT)) view.start = Math.max(0, start - view.span * FOLLOW_AT);
        root.dataset.loaded = '1';

        if (rec.constant && window.MediaSource && MediaSource.isTypeSupported('audio/mpeg')) {
            openStream(start);
        } else {
            // Not laid out in equal frames: the browser plays the file as it is (no following a growing file)
            audio.src = rec.url;
            audio.currentTime = start;
        }
        audio.playbackRate = parseFloat(el.rate ? el.rate.value : '1') || 1;
        loadPeaks();
        if (rec.live) statusTimer = setInterval(pollStatus, 1000);
        showState();
        showToggles();
        dirty();
        if (play) await playPause(true);
    }

    /** Empties the player (keepState: about to load another). */
    function unload(keepState) {
        savePosition(true);
        clearInterval(statusTimer);
        statusTimer = 0;
        closeStream();
        if (audio) {
            audio.pause();
            audio.removeAttribute('src');
            try { audio.load(); } catch (e) { }
        }
        rec = null;
        noiseOverride = null;
        clearTimeout(noiseSaveTimer);
        peaks = null;
        silences = [];
        silenceScan = { at: 0, runStart: -1 };
        events = [];
        signal = [];
        fmNoiseLog = [];
        sel = null;
        stopAtSelEnd = false;
        overviewCache = null;
        tiles = new Map();
        if (root && !keepState) {
            delete root.dataset.loaded;
            delete root.dataset.sel;
            setText('message', '');
        }
        showState();
        dirty();
    }

    /** Replaces the markers (the recording's event log: [{ t, e, v }]). */
    function setEvents(list) {
        const all = (list || []).slice().sort((x, y) => x.t - y.t);
        // Reception samples ("snr;bad-block share;locked") make the strip under the waveform, not markers
        signal = [];
        for (const e of all) {
            if (e.e !== 'signal' || !e.v) continue;
            const p = e.v.split(';');
            signal.push({ t: e.t, snr: parseFloat(p[0]), bler: parseFloat(p[1]), locked: p[2] === '1' });
        }
        fmNoiseLog = all.filter((e) => e.e === 'fmNoise').map(parseFmNoise).filter((n) => n);
        events = all.filter((e) => e.e !== 'signal' && e.e !== 'fmNoise');
        nowIndex = -2;
        dirty();
        applyNoise();
    }

    let signal = [];                    // [{ t, snr, bler, locked }]

    /** The reception sample in force at time t (the last at or before it), or null. */
    function signalAt(t) {
        let lo = 0, hi = signal.length - 1, found = null;
        while (lo <= hi) {
            const mid = (lo + hi) >> 1;
            if (signal[mid].t <= t) { found = signal[mid]; lo = mid + 1; } else hi = mid - 1;
        }
        return found;
    }

    function snrColor(snr) {
        // Red at 8 dB and below, through amber, to green at 30 dB and above (the stereo blend's range)
        const f = Math.max(0, Math.min(1, (snr - 8) / 22));
        return 'hsl(' + Math.round(f * 125) + ', 70%, 45%)';
    }

    function rdsColor(s) {
        if (!s.locked) return '#334155';
        return s.bler < 0.05 ? '#22c55e' : s.bler < 0.25 ? '#f59e0b' : '#ef4444';
    }

    /**
     * The reception strip along the bottom of the detail view: SNR as a colour band, RDS block errors as a thin
     * line above it (grey where RDS is not locked).
     */
    function drawSignal(ctx, w, h, t0, t1) {
        if (!signal.length) return;
        const dpr = window.devicePixelRatio || 1;
        const band = Math.round(4 * dpr), line = Math.max(1, Math.round(2 * dpr));
        const span = t1 - t0, d = duration();
        let x = 0;
        while (x < w) {
            const t = t0 + x / w * span;
            if (t > d) break;
            const s = signalAt(t);
            const next = s ? signal[signal.indexOf(s) + 1] : signal[0];
            const until = Math.min(d, next ? next.t : d, t1);
            const x1 = Math.max(x + 1, Math.ceil((until - t0) / span * w));
            if (s) {
                ctx.fillStyle = snrColor(s.snr);
                ctx.fillRect(x, h - band, x1 - x, band);
                ctx.fillStyle = rdsColor(s);
                ctx.fillRect(x, h - band - line, x1 - x, line);
            }
            x = x1;
        }
    }

    function duration() {
        if (!rec) return 0;
        if (rec.constant) return rec.frames * rec.frameSec;
        return isFinite(audio.duration) ? audio.duration : 0;
    }

    // ---- Streaming (Media Source Extensions) ----

    function openStream(at) {
        closeStream();
        const s = { ms: new MediaSource(), sb: null, next: 0, token: 0, ctrl: null, fetching: false, moving: false, ended: false, pendingSeek: null, url: null, retry: 0 };
        stream = s;
        s.url = URL.createObjectURL(s.ms);
        s.ms.addEventListener('sourceopen', () => {
            if (stream !== s) return;
            try {
                s.sb = s.ms.addSourceBuffer('audio/mpeg');
                try { s.sb.mode = 'sequence'; } catch (e) { }
            } catch (e) {
                console.error('Audio Library player: no MP3 source buffer', e);
                return;
            }
            s.sb.addEventListener('updateend', () => onUpdateEnd(s));
            setDuration(s);
            reposition(s, at);
        }, { once: true });
        audio.src = s.url;
    }

    function closeStream() {
        const s = stream;
        stream = null;
        if (!s) return;
        s.token++;
        if (s.ctrl) try { s.ctrl.abort(); } catch (e) { }
        if (s.url) URL.revokeObjectURL(s.url);
    }

    function idle(s) {
        return s.sb && s.sb.updating ? new Promise((resolve) => s.sb.addEventListener('updateend', resolve, { once: true })) : Promise.resolve();
    }

    function setDuration(s) {
        if (!s.sb || s.sb.updating || s.ms.readyState !== 'open') return;
        const d = duration();
        const end = s.sb.buffered.length ? s.sb.buffered.end(s.sb.buffered.length - 1) : 0;
        if (d > 0 && (!isFinite(s.ms.duration) || d > s.ms.duration) && d >= end) {
            try { s.ms.duration = d; } catch (e) { }
        }
    }

    function bufferedAround(t) {
        const b = audio.buffered;
        for (let i = 0; i < b.length; i++) if (t >= b.start(i) - 0.05 && t <= b.end(i)) return { start: b.start(i), end: b.end(i) };
        return null;
    }

    /**
     * Starts the stream over from time t: drops what is buffered and fetches from the frame before t. Nothing else
     * may fetch or append until it is done (s.moving): the buffer's updateend after the remove would otherwise start
     * a fetch from where the old stretch ended, and those bytes would be appended at the new time, so for a chunk
     * (about 10 s) the player would sound one place while showing another.
     */
    async function reposition(s, t) {
        const token = ++s.token;
        s.moving = true;
        if (s.ctrl) try { s.ctrl.abort(); } catch (e) { }
        s.ctrl = null;
        s.fetching = false;
        await idle(s);
        if (token !== s.token || stream !== s || !s.sb) return;
        try { if (s.ms.readyState === 'open') s.sb.abort(); } catch (e) { }
        if (s.sb.buffered.length) {
            try { s.sb.remove(0, Infinity); } catch (e) { }
            await idle(s);
            if (token !== s.token || stream !== s) return;
        }
        // One frame early: an MP3 frame may lean on bits from the one before it
        const frame = Math.max(0, Math.floor(t / rec.frameSec) - 1);
        try { s.sb.timestampOffset = frame * rec.frameSec; } catch (e) { }
        s.next = frame;
        s.ended = false;
        s.pendingSeek = t;
        s.moving = false;
        pump(s);
    }

    function onSeeking() {
        const s = stream;
        if (!s || !s.sb) return;
        const t = audio.currentTime;
        if (s.pendingSeek !== null && Math.abs(t - s.pendingSeek) < 0.01) return;
        if (!bufferedAround(t)) reposition(s, t);
        dirty();
    }

    async function pump(s) {
        if (stream !== s || !s.sb || s.moving || s.fetching || s.sb.updating || !rec) return;
        const now = s.pendingSeek !== null ? s.pendingSeek : audio.currentTime;
        const around = bufferedAround(now);
        if (around && around.end - now > AHEAD_SECONDS) return;
        if (s.next >= rec.frames) {
            if (!rec.live && !s.ended && s.ms.readyState === 'open') {
                s.ended = true;
                try { s.ms.endOfStream(); } catch (e) { }
            }
            return;
        }
        const count = Math.min(rec.frames - s.next, CHUNK_FRAMES);
        const from = rec.tagBytes + s.next * rec.frameBytes;
        const token = s.token;
        s.fetching = true;
        s.ctrl = new AbortController();
        let data;
        try {
            const response = await fetch(rec.url, { headers: { Range: 'bytes=' + from + '-' + (from + count * rec.frameBytes - 1) }, signal: s.ctrl.signal, cache: 'no-store' });
            if (response.status !== 206) throw new Error('HTTP ' + response.status);
            data = await response.arrayBuffer();
        } catch (e) {
            s.fetching = false;
            if (e.name !== 'AbortError' && stream === s) {
                console.warn('Audio Library player: fetch failed', e);
                setTimeout(() => pump(s), Math.min(5000, 500 * ++s.retry));
            }
            return;
        }
        s.fetching = false;
        s.retry = 0;
        if (stream !== s || token !== s.token) return;
        const whole = Math.floor(data.byteLength / rec.frameBytes);
        if (whole <= 0) return;
        s.next += whole;
        await idle(s);
        if (stream !== s || token !== s.token) return;
        try {
            s.sb.appendBuffer(whole * rec.frameBytes === data.byteLength ? data : data.slice(0, whole * rec.frameBytes));
        } catch (e) {
            // Full (QuotaExceededError): let go of what was played and come back for these frames
            s.next -= whole;
            const t = audio.currentTime;
            if (!s.sb.updating && t > 10) try { s.sb.remove(0, t - 5); } catch (e2) { }
        }
    }

    function onUpdateEnd(s) {
        // While starting over, reposition carries on from here itself
        if (stream !== s || s.moving) return;
        if (s.pendingSeek !== null && s.sb.buffered.length && audio.readyState >= 1) {
            const t = s.pendingSeek;
            s.pendingSeek = null;
            if (Math.abs(audio.currentTime - t) > 0.01) audio.currentTime = t;
        }
        // Let go of audio long played, so hours of listening do not pile up in memory
        const t = audio.currentTime;
        if (!s.sb.updating && s.sb.buffered.length && s.sb.buffered.start(0) < t - KEEP_BEHIND_SECONDS) {
            try { s.sb.remove(0, t - KEEP_BEHIND_SECONDS / 2); return; } catch (e) { }
        }
        setDuration(s);
        pump(s);
    }

    // ---- Following a recording that is still being made ----

    async function pollStatus() {
        if (!rec) return;
        const r = rec;
        let status;
        try {
            const response = await fetch(r.statusUrl, { cache: 'no-store' });
            if (!response.ok) return;
            status = await response.json();
        } catch (e) { return; }
        if (rec !== r) return;
        if (status.tagBytes !== r.tagBytes) {
            // The finished tag outgrew its space and the file was rewritten: the audio moved
            r.tagBytes = status.tagBytes;
            if (stream) openStream(audio.currentTime);
        }
        r.frames = Math.max(r.frames, Math.floor((status.size - r.tagBytes) / r.frameBytes));
        if (!status.live) {
            r.live = false;
            clearInterval(statusTimer);
            statusTimer = 0;
        }
        if (stream) { setDuration(stream); pump(stream); }
        loadPeaks();
        showState();
        dirty();
    }

    // ---- The waveform ----

    async function loadPeaks() {
        if (!rec || peaksBusy) return;
        const r = rec;
        peaksBusy = true;
        try {
            const have = peaks ? PEAKS_HEADER + peaks.n * 4 : 0;
            if (!peaks) setText('message', 'Building waveform…');
            const response = await fetch(r.peaksUrl, { cache: 'no-store', headers: have ? { Range: 'bytes=' + have + '-' } : {} });
            if (rec !== r) return;
            if (response.status === 416) return; // nothing new yet
            if (!response.ok) {
                if (!peaks) setText('message', r.live ? 'Waveform appears as it records' : 'No waveform for this recording');
                return;
            }
            const bytes = new Int8Array(await response.arrayBuffer());
            if (rec !== r) return;
            appendPeaks(have ? bytes : bytes.subarray(PEAKS_HEADER));
            setText('message', '');
        } catch (e) {
            console.warn('Audio Library player: no waveform', e);
        } finally {
            peaksBusy = false;
        }
    }

    function appendPeaks(bytes) {
        const add = Math.floor(bytes.length / 4);
        if (add <= 0) return;
        if (!peaks) peaks = { data: new Int8Array(Math.max(4096, add * 4 * 2)), n: 0, levels: [] };
        if ((peaks.n + add) * 4 > peaks.data.length) {
            const bigger = new Int8Array(Math.max(peaks.data.length * 2, (peaks.n + add) * 4 * 2));
            bigger.set(peaks.data.subarray(0, peaks.n * 4));
            peaks.data = bigger;
        }
        peaks.data.set(bytes.subarray(0, add * 4), peaks.n * 4);
        const from = peaks.n;
        peaks.n += add;
        buildLevels(from);
        scanSilence();
        overviewCache = null;
        dirty();
    }

    /** Summaries of the peaks 8, 64, 512… columns to one, so any zoom draws from about one column a pixel. */
    function buildLevels(changedFrom) {
        let below = { data: peaks.data, n: peaks.n }, from = changedFrom;
        for (let k = 0; below.n > 1; k++) {
            const n = Math.ceil(below.n / 8);
            let level = peaks.levels[k];
            if (!level || level.data.length < n * 4) {
                const data = new Int8Array(Math.max(256, n * 4 * 2));
                if (level) data.set(level.data.subarray(0, level.n * 4));
                level = peaks.levels[k] = { data: data, n: level ? level.n : 0 };
            }
            const start = Math.floor(from / 8);
            for (let i = start; i < n; i++) {
                let a = 127, b = -127, c = 127, d = -127;
                for (let j = i * 8; j < Math.min(below.n, i * 8 + 8); j++) {
                    const p = j * 4;
                    if (below.data[p] < a) a = below.data[p];
                    if (below.data[p + 1] > b) b = below.data[p + 1];
                    if (below.data[p + 2] < c) c = below.data[p + 2];
                    if (below.data[p + 3] > d) d = below.data[p + 3];
                }
                const q = i * 4;
                level.data[q] = a; level.data[q + 1] = b; level.data[q + 2] = c; level.data[q + 3] = d;
            }
            level.n = n;
            below = level;
            from = start;
        }
        peaks.levels.length = Math.min(peaks.levels.length, Math.max(0, Math.ceil(Math.log(Math.max(1, peaks.n)) / Math.log(8))));
    }

    const aggOut = [0, 0, 0, 0];

    /** The extremes of columns [c0, c1) (fractional): left min, left max, right min, right max, ±1. Null where there are none. */
    function aggregate(c0, c1) {
        if (!peaks || c1 <= 0 || c0 >= peaks.n) return null;
        let source = { data: peaks.data, n: peaks.n }, scale = 1;
        for (const level of peaks.levels) {
            if ((c1 - c0) / (scale * 8) < 2) break;
            source = level;
            scale *= 8;
        }
        let i0 = Math.max(0, Math.floor(c0 / scale)), i1 = Math.min(source.n, Math.max(i0 + 1, Math.ceil(c1 / scale)));
        let a = 127, b = -127, c = 127, d = -127;
        for (let i = i0; i < i1; i++) {
            const p = i * 4, x = source.data;
            if (x[p] < a) a = x[p];
            if (x[p + 1] > b) b = x[p + 1];
            if (x[p + 2] < c) c = x[p + 2];
            if (x[p + 3] > d) d = x[p + 3];
        }
        if (i1 <= i0) return null;
        aggOut[0] = a / 127; aggOut[1] = b / 127; aggOut[2] = c / 127; aggOut[3] = d / 127;
        return aggOut;
    }

    /** Finds stretches of silence in the peaks (for shading and Skip silence), carrying on from where it got to. */
    function scanSilence() {
        const limit = Math.round(SILENCE_LEVEL * 127), need = SILENCE_SECONDS * COLUMNS_PER_SECOND;
        const x = peaks.data;
        let run = silenceScan.runStart;
        for (let i = silenceScan.at; i < peaks.n; i++) {
            const p = i * 4;
            const quiet = -x[p] <= limit && x[p + 1] <= limit && -x[p + 2] <= limit && x[p + 3] <= limit;
            if (quiet) { if (run < 0) run = i; continue; }
            if (run >= 0 && i - run >= need) silences.push({ a: run / COLUMNS_PER_SECOND, b: i / COLUMNS_PER_SECOND });
            run = -1;
        }
        silenceScan = { at: peaks.n, runStart: run };
    }

    function openSilence() {
        const s = silenceScan;
        return s.runStart >= 0 && peaks && peaks.n - s.runStart >= SILENCE_SECONDS * COLUMNS_PER_SECOND
            ? { a: s.runStart / COLUMNS_PER_SECOND, b: peaks.n / COLUMNS_PER_SECOND } : null;
    }

    // ---- Drawing ----

    let needsDraw = true;
    function dirty() { needsDraw = true; }

    const COLORS = {
        bg: '#0b1220', grid: 'rgba(148, 163, 184, 0.12)', text: '#64748b',
        wave: '#38bdf8', waveRight: '#7dd3fc', played: '#fbbf24', playedRight: '#fcd34d',
        silence: 'rgba(100, 116, 139, 0.16)', sel: 'rgba(56, 189, 248, 0.18)', selEdge: '#38bdf8',
        playhead: '#f8fafc', live: '#ef4444', view: 'rgba(251, 191, 36, 0.14)', viewEdge: 'rgba(251, 191, 36, 0.7)',
        bookmark: '#fbbf24', text2: '#a78bfa', air: '#ef4444',
    };

    function markerColor(e) {
        if (e === 'bookmark') return COLORS.bookmark;
        if (e === 'offAir' || e === 'onAir') return COLORS.air;
        if (e === 'radioText' || e === 'name' || e === 'programType' || e === 'callSign' || e === 'rtPlus') return COLORS.text2;
        if (e === 'ta') return '#fb923c';
        return null;
    }

    function drawWave(ctx, x0, w, h, tFrom, tTo, colorOf) {
        const secPerPx = (tTo - tFrom) / w;
        const stereo = rec && rec.stereo;
        for (let x = x0; x < x0 + w; x++) {
            const t0 = tFrom + (x - x0) * secPerPx;
            const v = aggregate(t0 * COLUMNS_PER_SECOND, (t0 + secPerPx) * COLUMNS_PER_SECOND);
            if (!v) continue;
            const [left, right] = colorOf(t0);
            if (stereo) {
                const q = h / 4;
                ctx.fillStyle = left;
                ctx.fillRect(x, q - v[1] * (q - 0.5), 1, Math.max(1, (v[1] - v[0]) * (q - 0.5)));
                ctx.fillStyle = right;
                ctx.fillRect(x, 3 * q - v[3] * (q - 0.5), 1, Math.max(1, (v[3] - v[2]) * (q - 0.5)));
            } else {
                const lo = (v[0] + v[2]) / 2, hi = (v[1] + v[3]) / 2;
                ctx.fillStyle = left;
                ctx.fillRect(x, h / 2 - hi * h / 2, 1, Math.max(1, (hi - lo) * h / 2));
            }
        }
    }

    function drawOverview() {
        const canvas = el.overview;
        if (!canvas) return;
        const ctx = canvas.getContext('2d');
        const w = canvas.width, h = canvas.height;
        const d = duration();
        // The waveform of the whole recording changes only when the peaks do: drawn once, then copied
        if (!overviewCache || overviewCache.n !== (peaks ? peaks.n : 0) || overviewCache.w !== w || overviewCache.h !== h || overviewCache.d !== d) {
            const off = overviewCache && overviewCache.w === w && overviewCache.h === h ? overviewCache.canvas : document.createElement('canvas');
            off.width = w; off.height = h;
            const o = off.getContext('2d');
            o.fillStyle = COLORS.bg;
            o.fillRect(0, 0, w, h);
            if (rec && d > 0) {
                o.fillStyle = COLORS.silence;
                for (const s of silences) o.fillRect(s.a / d * w, 0, Math.max(1, (s.b - s.a) / d * w), h);
                drawWave(o, 0, w, h, 0, d, () => ['#475569', '#64748b']);
            }
            overviewCache = { canvas: off, n: peaks ? peaks.n : 0, w: w, h: h, d: d };
        }
        ctx.drawImage(overviewCache.canvas, 0, 0);
        if (!rec || d <= 0) return;
        const x = (t) => t / d * w;
        if (sel) {
            ctx.fillStyle = COLORS.sel;
            ctx.fillRect(x(sel.a), 0, Math.max(1, x(sel.b) - x(sel.a)), h);
        }
        for (const m of events) {
            if (m.e !== 'bookmark' && m.e !== 'offAir') continue;
            ctx.fillStyle = markerColor(m.e);
            ctx.fillRect(Math.round(x(m.t)), 0, 1, h);
        }
        // The stretch shown in the detail view
        ctx.fillStyle = COLORS.view;
        const vx = x(view.start), vw = Math.max(2, view.span / d * w);
        ctx.fillRect(vx, 0, vw, h);
        ctx.strokeStyle = COLORS.viewEdge;
        ctx.lineWidth = 1;
        ctx.strokeRect(Math.round(vx) + 0.5, 0.5, Math.round(vw) - 1, h - 1);
        ctx.fillStyle = COLORS.playhead;
        ctx.fillRect(Math.round(x(audio.currentTime)), 0, Math.max(1, Math.round(window.devicePixelRatio || 1)), h);
    }

    function niceStep(secPerPx) {
        const steps = [0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200];
        for (const s of steps) if (s / secPerPx >= 70 * (window.devicePixelRatio || 1)) return s;
        return 14400;
    }

    function drawDetail() {
        const canvas = el.detail;
        if (!canvas) return;
        const ctx = canvas.getContext('2d');
        const w = canvas.width, h = canvas.height;
        const dpr = window.devicePixelRatio || 1;
        ctx.fillStyle = COLORS.bg;
        ctx.fillRect(0, 0, w, h);
        if (!rec) return;
        const t0 = view.start, t1 = view.start + view.span, d = duration();
        const x = (t) => (t - t0) / view.span * w;
        const secPerPx = view.span / w;

        // Grid and time labels
        const step = niceStep(secPerPx);
        ctx.fillStyle = COLORS.grid;
        ctx.font = (10 * dpr) + 'px Segoe UI, sans-serif';
        for (let t = Math.ceil(t0 / step) * step; t < t1; t += step) {
            const gx = Math.round(x(t));
            ctx.fillStyle = COLORS.grid;
            ctx.fillRect(gx, 0, 1, h);
            ctx.fillStyle = COLORS.text;
            ctx.fillText(clock(t, step < 1), gx + 3 * dpr, 10 * dpr);
        }

        const tilesShown = spectro && drawSpectrogram(ctx, w, h, t0, t1);
        if (!tilesShown) {
            ctx.fillStyle = COLORS.silence;
            for (const s of silences) if (s.b > t0 && s.a < t1) ctx.fillRect(x(s.a), 0, (s.b - s.a) / secPerPx, h);
            const open = openSilence();
            if (open && open.b > t0) ctx.fillRect(x(open.a), 0, (open.b - open.a) / secPerPx, h);
            const now = audio.currentTime;
            drawWave(ctx, 0, w, h, t0, t1, (t) => t < now ? [COLORS.played, COLORS.playedRight] : [COLORS.wave, COLORS.waveRight]);
            if (rec.stereo) {
                ctx.fillStyle = 'rgba(148, 163, 184, 0.18)';
                ctx.fillRect(0, Math.round(h / 2), w, 1);
            }
        }

        drawSignal(ctx, w, h, t0, t1);

        // Past the end (and, while recording, the live edge)
        if (d < t1) {
            const ex = Math.max(0, x(d));
            ctx.fillStyle = 'rgba(2, 6, 12, 0.55)';
            ctx.fillRect(ex, 0, w - ex, h);
            if (rec.live) {
                ctx.fillStyle = COLORS.live;
                ctx.fillRect(Math.round(ex), 0, Math.max(1, Math.round(dpr)), h);
            }
        }

        if (sel) {
            // Everything outside the selection is dimmed, so it stands out over a loud waveform
            ctx.fillStyle = 'rgba(2, 6, 12, 0.6)';
            const sa = Math.max(0, x(sel.a)), sb = Math.min(w, x(sel.b));
            if (sa > 0) ctx.fillRect(0, 0, Math.min(w, sa), h);
            if (sb < w) ctx.fillRect(Math.max(0, sb), 0, w - Math.max(0, sb), h);
        }
        if (sel && sel.b > t0 && sel.a < t1) {
            ctx.fillStyle = COLORS.selEdge;
            ctx.fillRect(Math.round(x(sel.a)), 0, Math.max(1, Math.round(dpr)), h);
            ctx.fillRect(Math.round(x(sel.b)), 0, Math.max(1, Math.round(dpr)), h);
        }

        // Markers: bookmarks as flags, station text changes and off-air as ticks along the top
        for (const m of events) {
            if (m.t < t0 || m.t > t1) continue;
            const color = markerColor(m.e);
            if (!color) continue;
            const mx = Math.round(x(m.t));
            ctx.fillStyle = color;
            if (m.e === 'bookmark') {
                ctx.fillRect(mx, 0, Math.max(1, Math.round(dpr)), h);
                ctx.beginPath();
                ctx.moveTo(mx, h - 12 * dpr);
                ctx.lineTo(mx + 8 * dpr, h - 8 * dpr);
                ctx.lineTo(mx, h - 4 * dpr);
                ctx.fill();
            } else {
                ctx.fillRect(mx, 0, Math.max(1, Math.round(dpr)), 7 * dpr);
            }
        }

        // The playhead (where a scrub is dragging it, while it is)
        const head = drag && drag.kind === 'scrub' ? drag.t : audio.currentTime;
        if (head >= t0 && head <= t1) {
            const hx = Math.round(x(head));
            ctx.fillStyle = COLORS.playhead;
            ctx.fillRect(hx - Math.round(dpr / 2), 0, Math.max(1, Math.round(dpr * 1.5)), h);
            ctx.beginPath();
            ctx.moveTo(hx - 5 * dpr, 0);
            ctx.lineTo(hx + 5 * dpr, 0);
            ctx.lineTo(hx, 6 * dpr);
            ctx.fill();
        }

        if (hoverX >= 0 && !drag) {
            ctx.fillStyle = 'rgba(248, 250, 252, 0.35)';
            ctx.fillRect(Math.round(hoverX), 0, 1, h);
        }
    }

    // ---- Spectrogram ----
    // Tiles of SPECTRO_TILE columns at a rate to suit the zoom, computed on the server and kept here once fetched

    const SPECTRO_PALETTE = (function () {
        const stops = [[0, 11, 18, 32], [0.3, 30, 58, 138], [0.55, 14, 165, 233], [0.75, 250, 204, 21], [1, 254, 249, 235]];
        const p = new Uint8ClampedArray(256 * 3);
        for (let i = 0; i < 256; i++) {
            const v = i / 255;
            let k = 0;
            while (k < stops.length - 2 && v > stops[k + 1][0]) k++;
            const [a, r0, g0, b0] = stops[k], [b, r1, g1, b1] = stops[k + 1];
            const f = (v - a) / (b - a);
            p[i * 3] = r0 + (r1 - r0) * f; p[i * 3 + 1] = g0 + (g1 - g0) * f; p[i * 3 + 2] = b0 + (b1 - b0) * f;
        }
        return p;
    })();

    function drawSpectrogram(ctx, w, h, t0, t1) {
        const span = t1 - t0;
        if (span > SPECTRO_MAX_SPAN) {
            setText('message', 'Zoom in to under 30 minutes for the spectrogram');
            return false;
        }
        if (el.message && el.message.textContent.startsWith('Zoom in to')) setText('message', '');
        const need = w / span;
        let cps = SPECTRO_RATES[SPECTRO_RATES.length - 1];
        for (const r of SPECTRO_RATES) if (r >= need * 0.6) cps = r;
        const tileSeconds = SPECTRO_TILE / cps;
        const d = duration();
        const first = Math.max(0, Math.floor(t0 / tileSeconds)), last = Math.floor(Math.min(t1, d) / tileSeconds);
        ctx.imageSmoothingEnabled = true;
        let any = false;
        for (let i = first; i <= last; i++) {
            const tile = tileFor(cps, i, tileSeconds, d);
            if (!tile || !tile.canvas) continue;
            any = true;
            const ts = i * tileSeconds;
            const x0 = (ts - t0) / span * w, x1 = (ts + tileSeconds - t0) / span * w;
            ctx.drawImage(tile.canvas, x0, 0, x1 - x0, h);
        }
        return any || first <= last;
    }

    function tileFor(cps, index, tileSeconds, d) {
        const key = cps + ':' + index;
        let tile = tiles.get(key);
        const complete = (index + 1) * tileSeconds <= d;
        const stale = tile && !tile.complete && !tile.busy && performance.now() - tile.at > 3000 && d > tile.d + 1;
        if (!tile || stale) {
            if (!tile) {
                tile = { canvas: null, complete: false, busy: false, at: 0, d: 0 };
                tiles.set(key, tile);
                if (tiles.size > 80) tiles.delete(tiles.keys().next().value);
            }
            fetchTile(rec, tile, cps, index, tileSeconds, complete, d);
        }
        return tile;
    }

    async function fetchTile(r, tile, cps, index, tileSeconds, complete, d) {
        tile.busy = true;
        tile.at = performance.now();
        try {
            const url = r.spectrogramUrl + '?start=' + (index * tileSeconds) + '&columns=' + SPECTRO_TILE + '&cps=' + cps;
            const response = await fetch(url, { cache: 'no-store' });
            if (!response.ok || rec !== r) return;
            const bytes = new Uint8Array(await response.arrayBuffer());
            const view2 = new DataView(bytes.buffer);
            const cols = view2.getUint16(0, true), rows = view2.getUint16(2, true);
            const canvas = tile.canvas || document.createElement('canvas');
            canvas.width = cols; canvas.height = rows;
            const c = canvas.getContext('2d');
            const img = c.createImageData(cols, rows);
            for (let x = 0; x < cols; x++) {
                for (let y = 0; y < rows; y++) {
                    const v = bytes[4 + x * rows + y], p = ((rows - 1 - y) * cols + x) * 4;
                    img.data[p] = SPECTRO_PALETTE[v * 3]; img.data[p + 1] = SPECTRO_PALETTE[v * 3 + 1];
                    img.data[p + 2] = SPECTRO_PALETTE[v * 3 + 2]; img.data[p + 3] = 255;
                }
            }
            c.putImageData(img, 0, 0);
            tile.canvas = canvas;
            tile.complete = complete && !r.live || complete && (index + 1) * tileSeconds < d - 2;
            tile.d = d;
            dirty();
        } catch (e) {
            console.warn('Audio Library player: no spectrogram', e);
        } finally {
            tile.busy = false;
            tile.at = performance.now();
        }
    }

    // ---- The animation loop: time, playhead, following, loop, skip silence, meters ----

    /**
     * Loop, stop at the selection's end, skip silence. Run every animation frame for precision, and on timeupdate
     * too, which still fires when the tab is in the background and gets no animation frames.
     */
    function enforce() {
        if (!rec || !audio || audio.paused) return;
        const t = audio.currentTime;
        if (sel && loop && t >= sel.b) audio.currentTime = sel.a;
        else if (sel && stopAtSelEnd && t >= sel.b) { audio.pause(); stopAtSelEnd = false; audio.currentTime = sel.b; }
        if (skipSilence) {
            for (const s of silences) {
                if (t > s.a + 0.3 && t < s.b - 0.6) { audio.currentTime = s.b - 0.3; break; }
            }
        }
        catchUp(t);
    }

    /**
     * Played faster than real time, a recording still running catches up with what is being recorded: back to 1×
     * there (where the clock says live), or it would keep running into the end of what has been written.
     */
    function catchUp(t) {
        if (!rec.live || audio.playbackRate <= 1 || duration() - t >= LIVE_SECONDS) return;
        audio.playbackRate = 1;
        if (el.rate) el.rate.value = '1';
    }

    function loopFrame() {
        rafId = requestAnimationFrame(frame);
    }

    function frame(now) {
        rafId = 0;
        if (!root || !root.isConnected) return;
        const dt = lastFrame === null ? 0 : Math.min(0.1, (now - lastFrame) / 1000);
        lastFrame = now;
        const playing = audio && !audio.paused;

        if (rec && playing) {
            enforce();
            const t = audio.currentTime;
            if (follow && !drag) {
                const at = view.start + view.span * FOLLOW_AT;
                if (t < view.start || t > view.start + view.span * 0.9 || Math.abs(t - at) > 0.001) view.start = Math.max(0, t - view.span * FOLLOW_AT);
            }
            needsDraw = true;
        }
        updateMeter(dt, playing);
        if (needsDraw && rec !== undefined) {
            needsDraw = false;
            drawOverview();
            drawDetail();
            showTime();
        }
        loopFrame();
    }

    function setText(role, text) {
        const node = el[role];
        if (node && node.textContent !== text) node.textContent = text;
    }

    function showTime() {
        if (!rec) {
            setText('time', '0:00');
            setText('duration', '0:00');
            setText('behind', '');
            showNow(0);
            return;
        }
        const t = drag && drag.kind === 'scrub' ? drag.t : audio.currentTime, d = duration();
        setText('time', clock(t, true));
        setText('duration', clock(d, false));
        if (rec.live) {
            const behind = Math.max(0, d - t), atLive = behind < LIVE_SECONDS;
            setText('behind', atLive ? 'live' : '−' + clock(behind, false));
            if (el.behind) el.behind.title = atLive ? 'Playing what is being recorded now' : clock(behind, false) + ' behind what is being recorded: click to jump to now (End)';
            if (el.behind) el.behind.classList.toggle('at-live', atLive);
        } else {
            setText('behind', '');
        }
        setText('selinfo', sel ? clock(sel.a, true) + ' – ' + clock(sel.b, true) + ' · ' + clock(sel.b - sel.a, true) : 'Drag on the waveform to select');
        showNow(t);
    }

    // ---- What the station was sending at the playhead ----

    let nowIndex = -2;                  // how many markers are at or before the playhead, when last shown

    /** How many markers are at or before t (they are in time order). */
    function markersUpTo(t) {
        let lo = 0, hi = events.length;
        while (lo < hi) {
            const mid = (lo + hi) >> 1;
            if (events[mid].t <= t + 1e-6) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /**
     * Fills the readout over the waveform with what a radio showed at time t: the name, or the frame of it the
     * station was scrolling, and the radio text (with RT+ artist and title in its tooltip). Only when the playhead
     * has crossed into another event's time does anything change, and only then is the details pane told.
     */
    function showNow(t) {
        const n = rec ? markersUpTo(t) : -1;
        if (n === nowIndex) return;
        nowIndex = n;
        let name = '', text = '', rt = {};
        for (let i = 0; i < n; i++) {
            const m = events[i];
            switch (m.e) {
                case 'name':
                case 'psText': name = m.v || ''; break;
                case 'radioText': text = m.v || ''; break;
                case 'rtPlusItem': rt = {}; break;
                case 'rtPlus': {
                    const c = (m.v || '').indexOf(': ');
                    if (c > 0) rt[m.v.slice(0, c)] = m.v.slice(c + 2);
                    break;
                }
            }
        }
        // A scrolling frame stands until the next frame, or until the station's name is logged again
        setText('nowName', name);
        setText('nowText', text);
        if (el.nowText) {
            const tags = Object.keys(rt).map((k) => k + ': ' + rt[k]).join('\n');
            el.nowText.title = text ? text + (tags ? '\n\nRT+\n' + tags : '') : 'No radio text here';
        }
        if (el.nowName) el.nowName.title = name ? 'The station name (PS) as a radio showed it here' : '';
        if (el.now) el.now.classList.toggle('empty', !name && !text);
        if (rec && dotnet) dotnet.invokeMethodAsync('PlayheadAt', t).catch(() => { });
        scrollEventList(n - 1);
    }

    /** Keeps the details' event list on the event at the playhead, unless the pointer is in it. */
    function scrollEventList(index) {
        const list = root && root.parentElement ? root.parentElement.querySelector('[data-role="eventList"]') : null;
        // Not while the event search is stepping through its matches
        if (!list || index < 0 || list.matches(':hover') || list.dataset.searching) return;
        // The listed events are the markers less the reception samples, in the same order; rows are 20 px
        const row = 20, top = index * row;
        if (top < list.scrollTop || top + row > list.scrollTop + list.clientHeight)
            list.scrollTop = Math.max(0, top - list.clientHeight / 2);
    }

    /** The event search: brings the listed event at <index> to the middle of the list. */
    function scrollEventsTo(index) {
        const list = root && root.parentElement ? root.parentElement.querySelector('[data-role="eventList"]') : null;
        if (!list || index < 0) return;
        const row = 20, top = index * row;
        if (top < list.scrollTop || top + row > list.scrollTop + list.clientHeight)
            list.scrollTop = Math.max(0, top - (list.clientHeight - row) / 2);
    }

    /**
     * The drag bars of the details: one between the details and the list of recordings, one under the event list.
     * The details come and go, so the pane listens for the bars rather than the bars themselves. Each height is kept
     * as a custom property on the pane (with a class saying it is set), and across visits; a double click on a bar
     * goes back to sizing itself.
     */
    function initDetailsSplitter(on) {
        const pane = root.closest('.al-pane');
        if (!pane) return;
        const MIN_LIST = 60;
        const bars = [
            {
                // The details against the list of recordings: the list keeps at least MIN_LIST
                selector: '.al-details-splitter', target: '.al-details', prop: '--al-details-height', sized: 'al-details-sized',
                pref: 'detailsHeight', min: 80,
                max: (box) => {
                    const list = pane.querySelector('.al-list');
                    if (!list) return box.height;
                    // Whatever lies between the details and the list (the bar, the filter) keeps its height
                    const listBox = list.getBoundingClientRect();
                    return listBox.bottom - box.top - (listBox.top - box.bottom) - MIN_LIST;
                },
            },
            {
                // The event list on its own: the details scroll if it outgrows them
                selector: '.al-events-splitter', target: '.al-events', prop: '--al-events-height', sized: 'al-events-sized',
                pref: 'eventsHeight', min: 60, max: () => Math.max(200, window.innerHeight - 120),
            },
        ];
        const apply = (b, px) => {
            if (px > 0) {
                pane.style.setProperty(b.prop, px + 'px');
                pane.classList.add(b.sized);
            } else {
                pane.style.removeProperty(b.prop);
                pane.classList.remove(b.sized);
            }
        };
        for (const b of bars) apply(b, parseInt(getPref(b.pref, '0'), 10) || 0);
        const barAt = (e) => e.target.closest ? bars.find((b) => e.target.closest(b.selector)) : null;

        let drag = null;
        const move = (e) => {
            if (!drag) return;
            drag.px = Math.round(Math.max(drag.b.min, Math.min(drag.max, drag.start + e.clientY - drag.y)));
            if (!drag.raf) drag.raf = requestAnimationFrame(() => { if (drag) { drag.raf = 0; apply(drag.b, drag.px); } });
        };
        const end = () => {
            if (!drag) return;
            if (drag.raf) cancelAnimationFrame(drag.raf);
            apply(drag.b, drag.px);
            setPref(drag.b.pref, drag.px);
            drag.bar.classList.remove('active');
            document.body.style.userSelect = '';
            document.body.style.cursor = '';
            drag = null;
            window.removeEventListener('pointermove', move);
            window.removeEventListener('pointerup', end);
            window.removeEventListener('pointercancel', end);
        };
        on(pane, 'pointerdown', (e) => {
            const b = e.button === 0 ? barAt(e) : null;
            const target = b && pane.querySelector(b.target);
            if (!target) return;
            const box = target.getBoundingClientRect();
            const max = Math.max(b.min, b.max(box));
            const bar = e.target.closest(b.selector);
            drag = { b: b, bar: bar, y: e.clientY, start: box.height, px: Math.round(box.height), max: max, raf: 0 };
            bar.classList.add('active');
            document.body.style.userSelect = 'none';
            document.body.style.cursor = 'row-resize';
            window.addEventListener('pointermove', move);
            window.addEventListener('pointerup', end);
            window.addEventListener('pointercancel', end);
            e.preventDefault();
        });
        on(pane, 'dblclick', (e) => {
            const b = barAt(e);
            if (!b) return;
            apply(b, 0);
            setPref(b.pref, 0);
        });
        cleanup.push(end);
    }

    /** Markers logged since the recording was loaded (it is still being recorded). */
    function addEvents(list) {
        if (!list || !list.length) return;
        const markers = [], samples = [];
        for (const e of list) {
            if (e.e === 'fmNoise') {
                const n = parseFmNoise(e);
                if (n) fmNoiseLog = fmNoiseLog.concat([n]).sort((x, y) => x.t - y.t);
            } else if (e.e === 'signal') {
                if (!e.v) continue;
                const p = e.v.split(';');
                samples.push({ t: e.t, snr: parseFloat(p[0]), bler: parseFloat(p[1]), locked: p[2] === '1' });
            } else {
                markers.push(e);
            }
        }
        events = events.concat(markers).sort((x, y) => x.t - y.t);
        signal = signal.concat(samples).sort((x, y) => x.t - y.t);
        nowIndex = -2;
        dirty();
        applyNoise();
    }

    function showState() {
        if (!root) return;
        const playing = audio && !audio.paused;
        root.classList.toggle('playing', !!playing);
        if (rec && rec.live) root.dataset.live = '1'; else delete root.dataset.live;
        if (sel) root.dataset.sel = '1'; else delete root.dataset.sel;
        const icon = el.playIcon;
        if (icon) icon.className = 'bi ' + (playing ? 'bi-pause-fill' : 'bi-play-fill');
        if (el.play) el.play.title = playing ? 'Pause (Space)' : 'Play (Space)';
        dirty();
    }

    function showToggles() {
        if (!root) return;
        const set = (act, on) => {
            const b = root.querySelector('[data-act="' + act + '"]');
            if (b) b.setAttribute('aria-pressed', on ? 'true' : 'false');
        };
        set('follow', follow);
        set('loop', loop);
        set('silence', skipSilence);
        set('spectro', spectro);
        set('mute', muted);
        if (el.muteIcon) el.muteIcon.className = 'bi ' + (muted ? 'bi-volume-mute-fill' : 'bi-volume-up-fill');
        root.classList.toggle('player-muted', muted);
    }

    // ---- Sound: volume, mute, master, output, meters ----

    function master() {
        const lp = window.listeningPost;
        return lp && lp.masterState ? lp.masterState() : { volume: 100, muted: false, output: '' };
    }

    function ensureGraph() {
        if (graph) {
            if (graph.ctx.state === 'suspended') graph.ctx.resume();
            return graph;
        }
        try {
            const ctx = new AudioContext({ latencyHint: 'playback' });
            const source = ctx.createMediaElementSource(audio);
            const split = ctx.createChannelSplitter(2);
            const left = ctx.createAnalyser(), right = ctx.createAnalyser();
            left.fftSize = right.fftSize = 2048;
            source.connect(split);
            split.connect(left, 0);
            split.connect(right, 1);
            const gain = ctx.createGain();
            source.connect(gain);
            gain.connect(ctx.destination);
            graph = { ctx: ctx, gain: gain, left: left, right: right, buf: new Float32Array(2048), sink: null, noise: null };
            applyGain(true);
            applyOutput();
            insertNoise(graph, source, split);
        } catch (e) {
            console.error('Audio Library player: Web Audio failed', e);
        }
        return graph;
    }

    // ---- Noise remover ----
    // A recording's audio is as received. What it was heard with live is in its event log ('noise': 'off', or
    // 'voice 60 (auto)'), so playback applies the same, changing where it changed. A setting made here (kept in the
    // recording's sidecar) replaces that for the whole recording, until "As recorded" puts it back. The remover runs
    // in its own node (noiseRemover.js) between the audio element and the volume, so the meter shows what is heard.

    const NOISE_OFF = { on: false, engine: 'music', strength: 50 };
    let noiseOverride = null;           // { on, engine, strength } set in the player, or null: as recorded
    let noiseSent = '';
    let noiseShown = '';
    let noiseSaveTimer = 0;
    // Broadcast FM: the noise the server measured in the station's multiplex while recording ('fmNoise' events:
    // density, stereo width, de-emphasis in µs), so the remover knows the hiss as it did live
    let fmNoiseLog = [];                // [{ t, density, width, tau }] in time order
    let fmNoiseSent = '';

    function parseFmNoise(e) {
        const p = (e.v || '').trim().split(/\s+/);
        if (p.length !== 3) return null;
        const density = parseFloat(p[0]), width = parseFloat(p[1]), micros = parseFloat(p[2]);
        return density > 0 && isFinite(width) && isFinite(micros) ? { t: e.t, density: density, width: width, tau: micros * 1e-6 } : null;
    }

    /** The noise measured at t, or null where none was (another band, off the air, or an older recording). */
    function fmNoiseAt(t) {
        let found = null;
        for (const n of fmNoiseLog) {
            if (n.t > t + 1e-6) break;
            found = n;
        }
        return found;
    }

    /** Puts the remover between the source and the rest once its module has loaded (the sound is unaffected until then). */
    async function insertNoise(g, source, split) {
        try {
            await g.ctx.audioWorklet.addModule('js/noiseRemover.js');
            if (graph !== g) return;
            const node = new AudioWorkletNode(g.ctx, 'noise-remover', {
                numberOfInputs: 1, numberOfOutputs: 1, outputChannelCount: [2],
                channelCount: 2, channelCountMode: 'explicit', channelInterpretation: 'speakers',
            });
            source.disconnect();
            source.connect(node);
            node.connect(split);
            node.connect(g.gain);
            g.noise = node;
            // RNNoise for the Voice AI engine (loaded once per page; listeningPost.js does the loading)
            if (window.listeningPost && window.listeningPost.sendRnnoise) window.listeningPost.sendRnnoise(node.port);
            noiseSent = '';
            fmNoiseSent = '';
            applyNoise();
        } catch (e) {
            console.warn('Audio Library player: the noise remover did not load', e);
        }
    }

    function parseNoise(v) {
        if (!v || v === 'off') return NOISE_OFF;
        const m = /^(music|voice|ai) (\d+)/.exec(v);
        return m ? { on: true, engine: m[1], strength: Math.max(0, Math.min(100, parseInt(m[2], 10))) } : null;
    }

    /** The setting noted in the event log at t (events are in time order), with the value as logged. */
    function recordedNoiseAt(t) {
        let found = null, value = null;
        for (const e of events) {
            if (e.t > t + 1e-6) break;
            if (e.e !== 'noise') continue;
            const n = parseNoise(e.v);
            if (n) { found = n; value = e.v; }
        }
        return { setting: found || NOISE_OFF, value: value };
    }

    function noiseNow() {
        if (noiseOverride) return { setting: noiseOverride, mine: true, value: null };
        const recorded = recordedNoiseAt(audio ? audio.currentTime : 0);
        return { setting: recorded.setting, mine: false, value: recorded.value };
    }

    /** Sends the remover the setting for the playhead when it changes, and shows it. */
    function applyNoise() {
        if (!root) return;
        const now = noiseNow(), s = now.setting;
        const key = (s.on ? '1' : '0') + s.engine + s.strength;
        if (graph && graph.noise && key !== noiseSent) {
            noiseSent = key;
            graph.noise.port.postMessage({ on: s.on, engine: s.engine, strength: s.strength / 100 });
        }
        const fm = fmNoiseAt(audio ? audio.currentTime : 0);
        const fmKey = fm ? fm.density + ' ' + fm.width + ' ' + fm.tau : 'none';
        if (graph && graph.noise && fmKey !== fmNoiseSent) {
            fmNoiseSent = fmKey;
            graph.noise.port.postMessage({ fmNoise: fm ? { density: fm.density, width: fm.width, tau: fm.tau } : { density: NaN, width: 0, tau: 0 } });
        }
        const shown = key + (now.mine ? 'm' : 'r') + (rec ? 1 : 0);
        if (shown === noiseShown) return;
        noiseShown = shown;
        const button = root.querySelector('[data-act="nr"]');
        if (button) {
            button.setAttribute('aria-pressed', s.on ? 'true' : 'false');
            button.title = (s.on ? 'Noise remover on: click to switch it off' : 'Noise remover: takes out steady hiss as it plays (the recording is not changed)') +
                (now.mine ? '. Set here for this recording.' : '. As it was heard while recording' + (now.value && now.value.indexOf('(auto)') > 0 ? ' (engine picked by Auto)' : '') + '.');
        }
        if (el.nrEngine && document.activeElement !== el.nrEngine) el.nrEngine.value = s.engine;
        if (el.nrStrength && document.activeElement !== el.nrStrength) el.nrStrength.value = s.strength;
        setText('nrValue', s.strength + '%');
        setText('nrSource', !rec ? '' : now.mine ? 'set here' : 'as recorded');
        if (now.mine) root.dataset.nrMine = '1'; else delete root.dataset.nrMine;
        root.classList.toggle('nr-on', s.on);
    }

    /** A change made in the player: it becomes this recording's own setting, saved to its sidecar. */
    function changeNoise(change) {
        if (!rec) return;
        noiseOverride = Object.assign({}, noiseNow().setting, change);
        applyNoise();
        const name = rec.name, s = noiseOverride;
        clearTimeout(noiseSaveTimer);
        noiseSaveTimer = setTimeout(() => {
            if (dotnet) dotnet.invokeMethodAsync('SetPlaybackNoise', name, s.on, s.engine, s.strength).catch(() => { });
        }, 400);
    }

    /** Back to what was noted while recording. */
    function useRecordedNoise() {
        if (!rec) return;
        noiseOverride = null;
        clearTimeout(noiseSaveTimer);
        applyNoise();
        if (dotnet) dotnet.invokeMethodAsync('ClearPlaybackNoise', rec.name).catch(() => { });
    }

    function playerGain() { return (volume / 100) * (volume / 100); }

    function masterGain() {
        const m = master();
        return m.muted ? 0 : (m.volume / 100) * (m.volume / 100);
    }

    function applyGain(now) {
        if (!graph) return;
        const g = muted ? 0 : playerGain() * masterGain();
        if (now) graph.gain.gain.value = g;
        else graph.gain.gain.setTargetAtTime(g, graph.ctx.currentTime, 0.015);
    }

    async function applyOutput() {
        if (!graph || typeof graph.ctx.setSinkId !== 'function') return;
        const id = master().output || '';
        if (graph.sink === id) return;
        graph.sink = id;
        try { await graph.ctx.setSinkId(id); } catch (e) {
            try { await graph.ctx.setSinkId(''); } catch (e2) { }
        }
    }

    function peakOf(analyser) {
        analyser.getFloatTimeDomainData(graph.buf);
        let p = 0;
        for (let i = 0; i < graph.buf.length; i++) { const v = Math.abs(graph.buf[i]); if (v > p) p = v; }
        return p;
    }

    function toDb(peak) { return peak > 0 ? Math.max(METER_FLOOR_DB, 20 * Math.log10(peak)) : METER_FLOOR_DB; }

    // The player's meter follows its volume slider (shown even while muted, as the stations' are); what reaches
    // the speakers, after mute and the master, joins the master meter
    function updateMeter(dt, playing) {
        let left = 0, right = 0;
        if (graph && playing) {
            left = peakOf(graph.left) * playerGain();
            right = peakOf(graph.right) * playerGain();
            const out = muted ? 0 : masterGain();
            const lp = window.listeningPost;
            if (lp && lp.feedMaster && out > 0) lp.feedMaster(Math.min(1, left * out), Math.min(1, right * out));
        }
        const fall = METER_FALL_DB_PER_S * dt;
        const l = Math.max(toDb(Math.min(1, left)), meter.left - fall), r = Math.max(toDb(Math.min(1, right)), meter.right - fall);
        if (l === meter.left && r === meter.right) return;
        meter.left = l;
        meter.right = r;
        if (el.meter) {
            el.meter.style.setProperty('--lp-l', ((l - METER_FLOOR_DB) / -METER_FLOOR_DB).toFixed(3));
            el.meter.style.setProperty('--lp-r', ((r - METER_FLOOR_DB) / -METER_FLOOR_DB).toFixed(3));
        }
    }

    // ---- Transport ----

    async function playPause(forcePlay) {
        if (!rec) return;
        if (!forcePlay && !audio.paused) { audio.pause(); return; }
        ensureGraph();
        if (!rec.live && duration() > 0 && audio.currentTime >= duration() - 0.05) seek(0);
        try { await audio.play(); } catch (e) { if (e.name !== 'AbortError') console.warn('Audio Library player: could not play', e); }
        showState();
    }

    function seek(t) {
        if (!rec) return;
        const d = duration();
        t = Math.max(0, Math.min(t, rec.live ? Math.max(0, d - 0.5) : d));
        audio.currentTime = t;
        // Bring the view to the playhead if it went out of sight (following or not, playing or paused)
        if (t < view.start || t > view.start + view.span) view.start = Math.max(0, t - view.span * FOLLOW_AT);
        dirty();
    }

    function nudge(seconds) { seek(audio.currentTime + seconds); }

    function goLive() {
        if (!rec) return;
        follow = true;
        showToggles();
        seek(duration() - 1.5);
        playPause(true);
    }

    function setSel(a, b) {
        if (a === null || b === null || !isFinite(a) || !isFinite(b) || Math.abs(b - a) < 0.02) {
            sel = null;
        } else {
            const d = duration();
            sel = { a: Math.max(0, Math.min(a, b)), b: Math.min(d, Math.max(a, b)) };
            if (sel.b - sel.a < 0.02) sel = null;
        }
        showState();
        dirty();
    }

    function setIn() { const t = audio.currentTime; setSel(t, sel && sel.b > t ? sel.b : Math.min(duration(), t + 10)); }
    function setOut() { const t = audio.currentTime; setSel(sel && sel.a < t ? sel.a : Math.max(0, t - 10), t); }

    function playSelection() {
        if (!sel) return;
        stopAtSelEnd = !loop;
        seek(sel.a);
        playPause(true);
    }

    function zoom(factor, aroundT) {
        if (!rec) return;
        const d = Math.max(duration(), 1);
        const head = audio.currentTime, headInView = head >= view.start && head <= view.start + view.span;
        const t = aroundT === undefined ? (headInView ? head : view.start + view.span / 2) : aroundT;
        const frac = (t - view.start) / view.span;
        view.span = Math.max(MIN_SPAN, Math.min(Math.max(d * 1.05, 10), view.span * factor));
        view.start = Math.max(0, t - frac * view.span);
        dirty();
    }

    function fit() {
        if (!rec) return;
        view = { start: 0, span: Math.max(MIN_SPAN, duration() * 1.02 || DEFAULT_SPAN) };
        follow = false;
        showToggles();
        dirty();
    }

    function exportWav() {
        if (!rec || !sel) return;
        const a = document.createElement('a');
        a.href = rec.wavUrl + '?start=' + sel.a.toFixed(3) + '&end=' + sel.b.toFixed(3);
        a.download = '';
        document.body.appendChild(a);
        a.click();
        a.remove();
    }

    function bookmark() {
        if (!rec || !dotnet) return;
        dotnet.invokeMethodAsync('AddBookmarkFromPlayer', audio.currentTime).catch(() => { });
    }

    // ---- Controls ----

    function onClick(e) {
        const button = e.target.closest && e.target.closest('[data-act]');
        if (!button || !root.contains(button)) return;
        switch (button.dataset.act) {
            case 'play': playPause(false); break;
            case 'start': seek(0); break;
            case 'back': nudge(-10); break;
            case 'fwd': nudge(10); break;
            case 'live': goLive(); break;
            case 'mute':
                muted = !muted;
                setPref('muted', muted ? '1' : '0');
                applyGain();
                showToggles();
                break;
            case 'follow':
                follow = !follow;
                setPref('follow', follow ? '1' : '0');
                if (follow && audio) view.start = Math.max(0, audio.currentTime - view.span * FOLLOW_AT);
                showToggles();
                dirty();
                break;
            case 'loop': loop = !loop; if (loop) stopAtSelEnd = false; showToggles(); break;
            case 'silence': skipSilence = !skipSilence; setPref('skipSilence', skipSilence ? '1' : '0'); showToggles(); dirty(); break;
            case 'spectro': spectro = !spectro; setPref('spectro', spectro ? '1' : '0'); if (!spectro) setText('message', ''); showToggles(); dirty(); break;
            case 'zoomIn': zoom(0.5); break;
            case 'zoomOut': zoom(2); break;
            case 'fit': fit(); break;
            case 'in': setIn(); break;
            case 'out': setOut(); break;
            case 'playSel': playSelection(); break;
            case 'clearSel': setSel(null, null); break;
            case 'wav': exportWav(); break;
            case 'bookmark': bookmark(); break;
            case 'nr': changeNoise({ on: !noiseNow().setting.on }); break;
            case 'nrRecorded': useRecordedNoise(); break;
        }
    }

    function onInput(e) {
        const t = e.target;
        if (t === el.volume) {
            volume = Math.max(0, Math.min(100, parseInt(t.value, 10) || 0));
            setPref('volume', volume);
            if (muted && e.type === 'input') { muted = false; setPref('muted', '0'); showToggles(); }
            applyGain();
        } else if (t === el.rate) {
            if (audio) audio.playbackRate = parseFloat(t.value) || 1;
        } else if (t === el.nrEngine) {
            changeNoise({ engine: t.value === 'voice' || t.value === 'ai' ? t.value : 'music' });
        } else if (t === el.nrStrength) {
            const strength = Math.max(0, Math.min(100, parseInt(t.value, 10) || 0));
            if (strength !== noiseNow().setting.strength) changeNoise({ strength: strength });
        }
    }

    /** The playhead is within the selection (edges included), so Home and End act on the selection. */
    function headInSel() { return !!sel && audio.currentTime >= sel.a && audio.currentTime <= sel.b; }

    function onKey(e) {
        if (!rec || !root || !root.isConnected || e.ctrlKey || e.metaKey || e.altKey) return;
        const target = e.target;
        if (target && (target.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(target.tagName))) return;
        let handled = true;
        switch (e.key) {
            case ' ': playPause(false); break;
            case 'ArrowLeft': nudge(e.shiftKey ? -30 : -5); break;
            case 'ArrowRight': nudge(e.shiftKey ? 30 : 5); break;
            case 'j': case 'J': nudge(-10); break;
            case 'k': case 'K': audio.pause(); break;
            case 'l': case 'L': playPause(true); break;
            case 'i': case 'I': case '[': setIn(); break;
            case 'o': case 'O': case ']': setOut(); break;
            case 'Home':
                if (e.shiftKey) { setSel(audio.currentTime, 0); dirty(); }
                else if (headInSel()) seek(sel.a);
                else seek(0);
                break;
            case 'End':
                if (e.shiftKey) { setSel(audio.currentTime, duration()); dirty(); }
                else if (headInSel()) seek(sel.b);
                else rec.live ? goLive() : seek(duration());
                break;
            case 'm': case 'M': bookmark(); break;
            case '+': case '=': zoom(0.5); break;
            case '-': case '_': zoom(2); break;
            case '0': fit(); break;
            case 'Escape': if (sel) setSel(null, null); else handled = false; break;
            default: handled = false;
        }
        if (handled) e.preventDefault();
    }

    // ---- Pointer: scrub, select, pan ----

    function timeAt(canvas, clientX) {
        const r = canvas.getBoundingClientRect();
        const f = Math.max(0, Math.min(1, (clientX - r.left) / Math.max(1, r.width)));
        if (canvas === el.overview) return f * duration();
        return view.start + f * view.span;
    }

    function pxOf(canvas, t) {
        const r = canvas.getBoundingClientRect();
        return canvas === el.overview ? t / Math.max(1e-9, duration()) * r.width : (t - view.start) / view.span * r.width;
    }

    function onPointerDown(e) {
        if (!rec || e.button !== 0) return;
        const canvas = e.currentTarget;
        // Shift+click: select from the playhead to the pointer, leaving the playhead where it is
        if (e.shiftKey) {
            setSel(audio.currentTime, timeAt(canvas, e.clientX));
            e.preventDefault();
            dirty();
            return;
        }
        canvas.setPointerCapture(e.pointerId);
        const t = timeAt(canvas, e.clientX);
        const x = e.clientX - canvas.getBoundingClientRect().left;
        if (canvas === el.overview) {
            const vx0 = pxOf(canvas, view.start), vx1 = pxOf(canvas, view.start + view.span);
            if (x >= vx0 - 3 && x <= vx1 + 3) {
                drag = { kind: 'pan', canvas: canvas, startX: e.clientX, viewStart: view.start, moved: false, t: t };
            } else {
                drag = { kind: 'scrub', canvas: canvas, t: t, moved: false, overview: true };
                follow = false;
                view.start = Math.max(0, t - view.span / 2);
                showToggles();
            }
        } else {
            const head = pxOf(canvas, audio.currentTime);
            if (Math.abs(x - head) <= 6) {
                drag = { kind: 'scrub', canvas: canvas, t: t, moved: false };
            } else if (sel && Math.abs(x - pxOf(canvas, sel.a)) <= 5) {
                drag = { kind: 'edge', canvas: canvas, fixed: sel.b, moved: true };
            } else if (sel && Math.abs(x - pxOf(canvas, sel.b)) <= 5) {
                drag = { kind: 'edge', canvas: canvas, fixed: sel.a, moved: true };
            } else {
                drag = { kind: 'select', canvas: canvas, from: t, startX: e.clientX, moved: false, t: t };
            }
        }
        dirty();
    }

    function onPointerMove(e) {
        const canvas = e.currentTarget;
        const x = e.clientX - canvas.getBoundingClientRect().left;
        if (canvas === el.detail) hoverX = x * (window.devicePixelRatio || 1);
        if (!drag) {
            showHover(canvas, x, e.clientX, e.clientY);
            dirty();
            return;
        }
        const t = timeAt(canvas, e.clientX);
        switch (drag.kind) {
            case 'pan': {
                const r = canvas.getBoundingClientRect();
                const dt = (e.clientX - drag.startX) / Math.max(1, r.width) * duration();
                if (Math.abs(e.clientX - drag.startX) > 2) drag.moved = true;
                if (drag.moved) {
                    follow = false;
                    view.start = Math.max(0, drag.viewStart + dt);
                    showToggles();
                }
                break;
            }
            case 'scrub':
                drag.t = t;
                drag.moved = true;
                if (drag.overview) view.start = Math.max(0, t - view.span / 2);
                // Seek as the drag goes, a few times a second, so it can be heard where it is
                if (!drag.lastSeek || performance.now() - drag.lastSeek > 120) {
                    drag.lastSeek = performance.now();
                    audio.currentTime = t;
                }
                break;
            case 'edge':
                setSel(drag.fixed, t);
                break;
            case 'select':
                if (Math.abs(e.clientX - drag.startX) > 3) drag.moved = true;
                if (drag.moved) setSel(drag.from, t);
                break;
        }
        dirty();
    }

    function onPointerUp(e) {
        if (!drag) return;
        const d = drag;
        drag = null;
        const t = timeAt(d.canvas, e.clientX);
        if (d.kind === 'scrub') seek(d.t);
        else if (d.kind === 'pan' && !d.moved) seek(t);
        else if (d.kind === 'select' && !d.moved) seek(t);
        try { d.canvas.releasePointerCapture(e.pointerId); } catch (err) { }
        dirty();
    }

    function onWheel(e) {
        if (!rec) return;
        e.preventDefault();
        const canvas = e.currentTarget;
        if (e.shiftKey || Math.abs(e.deltaX) > Math.abs(e.deltaY)) {
            const delta = (e.shiftKey ? e.deltaY : e.deltaX) / Math.max(1, canvas.getBoundingClientRect().width) * view.span;
            view.start = Math.max(0, view.start + delta);
            follow = false;
            showToggles();
        } else {
            zoom(e.deltaY > 0 ? 1.25 : 0.8, timeAt(canvas, e.clientX));
        }
        dirty();
    }

    /** The tooltip under the pointer: a marker's text when one is close, otherwise the time there. */
    function showHover(canvas, x, clientX, clientY) {
        if (!rec) { canvas.title = ''; return; }
        const t = timeAt(canvas, clientX);
        let best = null, bestPx = 5;
        for (const m of events) {
            if (!markerColor(m.e)) continue;
            const px = Math.abs(pxOf(canvas, m.t) - x);
            if (px < bestPx) { best = m; bestPx = px; }
        }
        const labels = { bookmark: 'Bookmark', radioText: 'Radio text', name: 'Station name', programType: 'Programme type', callSign: 'Call sign', offAir: 'Off the air', onAir: 'Back on the air', rtPlus: 'RT+', ta: 'Traffic announcement' };
        let text = best ? clock(best.t, true) + ' · ' + (labels[best.e] || best.e) + (best.v ? ': ' + best.v : '') + (best.at ? ' · system time ' + best.at : '') : clock(t, true);
        const r = canvas.getBoundingClientRect();
        const s = canvas === el.detail ? signalAt(t) : null;
        if (!best && s && r.height - (clientY - r.top) <= 10) {
            // Over the reception strip
            text += ' · SNR ' + s.snr.toFixed(1) + ' dB · ' + (s.locked ? 'RDS ' + (s.bler * 100).toFixed(1) + '% blocks bad' : 'RDS not locked');
        } else if (!best && canvas === el.detail) {
            const head = pxOf(canvas, audio.currentTime);
            text += Math.abs(x - head) <= 6 ? ' · drag the playhead to scrub' : ' · click to seek, drag to select, wheel to zoom';
        }
        if (canvas.title !== text) canvas.title = text;
        canvas.style.cursor = canvas === el.detail && (Math.abs(x - pxOf(canvas, audio.currentTime)) <= 6 ||
            sel && (Math.abs(x - pxOf(canvas, sel.a)) <= 5 || Math.abs(x - pxOf(canvas, sel.b)) <= 5)) ? 'ew-resize' : '';
    }

    // ---- From the page ----

    /** The selection as [start, end] seconds, or null. */
    function selection() { return sel ? [sel.a, sel.b] : null; }

    function position() { return audio ? audio.currentTime : 0; }

    /** Scrolls the library list to a recording's row. */
    function reveal(name) {
        const pane = root && root.closest('.al-pane');
        if (!pane) return;
        for (const row of pane.querySelectorAll('[data-file]')) {
            if (row.dataset.file === name) { row.scrollIntoView({ block: 'nearest', behavior: 'smooth' }); return; }
        }
    }

    function dispose() {
        if (rafId) cancelAnimationFrame(rafId);
        rafId = 0;
        lastFrame = null;
        unload(false);
        for (const undo of cleanup) undo();
        cleanup = [];
        if (unsubscribeMaster) unsubscribeMaster();
        unsubscribeMaster = null;
        if (graph) try { graph.ctx.close(); } catch (e) { }
        graph = null;
        audio = null;
        root = null;
        dotnet = null;
        el = {};
    }

    // What the player is doing, for checking it from the outside
    function state() {
        return {
            loaded: rec ? rec.name : null, live: rec ? rec.live : false, time: audio ? audio.currentTime : 0, duration: duration(),
            paused: audio ? audio.paused : true, readyState: audio ? audio.readyState : 0, frames: rec ? rec.frames : 0,
            buffered: audio && audio.buffered.length ? [audio.buffered.start(0), audio.buffered.end(audio.buffered.length - 1)] : null,
            peaks: peaks ? peaks.n : 0, silences: silences.length, signal: signal.length, markers: events.length, view: { start: view.start, span: view.span }, follow: follow,
            selection: selection(), volume: volume, muted: muted, gain: graph ? graph.gain.gain.value : null,
            context: graph ? graph.ctx.state : 'none', meter: meter, noise: Object.assign({ node: !!(graph && graph.noise) }, noiseNow()), stream: stream ? { next: stream.next, ended: stream.ended } : null,
        };
    }

    return {
        init: init, load: load, unload: () => unload(false), play: () => playPause(true), pause: () => audio && audio.pause(),
        seek: seek, setEvents: setEvents, addEvents: addEvents, selection: selection, position: position, reveal: reveal, scrollEventsTo: scrollEventsTo, dispose: dispose, state: state,
    };
})();
