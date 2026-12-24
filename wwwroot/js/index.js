// @ts-check

(() => {
    const search = document.getElementById("search");
    const results = document.getElementById("results");
    const token = document.currentScript?.getAttribute("data-token");
    const pathBase = document.currentScript?.getAttribute("data-path-base") ?? "";
    
    if (!(results instanceof HTMLUListElement) || !(search instanceof HTMLInputElement) || !token) return;
    
    /**
     * @type {number | undefined}
     */
    let debounceTimer;
    let latestJobTime = 0;

    /**
     * @param {() => void} action
     * @param {number} time
     */
    const debounce = (action, time) => {
        if (debounceTimer) {
            clearTimeout(debounceTimer);
            debounceTimer = undefined;
        }

        debounceTimer = setTimeout(() => {
            action();
            clearTimeout(debounceTimer);
            debounceTimer = undefined;
        }, time);
    };
    
    /** @typedef {{id: string, name: string, year: string|null}} Game */

    /**
     * @param {string} rawXml
     * @returns {Game[]}
     */
    function extractGames(rawXml) {
        const parser = new DOMParser();
        const parsedXml = parser.parseFromString(rawXml, "text/xml");

        const itemNodes = Array.from(parsedXml.getElementsByTagName("item"));

        return itemNodes.flatMap(node => {
            let id = node.getAttribute("id");
            let name = node.getElementsByTagName("name")[0]?.getAttribute("value");
            let year = node.getElementsByTagName("yearpublished")[0]?.getAttribute("value") ?? null;

            if (!id || !name) {
                return [];
            }

            return ([{
                id,
                name,
                year,
            }]);
        });
    }

    /**
     * @param params {{query: string, exact?: boolean}}
     * @returns {Promise<Game[]>}
     */
    const searchForGame = async (params) => {
        const url = new URL("https://boardgamegeek.com/xmlapi2/search?type=boardgame");
        url.searchParams.set("query", params.query);
        if (params.exact) {
            url.searchParams.set("exact", "1");
        }

        const resp = await fetch(url, {
            method: "GET",
            mode: "cors",
            headers: {
                "Authorization": `Bearer ${token}`,
            },
        });
        if (!resp.ok) throw new Error(`BGG returned status ${resp.status}`);
        const rawXml = await resp.text();
        
        return extractGames(rawXml);
    }

    /**
     * Looks a game ID up on GameTime itself rather than BGG, whose errors reach the browser as CORS errors
     *
     * @param {string} id
     * @returns {Promise<string>} the list item to show, or an empty string if there's no such game
     */
    const getResultById = async (id) => {
        const resp = await fetch(`${pathBase}/game/${id}/search-result`);
        return resp.ok ? await resp.text() : "";
    }

    /**
     * @param {string} query
     * @returns {Promise<Game[]>}
     */
    const searchByName = async (query) => {
        const items = await searchForGame({ query });

        // Handle small searches
        if (items.length > 50) {
            const exactMatches = await searchForGame({ query, exact: true });
            items.unshift(...exactMatches);
        }

        return items;
    }

    const onSearch = async () => {
        const jobStart = Date.now();
        latestJobTime = jobStart;
        
        results.innerHTML = "";

        if (!search.value) {
            results.removeAttribute("aria-busy");
            return;
        }

        results.setAttribute("aria-busy", "true");
        const query = search.value;
        // Also handle literal IDs
        const isId = Number(query).toString() === query;

        // Separately, so that one failing doesn't lose the other's results
        const [idSearch, nameSearch] = await Promise.allSettled([
            isId ? getResultById(query) : "",
            searchByName(query),
        ]);
        
        // Abort if a newer request was issued
        if (jobStart < latestJobTime) {
            return;
        }

        const idResult = idSearch.status === "fulfilled" ? idSearch.value : "";
        results.innerHTML = idResult;

        // Deduplicate
        const ids = new Set(idResult ? [query] : []);
        const items = (nameSearch.status === "fulfilled" ? nameSearch.value : []).filter(item => {
            const isNew = !ids.has(item.id);
            ids.add(item.id);
            return isNew;
        });

        for (const item of items.slice(0, 100)) {
            const elem = document.createElement("li");
            const link = document.createElement("a");
            link.href = `game/${Number(item.id)}`;
            link.appendChild(document.createTextNode(`${item.name} (${item.year})`));
            elem.appendChild(link);
            results.appendChild(elem);
        }

        if (nameSearch.status === "rejected") {
            console.error(nameSearch.reason);
            const elem = document.createElement("li");
            elem.textContent = "Couldn't search BoardGameGeek by name. Try again in a moment.";
            results.appendChild(elem);
        }

        results.removeAttribute("aria-busy");
    };

    search.addEventListener("keydown", () => debounce(onSearch, 500));
})();
