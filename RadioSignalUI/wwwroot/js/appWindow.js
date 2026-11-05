// App-window mode: when the UI runs in a chromeless window (chrome --app=...), Chrome opens target="_blank"
// links as tabs in the regular browser. Intercept those clicks and open a popup window instead, so every
// page stays in its own app-style window. Enabled only when the server renders <html data-app-window="true">.
(function () {
    if (document.documentElement.dataset.appWindow !== "true") return;

    document.addEventListener("click", function (e) {
        // Leave modified / non-primary clicks alone (ctrl/shift/middle-click keep normal browser behavior).
        if (e.defaultPrevented || e.button !== 0 || e.ctrlKey || e.shiftKey || e.metaKey || e.altKey) return;

        const a = e.target instanceof Element ? e.target.closest("a[target='_blank'][href]") : null;
        if (!a) return;

        const url = new URL(a.href, document.baseURI);
        if (url.origin !== location.origin) return; // external links still go to the real browser

        e.preventDefault();

        // Match the current window's size, nudged so the new window doesn't sit exactly on top.
        const w = Math.max(800, window.outerWidth);
        const h = Math.max(600, window.outerHeight);
        const left = (window.screenX || 0) + 32;
        const top = (window.screenY || 0) + 32;
        const features = `popup,width=${w},height=${h},left=${left},top=${top}`;

        window.open(url.href, "_blank", features);
    }, true); // capture phase, ahead of Blazor's navigation interception
})();
