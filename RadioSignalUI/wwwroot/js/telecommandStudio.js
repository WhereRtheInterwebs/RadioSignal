(function () {
    window.telecommandStudio = {
        initLeftSplitter: function (splitterEl, containerEl, defaultWidth = 382, minWidth = 382, maxWidth = 600) {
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
        },

        normalizeKeyToken: function (rawKey) {
            if (!rawKey) return '';
            const key = String(rawKey).trim();
            if (['Control', 'Shift', 'Alt', 'Meta'].includes(key)) {
                return '';
            }
            if (key === ' ' || key === 'Spacebar' || key.toLowerCase() === 'space') {
                return 'Space';
            }
            if (key === 'ArrowUp' || key.toLowerCase() === 'up' || key === '↑') {
                return 'ArrowUp';
            }
            if (key === 'ArrowDown' || key.toLowerCase() === 'down' || key === '↓') {
                return 'ArrowDown';
            }
            if (key === 'ArrowLeft' || key.toLowerCase() === 'left' || key === '←') {
                return 'ArrowLeft';
            }
            if (key === 'ArrowRight' || key.toLowerCase() === 'right' || key === '→') {
                return 'ArrowRight';
            }
            if (key.toLowerCase() === 'enter' || key.toLowerCase() === 'return') {
                return 'Enter';
            }
            if (key.toLowerCase() === 'escape' || key.toLowerCase() === 'esc') {
                return 'Escape';
            }
            if (key.toLowerCase() === 'tab') {
                return 'Tab';
            }
            if (key.length === 1) {
                return key.toUpperCase();
            }
            return key.charAt(0).toUpperCase() + key.slice(1);
        },

        canonicalizeChord: function (chordStrOrTokens, ctrl, alt, shift) {
            let tokens = [];
            let hasCtrl = !!ctrl;
            let hasAlt = !!alt;
            let hasShift = !!shift;

            if (typeof chordStrOrTokens === 'string') {
                const parts = chordStrOrTokens.split('+');
                for (const p of parts) {
                    const trimmed = p.trim();
                    if (/^(ctrl|control)$/i.test(trimmed)) hasCtrl = true;
                    else if (/^alt$/i.test(trimmed)) hasAlt = true;
                    else if (/^shift$/i.test(trimmed)) hasShift = true;
                    else {
                        const norm = window.telecommandStudio.normalizeKeyToken(trimmed);
                        if (norm) tokens.push(norm);
                    }
                }
            } else if (Array.isArray(chordStrOrTokens) || (chordStrOrTokens instanceof Set)) {
                for (const t of chordStrOrTokens) {
                    const norm = window.telecommandStudio.normalizeKeyToken(t);
                    if (norm) tokens.push(norm);
                }
            }

            const uniqueSortedKeys = Array.from(new Set(tokens.map(k => k.toUpperCase()))).sort();
            const finalParts = [];
            if (hasCtrl) finalParts.push('Ctrl');
            if (hasAlt) finalParts.push('Alt');
            if (hasShift) finalParts.push('Shift');
            finalParts.push(...uniqueSortedKeys);

            return finalParts.join('+').toUpperCase();
        },

        parseBoundChordList: function (chordList) {
            const list = [];
            if (!chordList || !Array.isArray(chordList)) return list;

            for (const item of chordList) {
                if (!item) continue;
                const raw = String(item).trim();
                if (!raw) continue;

                const parts = raw.split('+');
                let hasCtrl = false, hasAlt = false, hasShift = false;
                const nonModifiers = new Set();

                for (const p of parts) {
                    const trimmed = p.trim();
                    if (/^(ctrl|control)$/i.test(trimmed)) hasCtrl = true;
                    else if (/^alt$/i.test(trimmed)) hasAlt = true;
                    else if (/^shift$/i.test(trimmed)) hasShift = true;
                    else {
                        const norm = window.telecommandStudio.normalizeKeyToken(trimmed);
                        if (norm) nonModifiers.add(norm.toUpperCase());
                    }
                }

                const canonical = window.telecommandStudio.canonicalizeChord(Array.from(nonModifiers), hasCtrl, hasAlt, hasShift);
                list.push({
                    raw: raw,
                    canonical: canonical,
                    hasCtrl: hasCtrl,
                    hasAlt: hasAlt,
                    hasShift: hasShift,
                    keySet: nonModifiers,
                    totalCount: (hasCtrl ? 1 : 0) + (hasAlt ? 1 : 0) + (hasShift ? 1 : 0) + nonModifiers.size
                });
            }
            return list;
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
            let parsedChords = window.telecommandStudio.parseBoundChordList(initialBoundKeys);
            window.telecommandStudio._parsedChords = parsedChords;
            window.telecommandStudio._dotNetHelper = dotNetHelper;

            // Track keys currently physically depressed
            const activeHeldKeys = new Set();
            let pendingChordTimer = null;
            let pendingChordToFire = null;
            let lastTriggeredCanonical = null;
            const CHORD_GRACE_MS = 70; // 70ms grace window to disambiguate multi-key chords (e.g., W vs W+D)

            function isPrefixOfAnyChord(currentKeys, ctrl, alt, shift) {
                const currentCount = (ctrl ? 1 : 0) + (alt ? 1 : 0) + (shift ? 1 : 0) + currentKeys.size;
                for (const chord of parsedChords) {
                    if (chord.totalCount <= currentCount) continue;
                    // If target chord requires modifier, current state must match
                    if (chord.hasCtrl && !ctrl) continue;
                    if (chord.hasAlt && !alt) continue;
                    if (chord.hasShift && !shift) continue;

                    let allPresent = true;
                    for (const k of currentKeys) {
                        if (!chord.keySet.has(k)) {
                            allPresent = false;
                            break;
                        }
                    }
                    if (allPresent) return true;
                }
                return false;
            }

            function releaseCurrentChord() {
                if (lastTriggeredCanonical) {
                    try {
                        dotNetHelper.invokeMethodAsync('HandleBoundKeyReleased', lastTriggeredCanonical);
                    } catch (err) {
                        console.warn('[TelecommandStudio] Error in HandleBoundKeyReleased:', err);
                    }
                    lastTriggeredCanonical = null;
                }
            }

            function triggerChord(chord) {
                if (!chord) return;
                if (lastTriggeredCanonical !== chord.canonical) {
                    releaseCurrentChord();
                    try {
                        dotNetHelper.invokeMethodAsync('HandleBoundKeyPressed', chord.raw);
                        lastTriggeredCanonical = chord.canonical;
                    } catch (err) {
                        console.warn('[TelecommandStudio] Error in HandleBoundKeyPressed:', err);
                    }
                }
            }

            function findExactMatch(currentKeys, ctrl, alt, shift) {
                const canonical = window.telecommandStudio.canonicalizeChord(Array.from(currentKeys), ctrl, alt, shift);
                return parsedChords.find(c => c.canonical === canonical);
            }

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

                // If recorder is active, let recorder's own handler deal with it
                if (target && target.closest && target.closest('.tc-recording')) {
                    return;
                }

                const isModifier = ['Control', 'Shift', 'Alt', 'Meta'].includes(e.key);
                if (isModifier) {
                    if (activeHeldKeys.size === 0) {
                        return;
                    }
                } else {
                    const token = window.telecommandStudio.normalizeKeyToken(e.key);
                    if (!token) return;

                    const upperToken = token.toUpperCase();
                    // If browser repeating key, do not trigger again if already held
                    if (e.repeat && activeHeldKeys.has(upperToken)) {
                        return;
                    }

                    activeHeldKeys.add(upperToken);
                }

                const ctrl = !!e.ctrlKey;
                const alt = !!e.altKey;
                const shift = !!e.shiftKey;

                const match = findExactMatch(activeHeldKeys, ctrl, alt, shift);
                const isPrefix = isPrefixOfAnyChord(activeHeldKeys, ctrl, alt, shift);

                if (match) {
                    e.preventDefault();
                    e.stopPropagation();

                    if (isPrefix) {
                        // There exists a larger combination that includes this chord (e.g. W pressed, but W+D exists)
                        if (pendingChordTimer) {
                            clearTimeout(pendingChordTimer);
                            pendingChordTimer = null;
                        }
                        pendingChordToFire = match;
                        pendingChordTimer = setTimeout(() => {
                            if (pendingChordToFire) {
                                triggerChord(pendingChordToFire);
                            }
                            pendingChordTimer = null;
                            pendingChordToFire = null;
                        }, CHORD_GRACE_MS);
                    } else {
                        // Exact match and NOT a subset of any larger chord (e.g. W+D, or Space alone)
                        if (pendingChordTimer) {
                            clearTimeout(pendingChordTimer);
                            pendingChordTimer = null;
                            pendingChordToFire = null;
                        }

                        triggerChord(match);
                    }
                } else if (isPrefix) {
                    // Not a match alone, but part of a larger chord being pressed (e.g. user pressed W on way to W+D)
                    e.preventDefault();
                    e.stopPropagation();
                }
            }

            function onKeyUp(e) {
                const isModifier = ['Control', 'Shift', 'Alt', 'Meta'].includes(e.key);
                if (!isModifier) {
                    const token = window.telecommandStudio.normalizeKeyToken(e.key);
                    if (token) {
                        activeHeldKeys.delete(token.toUpperCase());
                    }
                }

                // If all non-modifier keys released:
                if (activeHeldKeys.size === 0) {
                    // If a chord was pending (quick tap of a prefix key), fire it immediately!
                    if (pendingChordTimer && pendingChordToFire) {
                        clearTimeout(pendingChordTimer);
                        pendingChordTimer = null;
                        triggerChord(pendingChordToFire);
                        pendingChordToFire = null;
                    }

                    // If a hold-to-stream or chord was active, notify key release
                    releaseCurrentChord();
                } else {
                    // Some keys are still physically held down (e.g. user released 'a' from 'w+a', still holding 'w')
                    if (pendingChordTimer) {
                        clearTimeout(pendingChordTimer);
                        pendingChordTimer = null;
                        pendingChordToFire = null;
                    }

                    const ctrl = !!e.ctrlKey;
                    const alt = !!e.altKey;
                    const shift = !!e.shiftKey;

                    const match = findExactMatch(activeHeldKeys, ctrl, alt, shift);
                    if (match) {
                        // Switch active button to remaining match (e.g. 'w')
                        triggerChord(match);
                    } else {
                        // Remaining keys held do not form any bound chord/key; release active chord
                        releaseCurrentChord();
                    }
                }
            }

            function onBlur() {
                releaseCurrentChord();
                activeHeldKeys.clear();
                if (pendingChordTimer) {
                    clearTimeout(pendingChordTimer);
                    pendingChordTimer = null;
                }
                pendingChordToFire = null;
            }

            window.addEventListener('keydown', onKeyDown, true);
            window.addEventListener('keyup', onKeyUp, true);
            window.addEventListener('blur', onBlur, true);

            return {
                setBoundKeys: function (keys) {
                    parsedChords = window.telecommandStudio.parseBoundChordList(keys);
                    window.telecommandStudio._parsedChords = parsedChords;
                },
                dispose: function () {
                    window.removeEventListener('keydown', onKeyDown, true);
                    window.removeEventListener('keyup', onKeyUp, true);
                    window.removeEventListener('blur', onBlur, true);
                    if (pendingChordTimer) {
                        clearTimeout(pendingChordTimer);
                        pendingChordTimer = null;
                    }
                    activeHeldKeys.clear();
                    if (window.telecommandStudio._dotNetHelper === dotNetHelper) {
                        window.telecommandStudio._dotNetHelper = null;
                        window.telecommandStudio._parsedChords = null;
                    }
                }
            };
        },

        setBoundKeys: function (keys) {
            window.telecommandStudio._parsedChords = window.telecommandStudio.parseBoundChordList(keys);
        },

        initDraggableWindow: function (windowEl, headerEl) {
            if (!windowEl || !headerEl) return null;

            let isDragging = false;
            let startX = 0, startY = 0;
            let initLeft = 0, initTop = 0;

            function onPointerDown(e) {
                if (e.button !== 0) return;
                if (e.target && e.target.closest && e.target.closest('button')) return;

                isDragging = true;
                startX = e.clientX;
                startY = e.clientY;
                const rect = windowEl.getBoundingClientRect();
                initLeft = rect.left;
                initTop = rect.top;

                try {
                    headerEl.setPointerCapture(e.pointerId);
                } catch (err) {}
                e.preventDefault();
            }

            function onPointerMove(e) {
                if (!isDragging) return;
                const dx = e.clientX - startX;
                const dy = e.clientY - startY;

                const maxLeft = Math.max(10, window.innerWidth - 80);
                const maxTop = Math.max(10, window.innerHeight - 60);

                const newLeft = Math.min(Math.max(10, initLeft + dx), maxLeft);
                const newTop = Math.min(Math.max(10, initTop + dy), maxTop);

                windowEl.style.left = newLeft + 'px';
                windowEl.style.top = newTop + 'px';
            }

            function onPointerUp(e) {
                if (isDragging) {
                    isDragging = false;
                    try {
                        headerEl.releasePointerCapture(e.pointerId);
                    } catch (err) {}
                }
            }

            headerEl.addEventListener('pointerdown', onPointerDown);
            headerEl.addEventListener('pointermove', onPointerMove);
            headerEl.addEventListener('pointerup', onPointerUp);
            headerEl.addEventListener('pointercancel', onPointerUp);

            return {
                dispose: function () {
                    headerEl.removeEventListener('pointerdown', onPointerDown);
                    headerEl.removeEventListener('pointermove', onPointerMove);
                    headerEl.removeEventListener('pointerup', onPointerUp);
                    headerEl.removeEventListener('pointercancel', onPointerUp);
                }
            };
        },
        setUnsavedChanges: function (hasUnsaved) {
            window._tcHasUnsavedChanges = !!hasUnsaved;
            if (!window._tcBeforeUnloadRegistered) {
                window._tcBeforeUnloadRegistered = true;
                window.addEventListener('beforeunload', function (e) {
                    if (window._tcHasUnsavedChanges) {
                        e.preventDefault();
                        e.returnValue = '';
                        return '';
                    }
                });
            }
        },
        toggleFullscreen: function (element) {
            const target = element || document.documentElement;
            if (!document.fullscreenElement) {
                if (target.requestFullscreen) {
                    target.requestFullscreen().catch(function () {});
                    return true;
                }
            } else {
                if (document.exitFullscreen) {
                    document.exitFullscreen().catch(function () {});
                    return false;
                }
            }
            return false;
        }
    };
})();
