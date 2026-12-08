// @ts-check

(() => {
    const form = document.getElementById("finder");
    const results = document.getElementById("results");
    const pathBase = document.currentScript?.getAttribute("data-path-base") ?? "";

    if (!(form instanceof HTMLFormElement) || !(results instanceof HTMLDivElement)) return;

    /** @type {number | undefined} */
    let debounceTimer;
    /** @type {AbortController | undefined} */
    let inFlight;

    const update = async () => {
        if (!form.checkValidity()) return;

        // URLSearchParams accepts FormData at runtime; the cast satisfies the type checker
        const params = new URLSearchParams(/** @type {any} */ (new FormData(form)));

        inFlight?.abort();
        const controller = new AbortController();
        inFlight = controller;

        results.setAttribute("aria-busy", "true");
        try {
            const resp = await fetch(`${pathBase}/find/results?${params}`, { signal: controller.signal });
            if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
            results.innerHTML = await resp.text();
            history.replaceState(null, "", `${pathBase}/find?${params}`);
        } catch (e) {
            if (controller.signal.aborted) return;
            results.textContent = "Something went wrong loading results. Please try again.";
        } finally {
            if (inFlight === controller) {
                results.removeAttribute("aria-busy");
                inFlight = undefined;
            }
        }
    };

    const schedule = () => {
        clearTimeout(debounceTimer);
        debounceTimer = setTimeout(update, 300);
    };

    form.addEventListener("input", schedule);
    form.addEventListener("change", schedule);
    form.addEventListener("submit", (e) => {
        e.preventDefault();
        clearTimeout(debounceTimer);
        update();
    });
})();
