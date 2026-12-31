// Opens and closes the "Signal lost" dialog (Components/Layout/ReconnectModal.razor). Blazor does the reconnecting
// and reports each step through the components-reconnect-state-changed event.
(function () {
    const modal = document.getElementById("components-reconnect-modal");
    if (!modal) return;

    // How long "Signal locked" stays up once the connection is back
    const LOCKED_MS = 900;
    let closeTimer = 0;

    function open() {
        clearTimeout(closeTimer);
        modal.classList.remove("sl-locked");
        if (!modal.open) modal.showModal();
    }

    function closeLocked() {
        document.removeEventListener("visibilitychange", retryWhenVisible);
        if (!modal.open) return;
        clearTimeout(closeTimer);
        modal.classList.add("sl-locked");
        closeTimer = setTimeout(() => {
            modal.close();
            modal.classList.remove("sl-locked");
        }, LOCKED_MS);
    }

    async function retry() {
        document.removeEventListener("visibilitychange", retryWhenVisible);
        try {
            // false: the server answered but no longer has this session
            if (!await Blazor.reconnect() && !await Blazor.resumeCircuit()) location.reload();
        } catch {
            // Still unreachable: try again when the user comes back to this tab
            document.addEventListener("visibilitychange", retryWhenVisible);
        }
    }

    async function resume() {
        try {
            if (!await Blazor.resumeCircuit()) location.reload();
        } catch {
            modal.classList.replace("components-reconnect-paused", "components-reconnect-resume-failed");
        }
    }

    function retryWhenVisible() {
        if (document.visibilityState === "visible") retry();
    }

    modal.addEventListener("components-reconnect-state-changed", e => {
        switch (e.detail.state) {
            case "hide":
                closeLocked();
                break;
            case "rejected":
                location.reload();
                break;
            case "failed":
                open();
                document.addEventListener("visibilitychange", retryWhenVisible);
                break;
            default:
                open();
        }
    });

    // Esc would leave a dead page that looks alive. Chrome closes on a second Esc even when "cancel" is prevented.
    modal.addEventListener("cancel", e => e.preventDefault());
    modal.addEventListener("keydown", e => { if (e.key === "Escape") e.preventDefault(); });

    document.getElementById("signal-lost-retry").addEventListener("click", retry);
    document.getElementById("signal-lost-resume").addEventListener("click", resume);
    document.getElementById("signal-lost-reload").addEventListener("click", () => location.reload());
})();
