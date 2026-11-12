// Listening Post page: draws the band spectrum, the waterfall and each station's scrolling waveform from the
// packed frames the server sends (ListeningPostService.FrameReady), and plays the stations the user listens to
// from the audio socket through an AudioWorklet mixer (listeningPostWorklet.js).
window.listeningPost = (function () {
    const BAND_HEIGHT_KEY = 'listeningPost.bandHeight';
    // Spectrum bytes are dB = value / 3 − 40 (ListeningPostService)
    const BYTES_PER_DB = 3;
    const SPECTRUM_SPAN_DB = 70, SPECTRUM_BELOW_FLOOR_DB = 8;
    const WATERFALL_SPAN_DB = 50, WATERFALL_BELOW_FLOOR_DB = 3;

    let root = null, band = null, spectrum = null, waterfall = null;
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

    function sizeAll() {
        if (!root) return;
        // The spectrum is redrawn whole each frame: redraw the last one straight away at the new size
        if (sizeCanvas(spectrum) && lastPoints) drawSpectrum(lastPoints);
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

    function init(rootElement, centerFrequencyMHz, sampleRateMHz) {
        dispose();
        root = rootElement;
        centerMHz = centerFrequencyMHz;
        spanMHz = sampleRateMHz;
        band = root.querySelector('.lp-band');
        spectrum = root.querySelector('.lp-spectrum');
        waterfall = root.querySelector('.lp-waterfall');
        floor = null;
        lastPoints = null;
        stations = [];

        const saved = parseInt(localStorage.getItem(BAND_HEIGHT_KEY) || '', 10);
        if (saved >= 80) band.style.height = saved + 'px';

        resizeObserver = new ResizeObserver(sizeAll);
        resizeObserver.observe(spectrum);
        resizeObserver.observe(waterfall);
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
            if (e.target.closest && e.target.closest('.lp-listen')) startAudio();
        };
        root.addEventListener('pointerdown', onPress, true);
        cleanup.push(() => root.removeEventListener('pointerdown', onPress, true));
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

        // A marker over every station found: amber while listened to, grey while off the air
        for (const s of stations) {
            const x = xOfMHz(s.khz / 1000);
            const size = 4 * dpr;
            ctx.fillStyle = listening.has(s.khz) ? '#fbbf24' : s.active ? '#38bdf8' : '#475569';
            ctx.beginPath();
            ctx.moveTo(x - size, 1);
            ctx.lineTo(x + size, 1);
            ctx.lineTo(x, 1 + size * 1.4);
            ctx.closePath();
            ctx.fill();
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

    function drawWave(canvas, khz, active, view, at, columns) {
        const ctx = canvas.getContext('2d');
        const w = canvas.width, h = canvas.height;
        const dpr = window.devicePixelRatio || 1;
        const colWidth = Math.max(1, Math.round(dpr));
        const shift = columns * colWidth;
        // Scroll left by replacing the pixels, not painting over them: drawn with the default source-over, every
        // column would pile up the shapes of all the columns that passed through it into a solid bar
        ctx.globalCompositeOperation = 'copy';
        ctx.drawImage(canvas, shift, 0, w - shift, h, 0, 0, w - shift, h);
        ctx.globalCompositeOperation = 'source-over';
        ctx.clearRect(w - shift, 0, shift, h);
        const mid = h / 2;
        ctx.fillStyle = !active ? '#334155' : listening.has(khz) ? '#fbbf24' : '#38bdf8';
        for (let c = 0; c < columns; c++) {
            const min = view.getInt8(at + 2 * c) / 127, max = view.getInt8(at + 2 * c + 1) / 127;
            const top = mid - max * mid, bottom = mid - min * mid;
            ctx.fillRect(w - shift + c * colWidth, top, colWidth, Math.max(1, bottom - top));
        }
    }

    // One packed frame: version, uint16 point count, spectrum bytes, uint16 station count, then per station
    // uint32 kHz, active byte, column count byte and that many (min, max) signed-byte pairs
    function frame(bytes) {
        if (!root || !bytes || bytes.length < 5 || bytes[0] !== 1) return;
        const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        const pointCount = view.getUint16(1, true);
        const points = bytes.subarray(3, 3 + pointCount);
        let at = 3 + pointCount;
        const stationCount = view.getUint16(at, true);
        at += 2;

        const seen = [];
        let missing = false;
        const pending = [];
        for (let s = 0; s < stationCount; s++) {
            const khz = view.getUint32(at, true), active = bytes[at + 4] === 1, columns = bytes[at + 5];
            seen.push({ khz: khz, active: active });
            pending.push([khz, active, at + 6, columns]);
            if (!waves.has(khz) || !waves.get(khz).isConnected) missing = true;
            at += 6 + 2 * columns;
        }
        stations = seen;
        if (missing) findWaves(); // a row was added since the last frame

        noiseFloor(points);
        lastPoints = Uint8Array.from(points);
        drawSpectrum(points);
        drawWaterfall(points);
        for (const [khz, active, offset, columns] of pending) {
            const canvas = waves.get(khz);
            if (canvas) drawWave(canvas, khz, active, view, offset, columns);
        }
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
        root = null;
        waves = new Map();
    }

    // Small per-browser preferences (whether the Audio Library pane is open)
    function getPref(key) {
        try { return localStorage.getItem('listeningPost.' + key); } catch (e) { return null; }
    }

    function setPref(key, value) {
        try { localStorage.setItem('listeningPost.' + key, value); } catch (e) { }
    }

    return { getPref: getPref, setPref: setPref, init: init, frame: frame, setListen: setListen, stopAudio: stopAudio, audioState: audioState, dispose: dispose };
})();
