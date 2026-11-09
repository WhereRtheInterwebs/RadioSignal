// Capture Vault: Up/Down arrow keys move the file selection.
window.captureVault = {
    attachKeys: function (dotNetRef) {
        function onKeyDown(e) {
            if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;
            if (e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;
            const t = e.target;
            // Leave arrows alone while typing, in the sort menu, or with a dialog open
            if (t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName))) return;
            if (document.querySelector('.cv-modal')) return;
            e.preventDefault();
            dotNetRef.invokeMethodAsync('MoveSelection', e.key === 'ArrowUp' ? -1 : 1);
        }
        document.addEventListener('keydown', onKeyDown);
        return {
            dispose: function () { document.removeEventListener('keydown', onKeyDown); }
        };
    },

    scrollSelectedIntoView: function () {
        const row = document.querySelector('.cv-table tbody tr.selected');
        if (row) row.scrollIntoView({ block: 'nearest' });
    }
};
