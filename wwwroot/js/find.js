// @ts-check

(() => {
    const form = document.getElementById("finder");
    const results = document.getElementById("results");
    // Shows Pico's spinner without moving the results (see FinderView)
    const status = document.getElementById("results-status");
    const pathBase = document.currentScript?.getAttribute("data-path-base") ?? "";

    if (!(form instanceof HTMLFormElement) || !(results instanceof HTMLDivElement) || !status) return;

    /** @type {number | undefined} */
    let debounceTimer;
    /** @type {AbortController | undefined} */
    let inFlight;
    /** @type {number | undefined} */
    let pollTimer;

    // How often to ask again while a BGG collection is being fetched
    const POLL_MS = 3000;

    // While the server is fetching a collection, it marks the results; ask again until they're ready
    const pollIfPending = () => {
        clearTimeout(pollTimer);
        if (results.querySelector("[data-collection-pending]")) pollTimer = setTimeout(update, POLL_MS);
    };

    const update = async () => {
        if (!form.checkValidity()) return;

        // URLSearchParams accepts FormData at runtime; the cast satisfies the type checker
        const params = new URLSearchParams(/** @type {any} */ (new FormData(form)));
        // The form sends a hidden "off" ahead of the checkbox's "on" (see FinderView); one value is enough
        const expansions = form.elements.namedItem("expansions");
        if (expansions instanceof RadioNodeList) {
            const box = Array.from(expansions).find((el) => el instanceof HTMLInputElement && el.type === "checkbox");
            if (box instanceof HTMLInputElement) params.set("expansions", box.checked ? "on" : "off");
        }

        clearTimeout(pollTimer);
        inFlight?.abort();
        const controller = new AbortController();
        inFlight = controller;

        status.setAttribute("aria-busy", "true");
        try {
            const resp = await fetch(`${pathBase}/find/results?${params}`, { signal: controller.signal });
            if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
            results.innerHTML = await resp.text();
            history.replaceState(null, "", `${pathBase}/find?${params}`);
            pollIfPending();
        } catch (e) {
            if (controller.signal.aborted) return;
            results.textContent = "Something went wrong loading results. Please try again.";
        } finally {
            if (inFlight === controller) {
                status.removeAttribute("aria-busy");
                inFlight = undefined;
            }
        }
    };

    const schedule = () => {
        clearTimeout(debounceTimer);
        debounceTimer = setTimeout(update, 300);
    };

    form.addEventListener("input", (e) => {
        // A username searches on change (blur or Enter), so a half-typed one doesn't fetch someone else's collection
        if (e.target instanceof HTMLInputElement && e.target.name === "collection") return;
        schedule();
    });
    form.addEventListener("change", schedule);
    form.addEventListener("submit", (e) => {
        e.preventDefault();
        clearTimeout(debounceTimer);
        update();
    });

    // The page itself may have loaded with a collection still being fetched
    pollIfPending();
})();
