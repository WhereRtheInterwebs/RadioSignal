// Capture Vault keyboard shortcuts: Up/Down arrow keys move the file selection,
// Delete deletes the selected capture and F2 renames it (same as the Delete / Rename buttons),
// Escape dismisses an open dialog or the row context menu.
window.captureVault = {
    attachKeys: function (dotNetRef) {
        function isTyping(t) {
            return t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName));
        }

        function onKeyDown(e) {
            // Ctrl+A selects every listed capture (not while typing, or with a dialog or menu open)
            if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && (e.key === 'a' || e.key === 'A')) {
                if (isTyping(e.target) || document.querySelector('.cv-modal, .cv-ctx-menu')) return;
                if (!document.querySelector('.cv-table')) return;
                e.preventDefault();
                dotNetRef.invokeMethodAsync('SelectAll');
                return;
            }

            if (e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;

            if (e.key === 'Escape') {
                if (document.querySelector('.cv-modal, .cv-ctx-menu')) {
                    e.preventDefault();
                    dotNetRef.invokeMethodAsync('DismissOverlay');
                }
                return;
            }

            // Enter confirms an open confirm dialog (Delete, Restore, Discard), unless one of the dialog's own
            // buttons has focus: then the browser clicks that button, so Enter on Cancel still cancels.
            // A focused button behind the dialog (the Delete button just clicked) must not be clicked again.
            if (e.key === 'Enter') {
                if (e.repeat) return;
                if (e.target && e.target.tagName === 'BUTTON' && e.target.closest('.cv-modal')) return;
                if (document.querySelector('.cv-confirm-modal') && !document.querySelector('.cv-ctx-menu')) {
                    e.preventDefault();
                    dotNetRef.invokeMethodAsync('ConfirmOverlay');
                }
                return;
            }

            const isArrow = e.key === 'ArrowUp' || e.key === 'ArrowDown';
            const isShortcut = e.key === 'Delete' || e.key === 'F2';
            if (!isArrow && !isShortcut) return;
            const t = e.target;
            // Leave keys alone while typing, in the sort menu, or with a dialog or the context menu open
            if (isTyping(t)) return;
            if (document.querySelector('.cv-modal, .cv-ctx-menu')) return;
            e.preventDefault();
            if (isArrow)
                dotNetRef.invokeMethodAsync('MoveSelection', e.key === 'ArrowUp' ? -1 : 1);
            else
                dotNetRef.invokeMethodAsync('RunShortcut', e.key);
        }
        // Shift+click selects a range of rows; stop the browser also selecting the text in between
        function onMouseDown(e) {
            if (e.shiftKey && e.button === 0 && e.target.closest && e.target.closest('.cv-table tbody tr'))
                e.preventDefault();
        }

        document.addEventListener('keydown', onKeyDown);
        document.addEventListener('mousedown', onMouseDown);
        return {
            dispose: function () {
                document.removeEventListener('keydown', onKeyDown);
                document.removeEventListener('mousedown', onMouseDown);
            }
        };
    },

    // Focuses the rename box with its text selected, so typing replaces the whole name
    selectRenameText: function () {
        const input = document.querySelector('.cv-modal-input');
        if (!input) return;
        input.focus();
        input.select();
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
