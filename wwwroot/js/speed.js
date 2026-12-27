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

    const playCount = () => form.querySelectorAll(".play").length;

    const updateLimit = () => {
        search.disabled = playCount() >= maxPlays;
        for (const button of form.querySelectorAll(".another")) {
            if (button instanceof HTMLButtonElement) button.disabled = search.disabled;
        }
        search.placeholder = search.disabled ? `Up to ${maxPlays} plays` : "Game name";
    };

    /**
     * Adds a play to fill in, and starts at its first blank field
     *
     * @param {string} id
     * @param {string} name
     * @param {Element} [after] the play to add it below, or the last one if left out
     */
    const addPlay = (id, name, after) => {
        const play = document.importNode(template.content, true);
        const field = (/** @type {string} */ n) => /** @type {HTMLInputElement} */ (play.querySelector(`[name=${n}]`));
        const link = /** @type {HTMLAnchorElement} */ (play.querySelector("a"));
        link.href = `${pathBase}/game/${id}`;
        link.textContent = name;
        play.querySelector(".play")?.setAttribute("aria-label", name);
        field("game").value = id;

        // A group is usually about the same size each time
        const last = (after ?? form.lastElementChild)?.querySelector("[name=players]");
        const players = field("players");
        if (last instanceof HTMLInputElement) players.value = last.value;
        const next = players.value ? field("minutes") : players;

        if (after) after.after(play);
        else form.append(play);
        next.focus();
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

    updateLimit();
})();
