// Telemetry Hub: typing {{ in a webhook's URL, body or headers offers the values it can send.
// A box takes part with data-fill; the choices are in data-fill-options on an element around it, as
// [{ name, about, more }], where "more" marks the .text and .raw forms, listed once something is typed.
(function () {
    const LIST_ID = 'th-fill-list';
    let state = null;   // { el, start, items, index }

    const isBox = el => el instanceof HTMLElement && el.matches('[data-fill]');

    /** The unfinished placeholder before the caret, or null. */
    function typed(el) {
        if (el.selectionStart !== el.selectionEnd) return null;
        const match = /\{\{\s*([^{}\n]*)$/.exec(el.value.slice(0, el.selectionStart));
        return match && { start: match.index, query: match[1].trim().toLowerCase() };
    }

    function choices(el, query) {
        let all = [];
        try { all = JSON.parse(el.closest('[data-fill-options]')?.dataset.fillOptions ?? '[]'); } catch { }
        const at = o => o.name.toLowerCase().indexOf(query);
        // What starts with the typed text goes first; otherwise the packet's own order stays
        return all.filter(o => query ? at(o) >= 0 : !o.more).sort((a, b) => (at(a) > 0) - (at(b) > 0));
    }

    /** Where a character of the box is on the screen, measured on an invisible copy of it. */
    function place(el, position) {
        const style = getComputedStyle(el), copy = document.createElement('div'), mark = document.createElement('span');
        for (const p of ['font', 'letterSpacing', 'lineHeight', 'padding', 'border', 'boxSizing', 'textIndent', 'tabSize', 'webkitTextSecurity'])
            copy.style[p] = style[p];
        const oneLine = el.tagName === 'INPUT';
        Object.assign(copy.style, {
            position: 'absolute', visibility: 'hidden', top: 0, left: 0, width: oneLine ? 'max-content' : `${el.offsetWidth}px`,
            whiteSpace: oneLine ? 'pre' : 'pre-wrap', overflowWrap: 'break-word',
        });
        copy.textContent = el.value.slice(0, position);
        mark.textContent = '{{';
        copy.append(mark);
        document.body.append(copy);
        const box = el.getBoundingClientRect();
        const x = box.left + mark.offsetLeft - el.scrollLeft, y = box.top + mark.offsetTop - el.scrollTop, height = mark.offsetHeight;
        copy.remove();
        return { x: Math.min(Math.max(x, box.left), box.right), top: y, bottom: y + height };
    }

    function close() {
        document.getElementById(LIST_ID)?.remove();
        state?.el.removeAttribute('aria-activedescendant');
        state = null;
    }

    function select(index) {
        state.index = index;
        document.getElementById(LIST_ID).childNodes.forEach((row, i) => {
            row.setAttribute('aria-selected', i === index);
            if (i === index) row.scrollIntoView({ block: 'nearest' });
        });
        state.el.setAttribute('aria-activedescendant', `${LIST_ID}-${index}`);
    }

    function update(el) {
        const now = typed(el), items = now ? choices(el, now.query) : [];
        close();
        if (items.length === 0) return;
        state = { el, start: now.start, items, index: 0 };
        const list = document.createElement('div');
        list.id = LIST_ID;
        list.className = 'th-fill-list';
        list.setAttribute('role', 'listbox');
        items.forEach((item, i) => {
            const row = document.createElement('div'), name = document.createElement('span'), about = document.createElement('span');
            row.id = `${LIST_ID}-${i}`;
            row.setAttribute('role', 'option');
            name.textContent = item.name;
            about.textContent = item.about;
            row.append(name, about);
            // Not click: the box must keep the focus and its caret
            row.addEventListener('mousedown', e => { e.preventDefault(); insert(i); });
            list.append(row);
        });
        document.body.append(list);
        const at = place(el, now.start), below = at.bottom + 4;
        list.style.left = `${Math.max(8, Math.min(at.x, innerWidth - list.offsetWidth - 8))}px`;
        list.style.top = `${below + list.offsetHeight > innerHeight - 8 && at.top > list.offsetHeight + 8 ? at.top - list.offsetHeight - 4 : below}px`;
        select(0);
    }

    function insert(index) {
        const { el, start, items } = state, text = `{{${items[index].name}}}`;
        // Inside a finished placeholder the rest of it goes too
        const rest = /^[^{}\n]*\}\}/.exec(el.value.slice(el.selectionStart));
        const end = el.selectionStart + (rest ? rest[0].length : 0);
        close();
        el.focus();
        el.setSelectionRange(start, end);
        // Keeps Ctrl+Z working, which setRangeText does not
        if (!document.execCommand('insertText', false, text)) el.setRangeText(text, start, end, 'end');
        close();
        el.dispatchEvent(new Event('change', { bubbles: true }));
    }

    document.addEventListener('input', e => { if (isBox(e.target)) update(e.target); });
    document.addEventListener('keydown', e => {
        if (!state || e.target !== state.el || e.isComposing) return;
        const count = state.items.length;
        if (e.key === 'ArrowDown') select((state.index + 1) % count);
        else if (e.key === 'ArrowUp') select((state.index + count - 1) % count);
        else if (e.key === 'Enter' || e.key === 'Tab') insert(state.index);
        else if (e.key === 'Escape') close();
        else {
            if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(e.key)) close();
            return;
        }
        e.preventDefault();
        e.stopPropagation();
    }, true);
    document.addEventListener('focusout', e => { if (state?.el === e.target) close(); });
    document.addEventListener('mousedown', e => { if (state && !e.target.closest(`#${LIST_ID}`)) close(); });
    document.addEventListener('scroll', e => { if (state && e.target.id !== LIST_ID && e.target !== state.el) close(); }, true);
    window.addEventListener('resize', close);
})();

