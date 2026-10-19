// High-Performance Hardware-Accelerated Oscilloscope & Signal Canvas Chart
// Provides pixel-perfect 2D Box Zoom, Smooth Wheel Zoom, Drag Panning & Synchronized Scrubbers
(function () {
    const instances = new Map();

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

            this.boxOverlay = containerEl.querySelector('.dso-box-zoom-overlay');
            this.boxRect = containerEl.querySelector('.dso-box-zoom-rect');
            this.boxBadge = containerEl.querySelector('.dso-box-zoom-badge');

            this.hoverPos = null;
            this.plotBounds = { left: 52, right: 450, top: 14, bottom: 200, width: 398, height: 186 };

            this.boundEvents = [];
            this.initResizeObserver();
            this.initEvents();
            this.renderCanvas();
            this.syncDom();
        }

        update(newConfig, signalData, secondaryData) {
            this.config = Object.assign(this.config, newConfig);
            if (signalData !== undefined && signalData !== null) {
                this.signalData = signalData;
            }
            if (secondaryData !== undefined) {
                this.secondaryData = secondaryData;
            }
            this.renderCanvas();
            this.syncDom();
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
                            this.renderCanvas();
                        }
                    }
                });
                this.resizeObserver.observe(this.chartWrapper);
            }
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
        renderCanvas() {
            if (!this.canvas || !this.ctx) return;
            const ctx = this.ctx;

            let width = this.chartWrapper ? this.chartWrapper.clientWidth : 0;
            let height = 0;

            if (this.config.fillParent && this.chartWrapper && this.chartWrapper.clientHeight > 0) {
                height = this.chartWrapper.clientHeight;
            } else if (this.canvas) {
                const rect = this.canvas.getBoundingClientRect();
                if (!width) width = Math.round(rect.width);
                height = Math.round(rect.height) || (this.config.heightPx || 220);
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

            // Fixed, clean plot margins:
            const plotLeft = 52;
            const plotRight = Math.max(plotLeft + 50, width - 16);
            const plotTop = 14;
            const plotBottom = Math.max(plotTop + 30, height - 24);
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
            // Y-Axis Ticks:
            const yTicks = getNiceTicks(minY, maxY, Math.max(3, Math.floor(plotHeight / 36)));
            ctx.font = '10px "Cascadia Mono", Consolas, monospace';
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

            // X-Axis Ticks:
            const xTicks = getNiceTicks(minX, maxX, Math.max(3, Math.floor(plotWidth / 75)));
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

            // 4. Trigger Lines (if enabled)
            if (this.config.showTriggerLines) {
                if (this.config.trigger !== null && this.config.trigger !== undefined) {
                    const trigVal = this.config.trigger;
                    if (trigVal >= minY && trigVal <= maxY) {
                        const cy = yToCanvas(trigVal);
                        ctx.beginPath();
                        ctx.strokeStyle = '#ff4d4f';
                        ctx.lineWidth = 1.5;
                        ctx.setLineDash([5, 3]);
                        ctx.moveTo(plotLeft, cy);
                        ctx.lineTo(plotRight, cy);
                        ctx.stroke();

                        ctx.fillStyle = '#ff4d4f';
                        ctx.font = 'bold 9px "Cascadia Mono", Consolas, monospace';
                        ctx.textAlign = 'right';
                        ctx.textBaseline = 'bottom';
                        ctx.fillText(`Trig ${trigVal.toFixed(1)} dB`, plotRight - 4, cy - 2);
                    }
                }

                if (this.config.lowTrigger !== null && this.config.lowTrigger !== undefined) {
                    const lowTrigVal = this.config.lowTrigger;
                    if (lowTrigVal >= minY && lowTrigVal <= maxY) {
                        const cy = yToCanvas(lowTrigVal);
                        ctx.beginPath();
                        ctx.strokeStyle = '#faad14';
                        ctx.lineWidth = 1.2;
                        ctx.setLineDash([2, 2]);
                        ctx.moveTo(plotLeft, cy);
                        ctx.lineTo(plotRight, cy);
                        ctx.stroke();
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

            // 6. Secondary Signal (e.g. Sliced Digital Trace)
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

                // Secondary Title Legend Pill
                if (this.config.secondaryTitle) {
                    ctx.fillStyle = 'rgba(82, 196, 26, 0.15)';
                    ctx.strokeStyle = 'rgba(82, 196, 26, 0.5)';
                    ctx.lineWidth = 1;
                    ctx.beginPath();
                    ctx.roundRect(plotRight - 124, plotTop + 4, 120, 18, 3);
                    ctx.fill();
                    ctx.stroke();

                    ctx.fillStyle = '#52c41a';
                    ctx.font = 'bold 9px "Cascadia Mono", Consolas, monospace';
                    ctx.textAlign = 'center';
                    ctx.textBaseline = 'middle';
                    ctx.fillText(this.config.secondaryTitle, plotRight - 64, plotTop + 13);
                }
            }

            // 7. Outer Plot Frame
            ctx.strokeStyle = '#1e293b';
            ctx.lineWidth = 1;
            ctx.setLineDash([]);
            ctx.strokeRect(plotLeft, plotTop, plotWidth, plotHeight);

            // 8. Crosshair Cursor (when hovering inside plot)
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
                // Live Coordinate Tooltip Pill (only when not selecting a box)
                if (!this.isSelecting) {
                    const liveX = minX + ((hx - plotLeft) / plotWidth) * spanX;
                    const liveY = minY + ((plotBottom - hy) / plotHeight) * spanY;
                    const pillText = `X: ${formatNumber(liveX, 3)} | Y: ${liveY.toFixed(1)} dB`;

                    ctx.font = '10px "Cascadia Mono", Consolas, monospace';
                    const pillWidth = ctx.measureText(pillText).width + 12;
                    let pillX = hx + 12;
                    let pillY = hy - 18;
                    if (pillX + pillWidth > plotRight) pillX = hx - pillWidth - 10;
                    if (pillY < plotTop + 2) pillY = hy + 12;

                    ctx.fillStyle = '#090e17';
                    ctx.strokeStyle = '#38bdf8';
                    ctx.lineWidth = 1;
                    ctx.beginPath();
                    ctx.roundRect(pillX, pillY, pillWidth, 18, 3);
                    ctx.fill();
                    ctx.stroke();

                    ctx.fillStyle = '#38bdf8';
                    ctx.textAlign = 'left';
                    ctx.textBaseline = 'middle';
                    ctx.fillText(pillText, pillX + 6, pillY + 9);
                }
            }

            // 7. Render Box Zoom Marquee directly on canvas (100% reliable)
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
        // CANVAS INTERACTION (Box Zoom, Wheel, Pan)
        // ==========================================
        initCanvasEvents() {
            if (!this.canvas) return;

            let isSelecting = false;
            let isPanning = false;
            let startClientX = 0;
            let startClientY = 0;
            let startRelX = 0;
            let startRelY = 0;
            let origMinX = 0;
            let origMaxX = 0;
            let origMinY = 0;
            let origMaxY = 0;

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
                    if (this.config.isBoxZoomActive) {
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

            const onPointerDown = (e) => {
                if (e.button !== 0) return; // Primary left button only

                const rect = this.canvas.getBoundingClientRect();
                const b = this.plotBounds;

                const clientRelX = e.clientX - rect.left;
                const clientRelY = e.clientY - rect.top;

                // Clamp start point to plot bounds so dragging starting from margins works smoothly
                startRelX = Math.max(b.left, Math.min(b.right, clientRelX));
                startRelY = Math.max(b.top, Math.min(b.bottom, clientRelY));
                startClientX = e.clientX;
                startClientY = e.clientY;

                // Decide between Box Zoom vs Pan
                const shouldBoxZoom = !!(this.config.isBoxZoomActive || e.shiftKey);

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
                } else {
                    // Panning mode (left drag without shift)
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
                const rect = this.canvas.getBoundingClientRect();
                const b = this.plotBounds;

                const curCanvasX = e.clientX - rect.left;
                const curCanvasY = e.clientY - rect.top;
                this.hoverPos = { x: curCanvasX, y: curCanvasY };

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

                    this.renderCanvas();
                    this.syncDom();
                } else {
                    this.renderCanvas();
                }
            };

            const onPointerUp = (e) => {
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

                    this.dotNet.invokeMethodAsync('ApplyZoom', finalMinX, finalMaxX, finalMinY, finalMaxY);
                }
            };

            const onPointerLeave = () => {
                this.hoverPos = null;
                if (!isSelecting && !isPanning) {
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

            const onDblClick = () => {
                this.dotNet.invokeMethodAsync('ResetZoom');
            };

            this.addEventListenerWithCleanup(this.canvas, 'pointerdown', onPointerDown);
            this.addEventListenerWithCleanup(this.canvas, 'pointermove', onPointerMove);
            this.addEventListenerWithCleanup(this.canvas, 'pointerup', onPointerUp);
            this.addEventListenerWithCleanup(this.canvas, 'pointercancel', onPointerUp);
            this.addEventListenerWithCleanup(this.canvas, 'pointerleave', onPointerLeave);
            this.addEventListenerWithCleanup(this.canvas, 'wheel', onWheel, { passive: false });
            this.addEventListenerWithCleanup(this.canvas, 'dblclick', onDblClick);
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

                // Live canvas preview while scrubbing
                this.config.currentMinX = newMin;
                this.config.currentMaxX = newMax;
                this.renderCanvas();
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
            }

            if (this.handleE) {
                this.addEventListenerWithCleanup(this.handleE, 'pointerdown', (e) => onPointerDown(e, 'right'));
                this.addEventListenerWithCleanup(this.handleE, 'pointermove', onPointerMove);
                this.addEventListenerWithCleanup(this.handleE, 'pointerup', onPointerUp);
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

                // Live canvas preview while scrubbing
                this.config.currentMinY = newMin;
                this.config.currentMaxY = newMax;
                this.renderCanvas();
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
            }

            if (this.handleS) {
                this.addEventListenerWithCleanup(this.handleS, 'pointerdown', (e) => onPointerDown(e, 'bottom'));
                this.addEventListenerWithCleanup(this.handleS, 'pointermove', onPointerMove);
                this.addEventListenerWithCleanup(this.handleS, 'pointerup', onPointerUp);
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
            if (this.chartWrapper) {
                if (this.config.isBoxZoomActive) {
                    this.chartWrapper.classList.add('dso-box-zoom-active');
                } else {
                    this.chartWrapper.classList.remove('dso-box-zoom-active');
                }
            }
            if (this.canvas) {
                if (this.config.isBoxZoomActive) {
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

    window.signalChartZoom = {
        init: function (containerEl, dotNetHelper, config, signalData, secondaryData) {
            if (!containerEl) return;
            if (instances.has(containerEl)) {
                instances.get(containerEl).destroy();
                instances.delete(containerEl);
            }
            const handler = new ChartZoomHandler(containerEl, dotNetHelper, config, signalData, secondaryData);
            instances.set(containerEl, handler);
        },

        update: function (containerEl, newConfig, signalData, secondaryData) {
            if (!containerEl) return;
            const handler = instances.get(containerEl);
            if (handler) {
                handler.update(newConfig, signalData, secondaryData);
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
                const clamped = Math.max(opt.minHeight, Math.min(opt.maxHeight, Math.round(h)));
                document.documentElement.style.setProperty(opt.cssVarName, `${clamped}px`);
                if (dotNetHelper) {
                    dotNetHelper.invokeMethodAsync('OnSplitterHeightChanged', opt.cssVarName, clamped);
                }
                return clamped;
            }

            const onPointerMove = (e) => {
                if (!isDragging) return;
                const deltaY = e.clientY - startY;
                const targetH = opt.isBottomTarget ? (startHeight - deltaY) : (startHeight + deltaY);
                setHeight(targetH);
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
                startY = e.clientY;
                startHeight = getCurrentHeight();
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'row-resize';
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
            };

            const onDblClick = () => {
                setHeight(opt.defaultHeight);
            };

            splitterEl.addEventListener('pointerdown', onPointerDown);
            splitterEl.addEventListener('dblclick', onDblClick);

            return {
                setHeight: function (h) {
                    setHeight(h);
                },
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    splitterEl.removeEventListener('dblclick', onDblClick);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                }
            };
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
                const decoderH = isDecoderCollapsed ? 42 : 200;

                const minEnvelopeH = 200;
                const topbarMargin = 12; // gap between topbar and frontend row
                const splittersAndGaps = 20; // 10px per active horizontal splitter

                const totalNeeded = topbarH + topbarMargin + controlDeckH + spectrumH + decoderH + minEnvelopeH + splittersAndGaps;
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
