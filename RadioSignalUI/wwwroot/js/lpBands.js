// The Listening Post's extra band panels (one per band added below the main one): each draws its own spectrum and a
// short waterfall from the same packed frames the main band gets (version 2: uint16 point count, then one byte per
// point, dB = value / 3 - 40). One instance per panel, by id; the main band keeps listeningPost.js.
window.lpBands = (function () {
    const panels = new Map();

    function size(canvas) {
        const dpr = window.devicePixelRatio || 1;
        const w = Math.max(1, Math.round(canvas.clientWidth * dpr));
        const h = Math.max(1, Math.round(canvas.clientHeight * dpr));
        if (canvas.width !== w || canvas.height !== h) {
            canvas.width = w;
            canvas.height = h;
            return true;
        }
        return false;
    }

    function init(id, root) {
        const spectrum = root.querySelector('.lpb-spectrum');
        const waterfall = root.querySelector('.lpb-waterfall');
        const panel = { spectrum, waterfall, last: null, floor: null };
        panels.set(id, panel);
        panel.resize = new ResizeObserver(() => {
            size(spectrum);
            if (size(waterfall)) waterfall.getContext('2d').clearRect(0, 0, waterfall.width, waterfall.height);
            if (panel.last) drawSpectrum(panel, panel.last);
        });
        panel.resize.observe(spectrum);
        panel.resize.observe(waterfall);
        size(spectrum);
        size(waterfall);
    }

    function drawSpectrum(panel, points) {
        const canvas = panel.spectrum, ctx = canvas.getContext('2d');
        const w = canvas.width, h = canvas.height;
        ctx.clearRect(0, 0, w, h);
        // A slowly following noise floor keeps the trace in view whatever the gain
        let sorted = Array.from(points).filter(v => v > 0).sort((a, b) => a - b);
        const median = sorted.length ? sorted[Math.floor(sorted.length / 2)] : 0;
        panel.floor = panel.floor == null ? median : panel.floor + (median - panel.floor) * 0.1;
        const bottom = panel.floor - 15, top = panel.floor + 120;
        const y = v => h - Math.max(0, Math.min(1, (v - bottom) / (top - bottom))) * h;
        ctx.beginPath();
        ctx.moveTo(0, h);
        for (let i = 0; i < points.length; i++) {
            const x = (i + 0.5) / points.length * w;
            ctx.lineTo(x, points[i] > 0 ? y(points[i]) : h);
        }
        ctx.lineTo(w, h);
        ctx.closePath();
        ctx.fillStyle = 'rgba(56, 189, 248, 0.18)';
        ctx.fill();
        ctx.strokeStyle = '#38bdf8';
        ctx.lineWidth = Math.max(1, (window.devicePixelRatio || 1));
        ctx.stroke();
    }

    function drawWaterfall(panel, points) {
        const canvas = panel.waterfall, ctx = canvas.getContext('2d');
        const w = canvas.width, h = canvas.height;
        // Scroll down a pixel and paint the new row on top
        ctx.drawImage(canvas, 0, 0, w, h - 1, 0, 1, w, h - 1);
        const row = ctx.createImageData(w, 1);
        const floor = panel.floor ?? 0;
        for (let x = 0; x < w; x++) {
            const v = points[Math.min(points.length - 1, Math.floor(x / w * points.length))];
            const t = v > 0 ? Math.max(0, Math.min(1, (v - floor) / 90)) : 0;
            row.data[4 * x] = Math.round(15 + 60 * t + 180 * t * t);
            row.data[4 * x + 1] = Math.round(23 + 160 * t);
            row.data[4 * x + 2] = Math.round(42 + 200 * t * (1 - t * 0.6));
            row.data[4 * x + 3] = 255;
        }
        ctx.putImageData(row, 0, 0);
    }

    function frame(id, bytes) {
        const panel = panels.get(id);
        if (!panel || !bytes || bytes.length < 3 || bytes[0] !== 2) return;
        const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        const count = view.getUint16(1, true);
        if (bytes.length < 3 + count) return;
        const points = bytes.subarray(3, 3 + count);
        panel.last = points.slice();
        drawSpectrum(panel, points);
        drawWaterfall(panel, points);
    }

    function dispose(id) {
        const panel = panels.get(id);
        if (!panel) return;
        panel.resize.disconnect();
        panels.delete(id);
    }

    return { init, frame, dispose };
})();
