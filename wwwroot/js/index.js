// @ts-check

import { latest, pathBase, setBusy, settings } from "./helpers.js";

(() => {
    const search = document.getElementById("search");
    const results = document.getElementById("results");
    const token = settings.token;
    
    if (!(results instanceof HTMLUListElement) || !(search instanceof HTMLInputElement) || !token) return;
    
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
     * @param {{query: string, exact?: boolean}} params
     * @param {AbortSignal} signal
     * @returns {Promise<Game[]>}
     */
    const searchForGame = async (params, signal) => {
        const url = new URL("https://boardgamegeek.com/xmlapi2/search?type=boardgame");
        url.searchParams.set("query", params.query);
        if (params.exact) {
            url.searchParams.set("exact", "1");
        }

        const resp = await fetch(url, {
            method: "GET",
            mode: "cors",
            signal,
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
     * @param {AbortSignal} signal
     * @returns {Promise<string>} the list item to show, or an empty string if there's no such game
     */
    const getResultById = async (id, signal) => {
        const resp = await fetch(`${pathBase}/game/${id}/search-result`, { signal });
        return resp.ok ? await resp.text() : "";
    }

    /**
     * @param {string} query
     * @param {AbortSignal} signal
     * @returns {Promise<Game[]>}
     */
    const searchByName = async (query, signal) => {
        const items = await searchForGame({ query }, signal);

        // Handle small searches
        if (items.length > 50) {
            const exactMatches = await searchForGame({ query, exact: true }, signal);
            items.unshift(...exactMatches);
        }

        return items;
    }

    const onSearch = latest(async (signal) => {
        results.innerHTML = "";

        if (!search.value) {
            setBusy(results, false);
            return;
        }

        setBusy(results, true);
        const query = search.value;
        // Also handle literal IDs
        const isId = Number(query).toString() === query;

        // Separately, so that one failing doesn't lose the other's results
        const [idSearch, nameSearch] = await Promise.allSettled([
            isId ? getResultById(query, signal) : "",
            searchByName(query, signal),
        ]);
        
        // A newer search is coming
        if (signal.aborted) return;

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

        setBusy(results, false);
    }, 500);

    search.addEventListener("keydown", onSearch);
})();
