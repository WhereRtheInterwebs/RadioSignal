// The Frequency Directory card, opened the same way everywhere a frequency is shown:
//  • rest the pointer on a frequency badge (any element with data-freq-mhz) for a moment, or
//  • right-click the badge (opens it pinned, until closed), or
//  • a page's own menu calls freqCard.open(...).
// A hover card stays while the pointer is on the badge or the card, and goes when it leaves both. A pinned card
// stays until its close button, Escape or a click elsewhere. Badges inside something with its own right-click menu
// set data-freq-ctx="off" so that menu still opens (it offers the card itself).
// Badge attributes: data-freq-mhz (required), data-freq-bw (kHz), data-freq-call (e.g. RDS call letters),
// data-freq-label (what the page calls it, e.g. a station name).
(function () {
    const HOVER_MS = 650;   // rest this long before a hover opens the card
    const LEAVE_MS = 250;   // grace to move from the badge onto the card
    const STILL_PX = 8;     // moving further than this restarts the rest

    let host = null;        // DotNetObjectReference of the card host
    let open = null;        // { key, pinned }
    let hoverTimer = 0, leaveTimer = 0;
    let hoverKey = null, hoverStart = null;

    const card = () => document.getElementById('freq-card');

    function read(el) {
        const mhz = parseFloat(el.dataset.freqMhz);
        if (!isFinite(mhz) || mhz <= 0) return null;
        const bw = parseFloat(el.dataset.freqBw);
        return {
            mhz,
            bw: isFinite(bw) && bw > 0 ? bw : 12.5,
            call: el.dataset.freqCall || null,
            label: el.dataset.freqLabel || null,
        };
    }

    function anchorOf(el) {
        const r = el.getBoundingClientRect();
        return { x: r.left, y: r.bottom + 4, top: r.top };
    }

    function show(info, at, pinned, key) {
        clearTimeout(hoverTimer);
        clearTimeout(leaveTimer);
        if (!host) return;
        open = { key, pinned };
        host.invokeMethodAsync('Open', info.mhz, info.bw, info.call, info.label, at.x, at.y, at.top ?? at.y, pinned).catch(() => { });
    }

    function close() {
        clearTimeout(hoverTimer);
        clearTimeout(leaveTimer);
        if (!open) return;
        open = null;
        if (host) host.invokeMethodAsync('Close').catch(() => { });
    }

    function scheduleClose() {
        clearTimeout(leaveTimer);
        if (!open || open.pinned) return;
        leaveTimer = setTimeout(close, LEAVE_MS);
    }

    // ---- hover intent, shared by DOM badges and canvas-drawn ones (chart markers) ----

    // anchor: where the card goes; pointer: where the rest is measured (moving restarts it)
    function hover(key, info, anchor, pointer) {
        if (open && open.pinned) return;            // a pinned card stays put
        if (open && open.key === key) { clearTimeout(leaveTimer); return; }
        if (hoverKey === key && hoverStart && Math.hypot(pointer.x - hoverStart.x, pointer.y - hoverStart.y) <= STILL_PX) return;
        clearTimeout(hoverTimer);
        hoverKey = key;
        hoverStart = { x: pointer.x, y: pointer.y };
        hoverTimer = setTimeout(() => { hoverKey = null; show(info, anchor, false, key); }, HOVER_MS);
    }

    function unhover(key) {
        if (hoverKey === key || key == null) { clearTimeout(hoverTimer); hoverKey = null; }
        if (open && (open.key === key || key == null)) scheduleClose();
    }

    let badge = null;

    document.addEventListener('pointermove', (e) => {
        if (e.pointerType === 'touch' || e.buttons) return;
        const c = card();
        if (c && c.contains(e.target)) { clearTimeout(leaveTimer); return; }
        const el = e.target.closest ? e.target.closest('[data-freq-mhz]') : null;
        // Compared by key, not element: pages re-render rows many times a second, replacing the elements
        const key = el ? badgeKey(el) : null;
        if (key !== badge) {
            if (badge) unhover(badge);
            badge = key;
        }
        if (!el) {
            // Off every badge and off the card (a canvas marker's own hover call keeps its card)
            if (open && !open.pinned) scheduleClose();
            return;
        }
        const info = read(el);
        if (info)
            hover(badgeKey(el), info, anchorOf(el), { x: e.clientX, y: e.clientY });
    }, true);

    // A stable key for a badge across re-renders: the frequency only (an RDS name in the label can change every second)
    function badgeKey(el) {
        return `el:${el.dataset.freqMhz}`;
    }

    document.addEventListener('contextmenu', (e) => {
        const el = e.target.closest ? e.target.closest('[data-freq-mhz]') : null;
        if (!el || el.closest('[data-freq-ctx="off"]')) return;
        const info = read(el);
        if (!info) return;
        e.preventDefault();
        e.stopPropagation();
        show(info, anchorOf(el), true, badgeKey(el));
    }, true);

    document.addEventListener('pointerdown', (e) => {
        if (!open) return;
        const c = card();
        if (c && c.contains(e.target)) return;
        if (e.button === 2) return; // a right-click elsewhere opens its own thing; contextmenu decides
        close();
    }, true);

    document.addEventListener('keydown', (e) => { if (e.key === 'Escape' && open) close(); }, true);
    window.addEventListener('blur', () => { clearTimeout(hoverTimer); hoverKey = null; });

    window.freqCard = {
        /** Called once by the card host. */
        init(dotNet) { host = dotNet; },
        dispose(dotNet) { if (host === dotNet) { host = null; open = null; } },

        /** Opens the card now, pinned (for menus): freqCard.open(433.92, 12.5, clientX, clientY, { label }). */
        open(mhz, bwKHz, x, y, opts) {
            opts = opts || {};
            show({ mhz, bw: bwKHz || 12.5, call: opts.call || null, label: opts.label || null },
                { x, y, top: y }, opts.pinned !== false, opts.key || `menu:${mhz}`);
        },

        /** Hover intent for things drawn on a canvas: call on every move over it, and unhover when off it. */
        hover(key, mhz, bwKHz, x, y, opts) {
            opts = opts || {};
            hover(key, { mhz, bw: bwKHz || 12.5, call: opts.call || null, label: opts.label || null },
                { x, y: y + 12, top: y - 12 }, { x: opts.px ?? x, y: opts.py ?? y });
        },
        unhover(key) { unhover(key); },

        close,

        /** The host rendered the card: keep it on screen, flipping above the badge when there's no room below. */
        place(x, y, top) {
            const c = card();
            if (!c) return;
            c.style.maxHeight = '';
            const w = c.offsetWidth, h = c.offsetHeight;
            const left = Math.min(x, window.innerWidth - w - 8);
            // Below the badge if it fits, else above; if neither, the roomier side, shortened (the list scrolls),
            // so the card never covers the badge it is about
            const below = window.innerHeight - 8 - y;
            const above = top - 4 - 8;
            let t;
            if (h <= below) t = y;
            else if (h <= above) t = top - 4 - h;
            else if (below >= above) { c.style.maxHeight = `${Math.max(120, below)}px`; t = y; }
            else { c.style.maxHeight = `${Math.max(120, above)}px`; t = top - 4 - c.offsetHeight; }
            c.style.left = `${Math.max(8, left)}px`;
            c.style.top = `${Math.max(8, t)}px`;
            c.style.visibility = 'visible';
        },

        /** The pointer left the card: a hover card goes after the grace period. */
        cardLeft() { scheduleClose(); },
        cardEntered() { clearTimeout(leaveTimer); },
        /** The card was pinned from its own button. */
        pinned() { if (open) open.pinned = true; },
    };
})();
