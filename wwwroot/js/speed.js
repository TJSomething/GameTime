// @ts-check

(() => {
    const search = document.getElementById("game-search");
    const matches = document.getElementById("game-matches");
    const form = document.getElementById("plays");
    const template = document.getElementById("play-template");
    const results = document.getElementById("results");
    const status = document.getElementById("results-status");
    const pathBase = document.currentScript?.getAttribute("data-path-base") ?? "";
    const maxPlays = Number(document.currentScript?.getAttribute("data-max-plays"));

    if (!(search instanceof HTMLInputElement) || !matches || !(form instanceof HTMLFormElement)
        || !(template instanceof HTMLTemplateElement) || !results || !status) return;

    /**
     * Runs only the latest call, after a pause, and cancels the one before
     *
     * @param {(signal: AbortSignal) => Promise<void>} action
     */
    const latest = (action) => {
        /** @type {number | undefined} */
        let timer;
        /** @type {AbortController | undefined} */
        let inFlight;

        return () => {
            clearTimeout(timer);
            inFlight?.abort();
            const controller = new AbortController();
            inFlight = controller;
            timer = setTimeout(() => action(controller.signal), 300);
        };
    };

    /**
     * @param {string} url
     * @param {HTMLElement} target
     * @param {AbortSignal} signal
     * @param {string} errorHtml
     */
    const load = async (url, target, signal, errorHtml) => {
        let html = errorHtml;
        try {
            const resp = await fetch(url, { signal });
            if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
            html = await resp.text();
        } catch (e) {
            if (!signal.aborted) console.error(e);
        }
        if (!signal.aborted) target.innerHTML = html;
    };

    const showMatches = latest(async (signal) => {
        const query = search.value.trim();
        if (!query) {
            matches.innerHTML = "";
            return;
        }
        await load(`${pathBase}/speed/games?${new URLSearchParams({ q: query })}`, matches, signal,
            "<li>Something went wrong searching. Please try again.</li>");
        // Make room for the matches, since the search box is often near the bottom of the screen
        if (!signal.aborted && matches.getBoundingClientRect().bottom > window.innerHeight) {
            document.getElementById("game-search-label")?.scrollIntoView();
        }
    });

    /** The plays as the query string that SpeedController reads, or an empty string without any */
    const formParams = () => {
        const plays = Array.from(form.querySelectorAll(".play"), (play) =>
            ["game", "players", "minutes"].map((name) => {
                const input = play.querySelector(`[name=${name}]`);
                // Anything but a whole number is left blank
                return input instanceof HTMLInputElement && /^\d+$/.test(input.value) ? input.value : "";
            }).join("-"));
        return plays.length ? `plays=${plays.join("_")}` : "";
    };

    // The plays the results on screen are for: the page was rendered with the form's starting values
    let shownParams = formParams();

    // Dims the results and spins while they're behind the form
    const markStale = () => {
        const stale = formParams() !== shownParams;
        results.classList.toggle("stale", stale);
        if (stale) status.setAttribute("aria-busy", "true");
        else status.removeAttribute("aria-busy");
    };

    const loadResults = latest(async (signal) => {
        const params = formParams();
        // The plays are kept in the address, so the page can be reloaded, bookmarked or shared
        history.replaceState(null, "", `${pathBase}/speed${params && `?${params}`}`);
        await load(`${pathBase}/speed/results?${params}`, results, signal,
            "<p>Something went wrong comparing your plays. Please try again.</p>");
        if (signal.aborted) return;
        shownParams = params;
        markStale();
    });

    const showResults = () => {
        markStale();
        loadResults();
    };

    const userPlays = /** @type {HTMLElement} */ (document.getElementById("user-plays"));

    /** The BGG plays listed, with whether each one is in the form already */
    const listedPlays = () => Array.from(userPlays.querySelectorAll("tbody tr"), (row) => {
        const box = /** @type {HTMLInputElement} */ (row.querySelector("input"));
        return { row: /** @type {HTMLElement} */ (row), box, added: box.dataset.added === "true" };
    });

    // Added plays stay ticked and locked, and no more can be ticked than there's room for
    const updatePicker = () => {
        const add = document.getElementById("user-plays-add");
        if (!(add instanceof HTMLButtonElement)) return;

        const plays = listedPlays();
        const room = maxPlays - playCount();
        const ticked = plays.filter(({ box, added }) => box.checked && !added);
        // Plays added some other way can leave less room than what's ticked
        for (const { box } of ticked.splice(Math.max(room, 0))) box.checked = false;
        for (const { box, added } of plays) box.disabled = added || (!box.checked && ticked.length >= room);

        add.disabled = ticked.length === 0;
        add.textContent = room <= 0 ? `Up to ${maxPlays} plays`
            : ticked.length === 0 ? "Tick plays to add"
            : `Add ${ticked.length} ${ticked.length === 1 ? "play" : "plays"}`
                + (ticked.length === room ? " (no room for more)" : "");
    };

    const playCount = () => form.querySelectorAll(".play").length;

    const updateLimit = () => {
        search.disabled = playCount() >= maxPlays;
        for (const button of form.querySelectorAll(".another")) {
            if (button instanceof HTMLButtonElement) button.disabled = search.disabled;
        }
        updatePicker();
        search.placeholder = search.disabled ? `Up to ${maxPlays} plays` : "Game name";
    };

    /** Play in the form -> the ticked box in the BGG list it came from, if any */
    const sources = new Map();

    /**
     * Puts a play in the form
     *
     * @param {{id: string, name: string, players: string, minutes: string}} values
     * @param {Element} [after] the play to add it below, or the last one if left out
     * @returns {Element}
     */
    const insertPlay = (values, after) => {
        const play = /** @type {Element} */ (document.importNode(template.content, true).querySelector(".play"));
        const field = (/** @type {string} */ n) => /** @type {HTMLInputElement} */ (play.querySelector(`[name=${n}]`));
        const link = /** @type {HTMLAnchorElement} */ (play.querySelector("a"));
        link.href = `${pathBase}/game/${values.id}`;
        link.textContent = values.name;
        play.setAttribute("aria-label", values.name);
        field("game").value = values.id;
        field("players").value = values.players;
        field("minutes").value = values.minutes;

        if (after) after.after(play);
        else form.append(play);
        return play;
    };

    /**
     * Adds a play to fill in, and starts at its first blank field
     *
     * @param {string} id
     * @param {string} name
     * @param {Element} [after] the play to add it below, or the last one if left out
     */
    const addPlay = (id, name, after) => {
        // A group is usually about the same size each time
        const last = (after ?? form.lastElementChild)?.querySelector("[name=players]");
        const players = last instanceof HTMLInputElement ? last.value : "";
        const play = insertPlay({ id, name, players, minutes: "" }, after);
        const next = play.querySelector(players ? "[name=minutes]" : "[name=players]");
        if (next instanceof HTMLInputElement) next.focus();
        updateLimit();
        showResults();
    };

    search.addEventListener("input", showMatches);

    matches.addEventListener("click", (e) => {
        const button = e.target instanceof Element ? e.target.closest("button") : null;
        const id = button?.dataset.game;
        if (!button || !id) return;

        addPlay(id, button.textContent ?? "");
        search.value = "";
        matches.innerHTML = "";
        // Also drops a search that's still on its way
        showMatches();
    });

    form.addEventListener("input", showResults);

    form.addEventListener("click", (e) => {
        const button = e.target instanceof Element ? e.target.closest("button") : null;
        const play = button?.closest(".play");
        if (!button || !play) return;

        if (button.matches(".another")) {
            const id = play.querySelector("[name=game]");
            if (id instanceof HTMLInputElement) addPlay(id.value, play.querySelector("a")?.textContent ?? "", play);
            return;
        }

        play.remove();
        // It can be picked from the BGG list again
        const source = sources.get(play);
        if (source) {
            delete source.dataset.added;
            source.checked = false;
            sources.delete(play);
        }
        updateLimit();
        search.focus({ preventScroll: true });
        showResults();
    });

    // Enter moves on: from players to minutes, then to the search for the next game
    form.addEventListener("keydown", (e) => {
        if (e.key !== "Enter" || !(e.target instanceof HTMLInputElement)) return;
        e.preventDefault();
        const minutes = e.target.closest(".play")?.querySelector("[name=minutes]");
        if (e.target.name === "players" && minutes instanceof HTMLInputElement) minutes.focus();
        else search.focus();
    });

    form.addEventListener("submit", (e) => e.preventDefault());

    const userPlaysForm = document.getElementById("user-plays-form");

    // How often to ask again while plays are being fetched from BGG
    const POLL_MS = 3000;
    /** @type {number | undefined} */
    let pollTimer;
    /** @type {AbortController | undefined} */
    let userPlaysInFlight;

    const loadUserPlays = async (/** @type {string} */ username) => {
        clearTimeout(pollTimer);
        userPlaysInFlight?.abort();
        const { signal } = userPlaysInFlight = new AbortController();
        await load(`${pathBase}/speed/user-plays?${new URLSearchParams({ username })}`, userPlays, signal,
            "<p>Something went wrong getting the plays. Please try again.</p>");
        if (signal.aborted) return;
        // The new list has its own boxes
        sources.clear();
        updatePicker();
        if (userPlays.querySelector("[data-pending]")) pollTimer = setTimeout(() => loadUserPlays(username), POLL_MS);
    };

    userPlaysForm?.addEventListener("submit", (e) => {
        e.preventDefault();
        const field = userPlaysForm.querySelector("input");
        if (field) loadUserPlays(field.value.trim());
    });

    userPlays.addEventListener("change", updatePicker);

    userPlays.addEventListener("input", (e) => {
        if (!(e.target instanceof HTMLInputElement) || e.target.id !== "user-plays-filter") return;
        const text = e.target.value.trim().toLowerCase();
        for (const { row } of listedPlays()) row.hidden = !(row.textContent ?? "").toLowerCase().includes(text);
    });

    userPlays.addEventListener("click", (e) => {
        const id = e.target instanceof HTMLButtonElement ? e.target.id : "";
        const plays = listedPlays();

        if (id === "user-plays-each" || id === "user-plays-none") {
            for (const { box, added } of plays) box.checked = added;
        }

        if (id === "user-plays-each") {
            const games = new Set(Array.from(form.querySelectorAll("[name=game]"), (el) =>
                el instanceof HTMLInputElement ? el.value : ""));
            let room = maxPlays - playCount();
            // The latest come first
            for (const { row, box } of plays) {
                if (room <= 0) break;
                const game = row.dataset.game ?? "";
                if (row.hidden || games.has(game)) continue;
                games.add(game);
                box.checked = true;
                room--;
            }
        }

        if (id === "user-plays-add") {
            for (const { row, box, added } of plays) {
                if (added || !box.checked) continue;
                const { game = "", name = "", players = "", minutes = "" } = row.dataset;
                box.dataset.added = "true";
                sources.set(insertPlay({ id: game, name, players, minutes }), box);
            }
            updateLimit();
            showResults();
        }

        if (id) updatePicker();
    });

    updateLimit();
})();
