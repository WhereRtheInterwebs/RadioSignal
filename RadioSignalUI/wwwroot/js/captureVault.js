// Capture Vault keyboard shortcuts: Up/Down arrow keys move the file selection,
// Delete deletes the selected capture and F2 renames it (same as the Delete / Rename buttons),
// Escape dismisses an open dialog or the row context menu.
window.captureVault = {
    attachKeys: function (dotNetRef) {
        function onKeyDown(e) {
            if (e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;

            if (e.key === 'Escape') {
                if (document.querySelector('.cv-modal, .cv-ctx-menu')) {
                    e.preventDefault();
                    dotNetRef.invokeMethodAsync('DismissOverlay');
                }
                return;
            }

            const isArrow = e.key === 'ArrowUp' || e.key === 'ArrowDown';
            const isShortcut = e.key === 'Delete' || e.key === 'F2';
            if (!isArrow && !isShortcut) return;
            const t = e.target;
            // Leave keys alone while typing, in the sort menu, or with a dialog or the context menu open
            if (t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName))) return;
            if (document.querySelector('.cv-modal, .cv-ctx-menu')) return;
            e.preventDefault();
            if (isArrow)
                dotNetRef.invokeMethodAsync('MoveSelection', e.key === 'ArrowUp' ? -1 : 1);
            else
                dotNetRef.invokeMethodAsync('RunShortcut', e.key);
        }
        document.addEventListener('keydown', onKeyDown);
        return {
            dispose: function () { document.removeEventListener('keydown', onKeyDown); }
        };
    },

    scrollSelectedIntoView: function () {
        const row = document.querySelector('.cv-table tbody tr.selected');
        if (row) row.scrollIntoView({ block: 'nearest' });
    },

    // Keeps the context menu inside the window when opened near the right or bottom edge
    fitContextMenu: function () {
        const menu = document.querySelector('.cv-ctx-menu');
        if (!menu) return;
        const r = menu.getBoundingClientRect();
        const pad = 6;
        if (r.right > window.innerWidth - pad)
            menu.style.left = Math.max(pad, window.innerWidth - r.width - pad) + 'px';
        if (r.bottom > window.innerHeight - pad)
            menu.style.top = Math.max(pad, window.innerHeight - r.height - pad) + 'px';
        menu.style.visibility = 'visible';
    }
};
