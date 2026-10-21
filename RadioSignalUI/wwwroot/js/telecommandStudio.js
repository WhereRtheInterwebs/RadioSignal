(function () {
    window.telecommandStudio = {
        initLeftSplitter: function (splitterEl, containerEl, defaultWidth = 322, minWidth = 200, maxWidth = 550) {
            if (!splitterEl || !containerEl) return;

            let isDragging = false;
            let startX = 0;
            let startWidth = defaultWidth;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startX = e.clientX;
                const currentVal = getComputedStyle(containerEl).getPropertyValue('--tc-lib-width').trim();
                startWidth = parseInt(currentVal, 10) || defaultWidth;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'col-resize';
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
            }

            function onPointerMove(e) {
                if (!isDragging) return;
                const deltaX = e.clientX - startX;
                const newWidth = Math.max(minWidth, Math.min(maxWidth, startWidth + deltaX));
                containerEl.style.setProperty('--tc-lib-width', `${newWidth}px`);
            }

            function onPointerUp() {
                if (!isDragging) return;
                isDragging = false;
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
            }

            splitterEl.addEventListener('pointerdown', onPointerDown);

            return {
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                }
            };
        },

        initRightSplitter: function (splitterEl, containerEl, defaultWidth = 433, minWidth = 270, maxWidth = 650) {
            if (!splitterEl || !containerEl) return;

            let isDragging = false;
            let startX = 0;
            let startWidth = defaultWidth;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startX = e.clientX;
                const currentVal = getComputedStyle(containerEl).getPropertyValue('--tc-inspector-width').trim();
                startWidth = parseInt(currentVal, 10) || defaultWidth;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'col-resize';
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
            }

            function onPointerMove(e) {
                if (!isDragging) return;
                const deltaX = startX - e.clientX; // dragging left increases right pane
                const newWidth = Math.max(minWidth, Math.min(maxWidth, startWidth + deltaX));
                containerEl.style.setProperty('--tc-inspector-width', `${newWidth}px`);
            }

            function onPointerUp() {
                if (!isDragging) return;
                isDragging = false;
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
            }

            splitterEl.addEventListener('pointerdown', onPointerDown);

            return {
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
                }
            };
        },

        initLogSplitter: function (splitterEl, containerEl, defaultHeight = 180, minHeight = 90, maxHeight = 450) {
            if (!splitterEl || !containerEl) return;

            let isDragging = false;
            let startY = 0;
            let startHeight = defaultHeight;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                isDragging = true;
                startY = e.clientY;
                const currentVal = getComputedStyle(containerEl).getPropertyValue('--tc-log-height').trim();
                startHeight = parseInt(currentVal, 10) || defaultHeight;
                document.body.style.userSelect = 'none';
                document.body.style.cursor = 'row-resize';
                window.addEventListener('pointermove', onPointerMove);
                window.addEventListener('pointerup', onPointerUp);
            }

            function onPointerMove(e) {
                if (!isDragging) return;
                const deltaY = startY - e.clientY; // dragging up increases bottom log height
                const newHeight = Math.max(minHeight, Math.min(maxHeight, startHeight + deltaY));
                containerEl.style.setProperty('--tc-log-height', `${newHeight}px`);
            }

            function onPointerUp() {
                if (!isDragging) return;
                isDragging = false;
                document.body.style.userSelect = '';
                document.body.style.cursor = '';
                window.removeEventListener('pointermove', onPointerMove);
                window.removeEventListener('pointerup', onPointerUp);
            }

            splitterEl.addEventListener('pointerdown', onPointerDown);

            return {
                dispose: function () {
                    splitterEl.removeEventListener('pointerdown', onPointerDown);
                    window.removeEventListener('pointermove', onPointerMove);
                    window.removeEventListener('pointerup', onPointerUp);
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
        },

        formatKeyEvent: function (e) {
            if (!e || !e.key) return null;
            if (['Control', 'Shift', 'Alt', 'Meta'].includes(e.key)) {
                return null;
            }

            const parts = [];
            if (e.ctrlKey) parts.push('Ctrl');
            if (e.altKey) parts.push('Alt');

            let key = e.key;
            if (key === ' ' || key === 'Spacebar') {
                key = 'Space';
            } else if (key.length === 1) {
                if (e.shiftKey && (e.ctrlKey || e.altKey)) {
                    parts.push('Shift');
                }
                key = key.toUpperCase();
            } else {
                if (e.shiftKey) {
                    parts.push('Shift');
                }
            }

            parts.push(key);
            return parts.join('+');
        },

        initKeyBindings: function (dotNetHelper, initialBoundKeys) {
            let boundKeysSet = new Set((initialBoundKeys || []).map(k => String(k).toUpperCase()));
            window.telecommandStudio._currentBoundKeysSet = boundKeysSet;
            window.telecommandStudio._dotNetHelper = dotNetHelper;

            function onKeyDown(e) {
                // If user is typing in a form input, textarea, select or contentEditable, do not trigger remote buttons
                const target = e.target;
                if (target) {
                    const tag = target.tagName;
                    if ((tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || target.isContentEditable) &&
                        !target.classList.contains('tc-keybind-recorder')) {
                        return;
                    }
                }

                // If modifier alone, ignore
                if (['Control', 'Shift', 'Alt', 'Meta'].includes(e.key)) {
                    return;
                }

                // If recorder is active, let recorder's own handler deal with it
                if (target && target.closest && target.closest('.tc-recording')) {
                    return;
                }

                // Ignore browser auto-repeat holding
                if (e.repeat) return;

                const formattedKey = window.telecommandStudio.formatKeyEvent(e);
                if (!formattedKey) return;

                const upperKey = formattedKey.toUpperCase();

                if (boundKeysSet && boundKeysSet.has(upperKey)) {
                    // Prevent default browser actions (like Space scrolling, Arrow keys scrolling)
                    e.preventDefault();
                    e.stopPropagation();

                    try {
                        dotNetHelper.invokeMethodAsync('HandleBoundKeyPressed', formattedKey);
                    } catch (err) {
                        console.warn('[TelecommandStudio] Error in HandleBoundKeyPressed:', err);
                    }
                }
            }

            window.addEventListener('keydown', onKeyDown, true);

            return {
                setBoundKeys: function (keys) {
                    boundKeysSet = new Set((keys || []).map(k => String(k).toUpperCase()));
                    window.telecommandStudio._currentBoundKeysSet = boundKeysSet;
                },
                dispose: function () {
                    window.removeEventListener('keydown', onKeyDown, true);
                    if (window.telecommandStudio._dotNetHelper === dotNetHelper) {
                        window.telecommandStudio._dotNetHelper = null;
                        window.telecommandStudio._currentBoundKeysSet = null;
                    }
                }
            };
        },

        setBoundKeys: function (keys) {
            if (window.telecommandStudio._currentBoundKeysSet) {
                window.telecommandStudio._currentBoundKeysSet.clear();
                (keys || []).forEach(k => window.telecommandStudio._currentBoundKeysSet.add(String(k).toUpperCase()));
            }
        }
    };
})();
