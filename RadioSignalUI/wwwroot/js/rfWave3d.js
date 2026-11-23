// RF Calculator: a 3D view of one radio wave at its true physical size, drawn on a 2D canvas with a small
// perspective camera (no WebGL library needed, so it works offline). Everything in the scene is in metres:
//  • the wave travels along +x for a couple of wavelengths, with the electric field (E) and magnetic field (H)
//    at right angles to each other and to the direction of travel,
//  • a half-wave dipole at the start is the antenna sending it, at its real cut length,
//  • an everyday object (coin, card, banana, person, bus, football field) stands beside it at its real size,
//  • a ground grid with a stated square size.
// The field amplitude is not a size (a field has strength, not height), so it is drawn at a fixed fraction of λ.
// Drag to orbit, scroll to zoom, double-click to reset. Animation stops while the canvas is off screen.
window.rfWave3d = (function () {
    const scenes = new Map();

    const COLORS = {
        e: '#f97316',
        h: '#38bdf8',
        axis: '#64748b',
        grid: 'rgba(100, 116, 139, 0.22)',
        gridEdge: 'rgba(100, 116, 139, 0.45)',
        dim: '#e2e8f0',
        dipole: '#e2e8f0',
        feed: '#ef4444',
        pattern: '#c084fc',
        label: '#e2e8f0',
        labelBg: 'rgba(11, 18, 32, 0.78)',
    };
    const FOV = 45 * Math.PI / 180;
    const DEFAULT_VIEW = { yaw: 0.6, pitch: 0.32, zoom: 1 };

    // ---------- small vector helpers ----------
    const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
    const add = (a, b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
    const mul = (a, s) => [a[0] * s, a[1] * s, a[2] * s];
    const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
    const norm = a => { const l = Math.hypot(a[0], a[1], a[2]) || 1; return [a[0] / l, a[1] / l, a[2] / l]; };

    // ---------- public API ----------
    function init(canvasId, opts) {
        dispose(canvasId);
        const canvas = document.getElementById(canvasId);
        if (!canvas) return;
        const s = {
            canvas,
            ctx: canvas.getContext('2d'),
            opts: opts || {},
            view: { ...DEFAULT_VIEW },
            phase: 0,
            last: 0,
            raf: 0,
            visible: true,
            dpr: 1, w: 0, h: 0,
            drag: null,
        };
        scenes.set(canvasId, s);

        s.resize = () => {
            const r = canvas.getBoundingClientRect();
            s.dpr = window.devicePixelRatio || 1;
            s.w = Math.max(1, r.width);
            s.h = Math.max(1, r.height);
            canvas.width = Math.round(s.w * s.dpr);
            canvas.height = Math.round(s.h * s.dpr);
            schedule(s);
        };
        s.ro = new ResizeObserver(s.resize);
        s.ro.observe(canvas);
        s.io = new IntersectionObserver(entries => {
            s.visible = entries.some(e => e.isIntersecting);
            schedule(s);
        });
        s.io.observe(canvas);
        s.onVisibility = () => schedule(s);
        document.addEventListener('visibilitychange', s.onVisibility);

        s.onDown = e => {
            s.drag = { x: e.clientX, y: e.clientY, yaw: s.view.yaw, pitch: s.view.pitch };
            canvas.setPointerCapture(e.pointerId);
        };
        s.onMove = e => {
            if (!s.drag) return;
            s.view.yaw = s.drag.yaw - (e.clientX - s.drag.x) * 0.008;
            s.view.pitch = Math.max(-1.2, Math.min(1.45, s.drag.pitch + (e.clientY - s.drag.y) * 0.008));
            schedule(s);
        };
        s.onUp = () => { s.drag = null; };
        s.onWheel = e => {
            e.preventDefault();
            s.view.zoom = Math.max(0.15, Math.min(6, s.view.zoom * Math.exp(e.deltaY * 0.0012)));
            schedule(s);
        };
        s.onDbl = () => { s.view = { ...DEFAULT_VIEW }; schedule(s); };
        canvas.addEventListener('pointerdown', s.onDown);
        canvas.addEventListener('pointermove', s.onMove);
        canvas.addEventListener('pointerup', s.onUp);
        canvas.addEventListener('pointercancel', s.onUp);
        canvas.addEventListener('wheel', s.onWheel, { passive: false });
        canvas.addEventListener('dblclick', s.onDbl);

        s.resize();
    }

    function update(canvasId, opts) {
        const s = scenes.get(canvasId);
        if (!s) { init(canvasId, opts); return; }
        s.opts = opts || {};
        schedule(s);
    }

    function resetView(canvasId) {
        const s = scenes.get(canvasId);
        if (!s) return;
        s.view = { ...DEFAULT_VIEW };
        schedule(s);
    }

    function dispose(canvasId) {
        const s = scenes.get(canvasId);
        if (!s) return;
        cancelAnimationFrame(s.raf);
        s.ro.disconnect();
        s.io.disconnect();
        document.removeEventListener('visibilitychange', s.onVisibility);
        const c = s.canvas;
        c.removeEventListener('pointerdown', s.onDown);
        c.removeEventListener('pointermove', s.onMove);
        c.removeEventListener('pointerup', s.onUp);
        c.removeEventListener('pointercancel', s.onUp);
        c.removeEventListener('wheel', s.onWheel);
        c.removeEventListener('dblclick', s.onDbl);
        scenes.delete(canvasId);
    }

    // ---------- frame loop ----------
    function active(s) { return s.visible && !document.hidden; }

    function schedule(s) {
        if (s.raf || !active(s)) return;
        s.raf = requestAnimationFrame(t => frame(s, t));
    }

    function frame(s, t) {
        s.raf = 0;
        if (!scenes.has(s.canvas.id)) return;
        const o = s.opts;
        const dt = s.last ? Math.min(0.1, (t - s.last) / 1000) : 0;
        s.last = t;
        if (o.playing) s.phase = (s.phase + dt * 2 * Math.PI / (o.secondsPerCycle || 1.6)) % (2 * Math.PI);
        draw(s);
        if (o.playing) schedule(s); else s.last = 0;
    }

    // ---------- scene ----------
    function build(o) {
        const lam = o.wavelengthM;
        const cycles = o.cycles || 2;
        const L = lam * cycles;
        const A = lam * 0.3;
        const monopole = o.antenna === 'monopole';
        const antennaLen = o.antennaM || (monopole ? lam / 4 : lam / 2);
        // How far the antenna reaches below its feed point: half a dipole, or a monopole's mirror image
        const reach = monopole ? antennaLen : antennaLen / 2;
        // The pattern's largest radius. A monopole puts the same power into half the space: √2 the field
        const patternR = lam * 0.4 * (monopole ? Math.SQRT2 : 1);
        const horizontal = o.polarization === 'horizontal' && !monopole;
        const below = Math.max(A, horizontal ? A : reach, o.showPattern && horizontal ? patternR : 0);
        const ref = o.reference || { key: 'banana', sizeM: 0.18 };
        const groundY = -(below + lam * 0.15);
        const refShape = referenceShape(ref.key, ref.sizeM);
        // In front of the wave (toward +z, where the camera starts), clear of the field and the dipole
        const refZ = A + lam * 0.35 + (refShape.flat ? refShape.depth / 2 : 0);
        // Centred under the wave, so its label stays clear of the dipole's
        const refX = (L - refShape.width) / 2;
        const box = {
            min: [Math.min(o.showPattern ? -patternR : -lam * 0.1, refX), groundY, -A - lam * 0.2],
            max: [Math.max(L + lam * 0.3, refX + refShape.width), Math.max(A + lam * 0.3, groundY + refShape.height),
                refZ + (refShape.flat ? refShape.depth / 2 : lam * 0.1)],
        };
        return { lam, cycles, L, A, monopole, antennaLen, reach, patternR, horizontal, ref, refShape, refX, refZ, groundY, box };
    }

    function camera(s, sc) {
        const center = mul(add(sc.box.min, sc.box.max), 0.5);
        const radius = Math.hypot(...sub(sc.box.max, sc.box.min)) / 2;
        const aspect = s.w / s.h;
        const fit = radius / Math.sin(FOV / 2) / Math.min(1, aspect);
        const D = fit * 0.68 * s.view.zoom;
        const { yaw, pitch } = s.view;
        const pos = add(center, [D * Math.cos(pitch) * Math.sin(yaw), D * Math.sin(pitch), D * Math.cos(pitch) * Math.cos(yaw)]);
        const f = norm(sub(center, pos));
        const r = norm(cross(f, [0, 1, 0]));
        const u = cross(r, f);
        const F = s.h / 2 / Math.tan(FOV / 2);
        const near = D * 0.02;
        return {
            pos, f, r, u, F, near,
            project(p) {
                const d = sub(p, pos);
                const z = dot(d, f);
                if (z < near) return null;
                return [s.w / 2 + dot(d, r) / z * F, s.h / 2 - dot(d, u) / z * F, z];
            },
            depth(p) { return dot(sub(p, pos), f); },
        };
    }

    function draw(s) {
        const { ctx, opts: o } = s;
        ctx.setTransform(s.dpr, 0, 0, s.dpr, 0, 0);
        ctx.clearRect(0, 0, s.w, s.h);
        if (!o.wavelengthM || !isFinite(o.wavelengthM)) return;

        const sc = build(o);
        const cam = camera(s, sc);

        labelQueue = [];
        const gridStep = drawGrid(ctx, cam, sc, o.imperial);
        if (sc.refShape.flat) drawReference(ctx, cam, sc, o);

        const waveDepth = cam.depth([sc.L / 2, 0, 0]);
        const refDepth = cam.depth([sc.refX + sc.refShape.width / 2, sc.groundY + sc.refShape.height / 2, sc.refZ]);
        if (!sc.refShape.flat && refDepth > waveDepth) drawReference(ctx, cam, sc, o);
        drawWave(ctx, cam, sc, o, s.phase);
        if (!sc.refShape.flat && refDepth <= waveDepth) drawReference(ctx, cam, sc, o);

        drawDimensions(ctx, cam, sc, o);
        const queued = labelQueue;
        labelQueue = null;
        queued.forEach(paint => paint());
        drawHud(ctx, s, o, gridStep);
    }

    function polyline(ctx, cam, pts, color, width, dash) {
        ctx.strokeStyle = color;
        ctx.lineWidth = width;
        ctx.setLineDash(dash || []);
        ctx.beginPath();
        let pen = false;
        for (const p of pts) {
            const q = cam.project(p);
            if (!q) { pen = false; continue; }
            if (pen) ctx.lineTo(q[0], q[1]); else ctx.moveTo(q[0], q[1]);
            pen = true;
        }
        ctx.stroke();
        ctx.setLineDash([]);
    }

    function arrowHead(ctx, cam, tip, back, color, size) {
        const a = cam.project(tip), b = cam.project(back);
        if (!a || !b) return;
        const ang = Math.atan2(a[1] - b[1], a[0] - b[0]);
        ctx.fillStyle = color;
        ctx.beginPath();
        ctx.moveTo(a[0], a[1]);
        ctx.lineTo(a[0] - size * Math.cos(ang - 0.4), a[1] - size * Math.sin(ang - 0.4));
        ctx.lineTo(a[0] - size * Math.cos(ang + 0.4), a[1] - size * Math.sin(ang + 0.4));
        ctx.closePath();
        ctx.fill();
    }

    // Labels are queued while the scene draws and painted last, so nothing in the scene covers them
    let labelQueue = null;

    function label(ctx, cam, p, text, color, align) {
        const q = cam.project(p);
        if (!q || !text) return;
        if (labelQueue) { labelQueue.push(() => paintLabel(ctx, q, text, color, align)); return; }
        paintLabel(ctx, q, text, color, align);
    }

    function paintLabel(ctx, q, text, color, align) {
        ctx.font = '600 12px system-ui, sans-serif';
        const w = ctx.measureText(text).width;
        let x = align === 'left' ? q[0] : align === 'right' ? q[0] - w - 10 : q[0] - w / 2 - 5;
        // Keep it on the canvas
        const cw = ctx.canvas.width / (window.devicePixelRatio || 1);
        x = Math.max(4, Math.min(cw - w - 14, x));
        ctx.fillStyle = COLORS.labelBg;
        ctx.beginPath();
        ctx.roundRect(x, q[1] - 10, w + 10, 19, 5);
        ctx.fill();
        ctx.fillStyle = color || COLORS.label;
        ctx.textBaseline = 'middle';
        ctx.fillText(text, x + 5, q[1]);
    }

    // ---------- wave and antenna ----------
    function fieldAt(x, sc, o, phase) {
        const k = 2 * Math.PI / sc.lam;
        const th = k * x - phase;
        const A = sc.A;
        switch (o.polarization) {
            case 'horizontal':
                return { e: [x, 0, A * Math.sin(th)], h: [x, A * Math.sin(th), 0] };
            case 'circular':
                return {
                    e: [x, A * Math.cos(th), A * Math.sin(th)],
                    h: [x, -A * Math.sin(th), A * Math.cos(th)],
                };
            default:
                return { e: [x, A * Math.sin(th), 0], h: [x, 0, A * Math.sin(th)] };
        }
    }

    function drawWave(ctx, cam, sc, o, phase) {
        const { L, lam } = sc;
        // Axis: the direction of travel
        const axisEnd = [L + lam * 0.25, 0, 0];
        polyline(ctx, cam, [[0, 0, 0], axisEnd], COLORS.axis, 1.5);
        arrowHead(ctx, cam, axisEnd, [L, 0, 0], COLORS.axis, 10);

        if (o.showPattern) drawPattern(ctx, cam, sc);
        drawAntenna(ctx, cam, sc, o);

        const steps = Math.round(sc.cycles * 96);
        const stems = Math.round(sc.cycles * 16);
        const e = [], h = [];
        for (let i = 0; i <= steps; i++) {
            const f = fieldAt(L * i / steps, sc, o, phase);
            e.push(f.e);
            h.push(f.h);
        }
        const fields = [];
        if (o.showH) fields.push({ pts: h, color: COLORS.h, get: f => f.h });
        fields.push({ pts: e, color: COLORS.e, get: f => f.e });
        // The field further from the camera first
        fields.sort((a, b) => cam.depth(b.pts[steps >> 2]) - cam.depth(a.pts[steps >> 2]));
        for (const fld of fields) {
            ctx.globalAlpha = 0.45;
            for (let i = 0; i <= stems; i++) {
                const x = L * i / stems;
                polyline(ctx, cam, [[x, 0, 0], fld.get(fieldAt(x, sc, o, phase))], fld.color, 1);
            }
            ctx.globalAlpha = 1;
            polyline(ctx, cam, fld.pts, fld.color, 2.5);
        }
    }

    function drawAntenna(ctx, cam, sc, o) {
        const { lam } = sc;
        let tip;
        if (sc.monopole) {
            // A ¼-wave whip on four radials, on a mast down to the ground. The radials mirror the whip: below them,
            // dashed, is the image that makes the whole thing behave like a dipole above the radials.
            const h = sc.antennaLen;
            const gap = Math.min(h * 0.04, lam * 0.008);
            polyline(ctx, cam, [[0, sc.groundY, 0], [0, -gap, 0]], COLORS.axis, 2);
            polyline(ctx, cam, [[0, -gap, 0], [0, -h, 0]], 'rgba(226,232,240,0.5)', 2.5, [6, 5]);
            const r = o.radialM || h;
            for (let i = 0; i < 4; i++) {
                const a = Math.PI / 4 + i * Math.PI / 2;
                polyline(ctx, cam, [[0, 0, 0], [r * Math.cos(a), 0, r * Math.sin(a)]], '#94a3b8', 2.5);
            }
            polyline(ctx, cam, [[0, gap, 0], [0, h, 0]], COLORS.dipole, 4);
            label(ctx, cam, [lam * 0.03, -h * 0.75, 0], o.labels?.mirror, 'rgba(226,232,240,0.75)', 'left');
            tip = [0, -h, 0];
        } else {
            const half = sc.antennaLen / 2;
            const gap = Math.min(half * 0.06, lam * 0.01);
            const along = sc.horizontal ? [0, 0, 1] : [0, 1, 0];
            polyline(ctx, cam, [mul(along, gap), mul(along, half)], COLORS.dipole, 4);
            polyline(ctx, cam, [mul(along, -gap), mul(along, -half)], COLORS.dipole, 4);
            tip = sc.horizontal ? [0, 0, -half] : [0, -half, 0];
        }
        const feed = cam.project([0, 0, 0]);
        if (feed) {
            ctx.fillStyle = COLORS.feed;
            ctx.beginPath();
            ctx.arc(feed[0], feed[1], 3.5, 0, 2 * Math.PI);
            ctx.fill();
        }
        // Below the antenna, where the reference object's label (above it) can't collide
        label(ctx, cam, add(tip, [0, -lam * 0.06, 0]), o.labels?.antenna, COLORS.dipole, 'right');
    }

    // Field strength of a half-wave dipole at angle θ from its wire, relative to broadside
    function dipoleGain(theta) {
        const s = Math.sin(theta);
        return Math.abs(s) < 1e-6 ? 0 : Math.abs(Math.cos(Math.PI / 2 * Math.cos(theta)) / s);
    }

    // The radiation pattern as a wire-frame doughnut around the antenna (half a doughnut, on the radials, for a
    // monopole). Its radius in each direction is the field strength sent that way.
    function drawPattern(ctx, cam, sc) {
        const axis = sc.horizontal ? [0, 0, 1] : [0, 1, 0];
        const p1 = sc.horizontal ? [1, 0, 0] : [1, 0, 0];
        const p2 = sc.horizontal ? [0, 1, 0] : [0, 0, 1];
        const thetaMax = sc.monopole ? Math.PI / 2 : Math.PI;
        const point = (theta, phi) => {
            const r = sc.patternR * dipoleGain(theta);
            return add(add(mul(axis, r * Math.cos(theta)), mul(p1, r * Math.sin(theta) * Math.cos(phi))),
                mul(p2, r * Math.sin(theta) * Math.sin(phi)));
        };
        ctx.globalAlpha = 0.5;
        const n = 48;
        for (let m = 0; m < 12; m++) {
            const phi = m * Math.PI / 6;
            const pts = [];
            for (let i = 0; i <= n; i++) pts.push(point(thetaMax * i / n, phi));
            polyline(ctx, cam, pts, COLORS.pattern, 1);
        }
        for (const deg of [30, 50, 70, 90, 110, 130, 150]) {
            const theta = deg * Math.PI / 180;
            if (theta > thetaMax + 1e-9) continue;
            const pts = [];
            for (let i = 0; i <= n; i++) pts.push(point(theta, 2 * Math.PI * i / n));
            polyline(ctx, cam, pts, COLORS.pattern, deg === 90 ? 1.6 : 1);
        }
        ctx.globalAlpha = 1;
    }

    // ---------- dimensions ----------
    function dimension(ctx, cam, a, b, tickDir, text, color) {
        polyline(ctx, cam, [a, b], color, 1.25);
        polyline(ctx, cam, [add(a, tickDir), sub(a, tickDir)], color, 1.25);
        polyline(ctx, cam, [add(b, tickDir), sub(b, tickDir)], color, 1.25);
        arrowHead(ctx, cam, a, add(a, mul(sub(b, a), 0.05)), color, 7);
        arrowHead(ctx, cam, b, add(b, mul(sub(a, b), 0.05)), color, 7);
        label(ctx, cam, mul(add(a, b), 0.5), text, color);
    }

    function drawDimensions(ctx, cam, sc, o) {
        const { lam, A } = sc;
        // One wavelength, crest to crest, above the wave
        const y = A + lam * 0.16;
        const start = lam * 0.25;
        dimension(ctx, cam, [start, y, 0], [start + lam, y, 0], [0, lam * 0.04, 0], o.labels?.lambda, COLORS.dim);
        // Guides down to the crests it measures
        polyline(ctx, cam, [[start, y, 0], [start, A, 0]], 'rgba(226,232,240,0.35)', 1, [3, 3]);
        polyline(ctx, cam, [[start + lam, y, 0], [start + lam, A, 0]], 'rgba(226,232,240,0.35)', 1, [3, 3]);
    }

    // ---------- ground ----------
    function niceSteps(imperial) {
        if (!imperial) {
            const out = [];
            for (let e = -4; e <= 4; e++) for (const m of [1, 2, 5]) out.push({ m: m * Math.pow(10, e) });
            return out;
        }
        const inch = 0.0254, foot = 0.3048;
        return [0.125, 0.25, 0.5, 1, 2, 3, 6].map(i => ({ m: i * inch, imperial: true }))
            .concat([1, 2, 5, 10, 25, 50, 100, 250, 500, 1000, 2500].map(f => ({ m: f * foot, imperial: true })))
            .concat([1, 2, 5].map(mi => ({ m: mi * 1609.344, imperial: true })));
    }

    function drawGrid(ctx, cam, sc, imperial) {
        const { min, max } = sc.box;
        const span = Math.max(max[0] - min[0], max[2] - min[2]);
        const target = span / 12;
        const step = niceSteps(imperial).reduce((best, s) =>
            Math.abs(Math.log(s.m / target)) < Math.abs(Math.log(best.m / target)) ? s : best);
        const g = step.m;
        const pad = span * 0.12;
        const x0 = Math.floor((min[0] - pad) / g) * g, x1 = Math.ceil((max[0] + pad) / g) * g;
        const z0 = Math.floor((min[2] - pad) / g) * g, z1 = Math.ceil((max[2] + pad) / g) * g;
        const y = sc.groundY;
        const lines = Math.round((x1 - x0) / g) + Math.round((z1 - z0) / g);
        if (lines > 400) return g;
        for (let x = x0; x <= x1 + g / 2; x += g)
            polyline(ctx, cam, [[x, y, z0], [x, y, z1]], COLORS.grid, 1);
        for (let z = z0; z <= z1 + g / 2; z += g)
            polyline(ctx, cam, [[x0, y, z], [x1, y, z]], COLORS.grid, 1);
        polyline(ctx, cam, [[x0, y, z0], [x1, y, z0], [x1, y, z1], [x0, y, z1], [x0, y, z0]], COLORS.gridEdge, 1);
        return g;
    }

    // ---------- reference objects ----------
    // Each shape is drawn in a plane: upright ones in the x-y plane (u along x, v up), flat ones on the ground.
    function referenceShape(key, size) {
        switch (key) {
            case 'coin': return { width: size, height: size, flat: false };
            case 'card': return { width: size, height: 0, depth: size * 0.631, flat: true }; // lying on a table
            case 'person': return { width: size * 0.31, height: size, flat: false };
            case 'bus': return { width: size, height: size * 0.27, flat: false };
            case 'field': return { width: size, height: 0, depth: size * 0.445, flat: true };
            default: return { width: size, height: size * 0.36, flat: false }; // banana
        }
    }

    function shapePath(ctx, cam, toWorld, pts) {
        ctx.beginPath();
        let ok = false;
        for (let i = 0; i < pts.length; i++) {
            const q = cam.project(toWorld(pts[i][0], pts[i][1]));
            if (!q) return false;
            if (i === 0) ctx.moveTo(q[0], q[1]); else ctx.lineTo(q[0], q[1]);
            ok = true;
        }
        ctx.closePath();
        return ok;
    }

    function fillShape(ctx, cam, toWorld, pts, fill, stroke, lw) {
        if (!shapePath(ctx, cam, toWorld, pts)) return;
        if (fill) { ctx.fillStyle = fill; ctx.fill(); }
        if (stroke) { ctx.strokeStyle = stroke; ctx.lineWidth = lw || 1; ctx.stroke(); }
    }

    const circle = (cx, cy, r, n = 28) =>
        Array.from({ length: n }, (_, i) => [cx + r * Math.cos(2 * Math.PI * i / n), cy + r * Math.sin(2 * Math.PI * i / n)]);

    const rect = (x, y, w, h) => [[x, y], [x + w, y], [x + w, y + h], [x, y + h]];

    function roundRect(x, y, w, h, r, n = 6) {
        const pts = [];
        const corners = [[x + w - r, y + r, -Math.PI / 2], [x + w - r, y + h - r, 0], [x + r, y + h - r, Math.PI / 2], [x + r, y + r, Math.PI]];
        for (const [cx, cy, a0] of corners)
            for (let i = 0; i <= n; i++) {
                const a = a0 + (Math.PI / 2) * i / n;
                pts.push([cx + r * Math.cos(a), cy + r * Math.sin(a)]);
            }
        return pts;
    }

    function drawReference(ctx, cam, sc, o) {
        const { key, sizeM: S } = sc.ref;
        const shape = sc.refShape;
        const ox = sc.refX, oy = sc.groundY, oz = sc.refZ;
        const upright = (u, v) => [ox + u, oy + v, oz];
        const flat = (u, v) => [ox + u, oy, oz + v];

        switch (key) {
            case 'coin': {
                const r = S / 2;
                fillShape(ctx, cam, upright, circle(r, r, r), '#cbd5e1', '#64748b', 1.5);
                fillShape(ctx, cam, upright, circle(r, r, r * 0.78), null, '#94a3b8', 1);
                break;
            }
            case 'card': {
                // Lying face up, its top edge away from the viewer
                const h = shape.depth;
                const face = (u, v) => flat(u, h / 2 - v);
                fillShape(ctx, cam, face, roundRect(0, 0, S, h, h * 0.06), '#1d4ed8', '#93c5fd', 1.5);
                fillShape(ctx, cam, face, roundRect(S * 0.1, h * 0.3, S * 0.15, h * 0.22, h * 0.03), '#fbbf24', null);
                fillShape(ctx, cam, face, rect(S * 0.1, h * 0.72, S * 0.6, h * 0.07), 'rgba(219,234,254,0.6)', null);
                break;
            }
            case 'person': {
                const k = S / 1.75, cx = shape.width / 2;
                const body = [[-0.05, 1.53], [-0.2, 1.46], [-0.26, 1.38], [-0.27, 0.86], [-0.21, 0.86], [-0.19, 1.22],
                    [-0.17, 0.95], [-0.16, 0], [-0.04, 0], [0, 0.82], [0.04, 0], [0.16, 0], [0.17, 0.95], [0.19, 1.22],
                    [0.21, 0.86], [0.27, 0.86], [0.26, 1.38], [0.2, 1.46], [0.05, 1.53]]
                    .map(([u, v]) => [cx + u * k, v * k]);
                fillShape(ctx, cam, upright, body, '#a78bfa', '#ddd6fe', 1.25);
                fillShape(ctx, cam, upright, circle(cx, 1.64 * k, 0.11 * k), '#a78bfa', '#ddd6fe', 1.25);
                break;
            }
            case 'bus': {
                const H = shape.height;
                fillShape(ctx, cam, upright, roundRect(0, H * 0.13, S, H * 0.87, H * 0.08), '#eab308', '#713f12', 1.5);
                for (let i = 0; i < 8; i++)
                    fillShape(ctx, cam, upright, rect(S * (0.14 + i * 0.095), H * 0.58, S * 0.075, H * 0.25), '#1e293b', null);
                fillShape(ctx, cam, upright, rect(S * 0.02, H * 0.4, S * 0.07, H * 0.43), '#1e293b', null);
                for (const wx of [0.2, 0.8])
                    fillShape(ctx, cam, upright, circle(S * wx, H * 0.15, H * 0.15), '#0f172a', '#475569', 1);
                break;
            }
            case 'field': {
                const D = shape.depth, z = -D / 2, ez = S * 0.0833;
                fillShape(ctx, cam, flat, rect(0, z, S, D), 'rgba(22, 101, 52, 0.55)', '#e2e8f0', 1.5);
                fillShape(ctx, cam, flat, rect(0, z, ez, D), 'rgba(20, 83, 45, 0.75)', null);
                fillShape(ctx, cam, flat, rect(S - ez, z, ez, D), 'rgba(20, 83, 45, 0.75)', null);
                // Goal lines and every ten yards between them
                for (let i = 0; i <= 10; i++) {
                    const x = ez + i * (S - 2 * ez) / 10;
                    polyline(ctx, cam, [flat(x, z), flat(x, z + D)], 'rgba(226,232,240,0.55)', 1);
                }
                break;
            }
            default: { // banana, lying on its side with the ends curling up
                const n = 24, top = [], bot = [];
                for (let i = 0; i <= n; i++) {
                    const t = i / n;
                    const u = t * S;
                    const mid = S * 0.2 * (1 - Math.sin(Math.PI * t)) + S * 0.08;
                    const half = S * (0.09 * Math.pow(Math.sin(Math.PI * t), 0.7) + 0.012);
                    top.push([u, mid + half]);
                    bot.push([u, mid - half]);
                }
                fillShape(ctx, cam, upright, top.concat(bot.reverse()), '#facc15', '#a16207', 1.5);
                fillShape(ctx, cam, upright, rect(-S * 0.05, S * 0.27, S * 0.06, S * 0.035), '#78350f', null);
                break;
            }
        }
        const top = shape.flat ? [ox + S / 2, oy, oz - shape.depth / 2] : [ox + shape.width / 2, oy + shape.height, oz];
        label(ctx, cam, add(top, [0, sc.lam * 0.08, 0]), o.labels?.reference, '#fde68a');
    }

    // ---------- screen overlay ----------
    function fmtLen(m, imperial) {
        const sig = v => (+v.toPrecision(3)).toString();
        if (imperial) {
            if (m >= 1609.344) return sig(m / 1609.344) + ' mi';
            if (m >= 0.3048) return sig(m / 0.3048) + ' ft';
            return sig(m / 0.0254) + ' in';
        }
        if (m >= 1000) return sig(m / 1000) + ' km';
        if (m >= 1) return sig(m) + ' m';
        if (m >= 0.01) return sig(m * 100) + ' cm';
        return sig(m * 1000) + ' mm';
    }

    function drawHud(ctx, s, o, gridStep) {
        ctx.font = '600 13px system-ui, sans-serif';
        ctx.textBaseline = 'top';
        ctx.fillStyle = '#f8fafc';
        ctx.fillText(o.hud?.title || '', 12, 10);
        ctx.font = '12px system-ui, sans-serif';
        let x = 12, y = 30;
        const legend = [[COLORS.e, 'Electric field (E)']];
        if (o.showH) legend.push([COLORS.h, 'Magnetic field (H)']);
        if (o.showPattern) legend.push([COLORS.pattern, 'Radiation pattern']);
        legend.push([COLORS.axis, 'Direction of travel']);
        for (const [c, t] of legend) {
            const w = 19 + ctx.measureText(t).width;
            if (x > 12 && x + w > s.w - 12) { x = 12; y += 18; } // wrap
            ctx.fillStyle = c;
            ctx.fillRect(x, y + 5, 14, 3);
            ctx.fillStyle = '#cbd5e1';
            ctx.fillText(t, x + 19, y);
            x += w + 16;
        }
        ctx.textBaseline = 'bottom';
        ctx.fillStyle = '#94a3b8';
        const info = [o.hud?.slow, 'grid squares: ' + fmtLen(gridStep, o.imperial)].filter(Boolean).join(' · ');
        ctx.fillText(info, 12, s.h - 10);
        const hint = 'drag to orbit · scroll to zoom · double-click to reset';
        const hintW = ctx.measureText(hint).width;
        // On a narrow canvas the hint goes on the line above
        const hintY = 12 + ctx.measureText(info).width + 24 + hintW > s.w ? s.h - 28 : s.h - 10;
        ctx.fillStyle = '#64748b';
        ctx.fillText(hint, s.w - 12 - hintW, hintY);
    }

    return { init, update, resetView, dispose };
})();
