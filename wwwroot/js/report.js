// @ts-check

"use strict";

(() => {
    const form = document.getElementById("report-form");
    const elapsedEl = document.getElementById("report-elapsed");

    if (form instanceof HTMLFormElement) {
        const button = form.querySelector("button[type=submit]");

        // The POST returns quickly, then the report page waits on the server, so show the spinner meanwhile
        form.addEventListener("submit", () => {
            button?.setAttribute("aria-busy", "true");
            // Deferred so disabling the button can't cancel the submission
            setTimeout(() => button?.setAttribute("disabled", ""));
        });

        // Going back restores the page from the bfcache with the button still busy
        window.addEventListener("pageshow", (e) => {
            if (e.persisted && !elapsedEl) {
                button?.removeAttribute("aria-busy");
                button?.removeAttribute("disabled");
            }
        });
    }

    if (elapsedEl) {
        // Elapsed time comes from the server so client clock skew doesn't matter. Each reload only lands every
        // several seconds (see below), so this ticks the time in between. Formatting must match ReportView.fs.
        const startElapsed = Number(elapsedEl.dataset.elapsed ?? 0);
        const loadedAt = Date.now();
        setInterval(() => {
            const seconds = startElapsed + Math.floor((Date.now() - loadedAt) / 1000);
            elapsedEl.textContent = seconds < 60 ? `${seconds}s` : `${Math.floor(seconds / 60)}m ${seconds % 60}s`;
        }, 1000);

        // The server holds this request open until the report finishes (or a few seconds pass), and the browser
        // keeps showing this page in the meantime. The delay stops a tight loop if the server answers at once.
        setTimeout(() => location.replace(location.href), 1000);
    }
})();
