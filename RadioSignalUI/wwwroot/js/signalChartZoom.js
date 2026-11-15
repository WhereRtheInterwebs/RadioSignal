// High-Performance Hardware-Accelerated Oscilloscope & Signal Canvas Chart
// Provides pixel-perfect 2D Box Zoom, Smooth Wheel Zoom, Drag Panning & Synchronized Scrubbers
(function () {
    const instances = new Map();
    const activeHorizontalSplitters = {};

    // Sideways-scrolling lists (class dso-hscroll-wheel): a plain vertical mouse wheel scrolls them horizontally
    window.addEventListener('wheel', (e) => {
        if (e.ctrlKey || e.shiftKey || Math.abs(e.deltaX) > Math.abs(e.deltaY)) return;
        const el = e.target && e.target.closest ? e.target.closest('.dso-hscroll-wheel') : null;
        if (!el || el.scrollWidth <= el.clientWidth + 1) return;
        const delta = e.deltaMode === 1 ? e.deltaY * 16 : e.deltaY;
        const max = el.scrollWidth - el.clientWidth;
        if ((delta < 0 && el.scrollLeft <= 0) || (delta > 0 && el.scrollLeft >= max - 1)) return;
        e.preventDefault();
        el.scrollLeft = Math.max(0, Math.min(max, el.scrollLeft + delta));
    }, { passive: false });

    // A phone held upright: the chart tool bar is hidden (SignalChart.razor.css uses the same query), so one finger
    // only pans/zooms; tools that grab the chart (box zoom, ruler, annotate, cursors, trigger lines, filter band) are off
    const PHONE_PORTRAIT_QUERY = '(pointer: coarse) and (orientation: portrait) and (max-width: 600px)';
    const phonePortraitMql = window.matchMedia ? window.matchMedia(PHONE_PORTRAIT_QUERY) : null;
    function chartToolsAvailable() {
        return !(phonePortraitMql && phonePortraitMql.matches);
    }

    function formatNumber(val, decimals = 3) {
        if (val === null || val === undefined || isNaN(val)) return '';
        if (Math.abs(val) >= 1000) return val.toFixed(1);
        if (Math.abs(val) < 0.01 && val !== 0) return val.toExponential(2);
        return Number(val.toFixed(decimals)).toString();
    }

    function getNiceTicks(min, max, maxTicks = 6) {
        const span = max - min;
        if (span <= 0 || !isFinite(span)) return { ticks: [min], step: 1 };

        const rawStep = span / Math.max(1, maxTicks);
        const power = Math.floor(Math.log10(rawStep));
        const magnitude = Math.pow(10, power);
        const residual = rawStep / magnitude;

        let step;
        if (residual <= 1.5) step = 1 * magnitude;
        else if (residual <= 3.5) step = 2 * magnitude;
        else if (residual <= 7.5) step = 5 * magnitude;
        else step = 10 * magnitude;

        const firstTick = Math.ceil(min / step) * step;
        const ticks = [];
        for (let t = firstTick; t <= max + step * 0.001; t += step) {
            ticks.push(Number(t.toFixed(Math.max(0, -power + 2))));
        }
        return { ticks, step };
    }

    class ChartZoomHandler {
        constructor(containerEl, dotNetHelper, config, signalData, secondaryData) {
            this.container = containerEl;
            this.dotNet = dotNetHelper;
            this.config = config || {};
            this.signalData = signalData || [];
            this.secondaryData = secondaryData || null;

            this.chartWrapper = containerEl.querySelector('.dso-chart-wrapper');
            this.canvas = containerEl.querySelector('canvas.dso-canvas-chart');
            this.ctx = this.canvas ? this.canvas.getContext('2d') : null;

            this.trackH = containerEl.querySelector('.dso-scrub-track-h');
            this.windowH = containerEl.querySelector('.dso-scrub-window-h');
            this.handleW = containerEl.querySelector('.dso-handle-w');
            this.handleE = containerEl.querySelector('.dso-handle-e');
            this.tooltipH = containerEl.querySelector('.dso-scrub-tooltip-h');

            this.trackV = containerEl.querySelector('.dso-scrub-track-v');
            this.windowV = containerEl.querySelector('.dso-scrub-window-v');
            this.handleN = containerEl.querySelector('.dso-handle-n');
            this.handleS = containerEl.querySelector('.dso-handle-s');
            this.tooltipV = containerEl.querySelector('.dso-scrub-tooltip-v');
            this.scrubPathH = containerEl.querySelector('.dso-scrub-path-h');
            this.scrubPathV = containerEl.querySelector('.dso-scrub-path-v');
            this.scrubPathKeyH = null;
            this.scrubPathKeyV = null;
            this.localZoom = null;
            this.serverZoom = null;
            this.recordServerZoom(this.config);

            this.boxOverlay = containerEl.querySelector('.dso-box-zoom-overlay');
            this.boxRect = containerEl.querySelector('.dso-box-zoom-rect');
            this.boxBadge = containerEl.querySelector('.dso-box-zoom-badge');

            this.hoverPos = null;
            this.plotBounds = { left: 52, right: 450, top: 14, bottom: 200, width: 398, height: 186 };
            // Spectrum / waterfall divider: the user's dragged split wins over the component's default
            this.waterfallLayout = null;
            this.userWaterfallFraction = null;
            try {
                const saved = parseFloat(localStorage.getItem('signalChart.waterfallFraction'));
                if (Number.isFinite(saved)) this.userWaterfallFraction = saved;
            } catch { }

            // Interactive Drawing & Measurement Tool State
            this.cursors = { t1: null, t2: null, y1: null, y2: null };
            this.activeRuler = null; // { x1, x2, y }
            this.annotations = [];   // [{ id, x1, x2, y, label, color, isPin, closeHitBox }]
            this.draftAnnotation = null;
            this.nextAnnotationId = 1;
            this.hoveredInteractive = null; // 'trigHigh' | 'trigLow' | 't1' | 't2' | 'y1' | 'y2' | null
            this.draggingInteractive = null;

            // Peak Hold Tool State
            this.peakHoldData = null;
            this.peakHoldMaxStat = null;
            this.lastProcessedSignalData = null;

            // Clickable data markers: hit boxes are rebuilt on every render
            this.markerHitBoxes = [];
            this.hoveredMarkerX = null;

            this.boundEvents = [];
            this.initResizeObserver();
            this.initEvents();
            this.ensureCursorsInitialized();
            this.hopTimer = null;
            this.syncHopTrack(config && config.hopTrack);
            this.renderCanvas();
            this.syncDom();
        }

        update(newConfig, signalData, secondaryData) {
            // The waterfall payload is only sent when it changes; null means "keep the previous one"
            if (newConfig && newConfig.waterfall === null) delete newConfig.waterfall;
            const freshHopTrack = newConfig ? newConfig.hopTrack : null;
            if (newConfig && newConfig.hopTrack === null) delete newConfig.hopTrack;
            // Pulse / symbol / packet overlays are only sent when the frame changed; otherwise keep the current ones
            if (newConfig && newConfig.keepOverlays) {
                delete newConfig.pulses;
                delete newConfig.decodedSymbols;
                delete newConfig.decodedPacketSpans;
            }
            const prevMinX = this.config.dataMinX;
            const prevMaxX = this.config.dataMaxX;
            if (this.draggingInteractive === 'filterBandLeft' ||
                this.draggingInteractive === 'filterBandRight' ||
                this.draggingInteractive === 'filterBandBody') {
                const curCenter = this.config.filterBandCenter;
                const curWidth = this.config.filterBandWidth;
                this.config = Object.assign(this.config, newConfig);
                this.config.filterBandCenter = curCenter;
                this.config.filterBandWidth = curWidth;
            } else {
                this.config = Object.assign(this.config, newConfig);
            }
            this.recordServerZoom(newConfig);
            this.applyLocalZoomHold();
            this.syncHopTrack(freshHopTrack);
            const isNewSignalData = signalData !== undefined && signalData !== null && signalData !== this.lastProcessedSignalData;
            if (signalData !== undefined && signalData !== null) {
                this.signalData = signalData;
            }
            if (secondaryData !== undefined) {
                this.secondaryData = secondaryData;
            }

            // Update Peak Hold trace
            if (this.config.enablePeakHold && this.config.isPeakHoldActive && this.signalData && this.signalData.length > 0) {
                const spts = this.signalData;
                const slen = spts.length;
                const needsInit = !this.peakHoldData ||
                                  this.peakHoldData.length !== slen ||
                                  Math.abs(this.peakHoldData[0].x - spts[0].x) > 1e-4 ||
                                  Math.abs(this.peakHoldData[slen - 1].x - spts[slen - 1].x) > 1e-4;

                if (needsInit) {
                    this.peakHoldData = new Array(slen);
                    for (let i = 0; i < slen; i++) {
                        this.peakHoldData[i] = { x: spts[i].x, y: spts[i].y };
                    }
                } else if (isNewSignalData) {
                    const isDecay = this.config.peakHoldMode === 'decay';
                    const decayAmount = this.config.peakHoldDecayDb || 0.35;
                    for (let i = 0; i < slen; i++) {
                        const liveY = spts[i].y;
                        let heldY = this.peakHoldData[i].y;
                        if (isDecay) {
                            heldY = Math.max(liveY, heldY - decayAmount);
                        } else {
                            if (liveY > heldY) heldY = liveY;
                        }
                        this.peakHoldData[i].y = heldY;
                    }
                }

                this.lastProcessedSignalData = this.signalData;

                let maxVal = -Infinity;
                let maxFreq = spts[0].x;
                for (let i = 0; i < this.peakHoldData.length; i++) {
                    const val = this.peakHoldData[i].y;
                    if (val > maxVal) {
                        maxVal = val;
                        maxFreq = this.peakHoldData[i].x;
                    }
                }
                this.peakHoldMaxStat = { freq: maxFreq, db: maxVal };
            } else if (!this.config.isPeakHoldActive) {
                this.peakHoldData = null;
                this.peakHoldMaxStat = null;
            }

            // Re-anchor cursors if data domain shifted completely
            if (this.config.areCursorsVisible) {
                this.ensureCursorsInitialized(prevMinX !== this.config.dataMinX && prevMaxX !== this.config.dataMaxX);
            }
            // Coalesce into one draw per display frame: pushes can arrive faster than the screen refreshes, and an
            // in-between frame would be drawn and immediately overwritten
            this.scheduleRender(true);
        }

        resetPeakHold() {
            if (this.signalData && this.signalData.length > 0) {
                this.peakHoldData = new Array(this.signalData.length);
                let maxVal = -Infinity;
                let maxFreq = this.signalData[0].x;
                for (let i = 0; i < this.signalData.length; i++) {
                    const pt = this.signalData[i];
                    this.peakHoldData[i] = { x: pt.x, y: pt.y };
                    if (pt.y > maxVal) {
                        maxVal = pt.y;
                        maxFreq = pt.x;
                    }
                }
                this.peakHoldMaxStat = { freq: maxFreq, db: maxVal };
            } else {
                this.peakHoldData = null;
                this.peakHoldMaxStat = null;
            }
            this.renderCanvas();
            this.syncDom();
        }

        clearDrawings() {
            this.activeRuler = null;
            this.annotations = [];
            this.draftAnnotation = null;
            this.renderCanvas();
            this.notifyDrawingsState();
        }

        clearAnnotations() {
            this.annotations = [];
            this.draftAnnotation = null;
            this.renderCanvas();
            this.notifyDrawingsState();
        }

        clearRuler() {
            this.activeRuler = null;
            this.renderCanvas();
            this.notifyDrawingsState();
        }

        getFontScale() {
            const fs = Number(this.config.fontScale);
            return (isFinite(fs) && fs >= 0.5 && fs <= 3.0) ? fs : 1.0;
        }

        scaledFont(basePx, weight = '') {
            const fs = this.getFontScale();
            const px = Math.round(basePx * fs * 10) / 10;
            return `${weight ? weight + ' ' : ''}${px}px "Cascadia Mono", Consolas, monospace`;
        }

        notifyDrawingsState() {
            if (this.dotNet) {
                this.dotNet.invokeMethodAsync('OnDrawingsStateChanged', !!this.activeRuler, this.annotations.length);
            }
        }

        ensureCursorsInitialized(forceReset = false) {
            if (!this.config.areCursorsVisible) return;
            const minX = this.config.currentMinX ?? 0;
            const maxX = this.config.currentMaxX ?? 30;
            const spanX = Math.max(1e-6, maxX - minX);
            const minY = this.config.currentMinY ?? 0;
            const maxY = this.config.currentMaxY ?? 70;
            const spanY = Math.max(1, maxY - minY);

            const outOfBounds = this.cursors.t1 === null ||
                this.cursors.t2 === null ||
                forceReset ||
                this.cursors.t1 < (this.config.dataMinX ?? minX) - spanX ||
                this.cursors.t2 > (this.config.dataMaxX ?? maxX) + spanX;

            if (outOfBounds) {
                let t1 = minX + spanX * 0.30;
                let t2 = minX + spanX * 0.65;

                // If decoded symbols exist in the current view, snap initial T1/T2 to the first bit's start and end!
                const syms = this.config.decodedSymbols;
                if (syms && syms.length > 0) {
                    const firstBit = syms.find(s => (s.kind === 2 || s.kind === 3) && s.startTimeMs >= minX && s.endTimeMs <= maxX);
                    if (firstBit) {
                        t1 = firstBit.startTimeMs;
                        t2 = firstBit.endTimeMs;
                    }
                }

                this.cursors.t1 = Number(t1.toFixed(4));
                this.cursors.t2 = Number(t2.toFixed(4));
                this.cursors.y1 = (this.config.lowTrigger !== null && this.config.lowTrigger !== undefined)
                    ? this.config.lowTrigger
                    : Math.round(minY + spanY * 0.28);
                this.cursors.y2 = (this.config.trigger !== null && this.config.trigger !== undefined && this.config.showTriggerLines)
                    ? this.config.trigger
                    : Math.round(minY + spanY * 0.72);
            }
        }

        snapToPulseEdge(dataX, maxPixelDist = 8, disableSnap = false) {
            if (disableSnap) return { x: dataX, snapped: false };
            const b = this.plotBounds;
            const spanX = Math.max(1e-9, this.config.currentMaxX - this.config.currentMinX);
            const maxDataDist = (maxPixelDist / Math.max(1, b.width)) * spanX;

            let bestX = dataX;
            let bestDist = maxDataDist;
            let snapped = false;

            const pulses = this.config.pulses;
            if (pulses && pulses.length > 0) {
                for (let i = 0; i < pulses.length; i++) {
                    const p = pulses[i];
                    const dStart = Math.abs(p.startTimeMs - dataX);
                    if (dStart < bestDist) {
                        bestDist = dStart;
                        bestX = p.startTimeMs;
                        snapped = true;
                    }
                    const dEnd = Math.abs(p.endTimeMs - dataX);
                    if (dEnd < bestDist) {
                        bestDist = dEnd;
                        bestX = p.endTimeMs;
                        snapped = true;
                    }
                }
            }
            return { x: bestX, snapped };
        }

        // Counts HIGH slicer pulses (blips) whose midpoint lies within [startX, endX].
        // Midpoint test tolerates rulers that end slightly short of/past an edge when snapping is off.
        countHighPulsesInRange(startX, endX) {
            const pulses = this.config.pulses;
            if (!pulses || pulses.length === 0) return null;
            let count = 0;
            for (let i = 0; i < pulses.length; i++) {
                const p = pulses[i];
                if (!p.isHigh) continue;
                const mid = (p.startTimeMs + p.endTimeMs) * 0.5;
                if (mid >= startX && mid <= endX) count++;
            }
            return count;
        }

        findPulseAt(dataX) {
            const pulses = this.config.pulses;
            if (!pulses || pulses.length === 0) return null;
            for (let i = 0; i < pulses.length; i++) {
                const p = pulses[i];
                if (dataX >= p.startTimeMs && dataX <= p.endTimeMs) {
                    return p;
                }
            }
            return null;
        }

        findSymbolAt(dataX) {
            const syms = this.config.decodedSymbols;
            if (!syms || syms.length === 0) return null;
            for (let i = 0; i < syms.length; i++) {
                const s = syms[i];
                if (dataX >= s.startTimeMs && dataX <= s.endTimeMs) {
                    return s;
                }
            }
            return null;
        }

        initResizeObserver() {
            if (typeof ResizeObserver !== 'undefined' && this.chartWrapper) {
                let lastW = 0;
                let lastH = 0;
                this.resizeObserver = new ResizeObserver((entries) => {
                    for (const entry of entries) {
                        const cr = entry.contentRect;
                        const w = Math.round(cr.width);
                        const h = Math.round(cr.height);
                        if (w > 0 && h > 0 && (Math.abs(w - lastW) >= 1 || Math.abs(h - lastH) >= 1)) {
                            lastW = w;
                            lastH = h;
                            // Layout is already up to date inside a ResizeObserver callback, so measuring here is free
                            this.measureLayout();
                            this.renderCanvas();
                        }
                    }
                });
                this.resizeObserver.observe(this.chartWrapper);
            }
        }

        // The canvas size is measured only when the chart is resized (see initResizeObserver), not on every draw.
        // Reading clientWidth / getBoundingClientRect in renderCanvas made the browser lay out the whole page
        // synchronously right after Blazor had patched the DOM, on every live frame.
        measureLayout() {
            const wrap = this.chartWrapper;
            const rect = this.canvas ? this.canvas.getBoundingClientRect() : null;
            this.layoutSize = {
                wrapperW: wrap ? wrap.clientWidth : 0,
                wrapperH: wrap ? wrap.clientHeight : 0,
                canvasW: rect ? Math.round(rect.width) : 0,
                canvasH: rect ? Math.round(rect.height) : 0
            };
        }

        addEventListenerWithCleanup(el, event, handler, options) {
            if (!el) return;
            el.addEventListener(event, handler, options);
            this.boundEvents.push({ el, event, handler });
        }

        initEvents() {
            this.initCanvasEvents();
            this.initHorizontalScrubber();
            this.initVerticalScrubber();
        }

        // ==========================================
        // CANVAS RENDERING ENGINE (Oscilloscope UI)
        // ==========================================
        // ==========================================
        // SCRUBBER WAVEFORM PREVIEWS
        // ==========================================
        // Draws the miniature waveforms in the X and Y zoom bars from the chart's own data. The horizontal bar is
        // scaled to the visible Y range and the vertical bar shows only the visible X window, so both follow live
        // drags; the cache key skips rebuilding when nothing they depend on changed (renderCanvas runs on hover too).
        syncScrubberPaths() {
            if (!this.scrubPathH && !this.scrubPathV) return;
            const c = this.config;
            const pts = this.signalData;
            const len = pts ? pts.length : 0;
            const same = (a, b) => a && a.length === b.length && a.every((v, i) => v === b[i]);
            // Each preview depends on different inputs, so an X drag never rebuilds the X bar and a Y drag never the Y bar
            const keyH = [pts, len, c.currentMinY, c.currentMaxY];
            const keyV = [pts, len, c.currentMinX, c.currentMaxX, c.nominalMinY, c.nominalMaxY];
            const doH = !!this.scrubPathH && !same(this.scrubPathKeyH, keyH);
            const doV = !!this.scrubPathV && !same(this.scrubPathKeyV, keyV);
            if (!doH && !doV) return;
            if (doH) this.scrubPathKeyH = keyH;
            if (doV) this.scrubPathKeyV = keyV;

            if (len === 0) {
                if (doH) this.scrubPathH.setAttribute('d', '');
                if (doV) this.scrubPathV.setAttribute('d', '');
                return;
            }
            const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));

            if (doH) {
                // 500 x 36 viewBox; per-bucket peak so narrow carriers and pulses stand out above the noise floor
                const dataMinX = pts[0].x;
                const spanX = Math.max(1e-9, pts[len - 1].x - dataMinX);
                const minY = c.currentMinY;
                const spanY = Math.max(1, c.currentMaxY - c.currentMinY);
                const target = Math.min(300, len);
                const bucket = len / target;
                const parts = ['M 0,35'];
                for (let i = 0; i < target; i++) {
                    const start = Math.floor(i * bucket);
                    const end = Math.min(len, Math.floor((i + 1) * bucket));
                    if (start >= len) break;
                    let maxVal = -Infinity;
                    for (let j = start; j < end; j++) {
                        if (pts[j].y > maxVal) maxVal = pts[j].y;
                    }
                    if (maxVal === -Infinity) maxVal = pts[start].y;
                    const sx = clamp(((pts[start].x - dataMinX) / spanX) * 500, 0, 500);
                    const sy = clamp(33 - ((maxVal - minY) / spanY) * 30, 2, 34);
                    parts.push(`L ${sx.toFixed(1)},${sy.toFixed(1)}`);
                }
                parts.push('L 500,35 Z');
                this.scrubPathH.setAttribute('d', parts.join(' '));
            }

            if (doV) {
                // 32 x 200 viewBox: sample progression across the visible X window, amplitude on the full nominal Y range
                let lo = 0;
                let hi = len;
                const minX = c.currentMinX;
                const maxX = c.currentMaxX;
                if (Number.isFinite(minX) && Number.isFinite(maxX)) {
                    while (lo < len && pts[lo].x < minX) lo++;
                    hi = lo;
                    while (hi < len && pts[hi].x <= maxX) hi++;
                    if (hi <= lo) { lo = 0; hi = len; }
                }
                const count = hi - lo;
                const target = Math.min(120, count);
                const step = count / target;
                const nomMin = c.nominalMinY;
                const spanY = Math.max(1, c.nominalMaxY - c.nominalMinY);
                const parts = [];
                for (let i = 0; i < target; i++) {
                    const y = pts[lo + Math.min(count - 1, Math.floor(i * step))].y;
                    const sx = 2 + (i / target) * 28;
                    const sy = clamp(196 - ((y - nomMin) / spanY) * 192, 4, 196);
                    parts.push(`${i === 0 ? 'M' : 'L'} ${sx.toFixed(1)},${sy.toFixed(1)}`);
                }
                this.scrubPathV.setAttribute('d', parts.join(' '));
            }
        }

        // ==========================================
        // DRAG RENDERING & LOCAL ZOOM OWNERSHIP
        // ==========================================
        // Pointer moves can fire far faster than a frame (and a sweep chart with its waterfall is costly to draw),
        // so drags coalesce their redraws into one per animation frame instead of queueing a full render per event.
        scheduleRender(withDom) {
            if (withDom) this.renderPendingDom = true;
            if (this.renderFrame) return;
            this.renderFrame = requestAnimationFrame(() => {
                this.renderFrame = null;
                const dom = this.renderPendingDom;
                this.renderPendingDom = false;
                this.renderCanvas();
                if (dom) this.syncDom();
            });
        }

        // While the user drags a zoom (and briefly after, until .NET echoes the result back), the range being dragged
        // belongs to the browser: live frames (sweeps arrive continuously) carry the server's older range and would
        // otherwise snap the window back mid-drag. Pass the axes being dragged: 'x', 'y' or 'xy'.
        holdLocalZoom(axes) {
            const c = this.config;
            const prev = this.localZoom;
            // The server's range when this drag began: frames still carrying it are stale and get overridden
            const from = prev && prev.until === Infinity ? prev.from : this.serverZoom;
            this.localZoom = { axes, from, minX: c.currentMinX, maxX: c.currentMaxX, minY: c.currentMinY, maxY: c.currentMaxY, until: Infinity };
        }

        // Drag finished: keep overriding stale frames until the server sends any other range (its echo of the
        // zoom, or a clamp / reset of it), or at most graceMs
        releaseLocalZoom(graceMs = 750) {
            if (this.localZoom) this.localZoom.until = performance.now() + graceMs;
        }

        recordServerZoom(cfg) {
            if (cfg && cfg.currentMinX !== undefined) {
                this.serverZoom = { minX: cfg.currentMinX, maxX: cfg.currentMaxX, minY: cfg.currentMinY, maxY: cfg.currentMaxY };
            }
        }

        applyLocalZoomHold() {
            const z = this.localZoom;
            if (!z) return;
            if (z.until !== Infinity) {
                const s = this.serverZoom;
                const f = z.from;
                const stale = s && f && s.minX === f.minX && s.maxX === f.maxX && s.minY === f.minY && s.maxY === f.maxY;
                if (!stale || performance.now() > z.until) {
                    this.localZoom = null;
                    return;
                }
            }
            const c = this.config;
            if (z.axes.includes('x')) { c.currentMinX = z.minX; c.currentMaxX = z.maxX; }
            if (z.axes.includes('y')) { c.currentMinY = z.minY; c.currentMaxY = z.maxY; }
        }

        renderCanvas() {
            this.syncScrubberPaths();
            if (!this.canvas || !this.ctx) return;
            const ctx = this.ctx;

            // Without a ResizeObserver there is nothing to keep the cached size current, so measure every draw
            if (!this.layoutSize || !this.resizeObserver) this.measureLayout();
            const size = this.layoutSize;
            let width = size.wrapperW;
            let height = 0;

            if (this.config.fillParent && size.wrapperH > 0) {
                height = size.wrapperH;
            } else if (this.canvas) {
                if (!width) width = size.canvasW;
                height = size.canvasH || (this.config.heightPx || 220);
            }

            width = width || 500;
            height = height || (this.config.heightPx || 220);
            if (width <= 0 || height <= 0) return;

            const dpr = window.devicePixelRatio || 1;
            const targetW = Math.round(width * dpr);
            const targetH = Math.round(height * dpr);

            if (this.canvas.width !== targetW || this.canvas.height !== targetH) {
                this.canvas.width = targetW;
                this.canvas.height = targetH;
            }

            ctx.save();
            ctx.scale(dpr, dpr);

            const fs = this.getFontScale();

            // Fixed, clean plot margins (expand slightly if font scale > 1.2):
            const plotLeft = Math.round(52 * Math.max(1, (fs - 1) * 0.35 + 1));
            const plotRight = Math.max(plotLeft + 50, width - 16);
            const plotTop = 14;
            // Optional waterfall strip under the frequency axis: the spectrum keeps the top part of the canvas
            const waterfallOn = !!this.config.waterfallEnabled;
            const waterfallFrac = Math.min(0.75, Math.max(0.15, this.userWaterfallFraction ?? (this.config.waterfallFraction || 0.45)));
            const spectrumHeight = waterfallOn ? Math.round(height * (1 - waterfallFrac)) : height;
            this.waterfallLayout = waterfallOn
                ? { splitY: spectrumHeight, top: spectrumHeight + 2, bottom: height - 6, left: plotLeft, right: plotRight, height }
                : null;
            const plotBottom = Math.max(plotTop + 30, spectrumHeight - Math.round(24 * Math.max(1, (fs - 1) * 0.4 + 1)));
            const plotWidth = plotRight - plotLeft;
            const plotHeight = plotBottom - plotTop;

            this.plotBounds = { left: plotLeft, right: plotRight, top: plotTop, bottom: plotBottom, width: plotWidth, height: plotHeight };

            const minX = this.config.currentMinX;
            const maxX = this.config.currentMaxX;
            const minY = this.config.currentMinY;
            const maxY = this.config.currentMaxY;
            const spanX = Math.max(1e-9, maxX - minX);
            const spanY = Math.max(1e-9, maxY - minY);

            const xToCanvas = (x) => plotLeft + ((x - minX) / spanX) * plotWidth;
            const yToCanvas = (y) => plotBottom - ((y - minY) / spanY) * plotHeight;

            // 1. Background Fill
            ctx.fillStyle = '#080d16';
            ctx.fillRect(0, 0, width, height);

            // 2. Inner Plot Area Background
            ctx.fillStyle = '#0a101d';
            ctx.fillRect(plotLeft, plotTop, plotWidth, plotHeight);

            // 3. Grid Lines & Axis Ticks
            const yTicks = getNiceTicks(minY, maxY, Math.max(3, Math.floor(plotHeight / (36 * Math.max(0.85, fs * 0.85)))));
            ctx.font = this.scaledFont(10);
            ctx.textAlign = 'right';
            ctx.textBaseline = 'middle';

            for (const tick of yTicks.ticks) {
                if (tick < minY - 1e-4 || tick > maxY + 1e-4) continue;
                const cy = yToCanvas(tick);
                if (cy < plotTop - 1 || cy > plotBottom + 1) continue;

                ctx.beginPath();
                ctx.strokeStyle = 'rgba(56, 189, 248, 0.08)';
                ctx.lineWidth = 1;
                ctx.setLineDash([3, 3]);
                ctx.moveTo(plotLeft, cy);
                ctx.lineTo(plotRight, cy);
                ctx.stroke();

                ctx.fillStyle = '#64748b';
                ctx.fillText(formatNumber(tick, 0), plotLeft - 6, cy);
            }

            const xTicks = getNiceTicks(minX, maxX, Math.max(3, Math.floor(plotWidth / (75 * Math.max(0.85, fs * 0.85)))));
            ctx.textAlign = 'center';
            ctx.textBaseline = 'top';

            for (const tick of xTicks.ticks) {
                if (tick < minX - 1e-4 || tick > maxX + 1e-4) continue;
                const cx = xToCanvas(tick);
                if (cx < plotLeft - 1 || cx > plotRight + 1) continue;

                ctx.beginPath();
                ctx.strokeStyle = 'rgba(56, 189, 248, 0.08)';
                ctx.lineWidth = 1;
                ctx.setLineDash([3, 3]);
                ctx.moveTo(cx, plotTop);
                ctx.lineTo(cx, plotBottom);
                ctx.stroke();

                ctx.fillStyle = '#64748b';
                ctx.fillText(formatNumber(tick, 3), cx, plotBottom + 5);
            }

            // 3b. Faint dashed center-frequency marker (data-space X, so it follows pan/zoom)
            if (this.config.centerMarkerX !== null && this.config.centerMarkerX !== undefined &&
                Number.isFinite(this.config.centerMarkerX) &&
                this.config.centerMarkerX >= minX && this.config.centerMarkerX <= maxX) {
                const cmx = Math.round(xToCanvas(this.config.centerMarkerX)) + 0.5;
                ctx.save();
                ctx.beginPath();
                ctx.strokeStyle = 'rgba(226, 232, 240, 0.28)';
                ctx.lineWidth = 1;
                ctx.setLineDash([6, 4]);
                ctx.moveTo(cmx, plotTop);
                ctx.lineTo(cmx, plotBottom);
                ctx.stroke();
                ctx.restore();
            }

            // 3c. Interactive Channel FIR Filter Passband overlay (realistic windowed-sinc curve)
            this.filterBadgeBox = null;
            if (this.config.showFilterBand &&
                this.config.filterBandCenter !== null && this.config.filterBandCenter !== undefined &&
                Number.isFinite(this.config.filterBandCenter) &&
                this.config.filterBandWidth !== null && this.config.filterBandWidth !== undefined &&
                Number.isFinite(this.config.filterBandWidth) &&
                this.config.filterBandWidth > 0) {
                
                const fCenter = this.config.filterBandCenter;
                const fHalfBw = this.config.filterBandWidth / 2.0;
                const fLeft = fCenter - fHalfBw;
                const fRight = fCenter + fHalfBw;

                if (fRight >= minX && fLeft <= maxX) {
                    const cxLeft = xToCanvas(fLeft);
                    const cxRight = xToCanvas(fRight);
                    const cxCenter = xToCanvas(fCenter);
                    const bandWidthPx = Math.abs(cxRight - cxLeft);
                    const isActive = !!this.config.isFilterBandActive;
                    const isDraggingThis = this.draggingInteractive === 'filterBandLeft' ||
                                          this.draggingInteractive === 'filterBandRight' ||
                                          this.draggingInteractive === 'filterBandBody';

                    // Calculate true mathematical FIR transfer response |H(f)| based on SDR sample rate and tap resolution:
                    const fsMhz = this.config.sampleRateMHz || Math.max(1.0, maxX - minX);
                    const bwHz = this.config.filterBandWidth * 1_000_000.0;
                    const fsHz = fsMhz * 1_000_000.0;
                    // Matching DecimatingFirFilter dynamic tap sizing formula:
                    const targetTransHz = Math.max(15000.0, bwHz * 0.35);
                    let numTaps = Math.max(31, Math.min(511, Math.ceil(3.3 * fsHz / targetTransHz)));
                    if (numTaps % 2 === 0) numTaps++;
                    const transWidthMhz = (3.3 * fsMhz) / numTaps;
                    const transHalfMhz = transWidthMhz * 0.5;

                    const topY = plotTop + 4;
                    const dBScale = Math.max(0.5, (plotBottom - topY) / 60.0);
                    const shoulderY = topY + 3.01 * dBScale; // -3dB half-power level

                    const leftSkirtFreq = fLeft - transHalfMhz;
                    const rightSkirtFreq = fRight + transHalfMhz;
                    const leftSkirtX = xToCanvas(leftSkirtFreq);
                    const rightSkirtX = xToCanvas(rightSkirtFreq);

                    ctx.save();

                    // Helper to build the mathematically exact FIR transfer response curve
                    const buildFirPath = () => {
                        ctx.beginPath();
                        ctx.moveTo(leftSkirtX, plotBottom);

                        const steps = 20;
                        // 1. Left roll-off skirt: from stopband (-0.5) to -3dB cutoff shoulder (0.0)
                        for (let i = 0; i <= steps; i++) {
                            const u = -0.5 + (0.5 * i) / steps; // -0.5 .. 0.0
                            const f = leftSkirtFreq + (transHalfMhz * i) / steps;
                            const x = xToCanvas(f);
                            const p = Math.max(1e-6, 0.5 + 0.5 * Math.sin(Math.PI * u));
                            const attenDb = Math.max(-60, 10 * Math.log10(p));
                            const y = topY + (-attenDb) * dBScale;
                            ctx.lineTo(x, y);
                        }

                        // 2. Flat passband top
                        ctx.lineTo(cxCenter, topY);
                        ctx.lineTo(cxRight, shoulderY);

                        // 3. Right roll-off skirt: from -3dB cutoff shoulder (0.0) down to stopband (-0.5)
                        for (let i = 0; i <= steps; i++) {
                            const u = -(0.5 * i) / steps; // 0.0 .. -0.5
                            const f = fRight + (transHalfMhz * i) / steps;
                            const x = xToCanvas(f);
                            const p = Math.max(1e-6, 0.5 + 0.5 * Math.sin(Math.PI * u));
                            const attenDb = Math.max(-60, 10 * Math.log10(p));
                            const y = topY + (-attenDb) * dBScale;
                            ctx.lineTo(x, y);
                        }

                        ctx.lineTo(rightSkirtX, plotBottom);
                    };

                    // 1. Shaded passband & skirt area fill (vertical gradient fading down to floor)
                    buildFirPath();
                    ctx.lineTo(leftSkirtX, plotBottom);
                    ctx.closePath();

                    const grad = ctx.createLinearGradient(0, topY, 0, plotBottom);
                    if (isActive) {
                        const alphaTop = isDraggingThis ? 0.30 : 0.20;
                        const alphaMid = isDraggingThis ? 0.14 : 0.09;
                        grad.addColorStop(0, `rgba(6, 182, 212, ${alphaTop})`);
                        grad.addColorStop(0.35, `rgba(6, 182, 212, ${alphaMid})`);
                        grad.addColorStop(1, 'rgba(6, 182, 212, 0.01)');
                    } else {
                        const alphaTop = isDraggingThis ? 0.16 : 0.08;
                        grad.addColorStop(0, `rgba(148, 163, 184, ${alphaTop})`);
                        grad.addColorStop(1, 'rgba(148, 163, 184, 0.01)');
                    }
                    ctx.fillStyle = grad;
                    ctx.fill();

                    // 2. Stroke the FIR filter transfer response curve
                    buildFirPath();
                    ctx.lineWidth = isActive ? 2.0 : 1.2;
                    ctx.strokeStyle = isActive ? '#06b6d4' : 'rgba(148, 163, 184, 0.55)';
                    if (!isActive) {
                        ctx.setLineDash([4, 3]);
                    }
                    ctx.stroke();

                    // 3. Cutoff shoulder drag handles (without vertical drop lines)
                    if (this.config.canDragFilterBand) {
                        ctx.fillStyle = isActive ? '#06b6d4' : '#94a3b8';

                        // Left cutoff shoulder handle
                        if (cxLeft >= plotLeft && cxLeft <= plotRight) {
                            const hx = Math.round(cxLeft) - 2;
                            const hy = Math.round(shoulderY) - 8;
                            if (ctx.roundRect) {
                                ctx.beginPath();
                                ctx.roundRect(hx, hy, 4, 16, 2);
                                ctx.fill();
                            } else {
                                ctx.fillRect(hx, hy, 4, 16);
                            }
                        }

                        // Right cutoff shoulder handle
                        if (cxRight >= plotLeft && cxRight <= plotRight) {
                            const hx = Math.round(cxRight) - 2;
                            const hy = Math.round(shoulderY) - 8;
                            if (ctx.roundRect) {
                                ctx.beginPath();
                                ctx.roundRect(hx, hy, 4, 16, 2);
                                ctx.fill();
                            } else {
                                ctx.fillRect(hx, hy, 4, 16);
                            }
                        }
                    }

                    // 4. Center tuning frequency dashed line
                    if (cxCenter >= plotLeft && cxCenter <= plotRight) {
                        ctx.beginPath();
                        ctx.strokeStyle = isActive ? 'rgba(6, 182, 212, 0.55)' : 'rgba(148, 163, 184, 0.3)';
                        ctx.setLineDash([3, 3]);
                        ctx.moveTo(Math.round(cxCenter) + 0.5, topY + 16);
                        ctx.lineTo(Math.round(cxCenter) + 0.5, plotBottom);
                        ctx.stroke();
                    }

                    // 5. Passband title badge at top of the curve
                    if (bandWidthPx >= 28) {
                        ctx.setLineDash([]);
                        const bwKHz = Math.round(this.config.filterBandWidth * 1000);
                        const tagText = isActive ? `FIR: ${bwKHz} kHz` : `Wideband (${bwKHz}k)`;
                        ctx.font = `600 ${Math.max(9, Math.round(10 * fs))}px -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, monospace`;
                        const textMetrics = ctx.measureText(tagText);
                        const badgeW = textMetrics.width + 10;
                        const badgeH = 16 * fs;
                        const badgeX = Math.max(plotLeft + 2, Math.min(plotRight - badgeW - 2, cxCenter - badgeW / 2));
                        const badgeY = topY + 2;
                        this.filterBadgeBox = { x: badgeX, y: badgeY, w: badgeW, h: badgeH };

                        ctx.fillStyle = isActive ? 'rgba(8, 145, 178, 0.92)' : 'rgba(51, 65, 85, 0.88)';
                        ctx.beginPath();
                        if (ctx.roundRect) {
                            ctx.roundRect(badgeX, badgeY, badgeW, badgeH, 3);
                        } else {
                            ctx.rect(badgeX, badgeY, badgeW, badgeH);
                        }
                        ctx.fill();

                        ctx.fillStyle = '#ffffff';
                        ctx.textAlign = 'center';
                        ctx.textBaseline = 'middle';
                        ctx.fillText(tagText, badgeX + badgeW / 2, badgeY + badgeH / 2);
                    }

                    ctx.restore();
                }
            }

            // 4. Trigger & Hysteresis Lines (with interactive drag handles when enabled)
            if (this.config.showTriggerLines) {
                const canDrag = !!this.config.canDragTriggerLines;
                const trigPillH = Math.round(14 * fs);

                // Shaded hysteresis band between High and Low trigger when both are visible
                if (this.config.trigger !== null && this.config.trigger !== undefined &&
                    this.config.lowTrigger !== null && this.config.lowTrigger !== undefined) {
                    const cyHigh = Math.max(plotTop, Math.min(plotBottom, yToCanvas(this.config.trigger)));
                    const cyLow = Math.max(plotTop, Math.min(plotBottom, yToCanvas(this.config.lowTrigger)));
                    if (cyLow > cyHigh) {
                        ctx.fillStyle = 'rgba(250, 173, 20, 0.045)';
                        ctx.fillRect(plotLeft, cyHigh, plotWidth, cyLow - cyHigh);
                    }
                }

                if (this.config.trigger !== null && this.config.trigger !== undefined) {
                    const trigVal = this.config.trigger;
                    if (trigVal >= minY && trigVal <= maxY) {
                        const cy = yToCanvas(trigVal);
                        const isActive = this.hoveredInteractive === 'trigHigh' || this.draggingInteractive === 'trigHigh';
                        ctx.beginPath();
                        ctx.strokeStyle = isActive ? '#ff7875' : '#ff4d4f';
                        ctx.lineWidth = isActive ? 2.4 : 1.5;
                        ctx.setLineDash([5, 3]);
                        ctx.moveTo(plotLeft, cy);
                        ctx.lineTo(plotRight, cy);
                        ctx.stroke();

                        const yUnitT = this.config.yUnit || 'dB';
                        const labelText = canDrag ? `⇅ Trig ${trigVal.toFixed(1)} ${yUnitT}` : `Trig ${trigVal.toFixed(1)} ${yUnitT}`;
                        ctx.font = this.scaledFont(9, 'bold');
                        const tw = ctx.measureText(labelText).width + Math.round(10 * fs);
                        const pillY = Math.max(plotTop + 2, cy - trigPillH - 2);

                        ctx.setLineDash([]);
                        ctx.fillStyle = isActive ? 'rgba(255, 77, 79, 0.28)' : 'rgba(9, 14, 23, 0.88)';
                        ctx.strokeStyle = '#ff4d4f';
                        ctx.lineWidth = 1;
                        ctx.beginPath();
                        ctx.roundRect(plotRight - tw - 4, pillY, tw, trigPillH, 3);
                        ctx.fill();
                        ctx.stroke();

                        ctx.fillStyle = '#ff7875';
                        ctx.textAlign = 'right';
                        ctx.textBaseline = 'middle';
                        ctx.fillText(labelText, plotRight - 4 - Math.round(5 * fs), pillY + trigPillH * 0.5);
                    }
                }

                if (this.config.lowTrigger !== null && this.config.lowTrigger !== undefined) {
                    const lowTrigVal = this.config.lowTrigger;
                    if (lowTrigVal >= minY && lowTrigVal <= maxY) {
                        const cy = yToCanvas(lowTrigVal);
                        const isActive = this.hoveredInteractive === 'trigLow' || this.draggingInteractive === 'trigLow';
                        ctx.beginPath();
                        ctx.strokeStyle = isActive ? '#ffd666' : '#faad14';
                        ctx.lineWidth = isActive ? 2.2 : 1.2;
                        ctx.setLineDash([2, 2]);
                        ctx.moveTo(plotLeft, cy);
                        ctx.lineTo(plotRight, cy);
                        ctx.stroke();

                        if (canDrag || isActive) {
                            const hystVal = (this.config.trigger ?? lowTrigVal) - lowTrigVal;
                            const yUnitL = this.config.yUnit || 'dB';
                            const labelText = `⇅ Low ${lowTrigVal.toFixed(1)} ${yUnitL} (Hyst ${hystVal.toFixed(1)} ${yUnitL})`;
                            ctx.font = this.scaledFont(9, 'bold');
                            const tw = ctx.measureText(labelText).width + Math.round(10 * fs);
                            const pillY = Math.min(plotBottom - trigPillH - 2, cy + 2);

                            ctx.setLineDash([]);
                            ctx.fillStyle = isActive ? 'rgba(250, 173, 20, 0.25)' : 'rgba(9, 14, 23, 0.85)';
                            ctx.strokeStyle = '#faad14';
                            ctx.lineWidth = 1;
                            ctx.beginPath();
                            ctx.roundRect(plotRight - tw - 4, pillY, tw, trigPillH, 3);
                            ctx.fill();
                            ctx.stroke();

                            ctx.fillStyle = '#ffc53d';
                            ctx.textAlign = 'right';
                            ctx.textBaseline = 'middle';
                            ctx.fillText(labelText, plotRight - 4 - Math.round(5 * fs), pillY + trigPillH * 0.5);
                        }
                    }
                }
            }

            // 5. Primary Signal Waveform
            if (this.signalData && this.signalData.length > 0) {
                ctx.save();
                ctx.beginPath();
                ctx.rect(plotLeft, plotTop, plotWidth, plotHeight);
                ctx.clip();

                const pts = this.signalData;
                const len = pts.length;

                let startIdx = 0;
                let endIdx = len - 1;
                while (startIdx < len - 1 && pts[startIdx + 1].x < minX) startIdx++;
                while (endIdx > 0 && pts[endIdx - 1].x > maxX) endIdx--;

                const firstX = Math.max(plotLeft, Math.min(plotRight, xToCanvas(pts[startIdx].x)));
                const firstY = Math.max(plotTop, Math.min(plotBottom, yToCanvas(pts[startIdx].y)));

                // Shaded Area under curve
                ctx.beginPath();
                ctx.moveTo(firstX, firstY);
                for (let i = startIdx + 1; i <= endIdx; i++) {
                    ctx.lineTo(xToCanvas(pts[i].x), yToCanvas(pts[i].y));
                }
                const lastX = Math.max(plotLeft, Math.min(plotRight, xToCanvas(pts[endIdx].x)));
                ctx.lineTo(lastX, plotBottom);
                ctx.lineTo(firstX, plotBottom);
                ctx.closePath();

                ctx.fillStyle = this.config.primaryFill || 'rgba(56, 189, 248, 0.16)';
                ctx.fill();

                // Outline Curve
                ctx.beginPath();
                ctx.moveTo(firstX, firstY);
                for (let i = startIdx + 1; i <= endIdx; i++) {
                    ctx.lineTo(xToCanvas(pts[i].x), yToCanvas(pts[i].y));
                }
                ctx.strokeStyle = this.config.primaryColor || '#38bdf8';
                ctx.lineWidth = 1.8;
                ctx.setLineDash([]);
                ctx.stroke();

                ctx.restore();
            }

            // 5b. Peak Hold Spectrum Trace (Overlaid on Primary live signal)
            if (this.config.enablePeakHold && this.config.isPeakHoldActive && this.peakHoldData && this.peakHoldData.length > 0) {
                ctx.save();
                ctx.beginPath();
                ctx.rect(plotLeft, plotTop, plotWidth, plotHeight);
                ctx.clip();

                const ppts = this.peakHoldData;
                const plen = ppts.length;

                let pStart = 0;
                let pEnd = plen - 1;
                while (pStart < plen - 1 && ppts[pStart + 1].x < minX) pStart++;
                while (pEnd > 0 && ppts[pEnd - 1].x > maxX) pEnd--;

                const pFirstX = Math.max(plotLeft, Math.min(plotRight, xToCanvas(ppts[pStart].x)));
                const pFirstY = Math.max(plotTop, Math.min(plotBottom, yToCanvas(ppts[pStart].y)));

                // Subtle Peak Hold Area Fill
                ctx.beginPath();
                ctx.moveTo(pFirstX, pFirstY);
                for (let i = pStart + 1; i <= pEnd; i++) {
                    ctx.lineTo(xToCanvas(ppts[i].x), yToCanvas(ppts[i].y));
                }
                const pLastX = Math.max(plotLeft, Math.min(plotRight, xToCanvas(ppts[pEnd].x)));
                ctx.lineTo(pLastX, plotBottom);
                ctx.lineTo(pFirstX, plotBottom);
                ctx.closePath();
                ctx.fillStyle = this.config.peakHoldFill || 'rgba(245, 158, 11, 0.08)';
                ctx.fill();

                // Peak Hold Line Trace
                ctx.beginPath();
                ctx.moveTo(pFirstX, pFirstY);
                for (let i = pStart + 1; i <= pEnd; i++) {
                    ctx.lineTo(xToCanvas(ppts[i].x), yToCanvas(ppts[i].y));
                }
                ctx.strokeStyle = this.config.peakHoldColor || '#f59e0b';
                ctx.lineWidth = 1.9;
                ctx.setLineDash([]);
                ctx.stroke();

                ctx.restore();
            }

            // 5c. Live hopper overlay, spectrum part: dims and marks the traces but stays under every label and readout
            const hopTrackOn = !!(this.config.hopTrackEnabled && this.config.hopTrack);
            if (hopTrackOn) {
                this.renderHopTrack(ctx, plotLeft, plotRight, plotTop, plotBottom, minX, maxX, fs, 'spectrum');
            }

            if (this.config.enablePeakHold && this.config.isPeakHoldActive && this.peakHoldData && this.peakHoldData.length > 0) {
                // Peak Hold Status Badge / Readout Pill
                const modeLabel = this.config.peakHoldMode === 'decay' ? 'Decay' : 'Max';
                const xUnit = this.config.xUnit || 'MHz';
                let peakBadgeText = `▲ Peak Hold (${modeLabel})`;
                if (this.peakHoldMaxStat && Number.isFinite(this.peakHoldMaxStat.db)) {
                    peakBadgeText += `: ${this.peakHoldMaxStat.db.toFixed(1)} dB @ ${this.peakHoldMaxStat.freq.toFixed(3)} ${xUnit}`;
                }

                ctx.font = this.scaledFont(9, 'bold');
                const badgeW = Math.round(ctx.measureText(peakBadgeText).width + 16 * fs);
                const badgeH = Math.round(18 * fs);
                const badgeY = plotTop + 4;
                const badgeX = plotRight - badgeW - 4;

                ctx.fillStyle = 'rgba(245, 158, 11, 0.16)';
                ctx.strokeStyle = 'rgba(245, 158, 11, 0.65)';
                ctx.lineWidth = 1;
                ctx.beginPath();
                ctx.roundRect(badgeX, badgeY, badgeW, badgeH, 3);
                ctx.fill();
                ctx.stroke();

                ctx.fillStyle = '#fbbf24';
                ctx.textAlign = 'center';
                ctx.textBaseline = 'middle';
                ctx.fillText(peakBadgeText, badgeX + badgeW * 0.5, badgeY + badgeH * 0.5);
            }

            // 6. Secondary Signal (e.g. Sliced Digital Trace)
            const hasBitAnnotations = !!(this.config.showProtocolAnnotations &&
                ((this.config.decodedSymbols && this.config.decodedSymbols.length > 0) ||
                 (this.config.pulses && this.config.pulses.length > 0)));
            const hasPacketHeader = !!(this.config.decodedPacketSpans && this.config.decodedPacketSpans.length > 0);
            const protocolTrackHeight = hasBitAnnotations
                ? (hasPacketHeader ? Math.round(40 * fs) : Math.round(22 * fs))
                : 0;

            if (this.secondaryData && this.secondaryData.length > 0) {
                ctx.save();
                ctx.beginPath();
                ctx.rect(plotLeft, plotTop, plotWidth, plotHeight);
                ctx.clip();

                const spts = this.secondaryData;
                const slen = spts.length;

                ctx.beginPath();
                let started = false;
                for (let i = 0; i < slen; i++) {
                    const pt = spts[i];
                    if (pt.x < minX - 1 || pt.x > maxX + 1) continue;
                    const cx = xToCanvas(pt.x);
                    const cy = yToCanvas(pt.y);
                    if (!started) {
                        ctx.moveTo(cx, cy);
                        started = true;
                    } else {
                        ctx.lineTo(cx, cy);
                    }
                }
                ctx.strokeStyle = '#52c41a';
                ctx.lineWidth = 2.0;
                ctx.setLineDash([]);
                ctx.stroke();
                ctx.restore();

                // Secondary Title Legend Pill (shifted below bit lane when protocol annotations are active)
                if (this.config.secondaryTitle) {
                    ctx.font = this.scaledFont(9, 'bold');
                    const legW = Math.round(ctx.measureText(this.config.secondaryTitle).width + 16 * fs);
                    const legH = Math.round(18 * fs);
                    const legendY = hasBitAnnotations ? (plotTop + protocolTrackHeight + 4) : (plotTop + 4);
                    ctx.fillStyle = 'rgba(82, 196, 26, 0.15)';
                    ctx.strokeStyle = 'rgba(82, 196, 26, 0.5)';
                    ctx.lineWidth = 1;
                    ctx.beginPath();
                    ctx.roundRect(plotRight - legW - 4, legendY, legW, legH, 3);
                    ctx.fill();
                    ctx.stroke();

                    ctx.fillStyle = '#52c41a';
                    ctx.textAlign = 'center';
                    ctx.textBaseline = 'middle';
                    ctx.fillText(this.config.secondaryTitle, plotRight - 4 - legW * 0.5, legendY + legH * 0.5);
                }
            }

            // 6b. Logic-Analyzer Protocol & Decoded Bit Annotation Lane + Slicer Pulse Width Callouts
            if (hasBitAnnotations) {
                this.renderProtocolAnnotations(ctx, this.plotBounds, minX, maxX, minY, maxY, xToCanvas, yToCanvas);
            }

            // 6c. User Waveform Region & Pin Annotations
            if ((this.annotations && this.annotations.length > 0) || this.draftAnnotation) {
                this.renderAnnotations(ctx, this.plotBounds, minX, maxX, minY, maxY, xToCanvas, yToCanvas);
            }

            // 6d. Edge-Snapping Bit Ruler & Clock Comb
            if (this.activeRuler) {
                this.renderRuler(ctx, this.plotBounds, minX, maxX, minY, maxY, xToCanvas, yToCanvas);
            }

            // 6e. Dual Time & Amplitude Cursors (T1/T2 & Y1/Y2)
            if (this.config.areCursorsVisible) {
                this.renderCursors(ctx, this.plotBounds, minX, maxX, minY, maxY, xToCanvas, yToCanvas, hasBitAnnotations);
            }

            // 7. Outer Plot Frame
            ctx.strokeStyle = '#1e293b';
            ctx.lineWidth = 1;
            ctx.setLineDash([]);
            ctx.strokeRect(plotLeft, plotTop, plotWidth, plotHeight);

            // 8. Crosshair Cursor & Rich Decoder Hover Tooltip
            if (this.hoverPos && !this.isSelecting && !this.isPanning &&
                this.hoverPos.x >= plotLeft && this.hoverPos.x <= plotRight &&
                this.hoverPos.y >= plotTop && this.hoverPos.y <= plotBottom) {
                const hx = this.hoverPos.x;
                const hy = this.hoverPos.y;

                ctx.save();
                ctx.beginPath();
                ctx.rect(plotLeft, plotTop, plotWidth, plotHeight);
                ctx.clip();

                ctx.beginPath();
                ctx.strokeStyle = 'rgba(56, 189, 248, 0.3)';
                ctx.lineWidth = 1;
                ctx.setLineDash([2, 2]);
                ctx.moveTo(plotLeft, hy);
                ctx.lineTo(plotRight, hy);
                ctx.moveTo(hx, plotTop);
                ctx.lineTo(hx, plotBottom);
                ctx.stroke();

                // Show magnetic edge-snap indicator when using Ruler or Cursors
                const rawDataX = minX + ((hx - plotLeft) / plotWidth) * spanX;
                const liveY = minY + ((plotBottom - hy) / plotHeight) * spanY;
                if (this.config.activeTool === 'ruler' || this.config.areCursorsVisible) {
                    const snap = this.snapToPulseEdge(rawDataX, 8, false);
                    if (snap.snapped) {
                        const sx = xToCanvas(snap.x);
                        ctx.beginPath();
                        ctx.strokeStyle = '#34d399';
                        ctx.lineWidth = 1.5;
                        ctx.setLineDash([4, 2]);
                        ctx.moveTo(sx, plotTop);
                        ctx.lineTo(sx, plotBottom);
                        ctx.stroke();
                    }
                }

                // Multi-line Rich Decoder & Pulse Tooltip Pill
                if (!this.isSelecting && !this.draggingInteractive) {
                    const lines = [];
                    const xUnit = this.config.xUnit || 'ms';
                    const isMhz = xUnit === 'MHz';
                    const xDigits = isMhz ? 4 : 3;

                    if (this.config.enablePeakHold && this.config.isPeakHoldActive && this.peakHoldData && this.peakHoldData.length > 0) {
                        let heldY = null;
                        const ppts = this.peakHoldData;
                        let low = 0, high = ppts.length - 1;
                        while (low <= high) {
                            const mid = (low + high) >> 1;
                            if (ppts[mid].x < rawDataX) low = mid + 1;
                            else high = mid - 1;
                        }
                        const idx = Math.max(0, Math.min(ppts.length - 1, low));
                        heldY = ppts[idx].y;
                        const livePtY = (this.signalData && this.signalData[idx]) ? this.signalData[idx].y : liveY;
                        const delta = heldY - livePtY;

                        lines.push({
                            text: `Freq: ${formatNumber(rawDataX, xDigits)} ${xUnit} | Live: ${livePtY.toFixed(1)} dB | Peak: ${heldY.toFixed(1)} dB (${delta >= 0 ? '+' : ''}${delta.toFixed(1)} dB)`,
                            color: '#fbbf24'
                        });
                    } else if (isMhz) {
                        lines.push({
                            text: `Freq: ${formatNumber(rawDataX, xDigits)} MHz | Power: ${liveY.toFixed(1)} dB`,
                            color: '#38bdf8'
                        });
                    } else {
                        lines.push({
                            text: `X: ${formatNumber(rawDataX, xDigits)} ms | Y: ${liveY.toFixed(1)} ${this.config.yUnit || 'dB'}`,
                            color: '#38bdf8'
                        });
                    }

                    const pulse = this.findPulseAt(rawDataX);
                    if (pulse) {
                        const durStr = pulse.durationUs >= 1000
                            ? `${(pulse.durationUs / 1000).toFixed(2)} ms (${Math.round(pulse.durationUs)} µs)`
                            : `${pulse.durationUs.toFixed(1)} µs`;
                        lines.push({
                            text: `Slicer: ${pulse.isHigh ? 'HIGH (1)' : 'LOW (0)'} • ${durStr}`,
                            color: pulse.isHigh ? '#4ade80' : '#94a3b8'
                        });
                    }

                    const sym = this.findSymbolAt(rawDataX);
                    if (sym) {
                        if (sym.kind === 2 || sym.kind === 3) {
                            lines.push({
                                text: `${sym.protocolName} (${sym.packetHex}) • Bit #${sym.bitIndex} = ${sym.label} [${Math.round(sym.firstPhaseUs)}/${Math.round(sym.secondPhaseUs)} µs]`,
                                color: sym.kind === 3 ? '#6ee7b7' : '#7dd3fc'
                            });
                        } else {
                            lines.push({
                                text: `${sym.protocolName} (${sym.packetHex}) • ${sym.label} (${Math.round(sym.firstPhaseUs)} µs)`,
                                color: '#fcd34d'
                            });
                        }
                    }

                    ctx.font = this.scaledFont(10);
                    let maxTextW = 0;
                    for (const l of lines) {
                        const w = ctx.measureText(l.text).width;
                        if (w > maxTextW) maxTextW = w;
                    }

                    const pillWidth = maxTextW + Math.round(14 * fs);
                    const lineHeight = Math.round(14 * fs);
                    const pillHeight = lines.length * lineHeight + Math.round(6 * fs);
                    let pillX = hx + 12;
                    let pillY = hy - pillHeight - 6;
                    if (pillX + pillWidth > plotRight) pillX = Math.max(plotLeft + 4, hx - pillWidth - 10);
                    if (pillY < plotTop + protocolTrackHeight + 4) pillY = Math.min(plotBottom - pillHeight - 4, hy + 12);

                    ctx.setLineDash([]);
                    ctx.fillStyle = 'rgba(9, 14, 23, 0.94)';
                    ctx.strokeStyle = sym ? '#10b981' : '#38bdf8';
                    ctx.lineWidth = 1;
                    ctx.beginPath();
                    ctx.roundRect(pillX, pillY, pillWidth, pillHeight, 4);
                    ctx.fill();
                    ctx.stroke();

                    ctx.textAlign = 'left';
                    ctx.textBaseline = 'middle';
                    for (let i = 0; i < lines.length; i++) {
                        ctx.fillStyle = lines[i].color;
                        ctx.fillText(lines[i].text, pillX + Math.round(7 * fs), pillY + Math.round(3 * fs) + (i + 0.5) * lineHeight);
                    }
                }
                ctx.restore();
            }

            // 8a. Waterfall strip (shares the spectrum's X mapping, so pan / box zoom apply to both)
            if (waterfallOn) {
                this.renderWaterfall(ctx, plotLeft, plotRight, spectrumHeight + 2, height - 6, minX, maxX, fs);
                this.renderWaterfallHandle(ctx, plotLeft, plotRight, spectrumHeight);
            }

            // 8a'. Live hopper overlay, waterfall part: the bands continue down, plus the alert flashes
            if (hopTrackOn && waterfallOn) {
                this.renderHopTrack(ctx, plotLeft, plotRight, spectrumHeight + 2, height - 6, minX, maxX, fs, 'waterfall');
            }

            // 8b. Clickable Data Markers (e.g. "tune here" buttons above sweep peaks), drawn on top so they stay clickable
            this.markerHitBoxes = [];
            if (Array.isArray(this.config.markers) && this.config.markers.length > 0) {
                this.renderMarkers(ctx, xToCanvas, yToCanvas);
            }
            this.renderHopLabels(ctx);

            // 9. Render Box Zoom Marquee directly on canvas
            if (this.isSelecting && this.selectionBox && this.selectionBox.width > 0 && this.selectionBox.height > 0) {
                const sb = this.selectionBox;
                ctx.save();
                ctx.fillStyle = 'rgba(56, 189, 248, 0.22)';
                ctx.fillRect(sb.left, sb.top, sb.width, sb.height);

                ctx.strokeStyle = '#38bdf8';
                ctx.lineWidth = 1.5;
                ctx.setLineDash([4, 4]);
                ctx.strokeRect(sb.left, sb.top, sb.width, sb.height);
                ctx.restore();
            }

            ctx.restore();
        }

        // ==========================================
        // WATERFALL STRIP (BURSTS: FREQUENCY ACROSS, TIME DOWN)
        // ==========================================
        // config.waterfall = { points: [freqMHz, bwKHz, ageMs, powerDb, cls, ...], spanMs, rowMs, grid: [MHz...],
        //                      powerMin, powerMax }. cls: 0 other, 1 hopper, 2 not-the-hopper, 3 steady/spur.
        // ==========================================
        // LIVE HOPPER OVERLAY
        // ==========================================
        // config.hopTrack = { ageMs, focus, watchMHz, flashes: [MHz, atMs, ...],
        //   hoppers: [{ index, color, bandwidthKHz, spacingKHz, periodMs, schedule: [MHz|-1, startMs, durMs, conf, observed, ...],
        //               order: [MHz...], channels: [MHz...], lock }] }
        // Times are relative to the analysis anchor; the browser clock moves them on between server updates.
        syncHopTrack(track) {
            if (track) {
                this.hopAnchorPerf = performance.now() - (track.ageMs || 0);
                // Sweep stopped: hold the overlay at the moment it stopped instead of predicting on
                this.hopFrozenElapsed = track.frozen ? (track.ageMs || 0) : null;
            }
            const t = this.config.hopTrack;
            const live = !!(this.config.hopTrackEnabled && t && !t.frozen);
            if (live && !this.hopTimer) {
                // ~12 fps is plenty for countdowns and bands that change once per hop
                this.hopTimer = setInterval(() => {
                    if (!this.canvas || !this.canvas.isConnected) return;
                    if (this.draggingInteractive || this.isSelecting) return;
                    this.renderCanvas();
                }, 80);
            } else if (!live && this.hopTimer) {
                clearInterval(this.hopTimer);
                this.hopTimer = null;
            }
        }

        hopElapsed() {
            const t = this.config.hopTrack;
            if (t && t.frozen && this.hopFrozenElapsed !== null && this.hopFrozenElapsed !== undefined) return this.hopFrozenElapsed;
            return performance.now() - (this.hopAnchorPerf ?? performance.now());
        }

        // Where each hopper is relative to the current time: the hop on air, the last one seen, the next one due
        hopStates(elapsed) {
            const t = this.config.hopTrack;
            const states = [];
            for (const h of (t.hoppers || [])) {
                const s = h.schedule || [];
                let now = null, last = null, next = null;
                for (let i = 0; i + 4 < s.length; i += 5) {
                    const e = { freq: s[i] >= 0 ? s[i] : null, start: s[i + 1], dur: s[i + 2], conf: s[i + 3], observed: s[i + 4] === 1 };
                    if (e.start <= elapsed && elapsed < e.start + e.dur) now = e;
                    else if (e.start <= elapsed) { if (e.freq !== null) last = e; }
                    else if (!next) next = e;
                }
                states.push({ h, now, last: (now && now.freq !== null) ? now : last, next });
            }
            return states;
        }

        // The hopper's coming hops, 1 = the next one: from the learned order and period counted on from the latest hop,
        // or (no order) from the predicted timetable. [{ freq, steps, eta }]
        hopUpcoming(st, elapsed, maxSteps) {
            const h = st.h;
            const out = [];
            const order = h.order || [];
            const tol = Math.max((h.bandwidthKHz || 0) / 2000, ((h.spacingKHz || 0) / 1000) * 0.3, 1e-6);
            if (order.length > 0 && h.periodMs > 0 && st.last && st.last.freq !== null) {
                const cur = order.findIndex(f => Math.abs(f - st.last.freq) <= tol);
                if (cur >= 0) {
                    for (let k = 1; k <= maxSteps; k++) {
                        const eta = st.last.start + k * h.periodMs - elapsed;
                        out.push({ freq: order[(cur + k) % order.length], steps: k, eta });
                    }
                    return out;
                }
            }
            const s = h.schedule || [];
            let k = 0;
            for (let i = 0; i + 4 < s.length && k < maxSteps; i += 5) {
                if (s[i + 1] <= elapsed) continue;
                k++;
                if (s[i] >= 0) out.push({ freq: s[i], steps: k, eta: s[i + 1] - elapsed });
            }
            return out;
        }

        // region 'spectrum': focus dimming, bands, ghosts, watch line (drawn under the chart's labels);
        // region 'waterfall': the same bands continued down the waterfall, plus the alert flashes.
        renderHopTrack(ctx, left, right, top, bottom, minX, maxX, fs, region) {
            const t = this.config.hopTrack;
            const elapsed = this.hopElapsed();
            const spanX = Math.max(1e-9, maxX - minX);
            const xTo = (x) => left + ((x - minX) / spanX) * (right - left);
            const halfPx = (bwKHz) => Math.max(1.5, ((bwKHz / 1000) / spanX) * (right - left) / 2);
            const states = this.hopStates(elapsed);
            const spectrum = region === 'spectrum';
            const warnHops = Math.max(1, t.warnHops || 5);

            ctx.save();
            ctx.beginPath();
            ctx.rect(left, top, right - left, bottom - top);
            ctx.clip();
            ctx.setLineDash([]);

            // 1. Focus: dim every hopper channel in the spectrum so other signals stand out
            if (spectrum && t.focus) {
                // Only the channels' own width: the gaps between channels stay bright (other devices live there)
                ctx.fillStyle = 'rgba(8, 13, 22, 0.8)';
                for (const { h } of states) {
                    const sp = h.spacingKHz || 1e9;
                    const hp = halfPx(Math.min(Math.max(h.bandwidthKHz * 1.6, sp * 0.5, 30), sp * 0.85));
                    for (const f of (h.channels || [])) {
                        if (f < minX - 1 || f > maxX + 1) continue;
                        const cx = xTo(f);
                        ctx.fillRect(cx - hp, top, hp * 2, bottom - top);
                    }
                }
                // Tuned in: the receiver's mirror image of the hops in the shown frame (same width as a channel)
                const h0 = states.length > 0 ? states[0].h : null;
                if (h0 && (t.imageMHz || []).length > 0) {
                    const sp = h0.spacingKHz || 1e9;
                    const hp = halfPx(Math.min(Math.max(h0.bandwidthKHz * 1.6, sp * 0.5, 30), sp * 0.85));
                    for (const f of t.imageMHz) {
                        if (f < minX - 1 || f > maxX + 1) continue;
                        const cx = xTo(f);
                        ctx.fillRect(cx - hp, top, hp * 2, bottom - top);
                    }
                }
            }

            // 2. Bands: solid = on air now, faint = last seen, dashed = next predicted, dotted = further hops ahead
            const labels = [];
            for (const st of states) {
                const color = st.h.color || '#f59e0b';
                const hp = halfPx(Math.max(st.h.bandwidthKHz, 30));

                // Ghosts (watch mode only): hops 2..warnHops ahead that land in view, numbered, so a zoomed-in view sees it coming
                if (Number.isFinite(t.watchMHz)) {
                    const upcoming = this.hopUpcoming(st, elapsed, warnHops);
                    for (let i = upcoming.length - 1; i >= 0; i--) {
                        const u = upcoming[i];
                        if (u.steps < 2 || u.freq < minX - 1 || u.freq > maxX + 1) continue;
                        const cx = xTo(u.freq);
                        const a = 0.75 - 0.45 * ((u.steps - 2) / Math.max(1, warnHops - 1));
                        ctx.globalAlpha = Math.max(0.25, a);
                        ctx.strokeStyle = color;
                        ctx.lineWidth = 1;
                        ctx.setLineDash([2, 3]);
                        ctx.strokeRect(Math.round(cx - hp) + 0.5, top + 0.5, Math.round(hp * 2), bottom - top - 1);
                        ctx.setLineDash([]);
                        if (spectrum) {
                            ctx.font = this.scaledFont(9, 'bold');
                            ctx.fillStyle = color;
                            ctx.textAlign = 'center';
                            ctx.textBaseline = 'bottom';
                            ctx.fillText(`+${u.steps}`, cx, bottom - 3);
                        }
                        ctx.globalAlpha = 1;
                    }
                }

                if (st.last && st.last.freq !== null) {
                    const cx = xTo(st.last.freq);
                    const on = st.now === st.last;
                    ctx.globalAlpha = on ? (spectrum ? 0.26 : 0.18) : 0.09;
                    ctx.fillStyle = color;
                    ctx.fillRect(cx - hp, top, hp * 2, bottom - top);
                    ctx.globalAlpha = on ? 0.95 : 0.35;
                    ctx.strokeStyle = color;
                    ctx.lineWidth = on ? 1.6 : 1;
                    ctx.strokeRect(Math.round(cx - hp) + 0.5, top + 0.5, Math.round(hp * 2), bottom - top - 1);
                    ctx.globalAlpha = 1;
                    if (spectrum)
                        labels.push(this.edgeLabel(st.last.freq, minX, maxX, left, right, { x: cx, row: 0, color, solid: on,
                            text: `${on ? 'NOW' : 'LAST'} ${st.last.freq.toFixed(3)}${on ? ` · ${Math.max(0, st.now.start + st.now.dur - elapsed).toFixed(0)} ms left` : ''}` }));
                }
                if (st.next) {
                    const eta = Math.max(0, st.next.start - elapsed);
                    if (st.next.freq !== null) {
                        const cx = xTo(st.next.freq);
                        ctx.globalAlpha = 0.07 + 0.08 * (st.next.conf || 0);
                        ctx.fillStyle = color;
                        ctx.fillRect(cx - hp, top, hp * 2, bottom - top);
                        ctx.globalAlpha = 0.85;
                        ctx.strokeStyle = color;
                        ctx.lineWidth = 1.4;
                        ctx.setLineDash([5, 4]);
                        ctx.strokeRect(Math.round(cx - hp) + 0.5, top + 0.5, Math.round(hp * 2), bottom - top - 1);
                        ctx.setLineDash([]);
                        ctx.globalAlpha = 1;
                        if (spectrum)
                            labels.push(this.edgeLabel(st.next.freq, minX, maxX, left, right,
                                { x: cx, row: 1, color, solid: false, text: `NEXT ${st.next.freq.toFixed(3)} · ${eta.toFixed(0)} ms` }));
                    } else if (spectrum) {
                        labels.push({ x: right - 4, row: 1, color, solid: false, anchorRight: true,
                            text: `H${st.h.index + 1} next hop in ${eta.toFixed(0)} ms (channel unpredictable)` });
                    }
                }
            }

            // 3. Watch line with the "is it clear?" readout
            const watch = Number.isFinite(t.watchMHz) ? t.watchMHz : null;
            if (watch !== null && watch >= minX && watch <= maxX) {
                const wx = Math.round(xTo(watch)) + 0.5;
                ctx.strokeStyle = '#4ade80';
                ctx.lineWidth = 1.4;
                ctx.setLineDash([6, 3]);
                ctx.beginPath();
                ctx.moveTo(wx, top);
                ctx.lineTo(wx, bottom);
                ctx.stroke();
                ctx.setLineDash([]);
                if (spectrum)
                    labels.push(Object.assign({ x: wx, row: 2, outline: true }, this.watchReadout(watch, states, elapsed)));
            }

            // 4. Alert flashes (waterfall only): a thin column where something new just appeared, fading out
            if (!spectrum) {
                const fl = t.flashes || [];
                for (let i = 0; i + 1 < fl.length; i += 2) {
                    const age = elapsed - fl[i + 1];
                    if (age < 0 || age > 2500 || fl[i] < minX || fl[i] > maxX) continue;
                    const a = 1 - age / 2500;
                    const fx = xTo(fl[i]);
                    ctx.fillStyle = `rgba(74, 222, 128, ${(0.3 * a).toFixed(3)})`;
                    ctx.fillRect(fx - 4, top, 8, bottom - top);
                }
            }
            ctx.restore();
            // Labels are drawn after the chart's markers (renderHopLabels), so a tune marker never hides them
            if (spectrum)
                this.hopLabels = { labels, left, right, plotTop: top, fs };
        }

        // A hop outside the visible span (zoomed in, or outside the live receive window): pin its pill to that edge with an arrow
        edgeLabel(freq, minX, maxX, left, right, label) {
            if (freq < minX) return Object.assign(label, { x: left + 2, text: `◀ ${label.text}`, anchorLeft: true });
            if (freq > maxX) return Object.assign(label, { x: right - 2, text: `${label.text} ▶`, anchorRight: true });
            return label;
        }

        // Now / next / watch pills, one row each so they never overlap each other
        renderHopLabels(ctx) {
            const pending = this.hopLabels;
            this.hopLabels = null;
            if (!pending) return;
            const { labels, left, right, plotTop, fs } = pending;
            ctx.save();
            ctx.font = this.scaledFont(9, 'bold');
            const pillH = Math.round(15 * fs);
            for (const l of labels) {
                const tw = ctx.measureText(l.text).width + Math.round(10 * fs);
                const y = plotTop + 4 + l.row * (pillH + 3);
                let x = l.anchorRight ? l.x - tw : l.anchorLeft ? l.x : l.x - tw / 2;
                x = Math.max(left + 2, Math.min(right - tw - 2, x));
                ctx.fillStyle = l.solid ? l.color : 'rgba(9, 14, 23, 0.85)';
                ctx.strokeStyle = l.color;
                ctx.lineWidth = l.strong ? 2 : 1.2;
                ctx.setLineDash(l.dashed || (!l.solid && l.row === 1) ? [3, 2] : []);
                ctx.beginPath();
                ctx.roundRect(x, y, tw, pillH, 3);
                ctx.fill();
                ctx.stroke();
                ctx.setLineDash([]);
                ctx.fillStyle = l.solid ? '#0b1120' : l.color;
                ctx.textAlign = 'left';
                ctx.textBaseline = 'middle';
                ctx.fillText(l.text, x + Math.round(5 * fs), y + pillH / 2 + 0.5);
            }
            ctx.restore();
        }

        // "Can I take the picture now?" for the watched frequency. Fixed-width text (monospace, padded fields) so the
        // pill never changes size: WATCH f │ CLEAR / NEAR / HIT │ detail
        watchReadout(watch, states, elapsed) {
            const t = this.config.hopTrack;
            const guard = Number.isFinite(t.guardChannels) ? t.guardChannels : 1;
            const warnHops = Math.max(1, t.warnHops || 5);
            const secs = (ms) => `${(Math.max(0, ms) / 1000).toFixed(1)} s`;
            const hops = (n) => `${n} hop${n === 1 ? ' ' : 's'}`;
            const DETAIL = 26;
            const make = (state, detail, color, extra) => Object.assign({
                color,
                text: `WATCH ${watch.toFixed(3)} │ ${state.padEnd(5)} │ ${(detail.length > DETAIL ? detail.slice(0, DETAIL - 1) + '…' : detail).padEnd(DETAIL)}`
            }, extra || {});

            if (states.length === 0) return make('CLEAR', 'no hopper found', '#4ade80');

            let hit = null, near = null, later = null, unknown = false, quiet = null;
            for (const s of states) {
                const h = s.h;
                const spacing = (h.spacingKHz || 0) / 1000;
                const tol = guard < 0 ? Infinity : Math.max((guard + 0.5) * spacing, (h.bandwidthKHz || 0) / 2000);
                const isNear = (f) => f !== null && Math.abs(f - watch) <= tol;
                if (s.now && (guard < 0 || isNear(s.now.freq))) {
                    const leftMs = s.now.start + s.now.dur - elapsed;
                    if (!hit || leftMs > hit.leftMs) hit = { leftMs, h };
                }
                if (guard < 0) {
                    // Any channel counts: between hops it is clear until the next hop starts
                    if (s.next) {
                        const eta = s.next.start - elapsed;
                        if (quiet === null || eta < quiet) quiet = eta;
                    }
                    continue;
                }
                // Look a whole cycle ahead: through the order, or (learned live, no order) the whole timetable
                const ahead = this.hopUpcoming(s, elapsed, Math.max(warnHops, (h.order || []).length || 0, Math.floor((h.schedule || []).length / 5), 1));
                if (ahead.length === 0) { unknown = true; continue; }
                const first = ahead.find(u => isNear(u.freq));
                if (!first) continue;
                if (first.steps <= warnHops) { if (!near || first.eta < near.eta) near = first; }
                else if (!later || first.eta < later.eta) later = first;
            }

            const amber = '#fbbf24';
            if (hit) return make('HIT', `hopper here · ${Math.max(0, hit.leftMs).toFixed(0)} ms left`, amber, { strong: true });
            if (guard < 0) return make('CLEAR', quiet !== null ? `quiet · next hop in ${secs(quiet)}` : 'quiet', '#4ade80');
            if (near) return make('NEAR', `in ${hops(near.steps)} · ${secs(near.eta)}`, amber, { dashed: true });
            if (later) return make('CLEAR', `near in ${hops(later.steps)} · ${secs(later.eta)}`, '#4ade80');
            if (unknown) return make('CLEAR', 'hop order not learned', '#4ade80');
            return make('CLEAR', 'hopper never comes near', '#4ade80');
        }

        // Drag grip on the spectrum / waterfall divider (drag to resize, double-click to reset)
        renderWaterfallHandle(ctx, left, right, y) {
            const hot = this.hoveredInteractive === 'wfSplit' || this.draggingInteractive === 'wfSplit';
            const cy = Math.round(y) + 0.5;
            ctx.save();
            ctx.setLineDash([]);
            if (hot) {
                ctx.strokeStyle = 'rgba(56, 189, 248, 0.45)';
                ctx.lineWidth = 1;
                ctx.beginPath();
                ctx.moveTo(left, cy);
                ctx.lineTo(right, cy);
                ctx.stroke();
            }
            const gw = hot ? 48 : 36;
            const mid = (left + right) / 2;
            ctx.fillStyle = hot ? '#38bdf8' : '#475569';
            if (hot) { ctx.shadowColor = 'rgba(56, 189, 248, 0.5)'; ctx.shadowBlur = 8; }
            ctx.beginPath();
            ctx.roundRect(mid - gw / 2, cy - 2, gw, 4, 2);
            ctx.fill();
            ctx.restore();
        }

        setWaterfallFraction(frac, persist) {
            this.userWaterfallFraction = frac === null ? null : Math.min(0.75, Math.max(0.15, frac));
            if (!persist) return;
            try {
                if (this.userWaterfallFraction === null) localStorage.removeItem('signalChart.waterfallFraction');
                else localStorage.setItem('signalChart.waterfallFraction', this.userWaterfallFraction.toFixed(3));
            } catch { }
        }

        renderWaterfall(ctx, left, right, top, bottom, minX, maxX, fs) {
            const w = right - left;
            const h = bottom - top;
            if (w <= 0 || h < 12) return;

            ctx.save();
            ctx.setLineDash([]);
            ctx.fillStyle = '#05080f';
            ctx.fillRect(left, top, w, h);

            const wf = this.config.waterfall;
            const spanX = Math.max(1e-9, maxX - minX);
            const xTo = (x) => left + ((x - minX) / spanX) * w;

            ctx.save();
            ctx.beginPath();
            ctx.rect(left, top, w, h);
            ctx.clip();

            if (wf && Array.isArray(wf.points)) {
                const spanMs = wf.spanMs || 8000;
                const rowH = Math.max(1.5, ((wf.rowMs || 5) / spanMs) * h);

                if (Array.isArray(wf.grid) && wf.grid.length > 0) {
                    ctx.strokeStyle = 'rgba(245, 158, 11, 0.13)';
                    ctx.lineWidth = 1;
                    ctx.beginPath();
                    for (const g of wf.grid) {
                        if (g < minX || g > maxX) continue;
                        const gx = Math.round(xTo(g)) + 0.5;
                        ctx.moveTo(gx, top);
                        ctx.lineTo(gx, bottom);
                    }
                    ctx.stroke();
                }

                const rgb = ['34, 211, 238', '245, 158, 11', '236, 72, 153', '100, 116, 139'];
                const pMin = Number.isFinite(wf.powerMin) ? wf.powerMin : 0;
                const pRange = Math.max(1, (Number.isFinite(wf.powerMax) ? wf.powerMax : pMin + 40) - pMin);
                const pts = wf.points;
                // Focus mode: the hopper's own bursts fade to grey so everything else stands out
                const focus = !!(this.config.hopTrackEnabled && this.config.hopTrack && this.config.hopTrack.focus);
                for (let i = 0; i + 4 < pts.length; i += 5) {
                    if (focus && pts[i + 4] === 1) {
                        const fx0 = xTo(pts[i] - pts[i + 1] / 2000.0);
                        const fx1 = xTo(pts[i] + pts[i + 1] / 2000.0);
                        if (fx1 < left || fx0 > right) continue;
                        ctx.fillStyle = 'rgba(71, 85, 105, 0.22)';
                        ctx.fillRect(fx0, top + (pts[i + 2] / spanMs) * h, Math.max(1.5, fx1 - fx0), rowH);
                        continue;
                    }
                    const halfBw = pts[i + 1] / 2000.0;
                    const x0 = xTo(pts[i] - halfBw);
                    const x1 = xTo(pts[i] + halfBw);
                    if (x1 < left || x0 > right) continue;
                    const y = top + (pts[i + 2] / spanMs) * h;
                    // Stronger bursts are brighter
                    const a = 0.3 + 0.7 * Math.min(1, Math.max(0, (pts[i + 3] - pMin) / pRange));
                    ctx.fillStyle = `rgba(${rgb[pts[i + 4]] || rgb[0]}, ${a.toFixed(2)})`;
                    ctx.fillRect(x0, y, Math.max(1.5, x1 - x0), rowH);
                }
            }

            // Follow the spectrum's hover crosshair down into the waterfall
            if (this.hoverPos && this.hoverPos.x >= left && this.hoverPos.x <= right) {
                ctx.strokeStyle = 'rgba(226, 232, 240, 0.25)';
                ctx.setLineDash([3, 3]);
                ctx.beginPath();
                ctx.moveTo(Math.round(this.hoverPos.x) + 0.5, top);
                ctx.lineTo(Math.round(this.hoverPos.x) + 0.5, bottom);
                ctx.stroke();
            }

            // T1 / T2 cursors continue down through the waterfall (same colours and band as in the spectrum)
            const c = this.cursors;
            if (this.config.areCursorsVisible && c && c.t1 !== null && c.t2 !== null) {
                const cx1 = xTo(c.t1);
                const cx2 = xTo(c.t2);
                const bandL = Math.max(left, Math.min(cx1, cx2));
                const bandR = Math.min(right, Math.max(cx1, cx2));
                if (bandR > bandL) {
                    ctx.fillStyle = 'rgba(34, 211, 238, 0.05)';
                    ctx.fillRect(bandL, top, bandR - bandL, h);
                }
                const drawLine = (cx, color, key) => {
                    if (cx < left || cx > right) return;
                    const hot = this.hoveredInteractive === key || this.draggingInteractive === key;
                    ctx.strokeStyle = color;
                    ctx.globalAlpha = hot ? 1 : 0.8;
                    ctx.lineWidth = hot ? 2.4 : 1.6;
                    ctx.setLineDash([]);
                    ctx.beginPath();
                    ctx.moveTo(cx, top);
                    ctx.lineTo(cx, bottom);
                    ctx.stroke();
                    ctx.globalAlpha = 1;
                };
                drawLine(cx1, '#22d3ee', 't1');
                drawLine(cx2, '#f472b6', 't2');
            }
            ctx.restore();

            ctx.strokeStyle = 'rgba(56, 189, 248, 0.18)';
            ctx.lineWidth = 1;
            ctx.strokeRect(left + 0.5, top + 0.5, w - 1, h - 1);

            // Time axis: newest at the top
            ctx.font = this.scaledFont(9);
            ctx.fillStyle = '#64748b';
            ctx.textAlign = 'right';
            ctx.textBaseline = 'top';
            ctx.fillText('now', left - 6, top + 1);
            ctx.textBaseline = 'bottom';
            const spanS = ((wf && wf.spanMs) || 8000) / 1000;
            ctx.fillText(`-${spanS.toFixed(0)} s`, left - 6, bottom - 1);
            ctx.restore();
        }

        // ==========================================
        // CLICKABLE DATA MARKERS (ICON BUTTONS ABOVE PEAKS)
        // ==========================================
        renderMarkers(ctx, xToCanvas, yToCanvas) {
            const b = this.plotBounds;
            const fs = this.getFontScale();
            const r = Math.round(7 * fs);

            // Strongest first, so when two markers would overlap the stronger one is drawn
            const markers = this.config.markers.slice().sort((a, c) => c.y - a.y);

            ctx.save();
            ctx.beginPath();
            ctx.rect(b.left, b.top, b.width, b.height);
            ctx.clip();

            for (const m of markers) {
                const cx = xToCanvas(m.x);
                if (cx < b.left + r || cx > b.right - r) continue;

                const peakY = yToCanvas(m.y);
                const cy = Math.max(b.top + r + 2, Math.min(b.bottom - r - 2, peakY - r - 8));
                if (this.markerHitBoxes.some(h => Math.abs(h.cx - cx) < r * 2 + 2 && Math.abs(h.cy - cy) < r * 2 + 2)) continue;

                const color = m.color || '#22d3ee';
                const hovered = this.hoveredMarkerX !== null && this.hoveredMarkerX !== undefined && Math.abs(this.hoveredMarkerX - m.x) < 1e-9;

                // Dotted stem down to the peak
                if (peakY > cy + r + 1) {
                    ctx.beginPath();
                    ctx.strokeStyle = color;
                    ctx.globalAlpha = 0.55;
                    ctx.lineWidth = 1;
                    ctx.setLineDash([2, 2]);
                    ctx.moveTo(cx, cy + r);
                    ctx.lineTo(cx, Math.min(b.bottom, peakY));
                    ctx.stroke();
                    ctx.globalAlpha = 1;
                    ctx.setLineDash([]);
                }

                const radius = hovered ? r + 1.5 : r;
                ctx.beginPath();
                ctx.arc(cx, cy, radius, 0, Math.PI * 2);
                ctx.fillStyle = hovered ? color : 'rgba(8, 13, 22, 0.9)';
                ctx.fill();
                ctx.lineWidth = 1.5;
                ctx.strokeStyle = color;
                ctx.stroke();

                // Play-triangle "tune" icon
                const t = radius * 0.45;
                ctx.beginPath();
                ctx.moveTo(cx - t * 0.7, cy - t);
                ctx.lineTo(cx + t, cy);
                ctx.lineTo(cx - t * 0.7, cy + t);
                ctx.closePath();
                ctx.fillStyle = hovered ? '#080d16' : color;
                ctx.fill();

                this.markerHitBoxes.push({ cx, cy, r: r + 3, x: m.x, label: m.label, color });
            }

            // Hovered marker label pill
            const hovered = this.markerHitBoxes.find(h => this.hoveredMarkerX !== null && this.hoveredMarkerX !== undefined && Math.abs(h.x - this.hoveredMarkerX) < 1e-9);
            if (hovered && hovered.label) {
                ctx.font = this.scaledFont(11, '600');
                const tw = ctx.measureText(hovered.label).width + 12;
                const th = Math.round(18 * fs);
                const lx = Math.max(b.left + 2, Math.min(b.right - tw - 2, hovered.cx - tw / 2));
                let ly = hovered.cy - hovered.r - th - 2;
                if (ly < b.top + 2) ly = hovered.cy + hovered.r + 2;

                ctx.fillStyle = 'rgba(8, 13, 22, 0.95)';
                ctx.fillRect(lx, ly, tw, th);
                ctx.strokeStyle = hovered.color;
                ctx.lineWidth = 1;
                ctx.strokeRect(lx, ly, tw, th);
                ctx.fillStyle = '#f8fafc';
                ctx.textAlign = 'left';
                ctx.textBaseline = 'middle';
                ctx.fillText(hovered.label, lx + 6, ly + th / 2);
            }

            ctx.restore();
        }

        // Resting the pointer on a marker (a sweep peak) opens the Frequency Directory card for it (freqCard.js)
        hoverFrequencyCard(markerHit, e) {
            if (!window.freqCard) return;
            if (markerHit && e && this.config.xUnit === 'MHz') {
                const key = `chart:${this.canvas?.id || ''}:${markerHit.x}`;
                if (this.freqCardKey && this.freqCardKey !== key) window.freqCard.unhover(this.freqCardKey);
                this.freqCardKey = key;
                const r = this.canvas.getBoundingClientRect();
                window.freqCard.hover(key, markerHit.x, this.config.freqCardWidthKHz || 12.5,
                    r.left + markerHit.cx, r.top + markerHit.cy, { label: 'Detected signal', px: e.clientX, py: e.clientY });
            } else if (this.freqCardKey) {
                window.freqCard.unhover(this.freqCardKey);
                this.freqCardKey = null;
            }
        }

        hitTestMarker(cx, cy) {
            if (!this.markerHitBoxes) return null;
            for (const h of this.markerHitBoxes) {
                const dx = cx - h.cx;
                const dy = cy - h.cy;
                if (dx * dx + dy * dy <= h.r * h.r) return h;
            }
            return null;
        }

        // ==========================================
        // LOGIC-ANALYZER PROTOCOL & BIT ANNOTATION LANE
        // ==========================================
        renderProtocolAnnotations(ctx, b, minX, maxX, minY, maxY, xToCanvas, yToCanvas) {
            ctx.save();
            ctx.beginPath();
            ctx.rect(b.left, b.top, b.width, b.height);
            ctx.clip();

            const fs = this.getFontScale();
            const pulses = this.config.pulses || [];
            const symbols = this.config.decodedSymbols || [];
            const packetSpans = this.config.decodedPacketSpans || [];

            const headerH = Math.round(15 * fs);
            const symH = Math.round(19 * fs);
            const symTop = packetSpans.length > 0 ? (b.top + headerH + 4) : (b.top + 2);
            const trackHeight = packetSpans.length > 0 ? (headerH + symH + 6) : (symH + 4);

            // 1. Slicer Pulse Width Callouts (µs) when zoomed in enough
            if (pulses.length > 0 && this.secondaryData && this.secondaryData.length > 0) {
                ctx.font = this.scaledFont(9);
                ctx.textAlign = 'center';
                ctx.textBaseline = 'middle';
                const pulsePillH = Math.round(14 * fs);

                for (let i = 0; i < pulses.length; i++) {
                    const p = pulses[i];
                    if (p.endTimeMs < minX || p.startTimeMs > maxX) continue;

                    const px1 = Math.max(b.left, xToCanvas(p.startTimeMs));
                    const px2 = Math.min(b.right, xToCanvas(p.endTimeMs));
                    const pw = px2 - px1;
                    if (pw < 18) continue;

                    const midX = (px1 + px2) * 0.5;
                    const durText = p.durationUs >= 1000
                        ? `${(p.durationUs / 1000).toFixed(2)}ms`
                        : `${Math.round(p.durationUs)}µs`;

                    const tw = ctx.measureText(durText).width + Math.round(8 * fs);
                    if (tw > pw - 2) continue;

                    // Position HIGH pulse duration pill near upper-mid slicer level, LOW pulse near lower slicer level
                    const py = p.isHigh
                        ? Math.max(b.top + trackHeight + pulsePillH, b.top + b.height * 0.36)
                        : Math.min(b.bottom - pulsePillH, b.bottom - b.height * 0.16);

                    ctx.setLineDash([]);
                    ctx.fillStyle = p.isHigh ? 'rgba(6, 78, 59, 0.85)' : 'rgba(15, 23, 42, 0.85)';
                    ctx.strokeStyle = p.isHigh ? 'rgba(74, 222, 128, 0.55)' : 'rgba(148, 163, 184, 0.4)';
                    ctx.lineWidth = 1;
                    ctx.beginPath();
                    ctx.roundRect(midX - tw * 0.5, py - pulsePillH * 0.5, tw, pulsePillH, 3);
                    ctx.fill();
                    ctx.stroke();

                    ctx.fillStyle = p.isHigh ? '#86efac' : '#cbd5e1';
                    ctx.fillText(durText, midX, py);
                }
            }

            // 2. Top Logic-Analyzer Track Backdrop
            if (symbols.length > 0 || packetSpans.length > 0) {
                ctx.fillStyle = 'rgba(8, 13, 22, 0.86)';
                ctx.fillRect(b.left, b.top, b.width, trackHeight);
                ctx.strokeStyle = 'rgba(56, 189, 248, 0.22)';
                ctx.lineWidth = 1;
                ctx.setLineDash([]);
                ctx.beginPath();
                ctx.moveTo(b.left, b.top + trackHeight);
                ctx.lineTo(b.right, b.top + trackHeight);
                ctx.stroke();
            }

            // 3. Tier 1: Packet Frame Header Banner (Protocol + Hex + BitCount)
            const headerTop = b.top + 2;
            for (let i = 0; i < packetSpans.length; i++) {
                const pkt = packetSpans[i];
                if (pkt.endTimeMs < minX || pkt.startTimeMs > maxX) continue;

                const x1 = Math.max(b.left + 1, xToCanvas(pkt.startTimeMs));
                const x2 = Math.min(b.right - 1, xToCanvas(pkt.endTimeMs));
                const w = x2 - x1;
                if (w < 6) continue;

                ctx.setLineDash([]);
                ctx.fillStyle = 'rgba(30, 41, 59, 0.92)';
                ctx.strokeStyle = '#38bdf8';
                ctx.lineWidth = 1;
                ctx.beginPath();
                ctx.roundRect(x1, headerTop, w, headerH, 3);
                ctx.fill();
                ctx.stroke();

                if (w >= 28) {
                    ctx.font = this.scaledFont(9.5, 'bold');
                    const fullHdr = `${pkt.protocolName}: ${pkt.hex} (${pkt.bitCount}b • T0=${Math.round(pkt.teShortUs)}µs)`;
                    const medHdr = `${pkt.protocolName}: ${pkt.hex}`;
                    let headerLabel = pkt.hex;
                    if (ctx.measureText(fullHdr).width <= w - 8) {
                        headerLabel = fullHdr;
                    } else if (ctx.measureText(medHdr).width <= w - 8) {
                        headerLabel = medHdr;
                    }
                    ctx.fillStyle = '#e0f2fe';
                    ctx.textAlign = 'center';
                    ctx.textBaseline = 'middle';
                    ctx.save();
                    ctx.beginPath();
                    ctx.rect(x1 + 2, headerTop, Math.max(0, w - 4), headerH);
                    ctx.clip();
                    ctx.fillText(headerLabel, (x1 + x2) * 0.5, headerTop + headerH * 0.5);
                    ctx.restore();
                }
            }

            // 4. Tier 2: Individual Decoded Symbol & Bit Cells (SYNC, PILOT, 0, 1, STOP)
            for (let i = 0; i < symbols.length; i++) {
                const sym = symbols[i];
                if (sym.endTimeMs < minX || sym.startTimeMs > maxX) continue;

                const rawX1 = xToCanvas(sym.startTimeMs);
                const rawX2 = xToCanvas(sym.endTimeMs);
                const x1 = Math.max(b.left, rawX1);
                const x2 = Math.min(b.right, rawX2);
                const bw = x2 - x1;
                if (bw < 1.2) continue;

                // Vertical bit boundary guide down through the slicer trace
                const isNibbleStart = sym.bitIndex > 0 && (sym.bitIndex % 4 === 0);
                if (rawX1 >= b.left && rawX1 <= b.right && (isNibbleStart || bw >= 12)) {
                    ctx.beginPath();
                    ctx.strokeStyle = isNibbleStart ? 'rgba(56, 189, 248, 0.30)' : 'rgba(148, 163, 184, 0.12)';
                    ctx.lineWidth = isNibbleStart ? 1.2 : 0.8;
                    ctx.setLineDash(isNibbleStart ? [3, 2] : [2, 3]);
                    ctx.moveTo(rawX1, symTop + symH);
                    ctx.lineTo(rawX1, b.bottom);
                    ctx.stroke();
                }

                // Style by symbol kind: 0=Sync, 1=Pilot, 2=BitZero, 3=BitOne, 4=Stop
                let bgFill = 'rgba(14, 165, 233, 0.25)';
                let borderCol = '#0ea5e9';
                let textCol = '#bae6fd';

                if (sym.kind === 0) { // Sync
                    bgFill = 'rgba(245, 158, 11, 0.22)';
                    borderCol = '#f59e0b';
                    textCol = '#fde68a';
                } else if (sym.kind === 1 || sym.kind === 4) { // Pilot / Stop
                    bgFill = 'rgba(168, 85, 247, 0.26)';
                    borderCol = '#a855f7';
                    textCol = '#e9d5ff';
                } else if (sym.kind === 5) { // Repeat (held-button IR repeat burst)
                    bgFill = 'rgba(244, 114, 182, 0.22)';
                    borderCol = '#f472b6';
                    textCol = '#fbcfe8';
                } else if (sym.kind === 3) { // Bit '1'
                    bgFill = 'rgba(16, 185, 129, 0.28)';
                    borderCol = '#10b981';
                    textCol = '#a7f3d0';
                }

                ctx.setLineDash([]);
                ctx.fillStyle = bgFill;
                ctx.strokeStyle = borderCol;
                ctx.lineWidth = 1;
                ctx.beginPath();
                if (bw >= 6) {
                    ctx.roundRect(x1 + 0.4, symTop, Math.max(1, bw - 0.8), symH, 2.5);
                } else {
                    ctx.rect(x1, symTop, bw, symH);
                }
                ctx.fill();
                if (bw >= 3) ctx.stroke();

                // Adaptive text rendering inside the bit cell (auto-fits to scaled font width)
                if (bw >= 6) {
                    ctx.font = bw >= 16 * fs
                        ? this.scaledFont(10, 'bold')
                        : this.scaledFont(8.5, 'bold');

                    let candidates = [sym.label];
                    if (sym.kind === 0) {
                        candidates = [`SYNC ${(sym.firstPhaseUs / 1000).toFixed(1)}ms`, 'SYNC', 'S'];
                    } else if (sym.kind === 1) {
                        candidates = ['PILOT', 'P'];
                    } else if (sym.kind === 4) {
                        candidates = ['STOP', 'S'];
                    } else if (sym.kind === 5) {
                        candidates = ['REPEAT', 'RPT', 'R'];
                    } else if (sym.kind === 2 || sym.kind === 3) {
                        candidates = [
                            `${sym.label} (#${sym.bitIndex}) ${Math.round(sym.firstPhaseUs)}/${Math.round(sym.secondPhaseUs)}µs`,
                            `${sym.label} #${sym.bitIndex}`,
                            sym.label
                        ];
                    }

                    let cellText = null;
                    for (let c = 0; c < candidates.length; c++) {
                        if (ctx.measureText(candidates[c]).width <= bw - 3) {
                            cellText = candidates[c];
                            break;
                        }
                    }

                    if (cellText !== null) {
                        ctx.fillStyle = textCol;
                        ctx.textAlign = 'center';
                        ctx.textBaseline = 'middle';
                        ctx.save();
                        ctx.beginPath();
                        ctx.rect(x1 + 1, symTop, Math.max(0, bw - 2), symH);
                        ctx.clip();
                        ctx.fillText(cellText, (x1 + x2) * 0.5, symTop + symH * 0.5 + 0.5);
                        ctx.restore();
                    }
                }
            }

            ctx.restore();
        }

        // ==========================================
        // DUAL TIME & AMPLITUDE CURSORS (T1/T2 & Y1/Y2)
        // ==========================================
        renderCursors(ctx, b, minX, maxX, minY, maxY, xToCanvas, yToCanvas, hasBitAnnotations) {
            this.ensureCursorsInitialized();
            const c = this.cursors;
            if (c.t1 === null || c.t2 === null) return;

            ctx.save();
            ctx.beginPath();
            ctx.rect(b.left, b.top, b.width, b.height);
            ctx.clip();

            const fs = this.getFontScale();
            const cx1 = xToCanvas(c.t1);
            const cx2 = xToCanvas(c.t2);
            const cy1 = c.y1 !== null ? yToCanvas(c.y1) : null;
            const cy2 = c.y2 !== null ? yToCanvas(c.y2) : null;

            // Shaded delta band between T1 and T2
            const leftX = Math.max(b.left, Math.min(cx1, cx2));
            const rightX = Math.min(b.right, Math.max(cx1, cx2));
            if (rightX > leftX) {
                ctx.fillStyle = 'rgba(34, 211, 238, 0.05)';
                ctx.fillRect(leftX, b.top, rightX - leftX, b.height);
            }

            const hPillH = Math.round(14 * fs);
            // Draw Y1 and Y2 horizontal amplitude cursors
            const drawHCursor = (val, cy, label, color, isHovered) => {
                if (cy === null || cy < b.top || cy > b.bottom) return;
                ctx.beginPath();
                ctx.strokeStyle = color;
                ctx.lineWidth = isHovered ? 2.2 : 1.2;
                ctx.setLineDash([4, 3]);
                ctx.moveTo(b.left, cy);
                ctx.lineTo(b.right, cy);
                ctx.stroke();

                ctx.setLineDash([]);
                const tag = `${label}: ${val.toFixed(1)} ${this.config.yUnit || 'dB'}`;
                ctx.font = this.scaledFont(9, 'bold');
                const tw = ctx.measureText(tag).width + Math.round(8 * fs);
                const py = Math.max(b.top + 2, Math.min(b.bottom - hPillH - 1, cy - hPillH * 0.5));
                ctx.fillStyle = '#090e17';
                ctx.strokeStyle = color;
                ctx.lineWidth = 1;
                ctx.beginPath();
                ctx.roundRect(b.left + 4, py, tw, hPillH, 3);
                ctx.fill();
                ctx.stroke();
                ctx.fillStyle = color;
                ctx.textAlign = 'left';
                ctx.textBaseline = 'middle';
                ctx.fillText(tag, b.left + 4 + Math.round(4 * fs), py + hPillH * 0.5);
            };

            drawHCursor(c.y1, cy1, 'Y1', '#a78bfa', this.hoveredInteractive === 'y1' || this.draggingInteractive === 'y1');
            drawHCursor(c.y2, cy2, 'Y2', '#fb923c', this.hoveredInteractive === 'y2' || this.draggingInteractive === 'y2');

            // Draw T1 and T2 vertical time cursors
            const hasPacketHeader = !!(this.config.decodedPacketSpans && this.config.decodedPacketSpans.length > 0);
            const trackHeight = hasBitAnnotations
                ? (hasPacketHeader ? Math.round(40 * fs) : Math.round(22 * fs))
                : 0;
            const flagTop = hasBitAnnotations ? (b.top + trackHeight + 3) : (b.top + 4);
            const vPillH = Math.round(15 * fs);
            const drawVCursor = (val, cx, label, color, isHovered) => {
                if (cx < b.left || cx > b.right) return;
                ctx.beginPath();
                ctx.strokeStyle = color;
                ctx.lineWidth = isHovered ? 2.4 : 1.6;
                ctx.setLineDash([]);
                ctx.moveTo(cx, b.top);
                ctx.lineTo(cx, b.bottom);
                ctx.stroke();

                const isMhz = (this.config.xUnit || 'ms') === 'MHz';
                const tag = isMhz ? `${label}: ${val.toFixed(4)} MHz` : `${label}: ${val.toFixed(3)}ms`;
                ctx.font = this.scaledFont(9, 'bold');
                const tw = ctx.measureText(tag).width + Math.round(8 * fs);
                const fx = Math.max(b.left + 2, Math.min(b.right - tw - 2, cx - tw * 0.5));
                ctx.fillStyle = '#090e17';
                ctx.strokeStyle = color;
                ctx.lineWidth = 1.2;
                ctx.beginPath();
                ctx.roundRect(fx, flagTop, tw, vPillH, 3);
                ctx.fill();
                ctx.stroke();
                ctx.fillStyle = color;
                ctx.textAlign = 'center';
                ctx.textBaseline = 'middle';
                ctx.fillText(tag, fx + tw * 0.5, flagTop + vPillH * 0.5);
            };

            drawVCursor(c.t1, cx1, 'T1', '#22d3ee', this.hoveredInteractive === 't1' || this.draggingInteractive === 't1');
            drawVCursor(c.t2, cx2, 'T2', '#f472b6', this.hoveredInteractive === 't2' || this.draggingInteractive === 't2');

            // Dual Cursor Readout HUD Box
            const isMhz = (this.config.xUnit || 'ms') === 'MHz';
            const dyDb = (c.y2 !== null && c.y1 !== null) ? (c.y2 - c.y1) : 0;
            let line1 = '';
            let line2 = '';

            if (isMhz) {
                const dfMHz = Math.abs(c.t2 - c.t1);
                const dfKHz = dfMHz * 1000.0;
                line1 = `┃┃ Δf: ${dfKHz >= 1000 ? `${dfMHz.toFixed(4)} MHz` : `${dfKHz.toFixed(2)} kHz`} | Span: ${Math.min(c.t1, c.t2).toFixed(4)} → ${Math.max(c.t1, c.t2).toFixed(4)} MHz`;
                line2 = `   ΔY: ${dyDb >= 0 ? '+' : ''}${dyDb.toFixed(1)} dB (${c.y1 !== null ? c.y1.toFixed(1) : '—'} → ${c.y2 !== null ? c.y2.toFixed(1) : '—'} dB)`;
            } else {
                const dtMs = Math.abs(c.t2 - c.t1);
                const dtUs = dtMs * 1000.0;
                const freqHz = dtMs > 1e-6 ? (1000.0 / dtMs) : 0;
                const yU = this.config.yUnit || 'dB';

                line1 = `┃┃ Δt: ${dtUs >= 1000 ? `${dtMs.toFixed(3)} ms (${Math.round(dtUs)} µs)` : `${dtUs.toFixed(1)} µs`} | 1/Δt: ${freqHz >= 1000 ? `${(freqHz / 1000).toFixed(2)} kHz` : `${Math.round(freqHz)} Hz`} (${Math.round(freqHz)} bps)`;
                line2 = `   ΔY: ${dyDb >= 0 ? '+' : ''}${dyDb.toFixed(1)} ${yU} (${c.y1 !== null ? c.y1.toFixed(1) : '—'} → ${c.y2 !== null ? c.y2.toFixed(1) : '—'} ${yU})`;
                if (this.config.nominalTeUs > 0) {
                    const teMult = dtUs / this.config.nominalTeUs;
                    line2 += ` | ${teMult.toFixed(2)}× T0`;
                }
                if (this.config.nominalBitPeriodUs > 0) {
                    const bitMult = dtUs / this.config.nominalBitPeriodUs;
                    line2 += ` (${bitMult.toFixed(2)} bits)`;
                }
            }

            ctx.font = this.scaledFont(9.5);
            const boxW = Math.max(ctx.measureText(line1).width, ctx.measureText(line2).width) + Math.round(14 * fs);
            const boxH = Math.round(32 * fs);
            const boxX = b.left + 8;
            const boxY = Math.min(b.bottom - boxH - 6, flagTop + vPillH + 4);

            ctx.fillStyle = 'rgba(9, 14, 23, 0.92)';
            ctx.strokeStyle = 'rgba(34, 211, 238, 0.65)';
            ctx.lineWidth = 1;
            ctx.beginPath();
            ctx.roundRect(boxX, boxY, boxW, boxH, 4);
            ctx.fill();
            ctx.stroke();

            ctx.textAlign = 'left';
            ctx.textBaseline = 'middle';
            ctx.fillStyle = '#67e8f9';
            ctx.fillText(line1, boxX + Math.round(7 * fs), boxY + boxH * 0.32);
            ctx.fillStyle = '#f9a8d4';
            ctx.fillText(line2, boxX + Math.round(7 * fs), boxY + boxH * 0.72);

            ctx.restore();
        }

        // ==========================================
        // EDGE-SNAPPING BIT RULER & CLOCK COMB
        // ==========================================
        renderRuler(ctx, b, minX, maxX, minY, maxY, xToCanvas, yToCanvas) {
            const r = this.activeRuler;
            if (!r) return;

            const startX = Math.min(r.x1, r.x2);
            const endX = Math.max(r.x1, r.x2);
            const dtMs = endX - startX;
            const dtUs = dtMs * 1000.0;
            if (dtUs < 0.5) return;

            ctx.save();
            ctx.beginPath();
            ctx.rect(b.left, b.top, b.width, b.height);
            ctx.clip();

            const fs = this.getFontScale();
            const cx1 = xToCanvas(startX);
            const cx2 = xToCanvas(endX);
            const cy = Math.max(b.top + Math.round(48 * fs), Math.min(b.bottom - 24, yToCanvas(r.y)));

            // Determine Bit-Clock Comb period (either NominalBitPeriodUs, NominalTeUs, or auto-subdivision)
            let combStepUs = 0;
            let combUnitLabel = 'bits';
            if (this.config.nominalBitPeriodUs > 0 && dtUs >= this.config.nominalBitPeriodUs * 1.2) {
                combStepUs = this.config.nominalBitPeriodUs;
                combUnitLabel = 'bits';
            } else if (this.config.nominalTeUs > 0 && dtUs >= this.config.nominalTeUs * 1.2) {
                combStepUs = this.config.nominalTeUs;
                combUnitLabel = '×T0';
            }

            // Render repeating Bit-Clock Comb teeth across [startX, endX]
            if (combStepUs > 0) {
                const stepMs = combStepUs / 1000.0;
                const maxTeeth = Math.min(96, Math.floor(dtMs / stepMs));
                for (let k = 0; k <= maxTeeth; k++) {
                    const tx = startX + k * stepMs;
                    const tcx = xToCanvas(tx);
                    if (tcx < b.left || tcx > b.right) continue;

                    const nextTcx = xToCanvas(Math.min(endX, tx + stepMs));
                    if (k < maxTeeth && (k % 2 === 0)) {
                        ctx.fillStyle = 'rgba(52, 211, 153, 0.06)';
                        ctx.fillRect(tcx, b.top, Math.max(1, nextTcx - tcx), b.height);
                    }

                    ctx.beginPath();
                    ctx.strokeStyle = k === 0 ? '#34d399' : 'rgba(52, 211, 153, 0.45)';
                    ctx.lineWidth = (k % 4 === 0) ? 1.4 : 0.9;
                    ctx.setLineDash([3, 2]);
                    ctx.moveTo(tcx, cy - 22);
                    ctx.lineTo(tcx, b.bottom);
                    ctx.stroke();

                    if (k > 0 && (nextTcx - tcx) >= 16 * fs) {
                        ctx.setLineDash([]);
                        ctx.fillStyle = '#6ee7b7';
                        ctx.font = this.scaledFont(8.5);
                        ctx.textAlign = 'center';
                        ctx.textBaseline = 'bottom';
                        ctx.fillText(`#${k}`, (tcx + xToCanvas(tx - stepMs)) * 0.5, cy - 4);
                    }
                }
            }

            // Boundary vertical calipers at startX and endX
            ctx.setLineDash([]);
            ctx.strokeStyle = '#34d399';
            ctx.lineWidth = 1.8;
            ctx.beginPath();
            ctx.moveTo(cx1, cy - 16);
            ctx.lineTo(cx1, cy + 16);
            ctx.moveTo(cx2, cy - 16);
            ctx.lineTo(cx2, cy + 16);
            ctx.moveTo(cx1, cy);
            ctx.lineTo(cx2, cy);
            ctx.stroke();

            // Arrowheads
            if (cx2 - cx1 >= 14) {
                ctx.fillStyle = '#34d399';
                ctx.beginPath();
                ctx.moveTo(cx1, cy);
                ctx.lineTo(cx1 + 6, cy - 4);
                ctx.lineTo(cx1 + 6, cy + 4);
                ctx.closePath();
                ctx.moveTo(cx2, cy);
                ctx.lineTo(cx2 - 6, cy - 4);
                ctx.lineTo(cx2 - 6, cy + 4);
                ctx.closePath();
                ctx.fill();
            }

            // Ruler & Bit-Comb Readout Badge
            const baud = dtUs > 0 ? Math.round(1_000_000 / dtUs) : 0;
            let badgeText = `📏 ${dtUs >= 1000 ? `${dtMs.toFixed(3)} ms (${Math.round(dtUs)} µs)` : `${dtUs.toFixed(1)} µs`} | ${baud} bps`;
            if (combStepUs > 0) {
                const count = dtUs / combStepUs;
                badgeText += ` | ${count.toFixed(2)} ${combUnitLabel}`;
            }
            const pulseCount = this.countHighPulsesInRange(startX, endX);
            if (pulseCount !== null) {
                badgeText += ` | ${pulseCount} pulse${pulseCount === 1 ? '' : 's'}`;
            }

            ctx.font = this.scaledFont(9.5, 'bold');
            const badgeH = Math.round(18 * fs);
            const bw = ctx.measureText(badgeText).width + Math.round(12 * fs);
            const midCx = Math.max(b.left + bw * 0.5 + 4, Math.min(b.right - bw * 0.5 - 4, (cx1 + cx2) * 0.5));
            const by = Math.max(b.top + Math.round(44 * fs), cy - badgeH - 8);

            ctx.fillStyle = 'rgba(6, 78, 59, 0.94)';
            ctx.strokeStyle = '#34d399';
            ctx.lineWidth = 1.2;
            ctx.beginPath();
            ctx.roundRect(midCx - bw * 0.5, by, bw, badgeH, 4);
            ctx.fill();
            ctx.stroke();

            ctx.fillStyle = '#ecfdf5';
            ctx.textAlign = 'center';
            ctx.textBaseline = 'middle';
            ctx.fillText(badgeText, midCx, by + badgeH * 0.5);

            ctx.restore();
        }

        // ==========================================
        // WAVEFORM REGION HIGHLIGHTS & PIN ANNOTATIONS
        // ==========================================
        renderAnnotations(ctx, b, minX, maxX, minY, maxY, xToCanvas, yToCanvas) {
            ctx.save();
            ctx.beginPath();
            ctx.rect(b.left, b.top, b.width, b.height);
            ctx.clip();

            const fs = this.getFontScale();
            const badgeH = Math.round(15 * fs);
            const list = this.draftAnnotation
                ? [...this.annotations, this.draftAnnotation]
                : this.annotations;

            for (let i = 0; i < list.length; i++) {
                const ann = list[i];
                ann.closeHitBox = null;
                const x1 = Math.min(ann.x1, ann.x2);
                const x2 = Math.max(ann.x1, ann.x2);
                if (x2 < minX || x1 > maxX) continue;

                const cx1 = Math.max(b.left, xToCanvas(x1));
                const cx2 = Math.min(b.right, xToCanvas(x2));
                const color = ann.color || '#38bdf8';

                if (ann.isPin) {
                    const px = xToCanvas(ann.x1);
                    const py = Math.max(b.top + Math.round(45 * fs), Math.min(b.bottom - 18, yToCanvas(ann.y)));

                    ctx.beginPath();
                    ctx.strokeStyle = color;
                    ctx.lineWidth = 1.5;
                    ctx.setLineDash([3, 2]);
                    ctx.moveTo(px, py);
                    ctx.lineTo(px, b.bottom);
                    ctx.stroke();

                    ctx.setLineDash([]);
                    ctx.fillStyle = color;
                    ctx.beginPath();
                    ctx.arc(px, py, 3.5, 0, Math.PI * 2);
                    ctx.fill();

                    const labelStr = `📌 ${ann.label} (${ann.x1.toFixed(2)}ms) ×`;
                    ctx.font = this.scaledFont(9, 'bold');
                    const tw = ctx.measureText(labelStr).width + Math.round(10 * fs);
                    const lx = Math.max(b.left + 2, Math.min(b.right - tw - 2, px - tw * 0.5));
                    const ly = py - badgeH - 5;

                    ctx.fillStyle = 'rgba(9, 14, 23, 0.92)';
                    ctx.strokeStyle = color;
                    ctx.lineWidth = 1.2;
                    ctx.beginPath();
                    ctx.roundRect(lx, ly, tw, badgeH, 3);
                    ctx.fill();
                    ctx.stroke();

                    ctx.fillStyle = '#f8fafc';
                    ctx.textAlign = 'left';
                    ctx.textBaseline = 'middle';
                    ctx.fillText(labelStr, lx + Math.round(5 * fs), ly + badgeH * 0.5);
                    ann.closeHitBox = { left: lx, right: lx + tw, top: ly, bottom: ly + badgeH };
                } else {
                    const spanW = Math.max(2, cx2 - cx1);
                    ctx.setLineDash([]);
                    ctx.fillStyle = color + '22';
                    ctx.fillRect(cx1, b.top, spanW, b.height);

                    ctx.strokeStyle = color;
                    ctx.lineWidth = 1.5;
                    ctx.beginPath();
                    ctx.moveTo(cx1, b.top);
                    ctx.lineTo(cx1, b.bottom);
                    ctx.moveTo(cx2, b.top);
                    ctx.lineTo(cx2, b.bottom);
                    ctx.stroke();

                    const durUs = Math.round((x2 - x1) * 1000);
                    const labelStr = `${ann.label} (${durUs >= 1000 ? ((x2 - x1).toFixed(2) + 'ms') : (durUs + 'µs')})${ann.isDraft ? '' : ' ×'}`;
                    ctx.font = this.scaledFont(9, 'bold');
                    const tw = ctx.measureText(labelStr).width + Math.round(10 * fs);
                    const lx = Math.max(b.left + 2, Math.min(b.right - tw - 2, (cx1 + cx2) * 0.5 - tw * 0.5));
                    const ly = b.bottom - badgeH - 5 - (i % 2) * (badgeH + 3);

                    ctx.fillStyle = 'rgba(9, 14, 23, 0.92)';
                    ctx.strokeStyle = color;
                    ctx.lineWidth = 1.2;
                    ctx.beginPath();
                    ctx.roundRect(lx, ly, tw, badgeH, 3);
                    ctx.fill();
                    ctx.stroke();

                    ctx.fillStyle = '#f8fafc';
                    ctx.textAlign = 'left';
                    ctx.textBaseline = 'middle';
                    ctx.fillText(labelStr, lx + Math.round(5 * fs), ly + badgeH * 0.5);
                    if (!ann.isDraft) {
                        ann.closeHitBox = { left: lx, right: lx + tw, top: ly, bottom: ly + badgeH };
                    }
                }
            }

            ctx.restore();
        }

        // ==========================================
        // CANVAS INTERACTION (Box Zoom, Cursors, Ruler, Trigger Drag, Annotate, Pan)
        // ==========================================
        initCanvasEvents() {
            if (!this.canvas) return;

            let isSelecting = false;
            let isPanning = false;
            let isDrawingRuler = false;
            let isDrawingAnnotation = false;
            let startClientX = 0;
            let startClientY = 0;
            let startRelX = 0;
            let startRelY = 0;
            let origMinX = 0;
            let origMaxX = 0;
            let origMinY = 0;
            let origMaxY = 0;

            const canvasToDataX = (cx) => {
                const b = this.plotBounds;
                const clamped = Math.max(b.left, Math.min(b.right, cx));
                return this.config.currentMinX + ((clamped - b.left) / b.width) * (this.config.currentMaxX - this.config.currentMinX);
            };

            const canvasToDataY = (cy) => {
                const b = this.plotBounds;
                const clamped = Math.max(b.top, Math.min(b.bottom, cy));
                return this.config.currentMinY + ((b.bottom - clamped) / b.height) * (this.config.currentMaxY - this.config.currentMinY);
            };

            const xToCanvas = (x) => {
                const b = this.plotBounds;
                return b.left + ((x - this.config.currentMinX) / Math.max(1e-9, this.config.currentMaxX - this.config.currentMinX)) * b.width;
            };

            const yToCanvas = (y) => {
                const b = this.plotBounds;
                return b.bottom - ((y - this.config.currentMinY) / Math.max(1e-9, this.config.currentMaxY - this.config.currentMinY)) * b.height;
            };

            const hitTestInteractive = (cx, cy) => {
                const b = this.plotBounds;
                const wl = this.waterfallLayout;
                if (wl && cx >= wl.left && cx <= wl.right) {
                    // Divider between the spectrum and the waterfall
                    if (Math.abs(cy - wl.splitY) <= 5) return 'wfSplit';
                    // T1 / T2 can be grabbed in the waterfall too
                    if (cy > wl.splitY && cy <= wl.bottom) {
                        if (chartToolsAvailable() && this.config.areCursorsVisible && this.cursors.t1 !== null && this.cursors.t2 !== null) {
                            if (Math.abs(cx - xToCanvas(this.cursors.t1)) <= 7) return 't1';
                            if (Math.abs(cx - xToCanvas(this.cursors.t2)) <= 7) return 't2';
                        }
                        return null;
                    }
                }
                if (cx < b.left - 6 || cx > b.right + 6 || cy < b.top - 6 || cy > b.bottom + 6) return null;

                // Cursors, trigger lines and the filter band are tools; with the tool bar hidden they can't be grabbed
                if (!chartToolsAvailable()) return null;

                // 1. Check Dual Cursors first when visible
                if (this.config.areCursorsVisible && this.cursors.t1 !== null && this.cursors.t2 !== null) {
                    const t1Px = xToCanvas(this.cursors.t1);
                    if (Math.abs(cx - t1Px) <= 7) return 't1';
                    const t2Px = xToCanvas(this.cursors.t2);
                    if (Math.abs(cx - t2Px) <= 7) return 't2';
                    if (this.cursors.y1 !== null) {
                        const y1Px = yToCanvas(this.cursors.y1);
                        if (Math.abs(cy - y1Px) <= 6) return 'y1';
                    }
                    if (this.cursors.y2 !== null) {
                        const y2Px = yToCanvas(this.cursors.y2);
                        if (Math.abs(cy - y2Px) <= 6) return 'y2';
                    }
                }

                // 2. Check Trigger & Low Hysteresis Threshold lines when draggable
                if (this.config.canDragTriggerLines && this.config.showTriggerLines) {
                    if (this.config.trigger !== null && this.config.trigger !== undefined) {
                        const trigPx = yToCanvas(this.config.trigger);
                        if (Math.abs(cy - trigPx) <= 6) return 'trigHigh';
                    }
                    if (this.config.lowTrigger !== null && this.config.lowTrigger !== undefined) {
                        const lowPx = yToCanvas(this.config.lowTrigger);
                        if (Math.abs(cy - lowPx) <= 6) return 'trigLow';
                    }
                }

                // 3. Check Channel Filter Band (left/right edges for resize, body for shift)
                if (this.config.showFilterBand && this.config.canDragFilterBand &&
                    this.config.filterBandCenter !== null && this.config.filterBandCenter !== undefined &&
                    Number.isFinite(this.config.filterBandCenter) &&
                    this.config.filterBandWidth !== null && this.config.filterBandWidth !== undefined &&
                    Number.isFinite(this.config.filterBandWidth) &&
                    this.config.filterBandWidth > 0) {
                    const fCenter = this.config.filterBandCenter;
                    const fHalfBw = this.config.filterBandWidth / 2.0;
                    const cxLeft = xToCanvas(fCenter - fHalfBw);
                    const cxRight = xToCanvas(fCenter + fHalfBw);

                    if (cy >= b.top && cy <= b.bottom) {
                        if (Math.abs(cx - cxLeft) <= 7) return 'filterBandLeft';
                        if (Math.abs(cx - cxRight) <= 7) return 'filterBandRight';
                        if (cx > cxLeft + 7 && cx < cxRight - 7) return 'filterBandBody';
                    }
                }

                return null;
            };

            // Shift / Escape key listener for shortcuts
            const onKeyDown = (e) => {
                if (e.key === 'Shift' && !this.config.isBoxZoomActive) {
                    if (this.chartWrapper) this.chartWrapper.classList.add('dso-box-zoom-active');
                    if (this.canvas) this.canvas.classList.add('dso-box-zoom-active');
                }
                if (e.key === 'Escape') {
                    if (isSelecting) {
                        isSelecting = false;
                        this.isSelecting = false;
                        this.selectionBox = null;
                        if (this.boxRect) this.boxRect.style.display = 'none';
                        if (this.boxBadge) this.boxBadge.style.display = 'none';
                        this.renderCanvas();
                    }
                    if (isDrawingRuler) {
                        isDrawingRuler = false;
                        this.activeRuler = null;
                        this.renderCanvas();
                    }
                    if (isDrawingAnnotation) {
                        isDrawingAnnotation = false;
                        this.draftAnnotation = null;
                        this.renderCanvas();
                    }
                    if (this.config.isBoxZoomActive || (this.config.activeTool && this.config.activeTool !== 'pan')) {
                        this.dotNet.invokeMethodAsync('CancelBoxZoom');
                    }
                }
            };
            const onKeyUp = (e) => {
                if (e.key === 'Shift' && !this.config.isBoxZoomActive && !isSelecting) {
                    if (this.chartWrapper) this.chartWrapper.classList.remove('dso-box-zoom-active');
                    if (this.canvas) this.canvas.classList.remove('dso-box-zoom-active');
                }
            };
            this.addEventListenerWithCleanup(window, 'keydown', onKeyDown);
            this.addEventListenerWithCleanup(window, 'keyup', onKeyUp);

            // ---- Touch gestures: two-finger pinch zoom / pan, double-tap reset ----
            // One finger keeps the normal behaviour (pan, or the active tool). A second finger cancels whatever the
            // first started and takes over: the spread between the fingers zooms (sideways = X, up/down = Y) and the
            // midpoint pans, so the data under the fingers stays under them.
            const touchPoints = new Map(); // pointerId -> { x, y } relative to the canvas
            let pinch = null;
            let touchesIgnoredUntilAllUp = false; // a finger left on the chart after a pinch must not start a pan
            let tapStart = null;
            let lastTap = null;
            let lastTouchDoubleTapAt = 0;

            const relPoint = (e) => {
                const r = this.canvas.getBoundingClientRect();
                return { x: e.clientX - r.left, y: e.clientY - r.top };
            };

            const cancelSinglePointerAction = () => {
                if (isPanning) {
                    isPanning = false;
                    this.isPanning = false;
                }
                if (isSelecting) {
                    isSelecting = false;
                    this.isSelecting = false;
                    this.selectionBox = null;
                    if (this.boxRect) this.boxRect.style.display = 'none';
                    if (this.boxBadge) this.boxBadge.style.display = 'none';
                }
                if (isDrawingRuler) {
                    isDrawingRuler = false;
                    this.activeRuler = null;
                }
                if (isDrawingAnnotation) {
                    isDrawingAnnotation = false;
                    this.draftAnnotation = null;
                }
                // A half-dragged trigger / cursor / filter edge is dropped; the next update from the host restores it
                this.draggingInteractive = null;
                this.dragStartFilter = null;
            };

            const startPinch = () => {
                const [a, c] = [...touchPoints.values()];
                cancelSinglePointerAction();
                tapStart = null;
                lastTap = null;
                pinch = {
                    a0: { ...a }, c0: { ...c },
                    minX: this.config.currentMinX, maxX: this.config.currentMaxX,
                    minY: this.config.currentMinY, maxY: this.config.currentMaxY
                };
                this.isPanning = true; // hides the hover readout while the fingers are down
                this.renderCanvas();
            };

            const updatePinch = () => {
                const b = this.plotBounds;
                if (!pinch || !b || b.width <= 0 || b.height <= 0) return;
                const [a, c] = [...touchPoints.values()];
                const p = pinch;

                // X: zoom by the change in horizontal spread (only once the fingers are clearly apart sideways)
                const dx0 = Math.abs(p.a0.x - p.c0.x), dx = Math.abs(a.x - c.x);
                const spanX0 = p.maxX - p.minX;
                let spanX = (dx0 > 40 && dx > 8) ? spanX0 * (dx0 / dx) : spanX0;
                const dataSpanX = (this.config.dataMaxX ?? 0) - (this.config.dataMinX ?? 0);
                spanX = Math.max(this.config.minXSpan || 0.001, spanX);
                if (dataSpanX > 0) spanX = Math.min(dataSpanX, spanX);
                const midX0 = (p.a0.x + p.c0.x) / 2, midX = (a.x + c.x) / 2;
                const anchorX = p.minX + ((midX0 - b.left) / b.width) * spanX0;
                const minX = anchorX - ((midX - b.left) / b.width) * spanX;

                // Y: same with the vertical spread (data Y grows upward, canvas Y downward)
                const dy0 = Math.abs(p.a0.y - p.c0.y), dy = Math.abs(a.y - c.y);
                const spanY0 = p.maxY - p.minY;
                const spanY = Math.max(2, (dy0 > 40 && dy > 8) ? spanY0 * (dy0 / dy) : spanY0);
                const midY0 = (p.a0.y + p.c0.y) / 2, midY = (a.y + c.y) / 2;
                const anchorY = p.minY + ((b.bottom - midY0) / b.height) * spanY0;
                const minY = anchorY - ((b.bottom - midY) / b.height) * spanY;

                this.config.currentMinX = minX;
                this.config.currentMaxX = minX + spanX;
                this.config.currentMinY = minY;
                this.config.currentMaxY = minY + spanY;
                this.holdLocalZoom('xy');
                this.scheduleRender(true);
            };

            const endPinch = () => {
                pinch = null;
                this.isPanning = false;
                const finalMinX = Number(this.config.currentMinX.toFixed(4));
                const finalMaxX = Number(this.config.currentMaxX.toFixed(4));
                const finalMinY = Math.round(this.config.currentMinY);
                const finalMaxY = Math.max(finalMinY + 1, Math.round(this.config.currentMaxY));
                Object.assign(this.config, { currentMinX: finalMinX, currentMaxX: finalMaxX, currentMinY: finalMinY, currentMaxY: finalMaxY });
                this.holdLocalZoom('xy');
                this.releaseLocalZoom();
                this.scheduleRender(true);
                this.dotNet.invokeMethodAsync('ApplyZoom', finalMinX, finalMaxX, finalMinY, finalMaxY);
            };

            // Returns true when the touch event was consumed by the gesture handling
            const touchDown = (e) => {
                if (e.pointerType !== 'touch') return false;
                touchPoints.set(e.pointerId, relPoint(e));
                if (touchesIgnoredUntilAllUp) return true;
                if (touchPoints.size === 2) {
                    e.preventDefault();
                    try { this.canvas.setPointerCapture(e.pointerId); } catch { }
                    startPinch();
                    return true;
                }
                if (touchPoints.size > 2) return true;
                tapStart = { x: e.clientX, y: e.clientY, t: performance.now() };
                return false;
            };

            const touchMove = (e) => {
                if (e.pointerType !== 'touch' || !touchPoints.has(e.pointerId)) return false;
                touchPoints.set(e.pointerId, relPoint(e));
                if (pinch) {
                    e.preventDefault();
                    if (touchPoints.size >= 2) updatePinch();
                    return true;
                }
                return touchesIgnoredUntilAllUp;
            };

            const touchUp = (e) => {
                if (e.pointerType !== 'touch') return false;
                touchPoints.delete(e.pointerId);
                try { this.canvas.releasePointerCapture(e.pointerId); } catch { }
                if (pinch) {
                    if (touchPoints.size < 2) {
                        endPinch();
                        if (touchPoints.size > 0) touchesIgnoredUntilAllUp = true;
                    }
                    return true;
                }
                if (touchesIgnoredUntilAllUp) {
                    if (touchPoints.size === 0) touchesIgnoredUntilAllUp = false;
                    return true;
                }
                return false;
            };

            // A quick second tap near the first resets the zoom (the double-click action), checked after a touch ends.
            // Returns true when it was a double tap.
            const checkDoubleTap = (e) => {
                if (e.pointerType !== 'touch' || e.type !== 'pointerup' || !tapStart) return false;
                const now = performance.now();
                const isTap = now - tapStart.t < 350 && Math.hypot(e.clientX - tapStart.x, e.clientY - tapStart.y) < 14;
                tapStart = null;
                if (!isTap) { lastTap = null; return false; }
                if (lastTap && now - lastTap.t < 420 && Math.hypot(e.clientX - lastTap.x, e.clientY - lastTap.y) < 50) {
                    lastTap = null;
                    lastTouchDoubleTapAt = now;
                    handleDoubleActivate(e.clientX, e.clientY);
                    return true;
                }
                lastTap = { x: e.clientX, y: e.clientY, t: now };
                return false;
            };

            const onPointerDown = (e) => {
                if (e.button !== 0) return;
                if (touchDown(e)) return;

                const rect = this.canvas.getBoundingClientRect();
                const b = this.plotBounds;

                const clientRelX = e.clientX - rect.left;
                const clientRelY = e.clientY - rect.top;

                // Clickable data markers (e.g. sweep "tune" buttons) take priority over panning
                const markerHit = this.hitTestMarker(clientRelX, clientRelY);
                if (markerHit) {
                    e.preventDefault();
                    if (this.dotNet) {
                        this.dotNet.invokeMethodAsync('MarkerClicked', markerHit.x).catch(() => { });
                    }
                    return;
                }

                // Check if user clicked an annotation badge to delete it
                for (let i = this.annotations.length - 1; i >= 0; i--) {
                    const hb = this.annotations[i].closeHitBox;
                    if (hb && clientRelX >= hb.left && clientRelX <= hb.right && clientRelY >= hb.top && clientRelY <= hb.bottom) {
                        e.preventDefault();
                        this.annotations.splice(i, 1);
                        this.renderCanvas();
                        this.notifyDrawingsState();
                        return;
                    }
                }

                startRelX = Math.max(b.left, Math.min(b.right, clientRelX));
                startRelY = Math.max(b.top, Math.min(b.bottom, clientRelY));
                startClientX = e.clientX;
                startClientY = e.clientY;

                // Check if grabbing a cursor or trigger line
                const hit = hitTestInteractive(clientRelX, clientRelY);
                if (hit && (hit === 'wfSplit' || (!e.shiftKey && !this.config.isBoxZoomActive))) {
                    e.preventDefault();
                    this.draggingInteractive = hit;
                    if (hit === 'filterBandLeft' || hit === 'filterBandRight' || hit === 'filterBandBody') {
                        this.dragStartFilter = {
                            center: this.config.filterBandCenter,
                            width: this.config.filterBandWidth,
                            startX: canvasToDataX(clientRelX)
                        };
                    }
                    try { this.canvas.setPointerCapture(e.pointerId); } catch { }
                    this.renderCanvas();
                    return;
                }

                const toolsOn = chartToolsAvailable();
                const tool = toolsOn ? (this.config.activeTool || 'pan') : 'pan';
                const shouldBoxZoom = toolsOn && !!(this.config.isBoxZoomActive || tool === 'boxZoom' || e.shiftKey);

                if (shouldBoxZoom) {
                    e.preventDefault();
                    isSelecting = true;
                    this.isSelecting = true;
                    this.selectionBox = { left: startRelX, top: startRelY, width: 0, height: 0 };
                    try { this.canvas.setPointerCapture(e.pointerId); } catch { }

                    if (this.boxRect) {
                        this.boxRect.style.left = `${startRelX}px`;
                        this.boxRect.style.top = `${startRelY}px`;
                        this.boxRect.style.width = '0px';
                        this.boxRect.style.height = '0px';
                        this.boxRect.style.display = 'block';
                    }
                    if (this.boxBadge) {
                        this.boxBadge.style.left = `${startRelX + 10}px`;
                        this.boxBadge.style.top = `${startRelY + 10}px`;
                        this.boxBadge.innerText = 'Drag to zoom into area...';
                        this.boxBadge.style.display = 'block';
                    }
                    this.renderCanvas();
                } else if (tool === 'ruler') {
                    e.preventDefault();
                    isDrawingRuler = true;
                    const rawX = canvasToDataX(startRelX);
                    const snapped = this.snapToPulseEdge(rawX, 10, e.altKey);
                    const startY = canvasToDataY(startRelY);
                    this.activeRuler = { x1: snapped.x, x2: snapped.x, y: startY };
                    try { this.canvas.setPointerCapture(e.pointerId); } catch { }
                    this.renderCanvas();
                } else if (tool === 'annotate') {
                    e.preventDefault();
                    isDrawingAnnotation = true;
                    const rawX = canvasToDataX(startRelX);
                    const snapped = this.snapToPulseEdge(rawX, 8, e.altKey);
                    const startY = canvasToDataY(startRelY);
                    this.draftAnnotation = {
                        id: this.nextAnnotationId++,
                        x1: snapped.x,
                        x2: snapped.x,
                        y: startY,
                        label: this.config.annotationLabel || 'Note',
                        color: this.config.annotationColor || '#38bdf8',
                        isPin: false,
                        isDraft: true
                    };
                    try { this.canvas.setPointerCapture(e.pointerId); } catch { }
                    this.renderCanvas();
                } else {
                    // Default Panning mode
                    e.preventDefault();
                    isPanning = true;
                    this.isPanning = true;
                    origMinX = this.config.currentMinX;
                    origMaxX = this.config.currentMaxX;
                    origMinY = this.config.currentMinY;
                    origMaxY = this.config.currentMaxY;
                    try { this.canvas.setPointerCapture(e.pointerId); } catch { }
                }
            };

            const onPointerMove = (e) => {
                if (touchMove(e)) return;
                const rect = this.canvas.getBoundingClientRect();
                const b = this.plotBounds;

                const curCanvasX = e.clientX - rect.left;
                const curCanvasY = e.clientY - rect.top;
                this.hoverPos = { x: curCanvasX, y: curCanvasY };

                if (this.draggingInteractive) {
                    e.preventDefault();
                    const mode = this.draggingInteractive;
                    if (mode === 'wfSplit') {
                        const wl = this.waterfallLayout;
                        if (wl && wl.height > 0) this.setWaterfallFraction(1 - curCanvasY / wl.height, false);
                    } else if (mode === 't1' || mode === 't2') {
                        const rawX = canvasToDataX(curCanvasX);
                        const snapped = this.snapToPulseEdge(rawX, 8, e.altKey);
                        this.cursors[mode] = Number(snapped.x.toFixed(4));
                    } else if (mode === 'y1' || mode === 'y2') {
                        const rawY = canvasToDataY(curCanvasY);
                        this.cursors[mode] = Number(rawY.toFixed(1));
                    } else if (mode === 'trigHigh') {
                        const rawY = Math.max(0, Math.min(100, canvasToDataY(curCanvasY)));
                        const curHyst = Math.max(0.5, (this.config.trigger ?? 35) - (this.config.lowTrigger ?? 32));
                        this.config.trigger = Number(rawY.toFixed(1));
                        this.config.lowTrigger = Number((this.config.trigger - curHyst).toFixed(1));
                    } else if (mode === 'trigLow') {
                        const highDb = this.config.trigger ?? 35;
                        const rawLow = Math.max(highDb - 20.0, Math.min(highDb - 0.5, canvasToDataY(curCanvasY)));
                        this.config.lowTrigger = Number(rawLow.toFixed(1));
                    } else if (mode === 'filterBandLeft' || mode === 'filterBandRight') {
                        if (this.dragStartFilter) {
                            const curX = canvasToDataX(curCanvasX);
                            const center = this.config.filterBandCenter ?? this.dragStartFilter.center;
                            const newHalfBw = Math.abs(curX - center);
                            const minBw = 0.010; // 10 kHz
                            const maxBw = 20.0;  // 20 MHz
                            this.config.filterBandWidth = Math.max(minBw, Math.min(maxBw, Number((newHalfBw * 2.0).toFixed(4))));
                        }
                    } else if (mode === 'filterBandBody') {
                        if (this.dragStartFilter) {
                            const curX = canvasToDataX(curCanvasX);
                            const deltaX = curX - this.dragStartFilter.startX;
                            this.config.filterBandCenter = Number((this.dragStartFilter.center + deltaX).toFixed(4));
                        }
                    }
                    this.renderCanvas();
                    return;
                }

                if (isDrawingRuler && this.activeRuler) {
                    e.preventDefault();
                    const rawX = canvasToDataX(curCanvasX);
                    const snapped = this.snapToPulseEdge(rawX, 10, e.altKey);
                    this.activeRuler.x2 = snapped.x;
                    this.activeRuler.y = canvasToDataY(curCanvasY);
                    this.renderCanvas();
                    return;
                }

                if (isDrawingAnnotation && this.draftAnnotation) {
                    e.preventDefault();
                    const rawX = canvasToDataX(curCanvasX);
                    const snapped = this.snapToPulseEdge(rawX, 8, e.altKey);
                    this.draftAnnotation.x2 = snapped.x;
                    this.renderCanvas();
                    return;
                }

                if (isSelecting) {
                    e.preventDefault();
                    const clampedCurX = Math.max(b.left, Math.min(b.right, curCanvasX));
                    const clampedCurY = Math.max(b.top, Math.min(b.bottom, curCanvasY));

                    const boxLeft = Math.min(startRelX, clampedCurX);
                    const boxTop = Math.min(startRelY, clampedCurY);
                    const boxWidth = Math.abs(clampedCurX - startRelX);
                    const boxHeight = Math.abs(clampedCurY - startRelY);

                    this.selectionBox = { left: boxLeft, top: boxTop, width: boxWidth, height: boxHeight };

                    if (this.boxRect) {
                        this.boxRect.style.left = `${boxLeft}px`;
                        this.boxRect.style.top = `${boxTop}px`;
                        this.boxRect.style.width = `${boxWidth}px`;
                        this.boxRect.style.height = `${boxHeight}px`;
                        this.boxRect.style.display = 'block';
                    }

                    const liveMinX = canvasToDataX(boxLeft);
                    const liveMaxX = canvasToDataX(boxLeft + boxWidth);
                    const liveMaxY = canvasToDataY(boxTop);
                    const liveMinY = canvasToDataY(boxTop + boxHeight);

                    if (this.boxBadge) {
                        this.boxBadge.innerText = `X: ${formatNumber(liveMinX)} → ${formatNumber(liveMaxX)} | Y: ${Math.round(liveMinY)} → ${Math.round(liveMaxY)} dB`;
                        let badgeLeft = boxLeft + boxWidth + 10;
                        let badgeTop = boxTop + boxHeight + 10;
                        if (badgeLeft + 190 > rect.width) badgeLeft = Math.max(4, boxLeft - 10);
                        if (badgeTop + 30 > rect.height) badgeTop = Math.max(4, boxTop - 28);
                        this.boxBadge.style.left = `${badgeLeft}px`;
                        this.boxBadge.style.top = `${badgeTop}px`;
                        this.boxBadge.style.display = 'block';
                    }

                    this.renderCanvas();
                } else if (isPanning) {
                    e.preventDefault();
                    const deltaX = e.clientX - startClientX;
                    const deltaY = e.clientY - startClientY;

                    const spanX = origMaxX - origMinX;
                    const spanY = origMaxY - origMinY;
                    const dataDeltaX = -(deltaX / b.width) * spanX;
                    const dataDeltaY = (deltaY / b.height) * spanY;

                    this.config.currentMinX = origMinX + dataDeltaX;
                    this.config.currentMaxX = origMaxX + dataDeltaX;
                    this.config.currentMinY = origMinY + dataDeltaY;
                    this.config.currentMaxY = origMaxY + dataDeltaY;

                    this.holdLocalZoom('xy');
                    this.scheduleRender(true);
                } else {
                    const hit = hitTestInteractive(curCanvasX, curCanvasY);
                    this.hoveredInteractive = hit;
                    const markerHit = this.hitTestMarker(curCanvasX, curCanvasY);
                    this.hoveredMarkerX = markerHit ? markerHit.x : null;
                    this.hoverFrequencyCard(markerHit, e);
                    if (this.canvas) {
                        if (markerHit) {
                            this.canvas.style.cursor = 'pointer';
                        } else if (hit === 't1' || hit === 't2' || hit === 'filterBandLeft' || hit === 'filterBandRight') {
                            this.canvas.style.cursor = 'ew-resize';
                        } else if (hit === 'filterBandBody') {
                            this.canvas.style.cursor = 'move';
                        } else if (hit === 'wfSplit' || hit === 'y1' || hit === 'y2' || hit === 'trigHigh' || hit === 'trigLow') {
                            this.canvas.style.cursor = 'ns-resize';
                        } else if (this.config.activeTool === 'ruler' || this.config.activeTool === 'annotate' || this.config.isBoxZoomActive) {
                            this.canvas.style.cursor = 'crosshair';
                        } else {
                            this.canvas.style.cursor = '';
                        }
                    }
                    this.renderCanvas();
                }
            };

            const onPointerUp = (e) => {
                if (touchUp(e)) return;
                if (checkDoubleTap(e)) {
                    // The second tap also began a one-finger pan; ending it would send the old range right after the
                    // reset and undo it. A real finger also moves a pixel or two, which starts a local zoom hold that
                    // would keep showing the old range after the server resets; drop it so the reset shows.
                    cancelSinglePointerAction();
                    this.localZoom = null;
                    this.renderCanvas();
                    return;
                }
                if (this.draggingInteractive) {
                    const dragged = this.draggingInteractive;
                    this.draggingInteractive = null;
                    try { this.canvas.releasePointerCapture(e.pointerId); } catch { }
                    if (dragged === 'wfSplit') this.setWaterfallFraction(this.userWaterfallFraction, true);
                    this.renderCanvas();

                    if ((dragged === 'trigHigh' || dragged === 'trigLow') && this.dotNet) {
                        const highDb = Number((this.config.trigger ?? 35).toFixed(1));
                        const lowDb = Number((this.config.lowTrigger ?? (highDb - 3)).toFixed(1));
                        const hystDb = Math.max(0.5, Number((highDb - lowDb).toFixed(1)));
                        this.dotNet.invokeMethodAsync('ApplyTriggerLevels', highDb, hystDb);
                    } else if (dragged === 'filterBandLeft' || dragged === 'filterBandRight' || dragged === 'filterBandBody') {
                        this.applyFilterBandToHost();
                    }
                    return;
                }

                if (isDrawingRuler) {
                    isDrawingRuler = false;
                    try { this.canvas.releasePointerCapture(e.pointerId); } catch { }
                    if (this.activeRuler && Math.abs(this.activeRuler.x2 - this.activeRuler.x1) < 1e-5) {
                        this.activeRuler = null;
                    }
                    this.renderCanvas();
                    this.notifyDrawingsState();
                    return;
                }

                if (isDrawingAnnotation) {
                    isDrawingAnnotation = false;
                    try { this.canvas.releasePointerCapture(e.pointerId); } catch { }
                    if (this.draftAnnotation) {
                        const rect = this.canvas.getBoundingClientRect();
                        const endRelX = e.clientX - rect.left;
                        const isPinClick = Math.abs(endRelX - startRelX) < 5;
                        this.draftAnnotation.isPin = isPinClick;
                        this.draftAnnotation.isDraft = false;
                        this.draftAnnotation.label = this.config.annotationLabel || 'Note';
                        this.draftAnnotation.color = this.config.annotationColor || '#38bdf8';
                        this.annotations.push(this.draftAnnotation);
                        this.draftAnnotation = null;
                        this.renderCanvas();
                        this.notifyDrawingsState();
                    }
                    return;
                }

                if (isSelecting) {
                    isSelecting = false;
                    this.isSelecting = false;
                    try { this.canvas.releasePointerCapture(e.pointerId); } catch { }

                    const rect = this.canvas.getBoundingClientRect();
                    const b = this.plotBounds;
                    const curCanvasX = e.clientX - rect.left;
                    const curCanvasY = e.clientY - rect.top;

                    const clampedCurX = Math.max(b.left, Math.min(b.right, curCanvasX));
                    const clampedCurY = Math.max(b.top, Math.min(b.bottom, curCanvasY));

                    const boxLeft = Math.min(startRelX, clampedCurX);
                    const boxTop = Math.min(startRelY, clampedCurY);
                    const boxWidth = Math.abs(clampedCurX - startRelX);
                    const boxHeight = Math.abs(clampedCurY - startRelY);

                    this.selectionBox = null;
                    if (this.boxRect) this.boxRect.style.display = 'none';
                    if (this.boxBadge) this.boxBadge.style.display = 'none';

                    if (!this.config.isBoxZoomActive && !e.shiftKey) {
                        if (this.chartWrapper) this.chartWrapper.classList.remove('dso-box-zoom-active');
                        if (this.canvas) this.canvas.classList.remove('dso-box-zoom-active');
                        if (this.boxOverlay) this.boxOverlay.classList.remove('dso-active');
                    }

                    this.renderCanvas();

                    // Threshold of 5px to qualify as intentional zoom
                    if (boxWidth >= 5 && boxHeight >= 5) {
                        const newMinX = Number(canvasToDataX(boxLeft).toFixed(4));
                        const newMaxX = Number(canvasToDataX(boxLeft + boxWidth).toFixed(4));
                        const newMaxY = Math.round(canvasToDataY(boxTop));
                        const newMinY = Math.round(canvasToDataY(boxTop + boxHeight));

                        this.dotNet.invokeMethodAsync('ApplyZoom', newMinX, newMaxX, newMinY, newMaxY);
                    }
                } else if (isPanning) {
                    isPanning = false;
                    this.isPanning = false;
                    try { this.canvas.releasePointerCapture(e.pointerId); } catch { }

                    const finalMinX = Number(this.config.currentMinX.toFixed(4));
                    const finalMaxX = Number(this.config.currentMaxX.toFixed(4));
                    const finalMinY = Math.round(this.config.currentMinY);
                    const finalMaxY = Math.round(this.config.currentMaxY);

                    Object.assign(this.config, { currentMinX: finalMinX, currentMaxX: finalMaxX, currentMinY: finalMinY, currentMaxY: finalMaxY });
                    this.holdLocalZoom('xy');
                    this.releaseLocalZoom();
                    this.dotNet.invokeMethodAsync('ApplyZoom', finalMinX, finalMaxX, finalMinY, finalMaxY);
                }
            };

            const onPointerLeave = () => {
                this.hoverPos = null;
                this.hoveredInteractive = null;
                this.hoveredMarkerX = null;
                this.hoverFrequencyCard(null, null);
                if (!isSelecting && !isPanning && !this.draggingInteractive) {
                    this.renderCanvas();
                }
            };

            // Smooth Wheel Zoom (centered on mouse cursor)
            const onWheel = (e) => {
                e.preventDefault();
                const rect = this.canvas.getBoundingClientRect();
                const mouseX = e.clientX - rect.left;
                const mouseY = e.clientY - rect.top;
                const b = this.plotBounds;

                if (mouseX < b.left || mouseX > b.right || mouseY < b.top || mouseY > b.bottom) return;

                const zoomFactor = e.deltaY < 0 ? 0.85 : 1.18; // In/Out
                const curX = canvasToDataX(mouseX);
                const curY = canvasToDataY(mouseY);

                const spanX = this.config.currentMaxX - this.config.currentMinX;
                const spanY = this.config.currentMaxY - this.config.currentMinY;
                const minSpanX = this.config.minXSpan || 0.001;

                const newSpanX = Math.max(minSpanX, spanX * zoomFactor);
                const newSpanY = Math.max(2, spanY * zoomFactor);

                const fracX = (mouseX - b.left) / b.width;
                const fracY = (b.bottom - mouseY) / b.height;

                const newMinX = Number((curX - fracX * newSpanX).toFixed(4));
                const newMaxX = Number((newMinX + newSpanX).toFixed(4));
                const newMinY = Math.round(curY - fracY * newSpanY);
                const newMaxY = Math.round(newMinY + newSpanY);

                this.dotNet.invokeMethodAsync('ApplyZoom', newMinX, newMaxX, newMinY, newMaxY);
            };

            const onDblClick = (e) => {
                // Touch double-taps are handled by checkDoubleTap; ignore the browser's own dblclick for the same taps
                if (performance.now() - lastTouchDoubleTapAt < 600) return;
                handleDoubleActivate(e.clientX, e.clientY);
            };

            // Double-click / double-tap: the double-click action of whatever is under the pointer, else reset zoom.
            // (checkDoubleTap above calls this; it only runs on later events, after this line has executed.)
            const handleDoubleActivate = (clientX, clientY) => {
                const rect = this.canvas.getBoundingClientRect();
                const dx = clientX - rect.left, dy = clientY - rect.top;
                // Filter title badge ("Wideband" / "FIR"): toggles the channel filter envelope
                const fb = this.filterBadgeBox;                if (fb && this.config.canDragFilterBand &&
                    dx >= fb.x && dx <= fb.x + fb.w && dy >= fb.y && dy <= fb.y + fb.h) {
                    if (this.dotNet) this.dotNet.invokeMethodAsync('ToggleFilterEnvelope').catch(() => { });
                    return;
                }
                const hit = hitTestInteractive(dx, dy);
                if (hit === 'wfSplit') {
                    this.setWaterfallFraction(null, true);
                    this.renderCanvas();
                    return;
                }
                // Filter edge drag bars: reset the channel width to the 500 kHz default
                if (hit === 'filterBandLeft' || hit === 'filterBandRight') {
                    this.config.filterBandWidth = 0.5;
                    this.renderCanvas();
                    this.applyFilterBandToHost();
                    return;
                }
                this.dotNet.invokeMethodAsync('ResetZoom');
            };

            this.addEventListenerWithCleanup(this.canvas, 'pointerdown', onPointerDown);
            this.addEventListenerWithCleanup(this.canvas, 'pointermove', onPointerMove);
            this.addEventListenerWithCleanup(this.canvas, 'pointerup', onPointerUp);
            this.addEventListenerWithCleanup(this.canvas, 'pointercancel', onPointerUp);
            this.addEventListenerWithCleanup(this.canvas, 'pointerleave', onPointerLeave);
            this.addEventListenerWithCleanup(this.canvas, 'wheel', onWheel, { passive: false });
            this.addEventListenerWithCleanup(this.canvas, 'dblclick', onDblClick);

            // Right-click "Tune here" menu (spectrum charts that set enableTuneHere)
            const onContextMenu = (e) => {
                if (!this.config.enableTuneHere) return;
                const rect = this.canvas.getBoundingClientRect();
                const cx = e.clientX - rect.left;
                const cy = e.clientY - rect.top;
                const b = this.plotBounds;
                if (cx < b.left || cx > b.right || cy < b.top || cy > b.bottom) return;
                e.preventDefault();
                this.showTuneMenu(e.clientX, e.clientY, canvasToDataX(cx));
            };
            this.addEventListenerWithCleanup(this.canvas, 'contextmenu', onContextMenu);
        }

        showTuneMenu(clientX, clientY, freq) {
            this.hideTuneMenu();
            const unit = this.config.xUnit || '';
            const label = unit === 'MHz' ? `${freq.toFixed(4)} MHz` : `${Number(freq.toPrecision(7))} ${unit}`;
            const menu = document.createElement('div');
            menu.className = 'dso-chart-ctx-menu';
            menu.setAttribute('role', 'menu');
            const addItem = (icon, caption, onPick) => {
                const item = document.createElement('button');
                item.type = 'button';
                item.className = 'dso-chart-ctx-item';
                item.setAttribute('role', 'menuitem');
                const iconEl = document.createElement('span');
                iconEl.className = 'dso-chart-ctx-icon';
                iconEl.textContent = icon;
                const text = document.createElement('span');
                text.textContent = caption;
                item.append(iconEl, text);
                item.addEventListener('click', (ev) => {
                    ev.stopPropagation();
                    this.hideTuneMenu();
                    onPick();
                });
                menu.appendChild(item);
            };
            addItem('🎯', `Tune here (${label})`, () => {
                if (this.dotNet) this.dotNet.invokeMethodAsync('TuneHereClicked', freq).catch(() => { });
            });
            if (unit === 'MHz' && window.freqCard) {
                addItem('📖', `Frequency Directory (${label})`, () => {
                    // As precise as the menu says (0.1 kHz); the raw cursor position carries meaningless digits
                    window.freqCard.open(Math.round(freq * 1e4) / 1e4, this.config.freqCardWidthKHz || 12.5, clientX, clientY, { pinned: true });
                });
            }
            if (this.config.canDragFilterBand) {
                addItem('⊙', '0 offset', () => {
                    this.config.filterBandCenter = this.config.baseFrequencyMHz ?? this.config.filterBandCenter;
                    this.renderCanvas();
                    this.applyFilterBandToHost();
                });
            }
            document.body.appendChild(menu);

            // Keep the menu on screen
            const mw = menu.offsetWidth, mh = menu.offsetHeight;
            const x = Math.min(clientX, window.innerWidth - mw - 4);
            const y = Math.min(clientY, window.innerHeight - mh - 4);
            menu.style.left = `${Math.max(4, x)}px`;
            menu.style.top = `${Math.max(4, y)}px`;
            this.tuneMenu = menu;

            const close = (ev) => {
                if (ev && ev.type === 'keydown' && ev.key !== 'Escape') return;
                if (ev && ev.type === 'pointerdown' && menu.contains(ev.target)) return;
                this.hideTuneMenu();
            };
            this.tuneMenuClose = close;
            // Deferred so the right-click that opened it does not close it straight away
            setTimeout(() => {
                if (this.tuneMenu !== menu) return;
                window.addEventListener('pointerdown', close, true);
                window.addEventListener('keydown', close, true);
                window.addEventListener('wheel', close, true);
                window.addEventListener('blur', close);
                window.addEventListener('resize', close);
            }, 0);
        }

        // Sends the filter band's current centre (as an offset from the base frequency) and width to C#
        applyFilterBandToHost() {
            if (!this.dotNet) return;
            const baseFreq = this.config.baseFrequencyMHz ?? 0;
            const center = this.config.filterBandCenter ?? baseFreq;
            const offsetKHz = Number(((center - baseFreq) * 1000.0).toFixed(1));
            const widthKHz = Number(((this.config.filterBandWidth ?? 0.5) * 1000.0).toFixed(1));
            this.dotNet.invokeMethodAsync('ApplyFilterBand', offsetKHz, widthKHz).catch(() => { });
        }

        hideTuneMenu() {
            if (this.tuneMenuClose) {
                const close = this.tuneMenuClose;
                window.removeEventListener('pointerdown', close, true);
                window.removeEventListener('keydown', close, true);
                window.removeEventListener('wheel', close, true);
                window.removeEventListener('blur', close);
                window.removeEventListener('resize', close);
                this.tuneMenuClose = null;
            }
            if (this.tuneMenu) {
                this.tuneMenu.remove();
                this.tuneMenu = null;
            }
        }

        // ==========================================
        // HORIZONTAL SCRUBBER (X-Axis)
        // ==========================================
        initHorizontalScrubber() {
            if (!this.trackH || !this.windowH) return;

            let dragType = null;
            let startClientX = 0;
            let origMinX = 0;
            let origMaxX = 0;
            let trackRect = null;

            const onPointerDown = (e, type) => {
                e.preventDefault();
                e.stopPropagation();
                dragType = type;
                startClientX = e.clientX;
                origMinX = this.config.currentMinX;
                origMaxX = this.config.currentMaxX;
                trackRect = this.trackH.getBoundingClientRect();

                e.currentTarget.setPointerCapture(e.pointerId);
                if (this.tooltipH) this.tooltipH.style.display = 'block';
            };

            const onPointerMove = (e) => {
                if (!dragType || !trackRect) return;
                const deltaPx = e.clientX - startClientX;
                const dataSpan = this.config.dataMaxX - this.config.dataMinX;
                const deltaData = (deltaPx / trackRect.width) * dataSpan;
                const minSpan = this.config.minXSpan || 0.001;

                let newMin = origMinX;
                let newMax = origMaxX;

                if (dragType === 'pan') {
                    const span = origMaxX - origMinX;
                    newMin = origMinX + deltaData;
                    newMax = origMaxX + deltaData;
                    if (newMin < this.config.dataMinX) {
                        newMin = this.config.dataMinX;
                        newMax = newMin + span;
                    }
                    if (newMax > this.config.dataMaxX) {
                        newMax = this.config.dataMaxX;
                        newMin = newMax - span;
                    }
                } else if (dragType === 'left') {
                    newMin = Math.min(origMaxX - minSpan, Math.max(this.config.dataMinX, origMinX + deltaData));
                    newMax = origMaxX;
                } else if (dragType === 'right') {
                    newMin = origMinX;
                    newMax = Math.max(origMinX + minSpan, Math.min(this.config.dataMaxX, origMaxX + deltaData));
                }

                const leftRatio = Math.max(0, Math.min(1, (newMin - this.config.dataMinX) / dataSpan));
                const rightRatio = Math.max(leftRatio, Math.min(1, (newMax - this.config.dataMinX) / dataSpan));
                this.windowH.style.left = `${(leftRatio * 100).toFixed(2)}%`;
                this.windowH.style.width = `${Math.max(1.0, ((rightRatio - leftRatio) * 100)).toFixed(2)}%`;

                if (this.tooltipH) {
                    this.tooltipH.innerText = `${formatNumber(newMin)} → ${formatNumber(newMax)}`;
                    const winRect = this.windowH.getBoundingClientRect();
                    const ttLeft = (winRect.left + winRect.width / 2) - trackRect.left;
                    this.tooltipH.style.left = `${ttLeft}px`;
                }

                this.currentDragX = { min: newMin, max: newMax };

                // Live canvas preview while scrubbing (one redraw per frame; the browser owns X until .NET catches up)
                this.config.currentMinX = newMin;
                this.config.currentMaxX = newMax;
                this.holdLocalZoom('x');
                this.scheduleRender();
            };

            const onPointerUp = (e) => {
                if (!dragType) return;
                try { e.currentTarget.releasePointerCapture(e.pointerId); } catch { }

                dragType = null;
                if (this.tooltipH) this.tooltipH.style.display = 'none';

                if (this.currentDragX) {
                    const finalMin = Number(this.currentDragX.min.toFixed(4));
                    const finalMax = Number(this.currentDragX.max.toFixed(4));
                    this.currentDragX = null;
                    this.config.currentMinX = finalMin;
                    this.config.currentMaxX = finalMax;
                    this.holdLocalZoom('x');
                    this.releaseLocalZoom();
                    this.dotNet.invokeMethodAsync('ApplyXZoom', finalMin, finalMax);
                }
            };

            this.addEventListenerWithCleanup(this.windowH, 'pointerdown', (e) => onPointerDown(e, 'pan'));
            this.addEventListenerWithCleanup(this.windowH, 'pointermove', onPointerMove);
            this.addEventListenerWithCleanup(this.windowH, 'pointerup', onPointerUp);
            this.addEventListenerWithCleanup(this.windowH, 'pointercancel', onPointerUp);

            if (this.handleW) {
                this.addEventListenerWithCleanup(this.handleW, 'pointerdown', (e) => onPointerDown(e, 'left'));
                this.addEventListenerWithCleanup(this.handleW, 'pointermove', onPointerMove);
                this.addEventListenerWithCleanup(this.handleW, 'pointerup', onPointerUp);
                this.addEventListenerWithCleanup(this.handleW, 'pointercancel', onPointerUp);
            }

            if (this.handleE) {
                this.addEventListenerWithCleanup(this.handleE, 'pointerdown', (e) => onPointerDown(e, 'right'));
                this.addEventListenerWithCleanup(this.handleE, 'pointermove', onPointerMove);
                this.addEventListenerWithCleanup(this.handleE, 'pointerup', onPointerUp);
                this.addEventListenerWithCleanup(this.handleE, 'pointercancel', onPointerUp);
            }

            // Click track to center window, or drag track to brush
            this.addEventListenerWithCleanup(this.trackH, 'pointerdown', (e) => {
                if (e.target.closest('.dso-scrub-window-h')) return;
                const rect = this.trackH.getBoundingClientRect();
                const clickRatio = Math.max(0, Math.min(1, (e.clientX - rect.left) / rect.width));
                const dataSpan = this.config.dataMaxX - this.config.dataMinX;
                const clickedVal = this.config.dataMinX + clickRatio * dataSpan;
                const currentSpan = this.config.currentMaxX - this.config.currentMinX;

                let newMin = clickedVal - currentSpan / 2;
                let newMax = clickedVal + currentSpan / 2;
                if (newMin < this.config.dataMinX) {
                    newMin = this.config.dataMinX;
                    newMax = newMin + currentSpan;
                }
                if (newMax > this.config.dataMaxX) {
                    newMax = this.config.dataMaxX;
                    newMin = newMax - currentSpan;
                }
                this.dotNet.invokeMethodAsync('ApplyXZoom', Number(newMin.toFixed(4)), Number(newMax.toFixed(4)));
            });

            this.addEventListenerWithCleanup(this.trackH, 'dblclick', () => {
                this.dotNet.invokeMethodAsync('ApplyXZoom', null, null);
            });

            // Wheel over the scrubber zooms X only, anchored on the data value under the mouse
            this.addEventListenerWithCleanup(this.trackH, 'wheel', (e) => {
                e.preventDefault();
                if (dragType) return;
                const c = this.config;
                const rect = this.trackH.getBoundingClientRect();
                const dataSpan = c.dataMaxX - c.dataMinX;
                if (!(dataSpan > 0) || rect.width <= 0) return;

                const ratio = Math.max(0, Math.min(1, (e.clientX - rect.left) / rect.width));
                const anchor = c.dataMinX + ratio * dataSpan;
                const zoomFactor = e.deltaY < 0 ? 0.85 : 1.18;
                const curSpan = c.currentMaxX - c.currentMinX;
                const newSpan = Math.max(c.minXSpan || 0.001, curSpan * zoomFactor);

                if (newSpan >= dataSpan) {
                    c.currentMinX = c.dataMinX;
                    c.currentMaxX = c.dataMaxX;
                    this.syncDom();
                    this.holdLocalZoom('x');
                    this.releaseLocalZoom();
                    this.scheduleRender();
                    this.dotNet.invokeMethodAsync('ApplyXZoom', null, null);
                    return;
                }

                // Keep the anchor at the same relative spot inside the window
                const frac = curSpan > 0 ? Math.max(0, Math.min(1, (anchor - c.currentMinX) / curSpan)) : 0.5;
                let newMin = anchor - frac * newSpan;
                let newMax = newMin + newSpan;
                if (newMin < c.dataMinX) { newMin = c.dataMinX; newMax = newMin + newSpan; }
                if (newMax > c.dataMaxX) { newMax = c.dataMaxX; newMin = newMax - newSpan; }

                c.currentMinX = Number(newMin.toFixed(4));
                c.currentMaxX = Number(newMax.toFixed(4));
                this.syncDom();
                this.holdLocalZoom('x');
                this.releaseLocalZoom();
                this.scheduleRender();
                this.dotNet.invokeMethodAsync('ApplyXZoom', c.currentMinX, c.currentMaxX);
            }, { passive: false });
        }

        // ==========================================
        // VERTICAL SCRUBBER (Y-Axis)
        // ==========================================
        initVerticalScrubber() {
            if (!this.trackV || !this.windowV) return;

            let dragType = null;
            let startClientY = 0;
            let origMinY = 0;
            let origMaxY = 0;
            let trackRect = null;

            const onPointerDown = (e, type) => {
                e.preventDefault();
                e.stopPropagation();
                dragType = type;
                startClientY = e.clientY;
                origMinY = this.config.currentMinY;
                origMaxY = this.config.currentMaxY;
                trackRect = this.trackV.getBoundingClientRect();

                e.currentTarget.setPointerCapture(e.pointerId);
                if (this.tooltipV) this.tooltipV.style.display = 'block';
            };

            const onPointerMove = (e) => {
                if (!dragType || !trackRect) return;
                const deltaPx = e.clientY - startClientY;
                const ySpan = this.config.nominalMaxY - this.config.nominalMinY;
                const deltaData = -(deltaPx / trackRect.height) * ySpan;

                let newMin = origMinY;
                let newMax = origMaxY;

                if (dragType === 'pan') {
                    const span = origMaxY - origMinY;
                    newMin = origMinY + deltaData;
                    newMax = origMaxY + deltaData;
                    if (newMin < this.config.nominalMinY) {
                        newMin = this.config.nominalMinY;
                        newMax = newMin + span;
                    }
                    if (newMax > this.config.nominalMaxY) {
                        newMax = this.config.nominalMaxY;
                        newMin = newMax - span;
                    }
                } else if (dragType === 'top') {
                    newMax = Math.max(origMinY + 1, Math.min(this.config.nominalMaxY, origMaxY + deltaData));
                    newMin = origMinY;
                } else if (dragType === 'bottom') {
                    newMin = Math.min(origMaxY - 1, Math.max(this.config.nominalMinY, origMinY + deltaData));
                    newMax = origMaxY;
                }

                const topRatio = Math.max(0, Math.min(1, (this.config.nominalMaxY - newMax) / ySpan));
                const bottomRatio = Math.max(topRatio, Math.min(1, (this.config.nominalMaxY - newMin) / ySpan));
                this.windowV.style.top = `${(topRatio * 100).toFixed(2)}%`;
                this.windowV.style.height = `${Math.max(2.0, ((bottomRatio - topRatio) * 100)).toFixed(2)}%`;

                if (this.tooltipV) {
                    this.tooltipV.innerText = `${Math.round(newMin)} → ${Math.round(newMax)} dB`;
                    const winRect = this.windowV.getBoundingClientRect();
                    const ttTop = (winRect.top + winRect.height / 2) - trackRect.top;
                    this.tooltipV.style.top = `${ttTop}px`;
                }

                this.currentDragY = { min: newMin, max: newMax };

                // Live canvas preview while scrubbing (one redraw per frame; the browser owns Y until .NET catches up)
                this.config.currentMinY = newMin;
                this.config.currentMaxY = newMax;
                this.holdLocalZoom('y');
                this.scheduleRender();
            };

            const onPointerUp = (e) => {
                if (!dragType) return;
                try { e.currentTarget.releasePointerCapture(e.pointerId); } catch { }

                dragType = null;
                if (this.tooltipV) this.tooltipV.style.display = 'none';

                if (this.currentDragY) {
                    const finalMin = Math.round(this.currentDragY.min);
                    const finalMax = Math.round(this.currentDragY.max);
                    this.currentDragY = null;
                    this.config.currentMinY = finalMin;
                    this.config.currentMaxY = finalMax;
                    this.holdLocalZoom('y');
                    this.releaseLocalZoom();
                    this.dotNet.invokeMethodAsync('ApplyYZoom', finalMin, finalMax);
                }
            };

            this.addEventListenerWithCleanup(this.windowV, 'pointerdown', (e) => onPointerDown(e, 'pan'));
            this.addEventListenerWithCleanup(this.windowV, 'pointermove', onPointerMove);
            this.addEventListenerWithCleanup(this.windowV, 'pointerup', onPointerUp);
            this.addEventListenerWithCleanup(this.windowV, 'pointercancel', onPointerUp);

            if (this.handleN) {
                this.addEventListenerWithCleanup(this.handleN, 'pointerdown', (e) => onPointerDown(e, 'top'));
                this.addEventListenerWithCleanup(this.handleN, 'pointermove', onPointerMove);
                this.addEventListenerWithCleanup(this.handleN, 'pointerup', onPointerUp);
                this.addEventListenerWithCleanup(this.handleN, 'pointercancel', onPointerUp);
            }

            if (this.handleS) {
                this.addEventListenerWithCleanup(this.handleS, 'pointerdown', (e) => onPointerDown(e, 'bottom'));
                this.addEventListenerWithCleanup(this.handleS, 'pointermove', onPointerMove);
                this.addEventListenerWithCleanup(this.handleS, 'pointerup', onPointerUp);
                this.addEventListenerWithCleanup(this.handleS, 'pointercancel', onPointerUp);
            }

            this.addEventListenerWithCleanup(this.trackV, 'pointerdown', (e) => {
                if (e.target.closest('.dso-scrub-window-v')) return;
                const rect = this.trackV.getBoundingClientRect();
                const clickRatio = Math.max(0, Math.min(1, (e.clientY - rect.top) / rect.height));
                const ySpan = this.config.nominalMaxY - this.config.nominalMinY;
                const clickedVal = this.config.nominalMaxY - clickRatio * ySpan;
                const currentSpan = this.config.currentMaxY - this.config.currentMinY;

                let newMin = clickedVal - currentSpan / 2;
                let newMax = clickedVal + currentSpan / 2;
                if (newMin < this.config.nominalMinY) {
                    newMin = this.config.nominalMinY;
                    newMax = newMin + currentSpan;
                }
                if (newMax > this.config.nominalMaxY) {
                    newMax = this.config.nominalMaxY;
                    newMin = newMax - currentSpan;
                }
                this.dotNet.invokeMethodAsync('ApplyYZoom', Math.round(newMin), Math.round(newMax));
            });

            this.addEventListenerWithCleanup(this.trackV, 'dblclick', () => {
                this.dotNet.invokeMethodAsync('ApplyYZoom', null, null);
            });

            // Wheel over the scrubber zooms Y only, anchored on the level under the mouse
            this.addEventListenerWithCleanup(this.trackV, 'wheel', (e) => {
                e.preventDefault();
                if (dragType) return;
                const c = this.config;
                const rect = this.trackV.getBoundingClientRect();
                const ySpan = c.nominalMaxY - c.nominalMinY;
                if (!(ySpan > 0) || rect.height <= 0) return;

                const ratio = Math.max(0, Math.min(1, (e.clientY - rect.top) / rect.height));
                const anchor = c.nominalMaxY - ratio * ySpan;
                const zoomFactor = e.deltaY < 0 ? 0.85 : 1.18;
                const curSpan = c.currentMaxY - c.currentMinY;
                // Y is whole dB, so step at least 1 dB each notch or small spans would never change
                let newSpan = Math.max(2, Math.round(curSpan * zoomFactor));
                if (newSpan === curSpan) newSpan = Math.max(2, curSpan + (e.deltaY < 0 ? -1 : 1));

                if (newSpan >= ySpan) {
                    c.currentMinY = c.nominalMinY;
                    c.currentMaxY = c.nominalMaxY;
                    this.syncDom();
                    this.holdLocalZoom('y');
                    this.releaseLocalZoom();
                    this.scheduleRender();
                    this.dotNet.invokeMethodAsync('ApplyYZoom', null, null);
                    return;
                }

                const frac = curSpan > 0 ? Math.max(0, Math.min(1, (anchor - c.currentMinY) / curSpan)) : 0.5;
                let newMin = Math.round(anchor - frac * newSpan);
                let newMax = newMin + newSpan;
                if (newMin < c.nominalMinY) { newMin = c.nominalMinY; newMax = newMin + newSpan; }
                if (newMax > c.nominalMaxY) { newMax = c.nominalMaxY; newMin = newMax - newSpan; }

                c.currentMinY = newMin;
                c.currentMaxY = newMax;
                this.syncDom();
                this.holdLocalZoom('y');
                this.releaseLocalZoom();
                this.scheduleRender();
                this.dotNet.invokeMethodAsync('ApplyYZoom', newMin, newMax);
            }, { passive: false });
        }

        syncDom() {
            // Synchronize Horizontal scrubber window position from config
            if (this.windowH && this.trackH) {
                const dataSpan = Math.max(1e-9, this.config.dataMaxX - this.config.dataMinX);
                const leftRatio = Math.max(0, Math.min(1, (this.config.currentMinX - this.config.dataMinX) / dataSpan));
                const rightRatio = Math.max(leftRatio, Math.min(1, (this.config.currentMaxX - this.config.dataMinX) / dataSpan));

                const leftPct = (leftRatio * 100).toFixed(2);
                const widthPct = Math.max(1.0, ((rightRatio - leftRatio) * 100)).toFixed(2);

                this.windowH.style.left = `${leftPct}%`;
                this.windowH.style.width = `${widthPct}%`;
            }

            // Synchronize Vertical scrubber window position from config
            if (this.windowV && this.trackV) {
                const ySpan = Math.max(1, this.config.nominalMaxY - this.config.nominalMinY);
                const topRatio = Math.max(0, Math.min(1, (this.config.nominalMaxY - this.config.currentMaxY) / ySpan));
                const bottomRatio = Math.max(topRatio, Math.min(1, (this.config.nominalMaxY - this.config.currentMinY) / ySpan));

                const topPct = (topRatio * 100).toFixed(2);
                const heightPct = Math.max(2.0, ((bottomRatio - topRatio) * 100)).toFixed(2);

                this.windowV.style.top = `${topPct}%`;
                this.windowV.style.height = `${heightPct}%`;
            }

            // Sync Box Zoom active cursor classes
            const isCrosshairTool = !!(this.config.isBoxZoomActive || this.config.activeTool === 'ruler' || this.config.activeTool === 'annotate');
            if (this.chartWrapper) {
                if (isCrosshairTool) {
                    this.chartWrapper.classList.add('dso-box-zoom-active');
                } else {
                    this.chartWrapper.classList.remove('dso-box-zoom-active');
                }
            }
            if (this.canvas) {
                if (isCrosshairTool) {
                    this.canvas.classList.add('dso-box-zoom-active');
                } else {
                    this.canvas.classList.remove('dso-box-zoom-active');
                }
            }
            if (this.boxOverlay) {
                if (this.config.isBoxZoomActive) {
                    this.boxOverlay.classList.add('dso-active');
                } else {
                    this.boxOverlay.classList.remove('dso-active');
                }
            }
        }

        destroy() {
            this.hideTuneMenu();
            if (this.renderFrame) {
                cancelAnimationFrame(this.renderFrame);
                this.renderFrame = null;
            }
            if (this.hopTimer) {
                clearInterval(this.hopTimer);
                this.hopTimer = null;
            }
            if (this.resizeObserver) {
                this.resizeObserver.disconnect();
                this.resizeObserver = null;
            }
            this.boundEvents.forEach(({ el, event, handler }) => {
                try { el.removeEventListener(event, handler); } catch { }
            });
            this.boundEvents = [];
        }
    }

    // Unpacks ChartDataPacker's binary block (Uint8Array): N float64 X values, then N float32 Y values.
    // null / undefined pass through; plain arrays of {x, y} are accepted as-is.
    function decodeChartData(bytes) {
        if (bytes == null || Array.isArray(bytes)) return bytes;
        const n = Math.floor(bytes.byteLength / 12);
        // Copy so the typed-array views start aligned whatever offset Blazor's buffer used
        const buf = bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + n * 12);
        const xs = new Float64Array(buf, 0, n);
        const ys = new Float32Array(buf, n * 8, n);
        const out = new Array(n);
        for (let i = 0; i < n; i++) {
            out[i] = { x: xs[i], y: ys[i] };
        }
        return out;
    }

    window.signalChartZoom = {
        init: function (containerEl, dotNetHelper, config, signalBytes, secondaryBytes) {
            if (!containerEl) return;
            if (instances.has(containerEl)) {
                instances.get(containerEl).destroy();
                instances.delete(containerEl);
            }
            const handler = new ChartZoomHandler(containerEl, dotNetHelper, config, decodeChartData(signalBytes), decodeChartData(secondaryBytes));
            instances.set(containerEl, handler);
        },

        // signalBytes null = keep the current trace (unchanged); secondaryBytes null clears it unless keepSecondary
        update: function (containerEl, newConfig, signalBytes, secondaryBytes, keepSecondary) {
            if (!containerEl) return;
            const handler = instances.get(containerEl);
            if (handler) {
                handler.update(newConfig, decodeChartData(signalBytes), keepSecondary ? undefined : (decodeChartData(secondaryBytes) ?? null));
            }
        },

        getVisibleXRange: function (containerEl) {
            if (!containerEl) return null;
            const handler = instances.get(containerEl);
            if (handler && handler.config) {
                return {
                    minX: Number(handler.config.currentMinX ?? handler.config.dataMinX ?? 0),
                    maxX: Number(handler.config.currentMaxX ?? handler.config.dataMaxX ?? 0)
                };
            }
            return null;
        },

        clearDrawings: function (containerEl) {
            if (!containerEl) return;
            const handler = instances.get(containerEl);
            if (handler) {
                handler.clearDrawings();
            }
        },

        clearAnnotations: function (containerEl) {
            if (!containerEl) return;
            const handler = instances.get(containerEl);
            if (handler) {
                handler.clearAnnotations();
            }
        },

        clearRuler: function (containerEl) {
            if (!containerEl) return;
            const handler = instances.get(containerEl);
            if (handler) {
                handler.clearRuler();
            }
        },

        resetPeakHold: function (containerEl) {
            if (!containerEl) return;
            const handler = instances.get(containerEl);
            if (handler) {
                handler.resetPeakHold();
            }
        },

        dispose: function (containerEl) {
            if (!containerEl) return;
            const handler = instances.get(containerEl);
            if (handler) {
                handler.destroy();
                instances.delete(containerEl);
            }
        },

        initSplitter: function (containerEl, splitterEl, leftEl, rightEl, initialPercent, dotNetHelper) {
            if (!containerEl || !splitterEl || !leftEl || !rightEl) return;
            let currentPct = initialPercent || 50;

            function applyPercent(pct) {
                currentPct = Math.min(80, Math.max(20, pct));
                leftEl.style.flex = `0 0 calc(${currentPct}% - 6px)`;
                rightEl.style.flex = `1 1 calc(${100 - currentPct}% - 6px)`;
            }

            applyPercent(currentPct);

            let isDragging = false;

            const onPointerMove = (e) => {
                if (!isDragging) return;
                const rect = containerEl.getBoundingClientRect();
                if (rect.width <= 0) return;
                const pct = ((e.clientX - rect.left) / rect.width) * 100;
                applyPercent(pct);
            };

            const onPointerUp = (e) => {
                if (!isDragging) return;
                isDragging = false;
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                document.body.style.removeProperty('user-select');
                document.body.style.removeProperty('cursor');
                if (dotNetHelper) {
                    dotNetHelper.invokeMethodAsync('OnSplitterChanged', currentPct);
                }
            };

            splitterEl.addEventListener('pointerdown', (e) => {
                if (e.button !== 0) return;
                isDragging = true;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'col-resize';
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
                // A cancelled touch (the browser took the gesture) must end the drag rather than leave it stuck
                window.addEventListener('pointercancel', onPointerUp);
            });

            splitterEl.addEventListener('dblclick', () => {
                applyPercent(50);
                if (dotNetHelper) {
                    dotNetHelper.invokeMethodAsync('OnSplitterChanged', 50);
                }
            });

            return {
                setPercent: function (pct) {
                    applyPercent(pct);
                }
            };
        },

        initHorizontalSplitter: function (splitterEl, options, dotNetHelper) {
            if (!splitterEl) return;
            // Overlapping renders can initialize the same element twice; two live copies would each act on every drag
            if (splitterEl.__dsoHorizontalSplitter) {
                splitterEl.__dsoHorizontalSplitter.dispose();
            }
            const opt = Object.assign({
                cssVarName: '--dso-spectrum-height',
                defaultHeight: 240,
                minHeight: 160,
                maxHeight: 500,
                isBottomTarget: false // true if dragging adjusts bottom element (e.g. decoder)
            }, options || {});

            let isDragging = false;
            let startY = 0;
            let startHeight = opt.defaultHeight;

            function getCurrentHeight() {
                const val = getComputedStyle(document.documentElement).getPropertyValue(opt.cssVarName).trim();
                const parsed = parseInt(val, 10);
                return isNaN(parsed) ? opt.defaultHeight : parsed;
            }

            function setHeight(h) {
                // Dynamically ensure the logic slicer (envelope) pane never drops below its minimum height
                let effectiveMax = opt.maxHeight;
                const envPanel = document.querySelector('.dso-envelope-panel');
                const isSnapFit = document.querySelector('.dso-workbench.dso-snap-fit') !== null;

                if (isSnapFit && envPanel) {
                    const envMinHVar = parseInt(getComputedStyle(document.documentElement).getPropertyValue('--dso-envelope-min-height').trim(), 10);
                    const envMinH = (!isNaN(envMinHVar) && envMinHVar > 0) ? envMinHVar : 200;
                    const currentEnvH = envPanel.getBoundingClientRect().height;
                    const currentH = getCurrentHeight();
                    const maxAllowedIncrease = Math.max(0, currentEnvH - envMinH);
                    effectiveMax = Math.min(opt.maxHeight, currentH + maxAllowedIncrease);
                }

                const clamped = Math.max(opt.minHeight, Math.min(effectiveMax, Math.round(h)));
                document.documentElement.style.setProperty(opt.cssVarName, `${clamped}px`);
                if (dotNetHelper) {
                    try {
                        const p = dotNetHelper.invokeMethodAsync('OnSplitterHeightChanged', opt.cssVarName, clamped);
                        if (p && p.catch) p.catch(() => {});
                    } catch { }
                }
                return clamped;
            }

            // Optional opt.whenScrolling = { cssVarName, measureSelector, minHeight, maxHeight }: while the page scrolls
            // (no snap-fit), a bottom panel can't follow the pointer, so the drag resizes the element ABOVE the splitter
            // instead (like the spectrum splitter). Unset variable = that element's own default height.
            let scrollingDrag = false;
            const isPageScrolling = () => !!opt.whenScrolling && !document.querySelector('.dso-workbench.dso-snap-fit');

            function getScrollingStartHeight() {
                const w = opt.whenScrolling;
                const parsed = parseInt(getComputedStyle(document.documentElement).getPropertyValue(w.cssVarName).trim(), 10);
                if (!isNaN(parsed)) return parsed;
                const el = w.measureSelector ? document.querySelector(w.measureSelector) : null;
                return el ? Math.round(el.getBoundingClientRect().height) : (w.minHeight || 150);
            }

            function setScrollingHeight(h) {
                const w = opt.whenScrolling;
                const clamped = Math.max(w.minHeight || 150, Math.min(w.maxHeight || 900, Math.round(h)));
                document.documentElement.style.setProperty(w.cssVarName, `${clamped}px`);
                return clamped;
            }

            // Shrinking a pane while scrolled to the bottom of the page would make the browser scroll up to stay in
            // range, sliding everything down so the splitter never follows the pointer. A spacer after the page keeps
            // its height from dropping during the drag; it is removed once it is scrolled out of view (no jump).
            let dragStartDocH = 0;
            function getPageSpacer() {
                let s = document.getElementById('dso-splitter-page-spacer');
                if (!s) {
                    s = document.createElement('div');
                    s.id = 'dso-splitter-page-spacer';
                    s.setAttribute('aria-hidden', 'true');
                    s.style.height = '0px';
                    document.body.appendChild(s);
                }
                return s;
            }
            function holdPageHeight() {
                const s = getPageSpacer();
                const spacerH = s.offsetHeight;
                const contentH = document.documentElement.scrollHeight - spacerH;
                s.style.height = `${Math.max(0, dragStartDocH - contentH)}px`;
            }
            function releaseSpacerWhenHidden() {
                const s = document.getElementById('dso-splitter-page-spacer');
                if (!s) return;
                const check = () => {
                    const contentBottom = document.documentElement.scrollHeight - s.offsetHeight;
                    if (s.offsetHeight === 0 || window.scrollY + window.innerHeight <= contentBottom) {
                        s.style.height = '0px';
                        window.removeEventListener('scroll', check);
                    }
                };
                window.addEventListener('scroll', check, { passive: true });
                check();
            }

            const onPointerMove = (e) => {
                if (!isDragging) return;
                const deltaY = e.clientY - startY;
                if (scrollingDrag) {
                    // The spacer was sized for the largest shrink at pointerdown and is trimmed on release; trimming
                    // here would measure the page mid-update and let the browser clamp the scroll position
                    setScrollingHeight(startHeight + deltaY);
                    return;
                }
                const targetH = opt.isBottomTarget ? (startHeight - deltaY) : (startHeight + deltaY);
                setHeight(targetH);
            };

            const onPointerUp = (e) => {
                if (!isDragging) return;
                isDragging = false;
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                document.body.style.removeProperty('user-select');
                document.body.style.removeProperty('cursor');
                document.documentElement.style.removeProperty('overflow-anchor');
                if (scrollingDrag) {
                    holdPageHeight();
                    releaseSpacerWhenHidden();
                }
                window.dispatchEvent(new Event('resize'));
            };

            const onPointerDown = (e) => {
                if (e.button !== 0) return;
                isDragging = true;
                startY = e.clientY;
                scrollingDrag = isPageScrolling();
                startHeight = scrollingDrag ? getScrollingStartHeight() : getCurrentHeight();
                if (scrollingDrag) {
                    dragStartDocH = document.documentElement.scrollHeight;
                    // Pre-size the spacer for the largest possible shrink, so no move can make the browser clamp the
                    // scroll position; it is trimmed to the exact amount on release
                    const s = getPageSpacer();
                    const maxShrink = Math.max(0, startHeight - (opt.whenScrolling.minHeight || 150));
                    s.style.height = `${s.offsetHeight + maxShrink}px`;
                }
                // Scroll anchoring would scroll the page by however much the pane above grows, pinning the splitter
                // on screen while the pointer moves away; turn it off for the drag
                document.documentElement.style.overflowAnchor = 'none';
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'row-resize';
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
                window.addEventListener('pointercancel', onPointerUp);
            };

            const onDblClick = () => {
                if (isPageScrolling()) {
                    document.documentElement.style.removeProperty(opt.whenScrolling.cssVarName);
                } else {
                    setHeight(opt.defaultHeight);
                }
                window.dispatchEvent(new Event('resize'));
            };

            splitterEl.addEventListener('pointerdown', onPointerDown);
            splitterEl.addEventListener('dblclick', onDblClick);

            const instance = {
                setHeight: function (h) {
                    return setHeight(h);
                },
                setDefaultHeight: function (h) {
                    opt.defaultHeight = h;
                },
                dispose: function () {
                    if (activeHorizontalSplitters[opt.cssVarName] === instance) {
                        delete activeHorizontalSplitters[opt.cssVarName];
                    }
                    if (splitterEl.__dsoHorizontalSplitter === instance) {
                        delete splitterEl.__dsoHorizontalSplitter;
                    }
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    splitterEl.removeEventListener('dblclick', onDblClick);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                    window.removeEventListener('pointercancel', onPointerUp);
                }
            };

            splitterEl.__dsoHorizontalSplitter = instance;
            activeHorizontalSplitters[opt.cssVarName] = instance;
            return instance;
        },

        adjustSplittersForBitAnnotations: function (opts) {
            if (!opts) return;
            const showBits = !!opts.showBits;
            const targetDecoderH = opts.decoderHeight || (showBits ? 210 : 260);
            const targetEnvMinH = opts.envelopeMinHeight || (showBits ? 250 : 200);

            document.documentElement.style.setProperty('--dso-envelope-min-height', `${targetEnvMinH}px`);
            document.documentElement.style.setProperty('--dso-decoder-bottom-height', `${targetDecoderH}px`);

            if (activeHorizontalSplitters['--dso-decoder-bottom-height']) {
                activeHorizontalSplitters['--dso-decoder-bottom-height'].setDefaultHeight(targetDecoderH);
            }

            // Notify resize so canvas charts and snap detection update smoothly
            window.dispatchEvent(new Event('resize'));
        },

        initRightSidebarSplitter: function (splitterEl, options, dotNetHelper) {
            if (!splitterEl) return;
            const opt = Object.assign({
                cssVarName: '--dso-decoder-right-width',
                defaultWidth: 380,
                minWidth: 280,
                maxWidth: 650
            }, options || {});

            let isDragging = false;
            let startX = 0;
            let startWidth = opt.defaultWidth;

            function getCurrentWidth() {
                const val = getComputedStyle(document.documentElement).getPropertyValue(opt.cssVarName).trim();
                const parsed = parseInt(val, 10);
                return isNaN(parsed) ? opt.defaultWidth : parsed;
            }

            function setWidth(w) {
                const clamped = Math.max(opt.minWidth, Math.min(opt.maxWidth, Math.round(w)));
                document.documentElement.style.setProperty(opt.cssVarName, `${clamped}px`);
                if (dotNetHelper) {
                    dotNetHelper.invokeMethodAsync('OnSplitterWidthChanged', opt.cssVarName, clamped);
                }
                return clamped;
            }

            const onPointerMove = (e) => {
                if (!isDragging) return;
                const deltaX = e.clientX - startX;
                // Decoder is on the right, so moving left (deltaX < 0) increases width
                const targetW = startWidth - deltaX;
                setWidth(targetW);
            };

            const onPointerUp = (e) => {
                if (!isDragging) return;
                isDragging = false;
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                document.body.style.removeProperty('user-select');
                document.body.style.removeProperty('cursor');
            };

            const onPointerDown = (e) => {
                if (e.button !== 0) return;
                isDragging = true;
                startX = e.clientX;
                startWidth = getCurrentWidth();
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'col-resize';
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
            };

            const onDblClick = () => {
                setWidth(opt.defaultWidth);
            };

            splitterEl.addEventListener('pointerdown', onPointerDown);
            splitterEl.addEventListener('dblclick', onDblClick);

            return {
                setWidth: function (w) {
                    setWidth(w);
                },
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    splitterEl.removeEventListener('dblclick', onDblClick);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                }
            };
        },

        initLayoutSnapDetector: function (workbenchEl, dotNetHelper) {
            if (!workbenchEl) return;
            let lastState = null;

            function checkSnapFit() {
                if (!workbenchEl) return;
                const bodyEl = workbenchEl.querySelector('.dso-workspace-body');
                const isDockRight = bodyEl && bodyEl.classList.contains('dso-dock-right');
                if (isDockRight) {
                    workbenchEl.classList.remove('dso-snap-fit');
                    if (lastState !== false) {
                        lastState = false;
                        if (dotNetHelper) dotNetHelper.invokeMethodAsync('OnSnapFitChanged', false);
                    }
                    return;
                }

                const winHeight = window.innerHeight;
                const topbar = workbenchEl.querySelector('.dso-topbar');
                const topbarH = topbar ? topbar.getBoundingClientRect().height : 56;
                const controlDeck = workbenchEl.querySelector('.dso-control-deck-section') || workbenchEl.querySelector('.dso-grid-3');
                const controlDeckH = controlDeck ? controlDeck.getBoundingClientRect().height : 260;

                const spectrumSec = workbenchEl.querySelector('.dso-spectrum-section');
                const isSpectrumCollapsed = spectrumSec ? spectrumSec.classList.contains('dso-section-collapsed') : false;
                const spectrumH = isSpectrumCollapsed ? (spectrumSec ? spectrumSec.getBoundingClientRect().height : 42) : 290;

                const decoderCol = workbenchEl.querySelector('.dso-decoder-column');
                const isDecoderCollapsed = decoderCol ? (decoderCol.classList.contains('dso-decoder-column-collapsed') || workbenchEl.querySelector('.dso-decoder-collapsed-bar') !== null) : false;
                const currentDecoderVar = parseInt(getComputedStyle(document.documentElement).getPropertyValue('--dso-decoder-bottom-height').trim(), 10);
                const decoderH = isDecoderCollapsed ? 42 : ((!isNaN(currentDecoderVar) && currentDecoderVar > 0) ? currentDecoderVar : 200);

                const scrubberSec = workbenchEl.querySelector('.dso-timeline-scrubber-section');
                const scrubberH = scrubberSec ? scrubberSec.getBoundingClientRect().height + 8 : 0;

                const envMinHVar = parseInt(getComputedStyle(document.documentElement).getPropertyValue('--dso-envelope-min-height').trim(), 10);
                const minEnvelopeH = (!isNaN(envMinHVar) && envMinHVar > 0) ? envMinHVar : 200;
                const topbarMargin = 12; // gap between topbar and frontend row
                const splittersCount = workbenchEl.querySelectorAll('.dso-splitter-h').length;
                const splittersAndGaps = Math.max(20, splittersCount * 10);

                const totalNeeded = topbarH + topbarMargin + controlDeckH + spectrumH + scrubberH + decoderH + minEnvelopeH + splittersAndGaps;
                const canSnap = winHeight >= totalNeeded;

                if (canSnap) {
                    if (window.scrollY > 0) window.scrollTo(0, 0);
                    if (workbenchEl.scrollTop > 0) workbenchEl.scrollTop = 0;
                    workbenchEl.classList.add('dso-snap-fit');
                } else {
                    workbenchEl.classList.remove('dso-snap-fit');
                }

                if (lastState !== canSnap) {
                    lastState = canSnap;
                    if (dotNetHelper) {
                        dotNetHelper.invokeMethodAsync('OnSnapFitChanged', canSnap);
                    }
                }
            }

            const onResize = () => checkSnapFit();
            window.addEventListener('resize', onResize);

            let ro = null;
            if (typeof ResizeObserver !== 'undefined') {
                ro = new ResizeObserver(() => checkSnapFit());
                const controlDeck = workbenchEl.querySelector('.dso-control-deck-section') || workbenchEl.querySelector('.dso-grid-3');
                if (controlDeck) ro.observe(controlDeck);
            }

            // Run initial check
            setTimeout(checkSnapFit, 20);

            return {
                recheck: function () {
                    checkSnapFit();
                },
                dispose: function () {
                    window.removeEventListener('resize', onResize);
                    if (ro) ro.disconnect();
                }
            };
        },

        initTimelineScrubber: function (trackEl, dotNetHelper) {
            if (!trackEl) return null;

            let isDragging = false;
            let isResizing = false;
            let isPanningLens = false;
            let isSelecting = false;
            let isResizingSelLeft = false;
            let isResizingSelRight = false;
            let selectionAnchorFraction = 0;
            let pendingSelStartFraction = 0;
            let pendingSelEndFraction = 0;
            let panGrabOffsetFraction = 0;
            let rafPending = false;
            let pendingFraction = 0;
            let pendingDurationMs = 0;

            const getTotalDurationMs = () => {
                const val = parseFloat(trackEl.dataset.totalDurationMs);
                return isNaN(val) || val <= 0 ? 1000 : val;
            };

            const getWindowWidthFraction = () => {
                const lensEl = trackEl.querySelector('.dso-timeline-window-lens');
                if (lensEl && lensEl.style.width) {
                    const parsed = parseFloat(lensEl.style.width);
                    if (!isNaN(parsed) && parsed > 0) return parsed / 100.0;
                }
                const currentDur = parseFloat(trackEl.dataset.windowDurationMs) || 70;
                return currentDur / Math.max(1, getTotalDurationMs());
            };

            const getFractionFromEvent = (e) => {
                const rect = trackEl.getBoundingClientRect();
                if (!rect || rect.width <= 0) return 0;
                const relX = Math.max(0, Math.min(rect.width, e.clientX - rect.left));
                return relX / rect.width;
            };

            const updateSelectionDom = (startFrac, endFrac) => {
                let selEl = trackEl.querySelector(isSelecting ? '.dso-timeline-selection-range[data-js-sel]' : '.dso-timeline-selection-range');
                if (!selEl) {
                    selEl = document.createElement('div');
                    selEl.className = 'dso-timeline-selection-range';
                    selEl.setAttribute('data-js-sel', '1');
                    selEl.innerHTML = '<div class="dso-timeline-sel-handle dso-timeline-sel-handle-l" title="Drag to adjust selection start"></div><div class="dso-timeline-sel-badge">0.0 ms</div><div class="dso-timeline-sel-handle dso-timeline-sel-handle-r" title="Drag to adjust selection end"></div>';
                    // Insert before playhead if present
                    const playheadEl = trackEl.querySelector('.dso-timeline-playhead');
                    if (playheadEl) {
                        trackEl.insertBefore(selEl, playheadEl);
                    } else {
                        trackEl.appendChild(selEl);
                    }
                }
                selEl.style.display = 'block';
                selEl.style.left = `${(startFrac * 100).toFixed(2)}%`;
                selEl.style.width = `${Math.max(0.2, (endFrac - startFrac) * 100).toFixed(2)}%`;

                const badge = selEl.querySelector('.dso-timeline-sel-badge');
                if (badge) {
                    const durMs = Math.max(0, (endFrac - startFrac) * getTotalDurationMs());
                    badge.textContent = durMs >= 1000 ? `${(durMs / 1000).toFixed(2)} s` : `${durMs.toFixed(1)} ms`;
                }
            };

            // Each scrub makes the server read and DSP a whole lens-sized slice of the file, which can take far longer
            // than a frame. Only one seek is in flight at a time: positions reached meanwhile collapse into the latest,
            // which is sent as soon as the running seek completes (firing one per frame regardless piled up concurrent
            // seeks until the circuit stalled and dropped).
            let scrubInFlight = false;
            const flushScrub = () => {
                rafPending = false;
                if (!dotNetHelper || scrubInFlight) return;
                scrubInFlight = true;
                const sent = pendingFraction;
                dotNetHelper.invokeMethodAsync('OnTrackScrubbedFraction', sent)
                    .catch(() => { })
                    .finally(() => {
                        scrubInFlight = false;
                        if (pendingFraction !== sent) flushScrub();
                    });
            };

            const scheduleScrub = (fraction) => {
                pendingFraction = Math.max(0, Math.min(1, fraction));
                const playheadEl = trackEl.querySelector('.dso-timeline-playhead');
                if (playheadEl) {
                    playheadEl.style.left = `${(pendingFraction * 100).toFixed(2)}%`;
                }
                const lensEl = trackEl.querySelector('.dso-timeline-window-lens');
                if (lensEl) {
                    lensEl.style.left = `${(pendingFraction * 100).toFixed(2)}%`;
                }
                if (!rafPending) {
                    rafPending = true;
                    requestAnimationFrame(flushScrub);
                }
            };

            const onPointerMove = (e) => {
                if (isSelecting) {
                    const currentFrac = getFractionFromEvent(e);
                    pendingSelStartFraction = Math.max(0, Math.min(selectionAnchorFraction, currentFrac));
                    pendingSelEndFraction = Math.min(1, Math.max(selectionAnchorFraction, currentFrac));
                    updateSelectionDom(pendingSelStartFraction, pendingSelEndFraction);
                    return;
                }

                if (isResizingSelLeft) {
                    const currentFrac = getFractionFromEvent(e);
                    pendingSelStartFraction = Math.max(0, Math.min(currentFrac, pendingSelEndFraction - 0.001));
                    updateSelectionDom(pendingSelStartFraction, pendingSelEndFraction);
                    return;
                }

                if (isResizingSelRight) {
                    const currentFrac = getFractionFromEvent(e);
                    pendingSelEndFraction = Math.min(1, Math.max(currentFrac, pendingSelStartFraction + 0.001));
                    updateSelectionDom(pendingSelStartFraction, pendingSelEndFraction);
                    return;
                }

                if (isResizing) {
                    const rect = trackEl.getBoundingClientRect();
                    if (!rect || rect.width <= 0) return;
                    const relX = Math.max(0, Math.min(rect.width, e.clientX - rect.left));
                    const currentFraction = relX / rect.width;

                    const playheadEl = trackEl.querySelector('.dso-timeline-playhead');
                    const playheadFraction = playheadEl ? (parseFloat(playheadEl.style.left) / 100.0) : 0;
                    const newWidthFraction = Math.max(0.005, currentFraction - playheadFraction);

                    const totalMs = getTotalDurationMs();
                    pendingDurationMs = Math.max(10, Math.min(1000, newWidthFraction * totalMs));

                    const lensEl = trackEl.querySelector('.dso-timeline-window-lens');
                    if (lensEl) {
                        lensEl.style.width = `${(newWidthFraction * 100).toFixed(2)}%`;
                    }
                    return;
                }

                if (isPanningLens) {
                    const currentFraction = getFractionFromEvent(e);
                    const winFrac = getWindowWidthFraction();
                    const maxFrac = Math.max(0, 1.0 - (winFrac * 0.25));
                    const targetPlayheadFrac = Math.max(0, Math.min(maxFrac, currentFraction - panGrabOffsetFraction));
                    scheduleScrub(targetPlayheadFrac);
                    return;
                }

                if (isDragging) {
                    const clickFrac = getFractionFromEvent(e);
                    const winFrac = getWindowWidthFraction();
                    const leadInFrac = Math.min(0.05, winFrac * 0.15);
                    scheduleScrub(Math.max(0, clickFrac - leadInFrac));
                }
            };

            const onPointerUp = (e) => {
                if (isSelecting) {
                    isSelecting = false;
                    document.body.style.removeProperty('user-select');
                    document.body.style.removeProperty('cursor');
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);

                    // The JS-created preview box is replaced by Blazor's rendered one once state updates
                    const removeJsSel = () => {
                        const j = trackEl.querySelector('.dso-timeline-selection-range[data-js-sel]');
                        if (j) j.remove();
                    };
                    if (Math.abs(pendingSelEndFraction - pendingSelStartFraction) >= 0.002 && dotNetHelper) {
                        dotNetHelper.invokeMethodAsync('OnRangeSelectedFromJs', pendingSelStartFraction, pendingSelEndFraction)
                            .then(removeJsSel, removeJsSel);
                    } else {
                        // Plain click without drag leaves the selection cleared
                        removeJsSel();
                    }
                    return;
                }

                if (isResizingSelLeft || isResizingSelRight) {
                    isResizingSelLeft = false;
                    isResizingSelRight = false;
                    document.body.style.removeProperty('user-select');
                    document.body.style.removeProperty('cursor');
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);

                    if (dotNetHelper) {
                        dotNetHelper.invokeMethodAsync('OnRangeSelectedFromJs', pendingSelStartFraction, pendingSelEndFraction);
                    }
                    return;
                }

                if (isResizing) {
                    isResizing = false;
                    document.body.style.removeProperty('user-select');
                    document.body.style.removeProperty('cursor');
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                    if (dotNetHelper && pendingDurationMs > 0) {
                        dotNetHelper.invokeMethodAsync('OnWindowDurationChangedFromJs', Math.round(pendingDurationMs));
                    }
                    return;
                }

                if (isPanningLens || isDragging) {
                    isPanningLens = false;
                    isDragging = false;
                    document.body.style.removeProperty('user-select');
                    document.body.style.removeProperty('cursor');
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                    flushScrub();
                }
            };

            const onPointerDown = (e) => {
                if (e.button !== 0) return;
                // Ignore if clicking directly on a marker pill button that handles its own click
                if (e.target && e.target.closest && e.target.closest('.dso-timeline-marker-pin')) {
                    return;
                }

                const isSelHandleL = e.target && (e.target.classList.contains('dso-timeline-sel-handle-l') || e.target.closest('.dso-timeline-sel-handle-l'));
                const isSelHandleR = e.target && (e.target.classList.contains('dso-timeline-sel-handle-r') || e.target.closest('.dso-timeline-sel-handle-r'));
                const selRangeEl = trackEl.querySelector('.dso-timeline-selection-range');

                if (isSelHandleL && selRangeEl) {
                    e.preventDefault();
                    e.stopPropagation();
                    isResizingSelLeft = true;
                    pendingSelStartFraction = parseFloat(selRangeEl.style.left) / 100.0 || 0;
                    pendingSelEndFraction = pendingSelStartFraction + (parseFloat(selRangeEl.style.width) / 100.0 || 0);
                    document.body.style.userSelect = 'none';
                    document.body.style.cursor = 'ew-resize';
                    window.addEventListener('pointermove', onPointerMove);
                    window.addEventListener('pointerup', onPointerUp);
                    return;
                }

                if (isSelHandleR && selRangeEl) {
                    e.preventDefault();
                    e.stopPropagation();
                    isResizingSelRight = true;
                    pendingSelStartFraction = parseFloat(selRangeEl.style.left) / 100.0 || 0;
                    pendingSelEndFraction = pendingSelStartFraction + (parseFloat(selRangeEl.style.width) / 100.0 || 0);
                    document.body.style.userSelect = 'none';
                    document.body.style.cursor = 'ew-resize';
                    window.addEventListener('pointermove', onPointerMove);
                    window.addEventListener('pointerup', onPointerUp);
                    return;
                }

                // Check if Shift is held or if Select Tool mode is enabled
                const isSelectionMode = e.shiftKey || trackEl.dataset.selectionMode === 'true';
                if (isSelectionMode) {
                    e.preventDefault();
                    e.stopPropagation();
                    isSelecting = true;
                    isDragging = false;
                    isResizing = false;
                    isPanningLens = false;
                    // Starting a new selection: clear the previous one (DOM + .NET state)
                    trackEl.querySelectorAll('.dso-timeline-selection-range').forEach(el => { el.style.display = 'none'; });
                    if (dotNetHelper) dotNetHelper.invokeMethodAsync('OnRangeClearedFromJs');
                    selectionAnchorFraction = getFractionFromEvent(e);
                    pendingSelStartFraction = selectionAnchorFraction;
                    pendingSelEndFraction = selectionAnchorFraction;
                    updateSelectionDom(pendingSelStartFraction, pendingSelEndFraction);
                    document.body.style.userSelect = 'none';
                    document.body.style.cursor = 'crosshair';
                    window.addEventListener('pointermove', onPointerMove);
                    window.addEventListener('pointerup', onPointerUp);
                    return;
                }

                const isHandle = e.target && (e.target.classList.contains('dso-timeline-lens-handle-r') || e.target.closest('.dso-timeline-lens-handle-r'));
                const lensEl = trackEl.querySelector('.dso-timeline-window-lens');
                let isInsideLens = false;
                let isNearRight = false;
                if (lensEl) {
                    const lRect = lensEl.getBoundingClientRect();
                    if (e.clientX >= lRect.left && e.clientX <= lRect.right && e.clientY >= lRect.top && e.clientY <= lRect.bottom) {
                        isInsideLens = true;
                    }
                    if (Math.abs(e.clientX - lRect.right) <= 8 && e.clientY >= lRect.top && e.clientY <= lRect.bottom) {
                        isNearRight = true;
                    }
                }

                if (isHandle || isNearRight) {
                    e.preventDefault();
                    e.stopPropagation();
                    isResizing = true;
                    isDragging = false;
                    isPanningLens = false;
                    document.body.style.userSelect = 'none';
                    document.body.style.cursor = 'ew-resize';
                    window.addEventListener('pointermove', onPointerMove);
                    window.addEventListener('pointerup', onPointerUp);
                    return;
                }

                if (isInsideLens) {
                    e.preventDefault();
                    e.stopPropagation();
                    isPanningLens = true;
                    isDragging = false;
                    isResizing = false;
                    const clickFraction = getFractionFromEvent(e);
                    const playheadEl = trackEl.querySelector('.dso-timeline-playhead');
                    const playheadFraction = playheadEl ? (parseFloat(playheadEl.style.left) / 100.0) : 0;
                    panGrabOffsetFraction = clickFraction - playheadFraction;
                    document.body.style.userSelect = 'none';
                    document.body.style.cursor = 'grabbing';
                    window.addEventListener('pointermove', onPointerMove);
                    window.addEventListener('pointerup', onPointerUp);
                    return;
                }

                e.preventDefault();
                isDragging = true;
                isResizing = false;
                isPanningLens = false;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'ew-resize';
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);

                const clickFrac = getFractionFromEvent(e);
                const winFrac = getWindowWidthFraction();
                const leadInFrac = Math.min(0.05, winFrac * 0.15);
                scheduleScrub(Math.max(0, clickFrac - leadInFrac));
            };

            const onWheel = (e) => {
                const lensEl = trackEl.querySelector('.dso-timeline-window-lens');
                const isOverLens = lensEl && lensEl.contains(e.target);
                if (e.shiftKey || e.altKey || isOverLens) {
                    e.preventDefault();
                    const delta = Math.sign(e.deltaY) * 20;
                    const currentDur = parseFloat(trackEl.dataset.windowDurationMs) || 70;
                    const totalMs = getTotalDurationMs();
                    const newDur = Math.max(10, Math.min(1000, Math.min(totalMs, currentDur + delta)));
                    if (dotNetHelper) {
                        dotNetHelper.invokeMethodAsync('OnWindowDurationChangedFromJs', Math.round(newDur));
                    }
                }
            };

            trackEl.addEventListener('pointerdown', onPointerDown);
            trackEl.addEventListener('wheel', onWheel, { passive: false });

            return {
                dispose: function () {
                    trackEl.removeEventListener('pointerdown', onPointerDown);
                    trackEl.removeEventListener('wheel', onWheel);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                }
            };
        },

        downloadFile: function (url, fileName) {
            const a = document.createElement('a');
            a.href = url;
            if (fileName) {
                a.download = fileName;
            }
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
        },

        // Reports whether the viewport is at least minWidthPx wide (now, and whenever that changes)
        // through dotNetHelper.OnWideLayoutChanged(bool)
        watchMinWidth: function (minWidthPx, dotNetHelper) {
            if (!window.matchMedia || !dotNetHelper) return null;
            const mq = window.matchMedia(`(min-width: ${minWidthPx}px)`);
            const notify = () => {
                try {
                    const p = dotNetHelper.invokeMethodAsync('OnWideLayoutChanged', mq.matches);
                    if (p && p.catch) p.catch(() => {});
                } catch { }
            };
            mq.addEventListener('change', notify);
            notify();
            return {
                dispose: function () {
                    mq.removeEventListener('change', notify);
                }
            };
        },

        getStorageItem: function (key) {
            try {
                return localStorage.getItem(key);
            } catch (e) {
                return null;
            }
        },

        setStorageItem: function (key, value) {
            try {
                if (value === null || value === undefined) {
                    localStorage.removeItem(key);
                } else {
                    localStorage.setItem(key, value);
                }
            } catch (e) { }
        }
    };

    // Auto-track .dso-topbar height and update CSS custom property --dso-topbar-height
    function updateTopbarHeight() {
        const topbar = document.querySelector('.dso-topbar');
        if (topbar) {
            const h = topbar.getBoundingClientRect().height;
            if (h > 0) {
                document.documentElement.style.setProperty('--dso-topbar-height', `${Math.ceil(h)}px`);
            }
        }
    }

    if (typeof window !== 'undefined') {
        window.addEventListener('resize', updateTopbarHeight);
        if (typeof ResizeObserver !== 'undefined') {
            const ro = new ResizeObserver(() => updateTopbarHeight());
            const tryObserve = () => {
                const topbar = document.querySelector('.dso-topbar');
                if (topbar) {
                    ro.observe(topbar);
                    updateTopbarHeight();
                } else {
                    setTimeout(tryObserve, 150);
                }
            };
            if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', tryObserve);
            } else {
                tryObserve();
            }
        }
    }
})();

// Small helper for the sweep hopper panel: keeping the current hop in view
window.hopUi = (function () {
    return {
        // Scrolls the hop-order list so the current hop sits one row below the top, unless the user is
        // scrolling the list themselves (pointer over it)
        keepRowInView(container) {
            try {
                if (!container || container.matches(':hover')) return;
                const row = container.querySelector('tr.hop-row-now, tr.hop-row-last') || container.querySelector('tr.hop-row-next');
                if (!row) return;
                const head = container.querySelector('thead');
                const headH = head ? head.getBoundingClientRect().height : 0;
                const target = row.offsetTop - headH - row.getBoundingClientRect().height;
                if (Math.abs(container.scrollTop - target) > 2)
                    container.scrollTo({ top: Math.max(0, target), behavior: 'smooth' });
            } catch { }
        }
    };
})();
