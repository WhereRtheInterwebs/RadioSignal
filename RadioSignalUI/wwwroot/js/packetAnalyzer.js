(function () {
    window.packetAnalyzer = {
        initLeftSplitter: function (splitterEl, containerEl, defaultWidth = 360, minWidth = 240, maxWidth = 580) {
            if (!splitterEl || !containerEl) return null;

            let isDragging = false;
            let startX = 0;
            let startWidth = defaultWidth;
            let rafId = null;
            let pendingWidth = null;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startX = e.clientX;
                const currentVal = getComputedStyle(containerEl).getPropertyValue('--pa-lib-width').trim();
                startWidth = parseInt(currentVal, 10) || defaultWidth;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'col-resize';
                splitterEl.classList.add('pa-splitter-active');
                try {
                    splitterEl.setPointerCapture(e.pointerId);
                } catch (_) {}
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
                window.addEventListener('pointercancel', onPointerUp);
                e.preventDefault();
            }

            function onPointerMove(e) {
                if (!isDragging) return;
                const deltaX = e.clientX - startX;
                pendingWidth = Math.max(minWidth, Math.min(maxWidth, startWidth + deltaX));
                if (!rafId) {
                    rafId = requestAnimationFrame(() => {
                        if (pendingWidth !== null) {
                            containerEl.style.setProperty('--pa-lib-width', `${pendingWidth}px`);
                        }
                        rafId = null;
                    });
                }
            }

            function onPointerUp(e) {
                if (!isDragging) return;
                isDragging = false;
                if (rafId) {
                    cancelAnimationFrame(rafId);
                    rafId = null;
                }
                if (pendingWidth !== null) {
                    containerEl.style.setProperty('--pa-lib-width', `${pendingWidth}px`);
                    pendingWidth = null;
                }
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                splitterEl.classList.remove('pa-splitter-active');
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                if (e && splitterEl.hasPointerCapture && splitterEl.hasPointerCapture(e.pointerId)) {
                    try {
                        splitterEl.releasePointerCapture(e.pointerId);
                    } catch (_) {}
                }
            }

            function onDblClick() {
                containerEl.style.setProperty('--pa-lib-width', `${defaultWidth}px`);
            }

            splitterEl.addEventListener('pointerdown', onPointerDown);
            splitterEl.addEventListener('dblclick', onDblClick);

            return {
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    splitterEl.removeEventListener('dblclick', onDblClick);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                    window.removeEventListener('pointercancel', onPointerUp);
                    if (rafId) {
                        cancelAnimationFrame(rafId);
                        rafId = null;
                    }
                }
            };
        },

        // Also used by Listening Post for its Audio Library pane, with its own width variable
        initRightSplitter: function (splitterEl, containerEl, defaultWidth = 480, minWidth = 320, maxWidth = 960, widthVar = '--pa-dissector-width') {
            if (!splitterEl || !containerEl) return null;

            let isDragging = false;
            let startX = 0;
            let startWidth = defaultWidth;
            let rafId = null;
            let pendingWidth = null;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startX = e.clientX;
                const currentVal = getComputedStyle(containerEl).getPropertyValue(widthVar).trim();
                startWidth = parseInt(currentVal, 10) || defaultWidth;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'col-resize';
                splitterEl.classList.add('pa-splitter-active');
                try {
                    splitterEl.setPointerCapture(e.pointerId);
                } catch (_) {}
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
                window.addEventListener('pointercancel', onPointerUp);
                e.preventDefault();
            }

            function onPointerMove(e) {
                if (!isDragging) return;
                const deltaX = startX - e.clientX; // Dragging left increases right pane width
                const effectiveMaxWidth = Math.max(maxWidth, Math.floor(window.innerWidth / 2));
                pendingWidth = Math.max(minWidth, Math.min(effectiveMaxWidth, startWidth + deltaX));
                if (!rafId) {
                    rafId = requestAnimationFrame(() => {
                        if (pendingWidth !== null) {
                            containerEl.style.setProperty(widthVar, `${pendingWidth}px`);
                        }
                        rafId = null;
                    });
                }
            }

            function onPointerUp(e) {
                if (!isDragging) return;
                isDragging = false;
                if (rafId) {
                    cancelAnimationFrame(rafId);
                    rafId = null;
                }
                if (pendingWidth !== null) {
                    containerEl.style.setProperty(widthVar, `${pendingWidth}px`);
                    pendingWidth = null;
                }
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                splitterEl.classList.remove('pa-splitter-active');
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                if (e && splitterEl.hasPointerCapture && splitterEl.hasPointerCapture(e.pointerId)) {
                    try {
                        splitterEl.releasePointerCapture(e.pointerId);
                    } catch (_) {}
                }
            }

            function onDblClick() {
                containerEl.style.setProperty(widthVar, `${defaultWidth}px`);
            }

            splitterEl.addEventListener('pointerdown', onPointerDown);
            splitterEl.addEventListener('dblclick', onDblClick);

            return {
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    splitterEl.removeEventListener('dblclick', onDblClick);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                    window.removeEventListener('pointercancel', onPointerUp);
                    if (rafId) {
                        cancelAnimationFrame(rafId);
                        rafId = null;
                    }
                }
            };
        },

        initSlicerRatioSplitter: function (splitterEl, topEl, bottomEl, dotNetHelper, initialRatio = 0.5) {
            if (!splitterEl || !topEl || !bottomEl) return null;

            let isDragging = false;
            let startY = 0;
            let startTopH = 0;
            let startTotalH = 0;
            let pendingRatio = initialRatio;
            let rafId = null;
            let isInvoking = false;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                if (e.target.closest('button, input, select, .dso-header-toggle, a, .dso-input-box')) return;
                isDragging = true;
                startY = e.clientY;
                startTopH = topEl.offsetHeight || 195;
                const bottomH = bottomEl.offsetHeight || 195;
                startTotalH = startTopH + bottomH;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'row-resize';
                splitterEl.classList.add('pa-splitter-active');
                try {
                    splitterEl.setPointerCapture(e.pointerId);
                } catch (_) {}
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
                window.addEventListener('pointercancel', onPointerUp);
                e.preventDefault();
            }

            function onPointerMove(e) {
                if (!isDragging || startTotalH <= 0) return;
                const deltaY = e.clientY - startY;
                const newTopH = startTopH + deltaY;
                let ratio = newTopH / startTotalH;
                ratio = Math.max(0.18, Math.min(0.82, ratio));
                pendingRatio = Math.round(ratio * 100) / 100;

                if (!rafId) {
                    rafId = requestAnimationFrame(() => {
                        if (dotNetHelper && !isInvoking) {
                            isInvoking = true;
                            dotNetHelper.invokeMethodAsync('OnJsSlicerRatioChanged', pendingRatio)
                                .finally(() => {
                                    isInvoking = false;
                                });
                        }
                        rafId = null;
                    });
                }
            }

            function onPointerUp(e) {
                if (!isDragging) return;
                isDragging = false;
                if (rafId) {
                    cancelAnimationFrame(rafId);
                    rafId = null;
                }
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                splitterEl.classList.remove('pa-splitter-active');
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                if (dotNetHelper && pendingRatio !== null) {
                    dotNetHelper.invokeMethodAsync('OnJsSlicerRatioChanged', pendingRatio);
                }
                if (e && splitterEl.hasPointerCapture && splitterEl.hasPointerCapture(e.pointerId)) {
                    try {
                        splitterEl.releasePointerCapture(e.pointerId);
                    } catch (_) {}
                }
            }

            function onDblClick(e) {
                if (e.target.closest('button, input, select, .dso-header-toggle, a, .dso-input-box')) return;
                if (dotNetHelper) {
                    dotNetHelper.invokeMethodAsync('OnJsSlicerRatioChanged', 0.5);
                }
            }

            splitterEl.addEventListener('pointerdown', onPointerDown);
            splitterEl.addEventListener('dblclick', onDblClick);

            return {
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    splitterEl.removeEventListener('dblclick', onDblClick);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                    window.removeEventListener('pointercancel', onPointerUp);
                }
            };
        },

        initSlicersTotalHeightSplitter: function (splitterEl, dotNetHelper, defaultHeight = 440, minH = 180, maxH = 800) {
            if (!splitterEl) return null;

            let isDragging = false;
            let startY = 0;
            let startH = defaultHeight;
            let pendingH = defaultHeight;
            let rafId = null;
            let isInvoking = false;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startY = e.clientY;
                startH = defaultHeight;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'row-resize';
                splitterEl.classList.add('pa-splitter-active');
                try {
                    splitterEl.setPointerCapture(e.pointerId);
                } catch (_) {}
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
                window.addEventListener('pointercancel', onPointerUp);
                e.preventDefault();
            }

            function onPointerMove(e) {
                if (!isDragging) return;
                const deltaY = e.clientY - startY;
                pendingH = Math.max(minH, Math.min(maxH, startH + deltaY));

                if (!rafId) {
                    rafId = requestAnimationFrame(() => {
                        const ws = splitterEl.closest('.pa-workspace-body') || document.querySelector('.pa-workspace-body');
                        if (ws) {
                            ws.style.setProperty('--pa-slicers-total-height', `${pendingH}px`);
                        }
                        if (window.packetAnalyzer && window.packetAnalyzer.syncBitHunterAutoGrow) {
                            window.packetAnalyzer.syncBitHunterAutoGrow(ws);
                        }
                        if (dotNetHelper && !isInvoking) {
                            isInvoking = true;
                            dotNetHelper.invokeMethodAsync('OnJsSlicerTotalHeightChanged', pendingH)
                                .finally(() => {
                                    isInvoking = false;
                                });
                        }
                        rafId = null;
                    });
                }
            }

            function onPointerUp(e) {
                if (!isDragging) return;
                isDragging = false;
                if (rafId) {
                    cancelAnimationFrame(rafId);
                    rafId = null;
                }
                startH = pendingH;
                defaultHeight = pendingH;
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                splitterEl.classList.remove('pa-splitter-active');
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);

                const ws = splitterEl.closest('.pa-workspace-body') || document.querySelector('.pa-workspace-body');
                if (ws) {
                    ws.style.setProperty('--pa-slicers-total-height', `${pendingH}px`);
                }
                if (dotNetHelper) {
                    dotNetHelper.invokeMethodAsync('OnJsSlicerTotalHeightChanged', pendingH);
                }
                if (window.packetAnalyzer && window.packetAnalyzer.syncBitHunterAutoGrow) {
                    window.packetAnalyzer.syncBitHunterAutoGrow(ws);
                }
                if (e && splitterEl.hasPointerCapture && splitterEl.hasPointerCapture(e.pointerId)) {
                    try {
                        splitterEl.releasePointerCapture(e.pointerId);
                    } catch (_) {}
                }
            }

            function onDblClick() {
                defaultHeight = 440;
                startH = 440;
                const ws = splitterEl.closest('.pa-workspace-body') || document.querySelector('.pa-workspace-body');
                if (ws) {
                    ws.style.setProperty('--pa-slicers-total-height', '440px');
                }
                if (dotNetHelper) {
                    dotNetHelper.invokeMethodAsync('OnJsSlicerTotalHeightChanged', 440);
                }
                if (window.packetAnalyzer && window.packetAnalyzer.syncBitHunterAutoGrow) {
                    window.packetAnalyzer.syncBitHunterAutoGrow(ws);
                }
            }

            splitterEl.addEventListener('pointerdown', onPointerDown);
            splitterEl.addEventListener('dblclick', onDblClick);

            return {
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    splitterEl.removeEventListener('dblclick', onDblClick);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                    window.removeEventListener('pointercancel', onPointerUp);
                    if (rafId) {
                        cancelAnimationFrame(rafId);
                        rafId = null;
                    }
                }
            };
        },

        initBitHunterSplitter: function (splitterEl, containerEl, defaultHeight = 240, minH = 120, maxH = 800) {
            if (!splitterEl || !containerEl) return null;

            let isDragging = false;
            let startY = 0;
            let startH = defaultHeight;
            let pendingH = defaultHeight;
            let rafId = null;

            function getMatrixScroll() {
                const bitHunterCard = containerEl.querySelector('.pa-bithunter-card');
                return bitHunterCard ? bitHunterCard.querySelector('.pa-bh-matrix-scroll') : null;
            }

            function getContentHeight(matrixScroll) {
                if (!matrixScroll) return maxH;
                const table = matrixScroll.querySelector('.pa-bh-table') || matrixScroll.firstElementChild;
                return table ? (table.scrollHeight || table.offsetHeight) : matrixScroll.scrollHeight;
            }

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startY = e.clientY;
                const matrixScroll = getMatrixScroll();
                if (matrixScroll && matrixScroll.clientHeight > 0) {
                    startH = matrixScroll.clientHeight;
                } else {
                    const currentVal = getComputedStyle(containerEl).getPropertyValue('--pa-bithunter-height').trim();
                    startH = parseInt(currentVal, 10) || defaultHeight;
                }
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'row-resize';
                splitterEl.classList.add('pa-splitter-active');
                try {
                    splitterEl.setPointerCapture(e.pointerId);
                } catch (_) {}
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
                window.addEventListener('pointercancel', onPointerUp);
                e.preventDefault();
            }

            function onPointerMove(e) {
                if (!isDragging) return;
                const deltaY = e.clientY - startY;
                const matrixScroll = getMatrixScroll();
                const contentH = getContentHeight(matrixScroll);
                // Cap max vertical height to the content of Bit Hunter so it never stretches larger than its rows
                const effectiveMaxH = Math.min(maxH, Math.max(minH, contentH));
                pendingH = Math.max(minH, Math.min(effectiveMaxH, startH + deltaY));

                if (!rafId) {
                    rafId = requestAnimationFrame(() => {
                        if (pendingH !== null) {
                            containerEl.style.setProperty('--pa-bithunter-height', `${pendingH}px`);
                            if (matrixScroll) {
                                matrixScroll.style.maxHeight = `${pendingH}px`;
                                matrixScroll.style.height = `${pendingH}px`;
                                matrixScroll.style.overflowY = (pendingH < contentH) ? 'auto' : 'hidden';
                            }
                        }
                        rafId = null;
                    });
                }
            }

            function onPointerUp(e) {
                if (!isDragging) return;
                isDragging = false;
                if (rafId) {
                    cancelAnimationFrame(rafId);
                    rafId = null;
                }
                if (pendingH !== null) {
                    const matrixScroll = getMatrixScroll();
                    const contentH = getContentHeight(matrixScroll);
                    const effectiveMaxH = Math.min(maxH, Math.max(minH, contentH));
                    const finalH = Math.max(minH, Math.min(effectiveMaxH, pendingH));

                    containerEl.style.setProperty('--pa-bithunter-height', `${finalH}px`);
                    if (matrixScroll) {
                        matrixScroll.style.maxHeight = `${finalH}px`;
                        matrixScroll.style.height = `${finalH}px`;
                        matrixScroll.style.overflowY = (finalH < contentH) ? 'auto' : 'hidden';
                    }
                    startH = finalH;
                    defaultHeight = finalH;
                    pendingH = null;
                }
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                splitterEl.classList.remove('pa-splitter-active');
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                if (e && splitterEl.hasPointerCapture && splitterEl.hasPointerCapture(e.pointerId)) {
                    try {
                        splitterEl.releasePointerCapture(e.pointerId);
                    } catch (_) {}
                }
            }

            function onDblClick() {
                const matrixScroll = getMatrixScroll();
                const contentH = getContentHeight(matrixScroll);
                const targetH = Math.min(defaultHeight, contentH);
                containerEl.style.setProperty('--pa-bithunter-height', `${targetH}px`);
                if (matrixScroll) {
                    matrixScroll.style.maxHeight = `${targetH}px`;
                    matrixScroll.style.height = `${targetH}px`;
                }
            }

            splitterEl.addEventListener('pointerdown', onPointerDown);
            splitterEl.addEventListener('dblclick', onDblClick);

            return {
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    splitterEl.removeEventListener('dblclick', onDblClick);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                    window.removeEventListener('pointercancel', onPointerUp);
                    if (rafId) {
                        cancelAnimationFrame(rafId);
                        rafId = null;
                    }
                }
            };
        },

        syncBitHunterAutoGrow: function (workspaceEl) {
            if (!workspaceEl) {
                workspaceEl = document.querySelector('.pa-workspace-body');
            }
            if (!workspaceEl) return;

            const bitHunterCard = workspaceEl.querySelector('.pa-bithunter-card');
            if (!bitHunterCard) return;

            if (bitHunterCard.classList.contains('pa-pane-collapsed')) {
                const scroll = bitHunterCard.querySelector('.pa-bh-matrix-scroll');
                if (scroll) {
                    scroll.style.maxHeight = '';
                    scroll.style.height = '';
                }
                bitHunterCard.classList.remove('pa-bithunter-snapped');
                return;
            }

            const matrixScroll = bitHunterCard.querySelector('.pa-bh-matrix-scroll');
            if (!matrixScroll) return;

            const isDockRight = workspaceEl.classList.contains('pa-dock-right');
            const bottomDissector = !isDockRight ? workspaceEl.querySelector('.pa-dissector-card') : null;
            const mainCol = workspaceEl.querySelector('.pa-main-column');

            // Find the bottom boundary of the middle column
            let bottomLimit = window.innerHeight - 20;
            if (mainCol) {
                const mainColRect = mainCol.getBoundingClientRect();
                bottomLimit = mainColRect.bottom - 8;
            }

            if (bottomDissector) {
                const dissRect = bottomDissector.getBoundingClientRect();
                if (dissRect.top > 0) {
                    bottomLimit = Math.min(bottomLimit, dissRect.top - 8);
                }
            }

            // Account for card padding bottom and border so bit hunter never pushes past bottomLimit
            const cardStyle = window.getComputedStyle(bitHunterCard);
            const cardPadBottom = parseFloat(cardStyle.paddingBottom) || 12;
            const cardBorderBottom = parseFloat(cardStyle.borderBottomWidth) || 1;
            const extraBottomBuffer = cardPadBottom + cardBorderBottom + 4;

            const scrollRect = matrixScroll.getBoundingClientRect();
            const availableSpace = Math.floor(bottomLimit - scrollRect.top - extraBottomBuffer);

            const table = matrixScroll.querySelector('.pa-bh-table') || matrixScroll.firstElementChild;
            const contentH = table ? (table.scrollHeight || table.offsetHeight) : matrixScroll.scrollHeight;

            // Grow-to-viewport mode applies when nothing sits below Bit Hunter: dissector docked right,
            // dissector hidden entirely, or the bottom dissector collapsed to its bar.
            if (isDockRight || !bottomDissector || bottomDissector.classList.contains('pa-pane-collapsed')) {
                const isMainScrolled = mainCol && mainCol.scrollTop > 10;
                if (!isMainScrolled && availableSpace >= 120 && contentH > availableSpace) {
                    // Snapped mode: Table exceeds viewport space, bottom edge snaps cleanly inside viewport without triggering scrollbar
                    matrixScroll.style.maxHeight = `${availableSpace}px`;
                    matrixScroll.style.height = `${availableSpace}px`;
                    matrixScroll.style.overflowY = 'auto';
                    bitHunterCard.classList.add('pa-bithunter-snapped');
                } else if (availableSpace < 120 && contentH > availableSpace) {
                    // Pushed too far down by Slicers slider: snap Bit Hunter to FULL natural height matching content with NO internal scrollbar!
                    matrixScroll.style.maxHeight = 'none';
                    matrixScroll.style.height = 'auto';
                    matrixScroll.style.overflowY = 'visible';
                    bitHunterCard.classList.remove('pa-bithunter-snapped');
                } else {
                    // Free grow mode: Fits completely within viewport with space to spare
                    matrixScroll.style.maxHeight = 'none';
                    matrixScroll.style.height = 'auto';
                    matrixScroll.style.overflowY = 'visible';
                    bitHunterCard.classList.remove('pa-bithunter-snapped');
                }
            } else {
                const currentVar = workspaceEl.style.getPropertyValue('--pa-bithunter-height');
                const parsedVar = currentVar ? parseInt(currentVar, 10) : 240;
                // Never stretch larger than the content
                const effectiveH = Math.min(contentH, parsedVar || 240);
                matrixScroll.style.maxHeight = `${effectiveH}px`;
                matrixScroll.style.height = `${effectiveH}px`;
                matrixScroll.style.overflowY = (effectiveH < contentH) ? 'auto' : 'hidden';
                bitHunterCard.classList.remove('pa-bithunter-snapped');
            }
        }
    };

    // Bit Hunter: drag handles on the Signal / Hex header cells resize those columns
    // by updating a CSS variable on the table (survives Blazor re-renders).
    document.addEventListener('pointerdown', function (e) {
        const handle = e.target && e.target.closest ? e.target.closest('.pa-bh-col-resizer') : null;
        if (!handle) return;
        const table = handle.closest('.pa-bh-table');
        const th = handle.parentElement;
        const varName = handle.dataset.var;
        if (!table || !th || !varName) return;

        e.preventDefault();
        e.stopPropagation();
        const startX = e.clientX;
        const startW = th.getBoundingClientRect().width;

        function onMove(ev) {
            const w = Math.max(50, Math.min(800, startW + (ev.clientX - startX)));
            table.style.setProperty(varName, w + 'px');
        }
        function onUp() {
            window.removeEventListener('pointermove', onMove);
            window.removeEventListener('pointerup', onUp);
            window.removeEventListener('pointercancel', onUp);
            document.body.style.userSelect = '';
        }
        document.body.style.userSelect = 'none';
        window.addEventListener('pointermove', onMove);
        window.addEventListener('pointerup', onUp);
        window.addEventListener('pointercancel', onUp);
    }, true);

    // Bit Hunter: faint column highlight that follows the pointer. A single <style> rule is rewritten
    // only when the hovered bit column changes, so it stays cheap with many rows.
    (function () {
        let styleEl = null;
        let current = null;
        function setCol(b) {
            if (b === current) return;
            current = b;
            if (!styleEl) {
                styleEl = document.createElement('style');
                document.head.appendChild(styleEl);
            }
            styleEl.textContent = b === null ? '' :
                `.pa-bh-table [data-b="${b}"]{background-image:linear-gradient(rgba(148,163,184,0.09),rgba(148,163,184,0.09))!important;}`;
        }
        document.addEventListener('mouseover', function (e) {
            const t = e.target;
            if (!t || !t.closest) return;
            const cell = t.closest('.pa-bh-table [data-b]');
            setCol(cell ? cell.getAttribute('data-b') : null);
        });
        document.addEventListener('mouseleave', () => setCol(null));
    })();

    window.addEventListener('resize', function () {
        if (window.packetAnalyzer && window.packetAnalyzer.syncBitHunterAutoGrow) {
            window.packetAnalyzer.syncBitHunterAutoGrow();
        }
    });
})();
