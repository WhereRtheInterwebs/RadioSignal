// Listening Post, playing a recorded capture: draws the capture's overview spectrogram (time across, frequency up),
// moves the playhead between the page's updates, and seeks where the overview is clicked or dragged. The page
// (ListeningPost.razor) owns the transport buttons; this owns the overview, its playhead and the time readout.
window.capturePlayback = (function () {
    let root = null, canvas = null, head = null, tip = null, timeEl = null, dotnet = null;
    let image = null;                       // the overview at its own size (columns × bins), drawn scaled
    let centerMHz = 0, rateMHz = 0;
    let state = { position: 0, duration: 0, playing: false, at: 0 };
    let drag = null;                        // seconds under the pointer while dragging
    let raf = 0, resizeObserver = null, cleanup = [];

    // The band display's waterfall colours: black, deep blue, cyan, yellow, white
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

    function clock(seconds) {
        const total = Math.max(0, Math.floor(seconds));
        const h = Math.floor(total / 3600), m = Math.floor(total / 60) % 60, s = total % 60;
        const tenths = Math.floor((Math.max(0, seconds) * 10) % 10);
        const mm = h > 0 ? String(m).padStart(2, '0') : String(m);
        return (h > 0 ? h + ':' : '') + mm + ':' + String(s).padStart(2, '0') + (state.duration < 600 ? '.' + tenths : '');
    }

    function init(element, page) {
        dispose();
        root = element;
        dotnet = page;
        canvas = root.querySelector('canvas');
        head = root.querySelector('.lp-playhead');
        tip = root.querySelector('.lp-overview-tip');
        timeEl = document.querySelector('.lp-transport [data-time]');

        const secondsAt = clientX => {
            const r = canvas.getBoundingClientRect();
            return Math.max(0, Math.min(1, (clientX - r.left) / Math.max(1, r.width))) * state.duration;
        };
        const mhzAt = clientY => {
            const r = canvas.getBoundingClientRect();
            const share = 1 - Math.max(0, Math.min(1, (clientY - r.top) / Math.max(1, r.height)));
            return centerMHz - rateMHz / 2 + share * rateMHz;
        };
        const showTip = e => {
            if (!tip) return;
            const r = root.getBoundingClientRect();
            tip.hidden = false;
            tip.textContent = clock(secondsAt(e.clientX)) + (rateMHz > 0 ? ' · ' + mhzAt(e.clientY).toFixed(rateMHz < 2 ? 4 : 3) + ' MHz' : '');
            const x = e.clientX - r.left;
            tip.style.left = Math.min(Math.max(0, x + 10), r.width - tip.offsetWidth) + 'px';
        };
        const down = e => {
            if (e.button !== 0 || state.duration <= 0) return;
            canvas.setPointerCapture(e.pointerId);
            drag = secondsAt(e.clientX);
            draw();
            e.preventDefault();
        };
        const move = e => {
            showTip(e);
            if (drag !== null) { drag = secondsAt(e.clientX); draw(); }
        };
        const up = e => {
            if (drag === null) return;
            const seconds = secondsAt(e.clientX);
            drag = null;
            state.position = seconds;
            state.at = performance.now();
            draw();
            if (dotnet) dotnet.invokeMethodAsync('SeekCapture', seconds).catch(() => { });
        };
        const leave = () => { if (tip) tip.hidden = true; };
        canvas.addEventListener('pointerdown', down);
        canvas.addEventListener('pointermove', move);
        canvas.addEventListener('pointerup', up);
        canvas.addEventListener('pointercancel', () => { drag = null; draw(); });
        canvas.addEventListener('pointerleave', leave);
        cleanup.push(() => {
            canvas.removeEventListener('pointerdown', down);
            canvas.removeEventListener('pointermove', move);
            canvas.removeEventListener('pointerup', up);
            canvas.removeEventListener('pointerleave', leave);
        });

        resizeObserver = new ResizeObserver(() => paint());
        resizeObserver.observe(canvas);
        paint();
        const loop = () => { draw(); raf = requestAnimationFrame(loop); };
        raf = requestAnimationFrame(loop);
    }

    // The overview: columns × bins levels (0-255), column by column, lowest frequency first
    function setOverview(columns, bins, levels, center, rate) {
        centerMHz = center;
        rateMHz = rate;
        if (!columns || !bins || !levels) { image = null; paint(); return; }
        const off = document.createElement('canvas');
        off.width = columns;
        off.height = bins;
        const ctx = off.getContext('2d');
        const data = ctx.createImageData(columns, bins);
        for (let c = 0; c < columns; c++) {
            for (let b = 0; b < bins; b++) {
                const v = levels[c * bins + b] * 3;
                const at = ((bins - 1 - b) * columns + c) * 4;   // the highest frequency on top
                data.data[at] = palette[v];
                data.data[at + 1] = palette[v + 1];
                data.data[at + 2] = palette[v + 2];
                data.data[at + 3] = 255;
            }
        }
        ctx.putImageData(data, 0, 0);
        image = off;
        paint();
    }

    // Draws the overview at the canvas's size (on a resize and when it arrives)
    function paint() {
        if (!canvas) return;
        const dpr = window.devicePixelRatio || 1;
        const w = Math.max(1, Math.round(canvas.clientWidth * dpr)), h = Math.max(1, Math.round(canvas.clientHeight * dpr));
        if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
        const ctx = canvas.getContext('2d');
        ctx.fillStyle = '#04080f';
        ctx.fillRect(0, 0, w, h);
        if (image) {
            ctx.imageSmoothingEnabled = true;
            ctx.imageSmoothingQuality = 'high';
            ctx.drawImage(image, 0, 0, w, h);
        }
    }

    // The page's view of the transport, once a second or on a change; the playhead runs on between them
    function setState(position, duration, playing) {
        state = { position: position, duration: duration, playing: playing, at: performance.now() };
        draw();
    }

    function now() {
        if (drag !== null) return drag;
        const p = state.playing ? state.position + (performance.now() - state.at) / 1000 : state.position;
        return Math.max(0, Math.min(state.duration, p));
    }

    function draw() {
        if (!root) return;
        const p = now();
        if (head) head.style.left = (state.duration > 0 ? p / state.duration * 100 : 0) + '%';
        if (timeEl) {
            const text = clock(p) + ' / ' + clock(state.duration);
            if (timeEl.textContent !== text) timeEl.textContent = text;
        }
    }

    function dispose() {
        for (const undo of cleanup) undo();
        cleanup = [];
        if (resizeObserver) resizeObserver.disconnect();
        resizeObserver = null;
        if (raf) cancelAnimationFrame(raf);
        raf = 0;
        root = canvas = head = tip = timeEl = null;
        dotnet = null;
        image = null;
        drag = null;
    }

    return { init: init, setOverview: setOverview, setState: setState, dispose: dispose };
})();
