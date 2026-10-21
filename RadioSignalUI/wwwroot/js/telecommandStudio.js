(function () {
    window.telecommandStudio = {
        initLeftSplitter: function (splitterEl, containerEl, defaultWidth = 322, minWidth = 200, maxWidth = 550) {
            if (!splitterEl || !containerEl) return;

            let isDragging = false;
            let startX = 0;
            let startWidth = defaultWidth;
            let rafId = null;
            let pendingWidth = null;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startX = e.clientX;
                const currentVal = getComputedStyle(containerEl).getPropertyValue('--tc-lib-width').trim();
                startWidth = parseInt(currentVal, 10) || defaultWidth;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'col-resize';
                splitterEl.classList.add('tc-splitter-active');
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
                            containerEl.style.setProperty('--tc-lib-width', `${pendingWidth}px`);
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
                    containerEl.style.setProperty('--tc-lib-width', `${pendingWidth}px`);
                    pendingWidth = null;
                }
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                splitterEl.classList.remove('tc-splitter-active');
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                if (e && splitterEl.hasPointerCapture && splitterEl.hasPointerCapture(e.pointerId)) {
                    try { splitterEl.releasePointerCapture(e.pointerId); } catch (_) {}
                }
            }

            function onDblClick() {
                containerEl.style.setProperty('--tc-lib-width', `${defaultWidth}px`);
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

        initRightSplitter: function (splitterEl, containerEl, defaultWidth = 433, minWidth = 270, maxWidth = 650) {
            if (!splitterEl || !containerEl) return;

            let isDragging = false;
            let startX = 0;
            let startWidth = defaultWidth;
            let rafId = null;
            let pendingWidth = null;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startX = e.clientX;
                const currentVal = getComputedStyle(containerEl).getPropertyValue('--tc-inspector-width').trim();
                startWidth = parseInt(currentVal, 10) || defaultWidth;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'col-resize';
                splitterEl.classList.add('tc-splitter-active');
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
                const deltaX = startX - e.clientX; // dragging left increases right pane
                pendingWidth = Math.max(minWidth, Math.min(maxWidth, startWidth + deltaX));
                if (!rafId) {
                    rafId = requestAnimationFrame(() => {
                        if (pendingWidth !== null) {
                            containerEl.style.setProperty('--tc-inspector-width', `${pendingWidth}px`);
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
                    containerEl.style.setProperty('--tc-inspector-width', `${pendingWidth}px`);
                    pendingWidth = null;
                }
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                splitterEl.classList.remove('tc-splitter-active');
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                if (e && splitterEl.hasPointerCapture && splitterEl.hasPointerCapture(e.pointerId)) {
                    try { splitterEl.releasePointerCapture(e.pointerId); } catch (_) {}
                }
            }

            function onDblClick() {
                containerEl.style.setProperty('--tc-inspector-width', `${defaultWidth}px`);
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

        initLogSplitter: function (splitterEl, containerEl, defaultHeight = 180, minHeight = 90, maxHeight = 450) {
            if (!splitterEl || !containerEl) return;

            let isDragging = false;
            let startY = 0;
            let startHeight = defaultHeight;
            let rafId = null;
            let pendingHeight = null;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startY = e.clientY;
                const currentVal = getComputedStyle(containerEl).getPropertyValue('--tc-log-height').trim();
                startHeight = parseInt(currentVal, 10) || defaultHeight;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'row-resize';
                splitterEl.classList.add('tc-splitter-active');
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
                const deltaY = startY - e.clientY; // dragging up increases bottom log height
                pendingHeight = Math.max(minHeight, Math.min(maxHeight, startHeight + deltaY));
                if (!rafId) {
                    rafId = requestAnimationFrame(() => {
                        if (pendingHeight !== null) {
                            containerEl.style.setProperty('--tc-log-height', `${pendingHeight}px`);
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
                if (pendingHeight !== null) {
                    containerEl.style.setProperty('--tc-log-height', `${pendingHeight}px`);
                    pendingHeight = null;
                }
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                splitterEl.classList.remove('tc-splitter-active');
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
                window.removeEventListener('pointercancel', onPointerUp);
                if (e && splitterEl.hasPointerCapture && splitterEl.hasPointerCapture(e.pointerId)) {
                    try { splitterEl.releasePointerCapture(e.pointerId); } catch (_) {}
                }
            }

            function onDblClick() {
                containerEl.style.setProperty('--tc-log-height', `${defaultHeight}px`);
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

        downloadTextFile: function (fileName, content) {
            const blob = new Blob([content], { type: 'application/json;charset=utf-8;' });
            const url = URL.createObjectURL(blob);
            const a = document.createElement('a');
            a.href = url;
            a.download = fileName;
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
            URL.revokeObjectURL(url);
        }
    };
})();