// Dragging the watches and the devices into another order: by their .th-grab, or with the mouse by any part of one that
// has data-sort-whole. They only shift on screen; the page is told where one was dropped and puts them in that order itself.
window.telemetryHub = (function () {
    /** Calls the page's method with the id of what was moved and its new place. */
    function sortable(list, page, method) {
        const START_PX = 4;
        let drag = null;    // { row, grab, rows, spans, grid, from, to, height, step, x, y, pointer, moved }
        let dropped = false;

        const rowsOf = () => [...list.children].filter(r => r.dataset.sortId);

        async function move(row, to) {
            try { await page.invokeMethodAsync(method, row.dataset.sortId, to); } catch { }
        }

        function clear(rows) {
            for (const row of rows) {
                row.classList.remove('th-sorting', 'th-dragged');
                row.style.transform = '';
            }
        }

        async function end(drop) {
            if (!drag) return;
            const { row, rows, from, to, grab, pointer } = drag;
            drag = null;
            if (grab.hasPointerCapture(pointer)) grab.releasePointerCapture(pointer);
            // The rows stay where they were shown until the page has them in the new order
            if (drop && to !== from) await move(row, to);
            clear(rows);
        }

        function follow(e) {
            // Against the list, which may have been scrolled meanwhile
            const box = list.getBoundingClientRect(), byX = e.clientX - box.left - drag.x, by = e.clientY - box.top - drag.y;
            if (!drag.moved) {
                if (Math.hypot(byX, by) <= START_PX) return;
                drag.moved = dropped = true;
                drag.rows.forEach(r => r.classList.add(r === drag.row ? 'th-dragged' : 'th-sorting'));
            }
            if (drag.grid) followGrid(byX, by); else followList(by);
        }

        function followList(by) {
            const middle = drag.spans[drag.from].middle + by;
            const top = middle - drag.height / 2, bottom = middle + drag.height / 2;
            drag.to = drag.spans.filter((s, i) => i < drag.from ? s.middle < top : i > drag.from && s.middle < bottom).length;
            drag.rows.forEach((row, i) => {
                const shift = i === drag.from ? by : i > drag.from && i <= drag.to ? -drag.step : i < drag.from && i >= drag.to ? drag.step : 0;
                row.style.transform = shift ? `translateY(${shift}px)` : '';
            });
        }

        /** Side by side, the place is the nearest one, and the others move up into each other's places. */
        function followGrid(byX, by) {
            const { spans, from } = drag, away = s => Math.hypot(s.center - spans[from].center - byX, s.middle - spans[from].middle - by);
            const to = drag.to = spans.reduce((best, s, i) => away(s) < away(spans[best]) ? i : best, from);
            drag.rows.forEach((row, i) => {
                const at = spans[i > from && i <= to ? i - 1 : i < from && i >= to ? i + 1 : i];
                const x = i === from ? byX : at.left - spans[i].left, y = i === from ? by : at.top - spans[i].top;
                row.style.transform = x || y ? `translate(${x}px, ${y}px)` : '';
            });
        }

        list.addEventListener('pointerdown', e => {
            dropped = false;
            const row = e.target.closest('[data-sort-id]');
            const grab = e.target.closest('.th-grab') ?? (e.pointerType === 'mouse' && row?.hasAttribute('data-sort-whole') ? row : null);
            if (!grab || e.button !== 0 || drag) return;
            const rows = rowsOf(), from = rows.indexOf(row), origin = list.getBoundingClientRect();
            if (rows.length < 2) return;
            const boxes = rows.map(r => r.getBoundingClientRect());
            const gap = boxes[1].top - boxes[0].bottom;
            drag = {
                row, grab, rows, from, to: from, x: e.clientX - origin.left, y: e.clientY - origin.top, pointer: e.pointerId,
                height: boxes[from].height, step: boxes[from].height + gap, moved: false,
                grid: boxes.some(b => Math.abs(b.left - boxes[0].left) > 1),
                spans: boxes.map(b => ({
                    left: b.left - origin.left, top: b.top - origin.top,
                    center: (b.left + b.right) / 2 - origin.left, middle: (b.top + b.bottom) / 2 - origin.top,
                })),
            };
            grab.setPointerCapture(e.pointerId);
        });
        list.addEventListener('pointermove', e => { if (drag?.pointer === e.pointerId) follow(e); });
        list.addEventListener('pointerup', e => { if (drag?.pointer === e.pointerId) end(true); });
        list.addEventListener('pointercancel', () => end(false));
        // Letting go of what was dragged is also a click on it. One from the keyboard has no detail
        list.addEventListener('click', e => {
            if (dropped && e.detail) { e.preventDefault(); e.stopPropagation(); }
            dropped = false;
        }, true);
        list.addEventListener('keydown', async e => {
            if (e.key === 'Escape' && drag) { end(false); return; }
            const row = e.target.closest('[data-sort-id]'), whole = e.target === row && row.hasAttribute('data-sort-whole');
            const by = { ArrowUp: -1, ArrowDown: 1, ...(whole && { ArrowLeft: -1, ArrowRight: 1 }) }[e.key];
            if (!(whole ? e.shiftKey : e.target.closest('.th-grab')) || !by || drag) return;
            e.preventDefault();
            const rows = rowsOf(), to = rows.indexOf(row) + by, focused = e.target;
            if (to < 0 || to >= rows.length) return;
            await move(row, to);
            focused.focus();   // lost when the row is moved
        });
    }

    // The timeline: resting on a mark or a shaded stretch says what it is; a click on a mark, or a drag, narrows the log
    function timeline(body, page, slots) {
        const NEAR_PX = 6;
        let start = null;   // { slot, x, track, pointer }
        const tip = document.createElement('div');
        tip.className = 'th-tl-tip';
        tip.setAttribute('role', 'tooltip');

        const list = (track, name) => { try { return JSON.parse(track.dataset[name]); } catch { return []; } };
        const hide = () => tip.remove();

        function slotAt(track, x) {
            const box = track.getBoundingClientRect();
            return Math.max(0, Math.min(slots - 0.001, (x - box.left) / box.width * slots));
        }

        /** The mark under the pointer, or the nearest one a little beside it. */
        function markAt(track, x) {
            const at = slotAt(track, x), reach = Math.max(0.5, NEAR_PX * slots / track.getBoundingClientRect().width);
            let best = null, distance = reach;
            for (const mark of list(track, 'marks')) {
                const away = Math.abs(mark[0] + 0.5 - at);
                if (away <= distance) { best = mark; distance = away; }
            }
            return best;
        }

        function show(track, x) {
            const at = slotAt(track, x), mark = markAt(track, x), gap = mark ? null : list(track, 'gaps').find(g => at >= g[0] && at <= g[1]);
            if (!mark && !gap) { hide(); return; }
            const [lines, heading] = mark ? mark.slice(1) : gap.slice(2);
            const name = document.createElement('strong'), box = track.getBoundingClientRect();
            name.textContent = heading ?? track.parentElement.querySelector('.th-tl-name').textContent;
            tip.replaceChildren(name, ...lines.map(([text, color]) => {
                const line = document.createElement('div');
                if (color) {
                    const swatch = document.createElement('span');
                    swatch.className = 'th-tl-swatch';
                    swatch.style.background = color;
                    line.append(swatch);
                }
                line.append(text);
                return line;
            }));
            if (!tip.isConnected) document.body.append(tip);
            const left = mark ? box.left + (mark[0] + 0.5) / slots * box.width : x;
            tip.style.left = `${Math.max(8, Math.min(left - tip.offsetWidth / 2, innerWidth - tip.offsetWidth - 8))}px`;
            tip.style.top = `${box.top - tip.offsetHeight - 6}px`;
        }

        const span = x => {
            const a = Math.floor(start.slot), b = Math.floor(slotAt(start.track, x));
            return [Math.min(a, b), Math.max(a, b) + 1];
        };
        const shade = () => body.querySelector('.th-tl-drag');
        function stop() {
            start = null;
            shade().style.display = '';
        }

        body.addEventListener('pointerdown', e => {
            const track = e.target.closest('.th-tl-track');
            if (!track || e.button !== 0) return;
            start = { slot: slotAt(track, e.clientX), x: e.clientX, track, pointer: e.pointerId, dragged: false };
            show(track, e.clientX);
        });
        body.addEventListener('pointermove', e => {
            if (start?.pointer === e.pointerId && (start.dragged || Math.abs(e.clientX - start.x) > 4)) {
                if (!start.dragged) { start.dragged = true; body.setPointerCapture(e.pointerId); }
                hide();
                const [from, to] = span(e.clientX);
                Object.assign(shade().style, { display: 'block', left: `${100 * from / slots}%`, width: `${100 * (to - from) / slots}%` });
                return;
            }
            const track = e.target.closest('.th-tl-track');
            if (track) show(track, e.clientX); else hide();
        });
        body.addEventListener('pointerup', e => {
            if (start?.pointer !== e.pointerId) return;
            const mark = start.dragged ? null : markAt(start.track, e.clientX);
            // A click beside every mark shows the whole time again
            const [from, to] = start.dragged ? span(e.clientX) : mark ? [mark[0], mark[0] + 1] : [0, 0];
            stop();
            page.invokeMethodAsync('Pick', from, to).catch(() => { });
        });
        body.addEventListener('pointercancel', stop);
        body.addEventListener('pointerleave', hide);
        body.addEventListener('scroll', hide);
        // The page may be left with the pointer still on a mark
        new MutationObserver((_, seen) => { if (!body.isConnected) { hide(); seen.disconnect(); } }).observe(document.body, { childList: true, subtree: true });
    }

    /** Opens a page beside this one. By way of a link, so that appWindow.js makes it a window of its own there. */
    function openWindow(url) {
        const link = Object.assign(document.createElement('a'), { href: url, target: '_blank', rel: 'noopener' });
        document.body.append(link);
        link.click();
        link.remove();
    }

    return { sortable, timeline, openWindow };
})();
