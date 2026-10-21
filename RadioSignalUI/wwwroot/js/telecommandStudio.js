(function () {
    window.telecommandStudio = {
        initLeftSplitter: function (splitterEl, containerEl, defaultWidth = 280, minWidth = 200, maxWidth = 550) {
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

        initRightSplitter: function (splitterEl, containerEl, defaultWidth = 340, minWidth = 260, maxWidth = 600) {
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
        }
    };
})();
