// @ts-check

import { pathBase, setBusy } from "./helpers.js";

(() => {
    const form = document.getElementById("finder");
    const results = document.getElementById("results");
    // Shows Pico's spinner without moving the results (see FinderView)
    const status = document.getElementById("results-status");
    // Submits the username (see FinderView)
    const apply = document.getElementById("finder-collection-apply");
    // Empties the username and searches all games again (see FinderView)
    const clear = document.getElementById("finder-collection-clear");

    if (!(form instanceof HTMLFormElement) || !(results instanceof HTMLDivElement) || !status) return;

    /** @type {number | undefined} */
    let debounceTimer;
    /** @type {AbortController | undefined} */
    let inFlight;
    /**
     * What inFlight searches for
     * @type {string | undefined}
     */
    let inFlightParams;
    /** @type {number | undefined} */
    let pollTimer;

    // How often to ask again while a BGG collection is being fetched
    const POLL_MS = 3000;

    // While the server is fetching a collection, it marks the results; ask again until they're ready
    const pollIfPending = () => {
        clearTimeout(pollTimer);
        if (results.querySelector("[data-collection-pending]")) pollTimer = setTimeout(update, POLL_MS);
    };

    /** The search the form describes now, as the query string the results endpoint takes */
    const formParams = () => {
        // URLSearchParams accepts FormData at runtime; the cast satisfies the type checker
        const params = new URLSearchParams(/** @type {any} */ (new FormData(form)));
        // The form sends a hidden "off" ahead of the checkbox's "on" (see FinderView); one value is enough
        const expansions = form.elements.namedItem("expansions");
        if (expansions instanceof RadioNodeList) {
            const box = Array.from(expansions).find((el) => el instanceof HTMLInputElement && el.type === "checkbox");
            if (box instanceof HTMLInputElement) params.set("expansions", box.checked ? "on" : "off");
        }
        return params;
    };

    // The search the results on screen are for: the page was rendered from the form's starting values
    let shownParams = formParams().toString();

    // Dims the results while the form describes another search: one coming, one that can't run until a field is
    // fixed, or a username not searched yet
    const markStale = () => {
        const params = formParams();
        results.classList.toggle("results--stale", params.toString() !== shownParams);
        // Fills in Apply while the username typed isn't the one searched, so it's clear what to press
        const username = (/** @type {URLSearchParams} */ p) => (p.get("collection") ?? "").trim();
        const pending = username(params) !== username(new URLSearchParams(shownParams));
        apply?.classList.toggle("outline", !pending);
        if (clear) clear.hidden = username(params) === "";
    };

    const update = async () => {
        if (!form.checkValidity()) {
            // Nothing is coming until a field is fixed; the results stay dimmed
            if (!inFlight) setBusy(status, false);
            return;
        }

        const params = formParams();

        clearTimeout(pollTimer);
        inFlight?.abort();
        const controller = new AbortController();
        inFlight = controller;
        inFlightParams = params.toString();

        setBusy(status, true);
        try {
            const resp = await fetch(`${pathBase}/find/results?${params}`, { signal: controller.signal });
            if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
            results.innerHTML = await resp.text();
            shownParams = params.toString();
            markStale();
            history.replaceState(null, "", `${pathBase}/?${params}`);
            pollIfPending();
        } catch (e) {
            if (controller.signal.aborted) return;
            results.textContent = "Something went wrong loading results. Please try again.";
            // The message is about this search, not an older one
            shownParams = params.toString();
            markStale();
        } finally {
            if (inFlight === controller) {
                inFlight = undefined;
                inFlightParams = undefined;
                // A search may already be waiting out its debounce
                if (debounceTimer === undefined) setBusy(status, false);
            }
        }
    };

    const schedule = () => {
        clearTimeout(debounceTimer);
        // Leaving a number field fires change after its input events already searched, and a field can be put back as it
        // was. Apply and Clear don't come through here, so they can still retry a search that failed.
        if (formParams().toString() === (inFlightParams ?? shownParams)) {
            debounceTimer = undefined;
            setBusy(status, inFlight !== undefined);
            return;
        }
        // Spin from now, not only once the request goes out, so the dimmed results don't look abandoned
        if (form.checkValidity()) setBusy(status, true);
        debounceTimer = setTimeout(() => {
            debounceTimer = undefined;
            update();
        }, 300);
    };

    form.addEventListener("input", (e) => {
        markStale();
        // A username searches on change (blur or Enter), so a half-typed one doesn't fetch someone else's collection
        if (e.target instanceof HTMLInputElement && e.target.name === "collection") return;
        schedule();
    });
    form.addEventListener("change", () => {
        markStale();
        schedule();
    });
    const searchNow = () => {
        clearTimeout(debounceTimer);
        debounceTimer = undefined;
        update();
    };

    form.addEventListener("submit", (e) => {
        e.preventDefault();
        searchNow();
    });

    clear?.addEventListener("click", () => {
        const field = form.elements.namedItem("collection");
        if (!(field instanceof HTMLInputElement)) return;
        field.value = "";
        // The button hides itself now; keep typing where the name was
        field.focus();
        markStale();
        searchNow();
    });

    // Shows Clear if the page loaded with a username
    markStale();

    // The page itself may have loaded with a collection still being fetched
    pollIfPending();
})();
