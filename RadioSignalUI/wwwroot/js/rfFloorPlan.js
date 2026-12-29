// RF Calculator: the floor plan. A plan image (or a blank 20 × 15 m sheet) is the drawing surface; the user sets its
// scale by drawing a line of known length, draws walls of chosen materials, and places transmitters. The heatmap is
// the multi-wall model: free-space path loss over the straight line from each transmitter, plus the loss of every
// wall that line crosses at the angle it crosses it (tables worked out in C# from ITU-R P.2040, one per transmitter
// frequency and wall type). Each spot shows the strongest transmitter there.
//
// Everything is in plan pixels (pixels of the uploaded image); metresPerPixel turns them into metres. Walls, the
// image and the scale live here and are kept in IndexedDB; the transmitters belong to Blazor, which is told when
// one is placed, moved or removed, and they are saved with the plan so a reload brings everything back.
//
// What is on screen is a working copy. It can also be saved under a name, as a .plan file the server keeps
// (FloorPlanLibrary); s.file is the one the working copy came from or was last saved to, if any.
window.rfFloorPlan = (function () {
    const plans = new Map();

    const BLANK = { w: 1000, h: 750, mpp: 0.02 };        // a 20 m × 15 m sheet when there is no image

    // What the page starts with when there is no plan of the user's to bring back: a small house, 14 × 9 m, on the
    // blank sheet (50 px to the metre), with a sensor in the living room. Doors and windows lie along their walls.
    // The concrete garage and middle wall, the metal garage door and fridge, and the sensor's low power (0 dBm) are there to
    // give the heatmap its range: a 20 dBm router behind plasterboard and wood is strong everywhere in a house this size.
    const HOUSE = {
        walls: [
            [150, 150, 850, 150, 'exterior-frame'], [850, 150, 850, 400, 'exterior-frame'],     // outside
            [500, 600, 150, 600, 'exterior-frame'], [150, 600, 150, 150, 'exterior-frame'],
            [500, 150, 500, 400, 'concrete'], [150, 400, 500, 400, 'stud'],                     // living room over kitchen
            [500, 320, 850, 320, 'stud'], [680, 150, 680, 320, 'stud'],                         // hall, two bedrooms
            [500, 400, 850, 400, 'concrete'], [850, 400, 850, 600, 'concrete'],                 // garage
            [850, 600, 760, 600, 'concrete'], [600, 600, 500, 600, 'concrete'], [500, 600, 500, 400, 'concrete'],
            [600, 600, 760, 600, 'metal'],                                                      // garage door
            [270, 412, 310, 412, 'metal'],                                                      // fridge
            [200, 150, 245, 150, 'door-solid'], [180, 600, 225, 600, 'door-solid'],             // front and back
            [400, 400, 445, 400, 'door-hollow'], [500, 338, 500, 382, 'door-hollow'],
            [600, 320, 645, 320, 'door-hollow'], [720, 320, 765, 320, 'door-hollow'], [780, 400, 825, 400, 'door-solid'],
            [320, 150, 420, 150, 'window-double'], [150, 230, 150, 320, 'window-double'],
            [320, 600, 420, 600, 'window-double'], [550, 150, 630, 150, 'window-double'],
            [730, 150, 810, 150, 'window-double'], [850, 200, 850, 270, 'window-double'],
        ],
        sensor: { x: 300, y: 260 },
    };

    const MAX_IMAGE_PX = 4096;
    const FULL_CELLS = 60000, DRAG_CELLS = 7000;         // heatmap resolution: still and while dragging
    const MAX_MARGIN_CELLS = 3;                          // up to this many times the cells when it reaches past the plan
    const SNAP_PX = 10, ANGLE_SNAP_DEG = 6;
    const C = 299792458;
    // Weak to strong: red at the sensitivity, yellow halfway, green from SPAN_DB above it. The scale is fixed, so a
    // colour means the same margin on every plan, and before and after a calibration.
    const RAMP = ['#b91c1c', '#ef4444', '#f97316', '#facc15', '#a3d635', '#5fcf4a', '#16b455'].map(hex);
    const SPAN_DB = 40;
    const NO_SIGNAL = [100, 116, 139];

    const warn = e => console.warn('rfFloorPlan', e);

    function hex(h) { return [parseInt(h.slice(1, 3), 16), parseInt(h.slice(3, 5), 16), parseInt(h.slice(5, 7), 16)]; }

    // ---------- public API ----------
    async function init(canvasId, dotnet, opts) {
        dispose(canvasId);
        const canvas = document.getElementById(canvasId);
        if (!canvas) return null;
        const s = {
            canvas, ctx: canvas.getContext('2d'), dotnet, opts: opts || {},
            plan: { image: null, img: null, w: BLANK.w, h: BLANK.h, mpp: BLANK.mpp, walls: [] },
            view: { scale: 1, ox: 0, oy: 0 }, fitted: false,
            dpr: 1, w: 0, h: 0,
            draft: null, scaleLine: null, cursor: null, selected: null, drag: null,
            undo: [], nextWallId: 1,
            file: null, baseline: null, dirty: false,
            heat: { canvas: document.createElement('canvas'), dirty: true, coarse: false },
        };
        plans.set(canvasId, s);

        s.resize = () => {
            const r = canvas.getBoundingClientRect();
            if (r.width < 2 || r.height < 2) return;
            s.dpr = window.devicePixelRatio || 1;
            s.w = r.width; s.h = r.height;
            canvas.width = Math.round(s.w * s.dpr);
            canvas.height = Math.round(s.h * s.dpr);
            if (!s.fitted) fit(s);
            draw(s);
        };
        s.ro = new ResizeObserver(s.resize);
        s.ro.observe(canvas);
        bindPointer(s);
        bindFiles(s);

        let saved = await loadSaved();
        // Nothing of the user's in it: no plan, an empty sheet, or the starter house as it came
        if (!saved || (!saved.file && (saved.dirty === false || !hasContent(saved)))) {
            saved = starterHouse(s);
            await adopt(s, saved);
            s.baseline = starterContent(saved);
        } else {
            await adopt(s, saved);
            s.file = saved.file || null;
            // Kept with edits its file doesn't have: no baseline, so it counts as changed until it is saved
            if (s.file && !saved.dirty) s.baseline = contentOf(saved);
            s.dirty = s.file ? !!saved.dirty : hasContent(saved);
        }
        s.resize();
        notifyPlan(s);
        return {
            transmitters: saved.transmitters || [], readings: saved.readings || [], receiver: saved.receiver || null, margin: saved.margin || 0,
            file: s.file, dirty: s.dirty,
        };
    }

    function update(canvasId, opts) {
        const s = plans.get(canvasId);
        if (!s) return;
        const before = JSON.stringify(heatInputs(s));
        const margin = marginPx(s);
        s.opts = opts || {};
        if (marginPx(s) !== margin) {
            fit(s); // the new edge would be out of view, or the plan needlessly small
            // Coarse while the slider moves, sharp once it rests
            s.heat.coarse = true;
            clearTimeout(s.sharpTimer);
            s.sharpTimer = setTimeout(() => {
                if (s.drag) return; // letting go sharpens it
                s.heat.coarse = false;
                s.heat.dirty = true;
                draw(s);
            }, 250);
        }
        if (s.opts.tool !== 'wall') s.draft = null;
        if (s.opts.tool !== 'scale' && !s.opts.scalePending) s.scaleLine = null;
        if (JSON.stringify(heatInputs(s)) !== before) s.heat.dirty = true;
        s.evalDirty = true;
        save(s);
        draw(s);
    }

    // The scale line the user drew is this many metres long
    function setScale(canvasId, metres) {
        const s = plans.get(canvasId);
        if (!s || !s.scaleLine || !(metres > 0)) return;
        const px = Math.hypot(s.scaleLine.x2 - s.scaleLine.x1, s.scaleLine.y2 - s.scaleLine.y1);
        if (px < 1) return;
        s.plan.mpp = metres / px;
        s.scaleLine = null;
        changed(s);
    }

    function cancelScale(canvasId) {
        const s = plans.get(canvasId);
        if (!s) return;
        s.scaleLine = null;
        draw(s);
    }

    function fitView(canvasId) {
        const s = plans.get(canvasId);
        if (!s) return;
        fit(s);
        draw(s);
    }

    function undo(canvasId) {
        const s = plans.get(canvasId);
        if (!s || !s.undo.length) return;
        s.plan.walls = s.undo.pop();
        s.selected = null;
        changed(s, false);
    }

    function clearWalls(canvasId) {
        const s = plans.get(canvasId);
        if (!s || !s.plan.walls.length) return;
        pushUndo(s);
        s.plan.walls = [];
        s.selected = null;
        changed(s, false);
    }

    // ---------- plans saved by name ----------
    // The plan as a file, streamed to the server; markSaved follows once it is kept
    function planFile(canvasId) {
        const s = plans.get(canvasId);
        if (!s) return null;
        const data = snapshot(s);
        s.saving = contentOf(data);
        return new Blob([JSON.stringify(data)], { type: 'application/json' });
    }

    function markSaved(canvasId, file) {
        const s = plans.get(canvasId);
        if (!s || !s.saving) return;
        s.file = file;
        s.baseline = s.saving;
        s.saving = null;
        s.dirty = isDirty(s);
        save(s);
        notifyPlan(s);
    }

    // Puts a saved plan on screen; false when it can't be read, and then nothing changes
    async function openSaved(canvasId, file) {
        const s = plans.get(canvasId);
        if (!s) return false;
        let data;
        try {
            const res = await fetch(`/api/floor-plans/download?file=${encodeURIComponent(file)}`, { cache: 'no-store' });
            if (!res.ok) return false;
            data = await res.json();
            if (data?.version !== 1) return false;
        } catch { return false; }
        await adopt(s, data);
        s.file = file;
        s.baseline = contentOf(data);
        s.dirty = false;
        s.dotnet?.invokeMethodAsync('OnProjectImported', data.transmitters || [], data.readings || [], data.receiver || null, data.margin || 0).catch(warn);
        changed(s, false);
        return true;
    }

    function hasUnsavedChanges(canvasId) {
        const s = plans.get(canvasId);
        return !!s && isDirty(s);
    }

    // Opened from a link to a plan: the section is a long way down the page. The link has done its job, so it is
    // taken out of the address, or a reload would go back to that plan after another was opened.
    function showSection(canvasId) {
        document.getElementById(canvasId)?.closest('details')?.scrollIntoView();
        const url = new URL(location.href);
        url.searchParams.delete('plan');
        history.replaceState(history.state, '', url);
    }

    // Everything a file keeps; the image is held as it is, not copied into the text
    function contentOf(d) {
        return { image: d.image || null, text: JSON.stringify([d.w, d.h, d.mpp, d.walls, d.transmitters, d.readings, d.receiver, d.margin || 0]) };
    }

    function hasContent(d) {
        return !!(d.image || d.walls?.length || d.transmitters?.length || d.readings?.length);
    }

    function starterHouse(s) {
        return {
            version: 1, image: null, w: BLANK.w, h: BLANK.h, mpp: BLANK.mpp,
            walls: HOUSE.walls.map(([x1, y1, x2, y2, type]) => ({ x1, y1, x2, y2, type })),
            // No frequency of its own: it takes the page's
            transmitters: [{ id: 1, name: 'Sensor', ...HOUSE.sensor, powerDbm: 0, gainDbi: 2.15, hz: 0 }],
            readings: [],
            receiver: { gainDbi: s.opts.rxGainDbi, sensitivityDbm: s.opts.sensitivityDbm },
        };
    }

    // The starter house isn't the user's work until they change it, and trying the page at another
    // frequency, or looking further out, isn't that
    function starterContent(d) {
        return contentOf({ ...d, margin: 0, transmitters: d.transmitters.map(t => ({ ...t, hz: 0 })) });
    }

    // With no file, a baseline means the sheet started as the starter house
    function isDirty(s) {
        const now = snapshot(s);
        if (!s.file && !s.baseline) return hasContent(now);
        const c = s.file ? contentOf(now) : starterContent(now);
        return !s.baseline || c.text !== s.baseline.text || c.image !== s.baseline.image;
    }

    // A different plan is on the sheet: saving it must ask for a name, not write over the last one opened
    function detach(s) {
        s.file = null;
        s.baseline = null;
    }

    // Back to the blank sheet: no image, no walls (the transmitters are Blazor's to clear)
    function clearPlan(canvasId) {
        const s = plans.get(canvasId);
        if (!s) return;
        pushUndo(s);
        s.plan = { image: null, img: null, w: BLANK.w, h: BLANK.h, mpp: BLANK.mpp, walls: [] };
        s.selected = null;
        detach(s);
        s.dirty = false;
        fit(s);
        changed(s, false);
    }

    function exportProject(canvasId) {
        const s = plans.get(canvasId);
        if (!s) return;
        const blob = new Blob([JSON.stringify(snapshot(s))], { type: 'application/json' });
        const a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = s.file || 'floor-plan.plan';
        a.click();
        setTimeout(() => URL.revokeObjectURL(a.href), 1000);
    }

    function dispose(canvasId) {
        const s = plans.get(canvasId);
        if (!s) return;
        s.ro.disconnect();
        s.unbind?.forEach(f => f());
        s.unbindPointer?.();
        cancelAnimationFrame(s.raf);
        clearTimeout(s.saveTimer);
        clearTimeout(s.sharpTimer);
        if (s.saveTimer) writeSaved(workingCopy(s));
        plans.delete(canvasId);
    }

    // ---------- plan state ----------
    function snapshot(s) {
        return {
            version: 1,
            image: s.plan.image, w: s.plan.w, h: s.plan.h, mpp: s.plan.mpp,
            walls: s.plan.walls.map(w => ({ x1: w.x1, y1: w.y1, x2: w.x2, y2: w.y2, type: w.type })),
            transmitters: (s.opts.transmitters || []).map(t => ({ id: t.id, name: t.name, x: t.x, y: t.y, powerDbm: t.powerDbm, gainDbi: t.gainDbi, hz: t.hz })),
            // txId is the transmitter the user picked for the reading, or null for the strongest there
            readings: (s.opts.readings || []).map(r => ({ id: r.id, x: r.x, y: r.y, dbm: r.dbm, txId: r.choice ?? null })),
            receiver: { gainDbi: s.opts.rxGainDbi, sensitivityDbm: s.opts.sensitivityDbm },
            margin: s.opts.margin || 0,
        };
    }

    // What the browser keeps between visits: the plan, and which saved file it goes with
    function workingCopy(s) { return { ...snapshot(s), file: s.file, dirty: isDirty(s) }; }

    async function adopt(s, data) {
        const plan = { image: null, img: null, w: BLANK.w, h: BLANK.h, mpp: BLANK.mpp, walls: [] };
        if (data.image) {
            try {
                plan.img = await loadImage(data.image);
                plan.image = data.image;
                plan.w = plan.img.naturalWidth;
                plan.h = plan.img.naturalHeight;
            } catch { /* a broken image falls back to the blank sheet */ }
        }
        plan.mpp = data.mpp > 0 ? data.mpp : (plan.img ? null : BLANK.mpp);
        plan.walls = (data.walls || []).filter(w => [w.x1, w.y1, w.x2, w.y2].every(Number.isFinite))
            .map(w => ({ id: s.nextWallId++, x1: w.x1, y1: w.y1, x2: w.x2, y2: w.y2, type: w.type }));
        s.plan = plan;
        s.opts = { ...s.opts, margin: data.margin || 0 }; // Blazor is told too; here already so the plan fits the view at once
        s.selected = null;
        s.undo = [];
        fit(s);
        s.heat.dirty = true;
        s.evalDirty = true;
    }

    function changed(s, undoable = true) {
        s.heat.dirty = true;
        s.evalDirty = true;
        save(s);
        notifyPlan(s);
        draw(s);
    }

    function notifyPlan(s) {
        s.dotnet?.invokeMethodAsync('OnPlanChanged', {
            hasImage: !!s.plan.img, metresPerPixel: s.plan.mpp, widthPx: s.plan.w, heightPx: s.plan.h,
            wallCount: s.plan.walls.length, canUndo: s.undo.length > 0,
            file: s.file, dirty: s.dirty,
        }).catch(warn);
    }

    function pushUndo(s) {
        s.undo.push(s.plan.walls.map(w => ({ ...w })));
        if (s.undo.length > 100) s.undo.shift();
    }

    function save(s) {
        clearTimeout(s.saveTimer);
        s.saveTimer = setTimeout(() => {
            s.saveTimer = 0;
            const copy = workingCopy(s);
            writeSaved(copy);
            if (copy.dirty !== s.dirty) {
                s.dirty = copy.dirty;
                s.dotnet?.invokeMethodAsync('OnPlanDirty', s.dirty).catch(warn);
            }
        }, 400);
    }

    // ---------- IndexedDB ----------
    function db() {
        return new Promise((resolve, reject) => {
            const req = indexedDB.open('radiosignal-floorplan', 1);
            req.onupgradeneeded = () => req.result.createObjectStore('plans');
            req.onsuccess = () => resolve(req.result);
            req.onerror = () => reject(req.error);
        });
    }

    async function loadSaved() {
        try {
            const d = await db();
            return await new Promise(resolve => {
                const req = d.transaction('plans').objectStore('plans').get('current');
                req.onsuccess = () => resolve(req.result || null);
                req.onerror = () => resolve(null);
            });
        } catch { return null; }
    }

    async function writeSaved(data) {
        try {
            const d = await db();
            d.transaction('plans', 'readwrite').objectStore('plans').put(data, 'current');
        } catch { /* private mode or storage full: the plan just isn't kept */ }
    }

    // ---------- files ----------
    function loadImage(src) {
        return new Promise((resolve, reject) => {
            const img = new Image();
            img.onload = () => resolve(img);
            img.onerror = reject;
            img.src = src;
        });
    }

    function readFile(file, asText) {
        return new Promise((resolve, reject) => {
            const r = new FileReader();
            r.onload = () => resolve(r.result);
            r.onerror = () => reject(r.error);
            asText ? r.readAsText(file) : r.readAsDataURL(file);
        });
    }

    function bindFiles(s) {
        const imageInput = document.getElementById(s.opts.imageInputId);
        const projectInput = document.getElementById(s.opts.projectInputId);
        const onImage = async () => {
            const file = imageInput.files?.[0];
            imageInput.value = '';
            if (!file) return;
            try {
                let src = await readFile(file, false);
                let img = await loadImage(src);
                // Very large scans are shrunk so the plan stays quick to draw and to keep
                const big = Math.max(img.naturalWidth, img.naturalHeight);
                if (big > MAX_IMAGE_PX) {
                    const k = MAX_IMAGE_PX / big;
                    const c = document.createElement('canvas');
                    c.width = Math.round(img.naturalWidth * k);
                    c.height = Math.round(img.naturalHeight * k);
                    c.getContext('2d').drawImage(img, 0, 0, c.width, c.height);
                    src = c.toDataURL('image/png');
                    img = await loadImage(src);
                }
                // The starter house goes, its transmitter included, when the user's own plan comes
                if (!s.file && s.baseline && !isDirty(s))
                    s.dotnet?.invokeMethodAsync('OnProjectImported', [], [], null, null).catch(warn);
                pushUndo(s);
                s.plan = { image: src, img, w: img.naturalWidth, h: img.naturalHeight, mpp: null, walls: [] };
                s.selected = null;
                detach(s);
                fit(s);
                changed(s, false);
            } catch {
                s.dotnet?.invokeMethodAsync('OnPlanError', 'That file could not be read as an image.').catch(warn);
            }
        };
        const onProject = async () => {
            const file = projectInput.files?.[0];
            projectInput.value = '';
            if (!file) return;
            try {
                const data = JSON.parse(await readFile(file, true));
                if (!data || data.version !== 1) throw new Error('not a floor plan');
                await adopt(s, data);
                detach(s);
                s.dotnet?.invokeMethodAsync('OnProjectImported', data.transmitters || [], data.readings || [], data.receiver || null, data.margin || 0).catch(warn);
                changed(s, false);
            } catch {
                s.dotnet?.invokeMethodAsync('OnPlanError', 'That file is not a floor plan saved from here.').catch(warn);
            }
        };
        // The material box is read here as well as by Blazor, so a wall drawn straight after picking a material
        // is drawn in it without waiting for the round trip to the server
        const materialSelect = document.getElementById(s.opts.wallTypeSelectId);
        const onMaterial = () => {
            const type = materialSelect.value;
            s.opts = { ...s.opts, wallType: type };
            if (s.selected && s.selected.type !== type) {
                pushUndo(s);
                s.selected.type = type;
                changed(s);
            }
        };
        // Likewise the tool buttons
        const tools = document.getElementById(s.opts.toolsId);
        const onTool = e => {
            const tool = e.target.closest('[data-plan-tool]')?.dataset.planTool;
            if (!tool) return;
            s.opts = { ...s.opts, tool };
            if (tool !== 'wall') s.draft = null;
            draw(s);
        };
        // A door or window is one piece set into a wall: a run being drawn stops when the material changes
        const onMaterialDraft = () => {
            if (s.draft && isOpening(s, materialSelect.value) !== isOpening(s, s.draft.type)) s.draft = null;
        };
        imageInput?.addEventListener('change', onImage);
        projectInput?.addEventListener('change', onProject);
        materialSelect?.addEventListener('change', onMaterial);
        materialSelect?.addEventListener('change', onMaterialDraft);
        tools?.addEventListener('click', onTool);
        s.unbind = [
            () => tools?.removeEventListener('click', onTool),
            () => materialSelect?.removeEventListener('change', onMaterialDraft),
            () => imageInput?.removeEventListener('change', onImage),
            () => projectInput?.removeEventListener('change', onProject),
            () => materialSelect?.removeEventListener('change', onMaterial),
        ];
    }

    // ---------- view ----------
    // How far the heatmap reaches past each edge of the plan: opts.margin is a share of the plan's longer side
    function marginPx(s) { return Math.max(0, s.opts.margin || 0) * Math.max(s.plan.w, s.plan.h); }

    // The plan and the margin round it, in plan pixels: what the heatmap covers and where things can be placed
    function area(s) {
        const m = marginPx(s);
        return { x: -m, y: -m, w: s.plan.w + 2 * m, h: s.plan.h + 2 * m };
    }

    function inArea(s, x, y) {
        const a = area(s);
        return x >= a.x && y >= a.y && x <= a.x + a.w && y <= a.y + a.h;
    }

    function clampToArea(s, [x, y]) {
        const a = area(s);
        return [Math.max(a.x, Math.min(a.x + a.w, x)), Math.max(a.y, Math.min(a.y + a.h, y))];
    }

    function fit(s) {
        if (s.w < 2) return;
        const pad = 24;
        const k = Math.min((s.w - pad * 2) / area(s).w, (s.h - pad * 2) / area(s).h);
        s.view.scale = k > 0 ? k : 1;
        s.view.ox = (s.w - s.plan.w * s.view.scale) / 2;
        s.view.oy = (s.h - s.plan.h * s.view.scale) / 2;
        s.fitted = true;
    }

    const toScreen = (s, x, y) => [x * s.view.scale + s.view.ox, y * s.view.scale + s.view.oy];
    const toPlan = (s, x, y) => [(x - s.view.ox) / s.view.scale, (y - s.view.oy) / s.view.scale];

    function eventPoint(s, e) {
        const r = s.canvas.getBoundingClientRect();
        return [e.clientX - r.left, e.clientY - r.top];
    }

    // ---------- hit tests and snapping ----------
    function distToSegment(px, py, x1, y1, x2, y2) {
        const dx = x2 - x1, dy = y2 - y1;
        const len2 = dx * dx + dy * dy;
        const t = len2 ? Math.max(0, Math.min(1, ((px - x1) * dx + (py - y1) * dy) / len2)) : 0;
        return Math.hypot(px - (x1 + t * dx), py - (y1 + t * dy));
    }

    // ---------- doors and windows ----------
    function isOpening(s, type) { return !!wallStyle(s, type).opening; }

    // Where an opening sits along a wall, as fractions [a, b] of the wall's length: it must lie along the wall,
    // within the wall's own thickness of its line, and overlap it. Null when it doesn't.
    function cutOf(s, o, h) {
        const hx = h.x2 - h.x1, hy = h.y2 - h.y1;
        const hl2 = hx * hx + hy * hy;
        const ox = o.x2 - o.x1, oy = o.y2 - o.y1;
        const ol = Math.hypot(ox, oy);
        if (!hl2 || !ol) return null;
        const hl = Math.sqrt(hl2);
        if (Math.abs(hx * oy - hy * ox) / (hl * ol) > 0.17) return null; // more than ~10° off the wall
        const tol = s.plan.mpp ? (wallStyle(s, h.type).thicknessM / 2 + 0.1) / s.plan.mpp : 8;
        const off = (x, y) => Math.abs((x - h.x1) * hy - (y - h.y1) * hx) / hl;
        if (off(o.x1, o.y1) > tol || off(o.x2, o.y2) > tol) return null;
        const along = (x, y) => ((x - h.x1) * hx + (y - h.y1) * hy) / hl2;
        const a = Math.max(0, Math.min(along(o.x1, o.y1), along(o.x2, o.y2)));
        const b = Math.min(1, Math.max(along(o.x1, o.y1), along(o.x2, o.y2)));
        return b > a ? [a, b] : null;
    }

    // The walls as the model sees them: a wall with doors or windows in it is cut into the pieces between them,
    // and the openings fill the gaps. Each piece remembers the wall it came from.
    function effectiveWalls(s) {
        const walls = s.plan.walls;
        const openings = walls.filter(w => isOpening(s, w.type));
        if (!openings.length) return walls;
        const out = [];
        for (const w of walls) {
            if (isOpening(s, w.type)) { out.push(w); continue; }
            const cuts = openings.map(o => cutOf(s, o, w)).filter(Boolean).sort((p, q) => p[0] - q[0]);
            if (!cuts.length) { out.push(w); continue; }
            const dx = w.x2 - w.x1, dy = w.y2 - w.y1;
            const piece = (a, b) => {
                if (b - a > 1e-6) out.push({ ...w, x1: w.x1 + dx * a, y1: w.y1 + dy * a, x2: w.x1 + dx * b, y2: w.y1 + dy * b, host: w });
            };
            let t = 0;
            for (const [a, b] of cuts) { piece(t, a); t = Math.max(t, b); }
            piece(t, 1);
        }
        return out;
    }

    // The wall a door or window being drawn near this screen point would go into
    function nearestHost(s, sx, sy) {
        const [px, py] = toPlan(s, sx, sy);
        let best = null, bestD = 16 / s.view.scale;
        for (const w of s.plan.walls) {
            if (isOpening(s, w.type)) continue;
            const d = distToSegment(px, py, w.x1, w.y1, w.x2, w.y2);
            if (d < bestD) { best = w; bestD = d; }
        }
        return best;
    }

    function projectOnto(w, p) {
        const dx = w.x2 - w.x1, dy = w.y2 - w.y1;
        const l2 = dx * dx + dy * dy || 1;
        const t = Math.max(0, Math.min(1, ((p[0] - w.x1) * dx + (p[1] - w.y1) * dy) / l2));
        return [w.x1 + dx * t, w.y1 + dy * t];
    }

    // ---------- readings ----------
    function hitReading(s, sx, sy) {
        const list = s.opts.readings || [];
        for (let i = list.length - 1; i >= 0; i--) {
            const [x, y] = toScreen(s, list[i].x, list[i].y);
            if (Math.hypot(sx - x, sy - y) <= 9) return list[i];
        }
        return null;
    }

    function hitTransmitter(s, sx, sy) {
        const list = s.opts.transmitters || [];
        for (let i = list.length - 1; i >= 0; i--) {
            const [x, y] = toScreen(s, list[i].x, list[i].y);
            if (Math.hypot(sx - x, sy - y) <= 11) return list[i];
        }
        return null;
    }

    function hitWall(s, sx, sy) {
        const [px, py] = toPlan(s, sx, sy);
        let best = null, bestD = 7 / s.view.scale;
        for (const w of s.plan.walls) {
            // A door or window sits on top of its wall, so it wins a click on it
            const d = distToSegment(px, py, w.x1, w.y1, w.x2, w.y2) - (isOpening(s, w.type) ? 4 / s.view.scale : 0);
            if (d < bestD) { best = w; bestD = d; }
        }
        return best;
    }

    // Wall ends within reach of this screen point: [{wall, end: 1|2}]
    function hitEnds(s, sx, sy) {
        const out = [];
        for (const w of s.plan.walls) {
            for (const end of [1, 2]) {
                const [x, y] = toScreen(s, w['x' + end], w['y' + end]);
                if (Math.hypot(sx - x, sy - y) <= SNAP_PX) out.push({ wall: w, end });
            }
        }
        return out;
    }

    // The point to use for the cursor: an existing wall end if one is close, otherwise square to the last point
    function snapPoint(s, sx, sy, from, free, ignore) {
        // A door or window goes into a wall: onto the wall it was started on, or the nearest one
        if (!ignore && s.opts.tool === 'wall' && isOpening(s, s.opts.wallType)) {
            const host = s.draft ? s.draft.host : nearestHost(s, sx, sy);
            if (host) return { p: projectOnto(host, toPlan(s, sx, sy)), snapped: true, host };
        }
        let best = null, bestD = SNAP_PX;
        for (const w of s.plan.walls) {
            if (ignore && ignore.has(w)) continue;
            for (const end of [1, 2]) {
                const [x, y] = toScreen(s, w['x' + end], w['y' + end]);
                const d = Math.hypot(sx - x, sy - y);
                if (d < bestD) { best = [w['x' + end], w['y' + end]]; bestD = d; }
            }
        }
        if (s.draft) {
            for (const p of s.draft.pts) {
                const [x, y] = toScreen(s, p[0], p[1]);
                const d = Math.hypot(sx - x, sy - y);
                if (d < bestD) { best = [p[0], p[1]]; bestD = d; }
            }
        }
        if (best) return { p: best, snapped: true };
        let p = toPlan(s, sx, sy);
        if (from && !free) {
            const dx = p[0] - from[0], dy = p[1] - from[1];
            const len = Math.hypot(dx, dy);
            const ang = Math.atan2(dy, dx) * 180 / Math.PI;
            const near = Math.round(ang / 45) * 45;
            if (len > 0 && Math.abs(ang - near) <= ANGLE_SNAP_DEG) {
                const a = near * Math.PI / 180;
                const along = dx * Math.cos(a) + dy * Math.sin(a);
                p = [from[0] + along * Math.cos(a), from[1] + along * Math.sin(a)];
            }
        }
        return { p, snapped: false };
    }

    // ---------- pointer and keys ----------
    function bindPointer(s) {
        const c = s.canvas;
        const onDown = e => {
            c.focus({ preventScroll: true });
            const [sx, sy] = eventPoint(s, e);
            const tool = s.opts.tool || 'select';
            if (e.button === 1 || (e.button === 0 && e.shiftKey && tool !== 'wall')) {
                s.drag = { kind: 'pan', sx, sy, ox: s.view.ox, oy: s.view.oy };
            } else if (e.button === 2) {
                s.draft = null;
                draw(s);
                return;
            } else if (e.button !== 0) {
                return;
            } else if (tool === 'select') {
                const tx = hitTransmitter(s, sx, sy);
                const reading = tx ? null : hitReading(s, sx, sy);
                const ends = tx || reading ? [] : hitEnds(s, sx, sy);
                const wall = tx || reading || ends.length ? null : hitWall(s, sx, sy);
                if (tx) {
                    s.drag = { kind: 'tx', tx, sx, sy, moved: false };
                } else if (reading) {
                    s.drag = { kind: 'reading', reading, sx, sy, moved: false };
                } else if (ends.length) {
                    pushUndo(s);
                    s.selected = ends[0].wall;
                    s.drag = { kind: 'ends', ends, sx, sy, moved: false };
                } else if (wall) {
                    s.selected = wall;
                    pushUndo(s);
                    // Doors and windows in a wall move with it
                    const riders = isOpening(s, wall.type) ? [] : s.plan.walls
                        .filter(o => isOpening(s, o.type) && cutOf(s, o, wall)).map(o => ({ o, orig: { ...o } }));
                    s.drag = { kind: 'wall', wall, start: toPlan(s, sx, sy), orig: { ...wall }, riders, moved: false };
                } else {
                    s.selected = null;
                    s.drag = { kind: 'pan', sx, sy, ox: s.view.ox, oy: s.view.oy };
                }
                draw(s);
            } else if (tool === 'scale') {
                const p = toPlan(s, sx, sy);
                s.scaleLine = { x1: p[0], y1: p[1], x2: p[0], y2: p[1] };
                s.drag = { kind: 'scale' };
            } else if (tool === 'wall') {
                const from = s.draft?.pts[s.draft.pts.length - 1];
                const { p, host } = snapPoint(s, sx, sy, from, e.altKey);
                if (!s.draft) {
                    s.draft = { pts: [p], type: s.opts.wallType, host };
                } else if (Math.hypot(p[0] - from[0], p[1] - from[1]) * s.view.scale < 3) {
                    s.draft = null; // clicking the last point again (or a double-click) ends the run
                } else {
                    pushUndo(s);
                    const type = s.opts.wallType;
                    s.plan.walls.push({ id: s.nextWallId++, x1: from[0], y1: from[1], x2: p[0], y2: p[1], type });
                    // A door or window is one piece; closing a shape back on its first point ends the run too
                    const first = s.draft.pts[0];
                    if (isOpening(s, type) || (s.draft.pts.length > 1 && p[0] === first[0] && p[1] === first[1])) s.draft = null;
                    else s.draft.pts.push(p);
                    changed(s);
                }
                draw(s);
            } else if (tool === 'tx') {
                const [x, y] = toPlan(s, sx, sy);
                if (inArea(s, x, y))
                    s.dotnet?.invokeMethodAsync('OnTransmitterPlaced', x, y).catch(warn);
            } else if (tool === 'reading') {
                const [x, y] = toPlan(s, sx, sy);
                const hit = hitReading(s, sx, sy);
                if (hit) s.drag = { kind: 'reading', reading: hit, sx, sy, moved: false };
                else if (inArea(s, x, y))
                    s.dotnet?.invokeMethodAsync('OnReadingPlaced', x, y).catch(warn);
            } else if (tool === 'erase') {
                const tx = hitTransmitter(s, sx, sy);
                const reading = tx ? null : hitReading(s, sx, sy);
                const wall = tx || reading ? null : hitWall(s, sx, sy);
                if (tx) {
                    s.dotnet?.invokeMethodAsync('OnTransmitterRemoved', tx.id).catch(warn);
                } else if (reading) {
                    s.dotnet?.invokeMethodAsync('OnReadingRemoved', reading.id).catch(warn);
                } else if (wall) {
                    pushUndo(s);
                    s.plan.walls = s.plan.walls.filter(w => w !== wall);
                    if (s.selected === wall) s.selected = null;
                    changed(s);
                }
            }
            if (s.drag) c.setPointerCapture(e.pointerId);
        };

        const onMove = e => {
            const [sx, sy] = eventPoint(s, e);
            s.cursor = [sx, sy];
            s.altKey = e.altKey;
            const d = s.drag;
            if (d?.kind === 'pan') {
                s.view.ox = d.ox + sx - d.sx;
                s.view.oy = d.oy + sy - d.sy;
            } else if (d?.kind === 'scale') {
                const p = toPlan(s, sx, sy);
                const { p: q } = snapPoint(s, sx, sy, [s.scaleLine.x1, s.scaleLine.y1], e.altKey);
                s.scaleLine.x2 = q[0] ?? p[0];
                s.scaleLine.y2 = q[1] ?? p[1];
            } else if (d?.kind === 'tx') {
                if (Math.hypot(sx - d.sx, sy - d.sy) > 3) d.moved = true;
                if (d.moved) {
                    [d.tx.x, d.tx.y] = clampToArea(s, toPlan(s, sx, sy));
                    s.heat.dirty = true;
                    s.heat.coarse = true;
                }
            } else if (d?.kind === 'reading') {
                if (Math.hypot(sx - d.sx, sy - d.sy) > 3) d.moved = true;
                if (d.moved) {
                    [d.reading.x, d.reading.y] = clampToArea(s, toPlan(s, sx, sy));
                }
            } else if (d?.kind === 'ends') {
                if (Math.hypot(sx - d.sx, sy - d.sy) > 3) d.moved = true;
                if (d.moved) {
                    const ignore = new Set(d.ends.map(x => x.wall));
                    const other = d.ends[0].end === 1 ? [d.ends[0].wall.x2, d.ends[0].wall.y2] : [d.ends[0].wall.x1, d.ends[0].wall.y1];
                    const { p } = snapPoint(s, sx, sy, d.ends.length === 1 ? other : null, e.altKey, ignore);
                    for (const { wall, end } of d.ends) { wall['x' + end] = p[0]; wall['y' + end] = p[1]; }
                    s.heat.dirty = true;
                    s.heat.coarse = true;
                }
            } else if (d?.kind === 'wall') {
                const p = toPlan(s, sx, sy);
                const dx = p[0] - d.start[0], dy = p[1] - d.start[1];
                if (Math.hypot(dx, dy) * s.view.scale > 3) d.moved = true;
                if (d.moved) {
                    Object.assign(d.wall, { x1: d.orig.x1 + dx, y1: d.orig.y1 + dy, x2: d.orig.x2 + dx, y2: d.orig.y2 + dy });
                    for (const { o, orig } of d.riders)
                        Object.assign(o, { x1: orig.x1 + dx, y1: orig.y1 + dy, x2: orig.x2 + dx, y2: orig.y2 + dy });
                    s.heat.dirty = true;
                    s.heat.coarse = true;
                }
            }
            draw(s);
        };

        const onUp = () => {
            const d = s.drag;
            s.drag = null;
            if (!d) return;
            if (d.kind === 'scale') {
                const l = s.scaleLine;
                const px = Math.hypot(l.x2 - l.x1, l.y2 - l.y1);
                if (px * s.view.scale < 6) s.scaleLine = null;
                else s.dotnet?.invokeMethodAsync('OnScaleLine', px).catch(warn);
            } else if (d.kind === 'tx' && d.moved) {
                s.dotnet?.invokeMethodAsync('OnTransmitterMoved', d.tx.id, d.tx.x, d.tx.y).catch(warn);
            } else if (d.kind === 'reading' && d.moved) {
                s.evalDirty = true;
                s.dotnet?.invokeMethodAsync('OnReadingMoved', d.reading.id, d.reading.x, d.reading.y).catch(warn);
            } else if ((d.kind === 'ends' || d.kind === 'wall')) {
                if (d.moved) changed(s);
                else s.undo.pop();
            }
            if (s.heat.coarse) { s.heat.coarse = false; s.heat.dirty = true; }
            draw(s);
        };

        const onLeave = () => { s.cursor = null; draw(s); };

        const onWheel = e => {
            // The page scrolls past the plan until it is clicked into; Ctrl (and a trackpad pinch) always zooms
            if (!e.ctrlKey && document.activeElement !== c) return;
            e.preventDefault();
            const [sx, sy] = eventPoint(s, e);
            const k = Math.exp(-e.deltaY * 0.0015);
            const scale = Math.max(0.02, Math.min(60, s.view.scale * k));
            const [px, py] = toPlan(s, sx, sy);
            s.view.scale = scale;
            s.view.ox = sx - px * scale;
            s.view.oy = sy - py * scale;
            draw(s);
        };

        const onDbl = () => { s.draft = null; draw(s); };
        const onContext = e => e.preventDefault();

        const onKey = e => {
            if (e.key === 'Escape') {
                s.draft = null;
                s.selected = null;
                draw(s);
            } else if ((e.key === 'Delete' || e.key === 'Backspace') && s.selected) {
                pushUndo(s);
                s.plan.walls = s.plan.walls.filter(w => w !== s.selected);
                s.selected = null;
                changed(s);
                e.preventDefault();
            } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'z') {
                s.draft = null;
                if (s.undo.length) { s.plan.walls = s.undo.pop(); s.selected = null; changed(s); }
                e.preventDefault();
            }
        };

        c.addEventListener('pointerdown', onDown);
        c.addEventListener('pointermove', onMove);
        c.addEventListener('pointerup', onUp);
        c.addEventListener('pointercancel', onUp);
        c.addEventListener('pointerleave', onLeave);
        c.addEventListener('wheel', onWheel, { passive: false });
        c.addEventListener('dblclick', onDbl);
        c.addEventListener('contextmenu', onContext);
        c.addEventListener('keydown', onKey);
        s.unbindPointer = () => {
            c.removeEventListener('pointerdown', onDown);
            c.removeEventListener('pointermove', onMove);
            c.removeEventListener('pointerup', onUp);
            c.removeEventListener('pointercancel', onUp);
            c.removeEventListener('pointerleave', onLeave);
            c.removeEventListener('wheel', onWheel);
            c.removeEventListener('dblclick', onDbl);
            c.removeEventListener('contextmenu', onContext);
            c.removeEventListener('keydown', onKey);
        };
    }

    // Selecting a wall and then picking a material in the toolbar changes that wall
    function setSelectedWallType(canvasId, type) {
        const s = plans.get(canvasId);
        if (!s || !s.selected || s.selected.type === type) return false;
        pushUndo(s);
        s.selected.type = type;
        changed(s);
        return true;
    }

    // ---------- the model ----------
    function heatInputs(s) {
        const o = s.opts;
        return {
            rx: o.rxGainDbi, sens: o.sensitivityDbm, op: o.opacity, margin: o.margin || 0, cal: o.calibration || null,
            tx: (o.transmitters || []).map(t => [t.id, t.x, t.y, t.powerDbm, t.gainDbi, t.hz]),
        };
    }

    // Loss of one straight path from a transmitter to (px, py): free space plus every wall it crosses. With a
    // calibration, each wall crossed also takes out the extra fitted for its type from the readings.
    function pathLoss(s, t, px, py, walls, breakdown, cal) {
        const extra = cal?.extraDb;
        const mpp = s.plan.mpp;
        const dx = px - t.x, dy = py - t.y;
        const dist = Math.max(0.1, Math.hypot(dx, dy) * mpp);
        let loss = 20 * Math.log10(4 * Math.PI * dist * t.hz / C);
        if (breakdown) { breakdown.distance = dist; breakdown.fspl = loss; breakdown.walls = {}; }
        const len = Math.hypot(dx, dy) || 1;
        for (let i = 0; i < walls.length; i++) {
            const w = walls[i];
            // Segment intersection: transmitter → point against the wall
            const ex = w.x2 - w.x1, ey = w.y2 - w.y1;
            const den = dx * ey - dy * ex;
            if (den === 0) continue;
            const ax = w.x1 - t.x, ay = w.y1 - t.y;
            const u = (ax * ey - ay * ex) / den;   // along the ray
            const v = (ax * dy - ay * dx) / den;   // along the wall
            if (u <= 0 || u >= 1 || v < 0 || v >= 1) continue;
            const table = t.loss?.[w.type];
            if (!table) continue;
            // Angle from the wall's normal: |sin| of the angle between the ray and the wall
            const sinA = Math.abs(den) / (len * w.len);
            const deg = Math.acos(Math.min(1, sinA)) * 180 / Math.PI;
            const i0 = Math.min(88, Math.floor(deg));
            const f = Math.min(1, deg - i0);
            const wl = table[i0] * (1 - f) + table[i0 + 1] * f + (extra?.[w.type] || 0);
            loss += wl;
            if (breakdown) {
                const b = breakdown.walls[w.type] || (breakdown.walls[w.type] = { count: 0, db: 0 });
                b.count++; b.db += wl;
            }
        }
        return loss;
    }

    function prepareWalls(s) {
        return effectiveWalls(s).map(w => ({ ...w, len: Math.hypot(w.x2 - w.x1, w.y2 - w.y1) || 1 }));
    }

    function received(t, loss, rxGain, cal) { return t.powerDbm + t.gainDbi + rxGain - loss + (cal?.offsetDb || 0); }

    // What the model, before any calibration, says at each reading for each transmitter, and the walls in the
    // way: Blazor fits the calibration to these. Sent only when something in them changed.
    function evaluate(s) {
        s.evalDirty = false;
        const list = (s.opts.transmitters || []).filter(t => t.loss && t.hz > 0);
        const rx = s.opts.rxGainDbi || 0;
        const walls = s.plan.mpp ? prepareWalls(s) : [];
        const out = s.plan.mpp ? (s.opts.readings || []).map(r => ({
            id: r.id,
            tx: list.map(t => {
                const b = {};
                const level = received(t, pathLoss(s, t, r.x, r.y, walls, b), rx);
                const counts = {};
                for (const [type, v] of Object.entries(b.walls)) counts[type] = v.count;
                return { txId: t.id, predictedDbm: Math.round(level * 100) / 100, walls: counts };
            }),
        })) : [];
        const json = JSON.stringify(out);
        if (json === s.lastEval) return;
        s.lastEval = json;
        s.dotnet?.invokeMethodAsync('OnReadingsEvaluated', out).catch(warn);
    }

    function computeHeat(s) {
        const o = s.opts, mpp = s.plan.mpp;
        const list = (o.transmitters || []).filter(t => t.loss && t.hz > 0);
        const hc = s.heat.canvas;
        s.heat.dirty = false;
        if (!mpp || !list.length) { s.heat.ready = false; return; }
        const a = area(s);
        const share = a.w * a.h / (s.plan.w * s.plan.h);
        const cells = (s.heat.coarse ? DRAG_CELLS : FULL_CELLS) * Math.min(MAX_MARGIN_CELLS, share);
        const cell = Math.max(0.5, Math.sqrt(a.w * a.h / cells));
        const nx = Math.ceil(a.w / cell), ny = Math.ceil(a.h / cell);
        hc.width = nx; hc.height = ny;
        const ctx = hc.getContext('2d');
        const img = ctx.createImageData(nx, ny);
        const walls = prepareWalls(s);
        const sens = o.sensitivityDbm, rx = o.rxGainDbi || 0, cal = o.calibration;
        const alpha = Math.round(255 * Math.max(0.1, Math.min(1, o.opacity ?? 0.65)));
        const levels = new Float32Array(nx * ny);
        for (let j = 0; j < ny; j++) {
            const py = a.y + (j + 0.5) * cell;
            for (let i = 0; i < nx; i++) {
                const px = a.x + (i + 0.5) * cell;
                let best = -Infinity;
                for (const t of list) {
                    const r = received(t, pathLoss(s, t, px, py, walls, null, cal), rx, cal);
                    if (r > best) best = r;
                }
                levels[j * nx + i] = best;
            }
        }
        for (let n = 0; n < levels.length; n++) {
            const best = levels[n];
            const k = n * 4;
            let rgb;
            if (best < sens) {
                rgb = NO_SIGNAL;
                img.data[k + 3] = Math.round(alpha * 0.55);
            } else {
                const u = Math.min(1, (best - sens) / SPAN_DB);
                rgb = rampAt(u);
                img.data[k + 3] = alpha;
            }
            img.data[k] = rgb[0]; img.data[k + 1] = rgb[1]; img.data[k + 2] = rgb[2];
        }
        ctx.putImageData(img, 0, 0);
        s.heat.ready = true;
    }

    function rampAt(u) {
        const x = u * (RAMP.length - 1);
        const i = Math.min(RAMP.length - 2, Math.floor(x));
        const f = x - i;
        const a = RAMP[i], b = RAMP[i + 1];
        return [a[0] + (b[0] - a[0]) * f, a[1] + (b[1] - a[1]) * f, a[2] + (b[2] - a[2]) * f];
    }

    // ---------- drawing ----------
    function draw(s) {
        if (s.raf) return;
        s.raf = requestAnimationFrame(() => { s.raf = 0; paint(s); });
    }

    function paint(s) {
        const { ctx, dpr } = s;
        if (s.w < 2) return;
        if (s.heat.dirty) computeHeat(s);
        if (s.evalDirty && !s.drag) evaluate(s);
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        ctx.clearRect(0, 0, s.w, s.h);
        ctx.fillStyle = '#0b1220';
        ctx.fillRect(0, 0, s.w, s.h);

        const [x0, y0] = toScreen(s, 0, 0);
        const pw = s.plan.w * s.view.scale, ph = s.plan.h * s.view.scale;
        const a = area(s);
        const [ax0, ay0] = toScreen(s, a.x, a.y);
        const aw = a.w * s.view.scale, ah = a.h * s.view.scale;
        ctx.fillStyle = s.plan.img ? edgeColour(s.plan) : '#111827';
        ctx.fillRect(ax0, ay0, aw, ah);
        if (s.plan.img) {
            ctx.imageSmoothingEnabled = true;
            ctx.drawImage(s.plan.img, x0, y0, pw, ph);
        } else {
            drawGrid(s, ax0, ay0, aw, ah);
        }

        if (s.heat.ready && s.plan.mpp) {
            ctx.imageSmoothingEnabled = true;
            ctx.drawImage(s.heat.canvas, ax0, ay0, aw, ah);
        }
        if (a.x < 0) { // where the plan itself ends
            ctx.strokeStyle = 'rgba(248, 250, 252, 0.35)';
            ctx.lineWidth = 1;
            ctx.strokeRect(x0, y0, pw, ph);
        }

        drawWalls(s);
        drawDraft(s);
        drawScaleLine(s);
        drawReadings(s);
        drawTransmitters(s);
        drawScaleBar(s);
        drawLegend(s);
        drawHover(s);
    }

    // The image's average colour round its edges, for the margin: the heatmap is see-through, so over a background
    // unlike the image's the same level would look like a different one
    function edgeColour(plan) {
        if (plan.edge) return plan.edge;
        const n = 32;
        const c = document.createElement('canvas');
        c.width = c.height = n;
        const ctx = c.getContext('2d');
        ctx.fillStyle = '#111827';
        ctx.fillRect(0, 0, n, n);
        ctx.drawImage(plan.img, 0, 0, n, n);
        const d = ctx.getImageData(0, 0, n, n).data;
        const sum = [0, 0, 0];
        let count = 0;
        for (let i = 0; i < n * n; i++) {
            const x = i % n, y = (i - x) / n;
            if (x && y && x < n - 1 && y < n - 1) continue;
            for (let k = 0; k < 3; k++) sum[k] += d[i * 4 + k];
            count++;
        }
        return plan.edge = `rgb(${sum.map(v => Math.round(v / count)).join(',')})`;
    }

    function niceLength(m, imperial) {
        const unit = imperial ? 0.3048 : 1;
        const v = m / unit;
        const p = Math.pow(10, Math.floor(Math.log10(v)));
        const n = [1, 2, 5, 10].find(k => k * p >= v) * p;
        return n * unit;
    }

    function fmtLen(m, imperial) {
        if (imperial) {
            const ft = m / 0.3048;
            if (ft < 1) return `${+(ft * 12).toFixed(ft * 12 < 10 ? 1 : 0)} in`;
            return `${+(ft < 10 ? ft.toFixed(1) : ft.toFixed(0))} ft`;
        }
        if (m < 1) return `${+(m * 100).toFixed(m < 0.1 ? 1 : 0)} cm`;
        return `${+(m < 10 ? m.toFixed(2) : m.toFixed(1))} m`;
    }

    function drawGrid(s, x0, y0, pw, ph) {
        const { ctx } = s;
        const mpp = s.plan.mpp || BLANK.mpp;
        const step = niceLength(30 / s.view.scale * mpp, s.opts.imperial) / mpp * s.view.scale;
        ctx.save();
        ctx.beginPath();
        ctx.rect(x0, y0, pw, ph);
        ctx.clip();
        ctx.strokeStyle = 'rgba(100, 116, 139, 0.18)';
        ctx.lineWidth = 1;
        ctx.beginPath();
        for (let x = x0; x <= x0 + pw; x += step) { ctx.moveTo(Math.round(x) + 0.5, y0); ctx.lineTo(Math.round(x) + 0.5, y0 + ph); }
        for (let y = y0; y <= y0 + ph; y += step) { ctx.moveTo(x0, Math.round(y) + 0.5); ctx.lineTo(x0 + pw, Math.round(y) + 0.5); }
        ctx.stroke();
        ctx.restore();
        ctx.strokeStyle = '#334155';
        ctx.strokeRect(x0 + 0.5, y0 + 0.5, pw, ph);
    }

    function wallStyle(s, type) {
        return (s.opts.wallTypes || []).find(w => w.key === type) || { color: '#e2e8f0', thicknessM: 0.1 };
    }

    function wallWidth(s, style) {
        const px = s.plan.mpp ? style.thicknessM / s.plan.mpp * s.view.scale : 3;
        return Math.max(2.5, Math.min(24, px));
    }

    function drawWalls(s) {
        const { ctx } = s;
        // Walls first, cut where their doors and windows are, then the openings on top
        const pieces = effectiveWalls(s);
        const ordered = [...pieces.filter(w => !isOpening(s, w.type)), ...pieces.filter(w => isOpening(s, w.type))];
        for (const w of ordered) {
            const st = wallStyle(s, w.type);
            const opening = isOpening(s, w.type);
            ctx.lineCap = opening ? 'butt' : 'round';
            const [ax, ay] = toScreen(s, w.x1, w.y1);
            const [bx, by] = toScreen(s, w.x2, w.y2);
            const lw = opening ? Math.max(4, wallWidth(s, st)) : wallWidth(s, st);
            if (w === s.selected || (w.host && w.host === s.selected)) {
                ctx.strokeStyle = '#f8fafc';
                ctx.lineWidth = lw + 5;
                ctx.beginPath(); ctx.moveTo(ax, ay); ctx.lineTo(bx, by); ctx.stroke();
            }
            ctx.strokeStyle = '#0b1220';
            ctx.lineWidth = lw + 2;
            ctx.beginPath(); ctx.moveTo(ax, ay); ctx.lineTo(bx, by); ctx.stroke();
            ctx.strokeStyle = st.color;
            ctx.lineWidth = lw;
            ctx.beginPath(); ctx.moveTo(ax, ay); ctx.lineTo(bx, by); ctx.stroke();
        }
        ctx.lineCap = 'round';
        if (s.selected) {
            const w = s.selected;
            const st = wallStyle(s, w.type);
            const [ax, ay] = toScreen(s, w.x1, w.y1);
            const [bx, by] = toScreen(s, w.x2, w.y2);
            const len = s.plan.mpp ? ` · ${fmtLen(Math.hypot(w.x2 - w.x1, w.y2 - w.y1) * s.plan.mpp, s.opts.imperial)}` : '';
            tag(ctx, (ax + bx) / 2, (ay + by) / 2 - 14, `${st.name || w.type}${len}`, '#f8fafc');
            for (const [x, y] of [[ax, ay], [bx, by]]) {
                ctx.fillStyle = '#f8fafc';
                ctx.beginPath(); ctx.arc(x, y, 4, 0, Math.PI * 2); ctx.fill();
            }
        }
    }

    function drawDraft(s) {
        const { ctx } = s;
        const tool = s.opts.tool;
        if (tool !== 'wall' || !s.cursor) return;
        const from = s.draft?.pts[s.draft.pts.length - 1];
        const { p, snapped } = snapPoint(s, s.cursor[0], s.cursor[1], from, s.altKey);
        const [cx, cy] = toScreen(s, p[0], p[1]);
        if (from) {
            const [fx, fy] = toScreen(s, from[0], from[1]);
            const st = wallStyle(s, s.opts.wallType);
            ctx.strokeStyle = st.color;
            ctx.globalAlpha = 0.75;
            ctx.lineWidth = wallWidth(s, st);
            ctx.setLineDash([6, 5]);
            ctx.beginPath(); ctx.moveTo(fx, fy); ctx.lineTo(cx, cy); ctx.stroke();
            ctx.setLineDash([]);
            ctx.globalAlpha = 1;
            if (s.plan.mpp) {
                const m = Math.hypot(p[0] - from[0], p[1] - from[1]) * s.plan.mpp;
                tag(ctx, (fx + cx) / 2, (fy + cy) / 2 - 14, fmtLen(m, s.opts.imperial), '#f8fafc');
            }
        }
        ctx.strokeStyle = snapped ? '#fbbf24' : '#f8fafc';
        ctx.lineWidth = 1.5;
        ctx.beginPath(); ctx.arc(cx, cy, snapped ? 6 : 4, 0, Math.PI * 2); ctx.stroke();
    }

    function drawScaleLine(s) {
        const l = s.scaleLine;
        if (!l) return;
        const { ctx } = s;
        const [ax, ay] = toScreen(s, l.x1, l.y1);
        const [bx, by] = toScreen(s, l.x2, l.y2);
        ctx.strokeStyle = '#fbbf24';
        ctx.lineWidth = 2;
        ctx.setLineDash([7, 4]);
        ctx.beginPath(); ctx.moveTo(ax, ay); ctx.lineTo(bx, by); ctx.stroke();
        ctx.setLineDash([]);
        // End ticks across the line
        const a = Math.atan2(by - ay, bx - ax) + Math.PI / 2;
        for (const [x, y] of [[ax, ay], [bx, by]]) {
            ctx.beginPath();
            ctx.moveTo(x - Math.cos(a) * 7, y - Math.sin(a) * 7);
            ctx.lineTo(x + Math.cos(a) * 7, y + Math.sin(a) * 7);
            ctx.stroke();
        }
        const px = Math.hypot(l.x2 - l.x1, l.y2 - l.y1);
        const text = s.plan.mpp ? `${fmtLen(px * s.plan.mpp, s.opts.imperial)} now` : `${Math.round(px)} px`;
        tag(ctx, (ax + bx) / 2, (ay + by) / 2 - 14, text, '#fbbf24');
    }

    // The places readings were taken: a small diamond with what the receiver showed there
    function drawReadings(s) {
        const { ctx } = s;
        const txs = s.opts.transmitters || [];
        for (const r of s.opts.readings || []) {
            const [x, y] = toScreen(s, r.x, r.y);
            const tx = txs.find(t => t.id === r.txId);
            ctx.fillStyle = tx?.color || '#f8fafc';
            ctx.strokeStyle = '#0b1220';
            ctx.lineWidth = 2;
            ctx.beginPath();
            ctx.moveTo(x, y - 7); ctx.lineTo(x + 7, y); ctx.lineTo(x, y + 7); ctx.lineTo(x - 7, y);
            ctx.closePath();
            ctx.fill(); ctx.stroke();
            ctx.strokeStyle = '#f8fafc';
            ctx.lineWidth = 1.25;
            ctx.stroke();
            tag(ctx, x, y - 17, Number.isFinite(r.dbm) ? `${dbm(r.dbm)}` : '?', '#f8fafc');
        }
    }

    function drawTransmitters(s) {
        const { ctx } = s;
        for (const t of s.opts.transmitters || []) {
            const [x, y] = toScreen(s, t.x, t.y);
            ctx.fillStyle = t.color || '#f47230';
            ctx.strokeStyle = '#0b1220';
            ctx.lineWidth = 2.5;
            ctx.beginPath(); ctx.arc(x, y, 8, 0, Math.PI * 2); ctx.fill(); ctx.stroke();
            ctx.strokeStyle = '#f8fafc';
            ctx.lineWidth = 1.5;
            ctx.beginPath(); ctx.arc(x, y, 10.5, 0, Math.PI * 2); ctx.stroke();
            // Little radiating arcs
            ctx.beginPath(); ctx.arc(x, y, 4, -Math.PI * 0.75, -Math.PI * 0.25); ctx.stroke();
            tag(ctx, x, y + 22, t.name, '#f8fafc');
        }
    }

    function drawScaleBar(s) {
        const mpp = s.plan.mpp;
        if (!mpp) return;
        const { ctx } = s;
        const m = niceLength(110 / s.view.scale * mpp, s.opts.imperial);
        const px = m / mpp * s.view.scale;
        const x = s.w - 16 - px, y = s.h - 18;
        ctx.strokeStyle = '#e2e8f0';
        ctx.lineWidth = 2;
        ctx.beginPath();
        ctx.moveTo(x, y - 5); ctx.lineTo(x, y); ctx.lineTo(x + px, y); ctx.lineTo(x + px, y - 5);
        ctx.stroke();
        tag(ctx, x + px / 2, y - 14, fmtLen(m, s.opts.imperial), '#e2e8f0');
    }

    function drawLegend(s) {
        if (!s.heat.ready || !s.plan.mpp) return;
        const { ctx } = s;
        const sens = s.opts.sensitivityDbm, span = SPAN_DB;
        const sw = 34, gap = 10, gw = 190, h = 10;
        const x = 14, y = s.h - 40;
        ctx.fillStyle = 'rgba(11, 18, 32, 0.85)';
        roundRect(ctx, x - 8, y - 22, sw + gap + gw + 50, 54, 6);
        ctx.fill();
        const gx = x + sw + gap;
        const g = ctx.createLinearGradient(gx, 0, gx + gw, 0);
        RAMP.forEach((c, i) => {
            const u = i / (RAMP.length - 1);
            g.addColorStop(u, `rgb(${c[0]},${c[1]},${c[2]})`);
        });
        ctx.fillStyle = `rgba(${NO_SIGNAL[0]},${NO_SIGNAL[1]},${NO_SIGNAL[2]},0.6)`;
        ctx.fillRect(x, y, sw, h);
        ctx.fillStyle = g;
        ctx.fillRect(gx, y, gw, h);
        ctx.font = '11px system-ui, sans-serif';
        ctx.fillStyle = '#cbd5e1';
        ctx.textBaseline = 'alphabetic';
        ctx.textAlign = 'left';
        ctx.fillText('Received power, strongest transmitter (dBm)', x, y - 8);
        ctx.font = '10.5px ui-monospace, Consolas, monospace';
        ctx.fillStyle = '#94a3b8';
        const ly = y + h + 13;
        ctx.textAlign = 'center';
        ctx.fillText('none', x + sw / 2, ly);
        ctx.textAlign = 'left';
        ctx.fillText(dbm(sens), gx, ly);
        ctx.textAlign = 'center';
        ctx.fillText(dbm(sens + span / 2), gx + gw / 2, ly);
        ctx.textAlign = 'right';
        ctx.fillText(`${dbm(sens + span)}+`, gx + gw, ly);
    }

    const dbm = v => (Math.round(v * 10) / 10).toString().replace('-', '−');

    // Under the cursor: the level there and what took it away, for the strongest transmitter
    function drawHover(s) {
        if (!s.cursor || s.drag || !s.plan.mpp) return;
        const tool = s.opts.tool;
        if (tool === 'wall' || tool === 'scale') return;
        const list = (s.opts.transmitters || []).filter(t => t.loss && t.hz > 0);
        if (!list.length) return;
        const [px, py] = toPlan(s, s.cursor[0], s.cursor[1]);
        if (!inArea(s, px, py)) return;
        const walls = prepareWalls(s);
        const rx = s.opts.rxGainDbi || 0, cal = s.opts.calibration;
        // Over a reading, the transmitter it was taken from; elsewhere the strongest
        const reading = hitReading(s, s.cursor[0], s.cursor[1]);
        const [qx, qy] = reading ? [reading.x, reading.y] : [px, py];
        let best = null;
        for (const t of list) {
            const b = {};
            const r = received(t, pathLoss(s, t, qx, qy, walls, b, cal), rx, cal);
            if (reading?.txId != null ? t.id === reading.txId : !best || r > best.r) best = { t, r, b };
        }
        if (!best) return;
        const margin = best.r - s.opts.sensitivityDbm;
        const lines = [];
        if (reading && Number.isFinite(reading.dbm)) {
            const diff = reading.dbm - best.r;
            lines.push([`Reading ${dbm(reading.dbm)} dBm`, '#f8fafc', true]);
            lines.push([`model ${dbm(best.r)} · ${diff >= 0 ? 'reads ' + diff.toFixed(1) + ' dB stronger' : 'reads ' + (-diff).toFixed(1) + ' dB weaker'}`,
                Math.abs(diff) <= 3 ? '#86efac' : Math.abs(diff) <= 8 ? '#fcd34d' : '#fca5a5']);
        }
        lines.push(
            [`${dbm(best.r)} dBm from ${best.t.name}`, '#f8fafc', !reading],
            [`margin ${margin >= 0 ? '+' : '−'}${Math.abs(margin).toFixed(1)} dB`, margin >= 10 ? '#86efac' : margin >= 0 ? '#fcd34d' : '#fca5a5'],
            [`${fmtLen(best.b.distance, s.opts.imperial)} away · free space −${best.b.fspl.toFixed(1)} dB`, '#cbd5e1'],
        );
        for (const [type, v] of Object.entries(best.b.walls).sort((a, b) => b[1].db - a[1].db)) {
            const name = wallStyle(s, type).name || type;
            lines.push([`${v.count > 1 ? v.count + ' × ' : ''}${name} −${v.db.toFixed(1)} dB`, '#cbd5e1']);
        }
        if (!Object.keys(best.b.walls).length) lines.push(['no walls in the way', '#94a3b8']);
        if (cal && cal.offsetDb) lines.push([`receiver, from readings ${cal.offsetDb >= 0 ? '+' : '−'}${Math.abs(cal.offsetDb).toFixed(1)} dB`, '#cbd5e1']);

        const { ctx } = s;
        ctx.font = '12px system-ui, sans-serif';
        const w = Math.max(...lines.map(l => ctx.measureText(l[0]).width)) + 18;
        const h = lines.length * 16 + 10;
        let x = s.cursor[0] + 16, y = s.cursor[1] + 16;
        if (x + w > s.w - 4) x = s.cursor[0] - 16 - w;
        if (y + h > s.h - 4) y = s.cursor[1] - 16 - h;
        ctx.fillStyle = 'rgba(11, 18, 32, 0.92)';
        ctx.strokeStyle = '#334155';
        ctx.lineWidth = 1;
        roundRect(ctx, x, y, w, h, 6);
        ctx.fill(); ctx.stroke();
        ctx.textAlign = 'left';
        ctx.textBaseline = 'alphabetic';
        lines.forEach(([text, color, bold], i) => {
            ctx.font = `${bold ? '600 ' : ''}12px system-ui, sans-serif`;
            ctx.fillStyle = color;
            ctx.fillText(text, x + 9, y + 19 + i * 16);
        });
        // A faint line back to the transmitter it came from
        const [tx, ty] = toScreen(s, best.t.x, best.t.y);
        ctx.strokeStyle = 'rgba(248, 250, 252, 0.45)';
        ctx.setLineDash([3, 4]);
        ctx.beginPath(); ctx.moveTo(tx, ty); ctx.lineTo(s.cursor[0], s.cursor[1]); ctx.stroke();
        ctx.setLineDash([]);
    }

    function tag(ctx, x, y, text, color) {
        ctx.font = '11.5px system-ui, sans-serif';
        const w = ctx.measureText(text).width + 10;
        ctx.fillStyle = 'rgba(11, 18, 32, 0.82)';
        roundRect(ctx, x - w / 2, y - 9, w, 17, 4);
        ctx.fill();
        ctx.fillStyle = color;
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        ctx.fillText(text, x, y);
        ctx.textBaseline = 'alphabetic';
    }

    function roundRect(ctx, x, y, w, h, r) {
        ctx.beginPath();
        ctx.moveTo(x + r, y);
        ctx.arcTo(x + w, y, x + w, y + h, r);
        ctx.arcTo(x + w, y + h, x, y + h, r);
        ctx.arcTo(x, y + h, x, y, r);
        ctx.arcTo(x, y, x + w, y, r);
        ctx.closePath();
    }

    function focusInput(id) {
        const el = document.getElementById(id);
        if (el) { el.focus({ preventScroll: true }); el.select?.(); }
    }

    return { init, update, setScale, cancelScale, fitView, undo, clearWalls, clearPlan, exportProject, setSelectedWallType, focusInput, dispose,
        planFile, markSaved, openSaved, hasUnsavedChanges, showSection };
})();
