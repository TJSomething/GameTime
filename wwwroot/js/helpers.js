// @ts-check

// Shared by the pages' scripts, which are modules so that they can import this. The ?v=2 on their URLs keeps browsers from
// using a cached copy from before that, which wouldn't work as a module.

/** The data attributes on the page's script tag. A module can't find its own tag with document.currentScript. */
export const settings = /** @type {HTMLElement | null} */ (document.querySelector("script[data-path-base]"))?.dataset ?? {};

export const pathBase = settings.pathBase ?? "";

/**
 * Runs only the latest call, after a pause, and cancels the one before
 *
 * @param {(signal: AbortSignal) => Promise<void>} action
 * @param {number} [pauseMs]
 */
export const latest = (action, pauseMs = 300) => {
    /** @type {number | undefined} */
    let timer;
    /** @type {AbortController | undefined} */
    let inFlight;

    return () => {
        clearTimeout(timer);
        inFlight?.abort();
        const controller = new AbortController();
        inFlight = controller;
        timer = setTimeout(() => action(controller.signal), pauseMs);
    };
};

/**
 * Puts a page's HTML in an element, or the error's if it can't be loaded, unless it's cancelled first
 *
 * @param {string} url
 * @param {HTMLElement} target
 * @param {AbortSignal} signal
 * @param {string} errorHtml
 */
export const load = async (url, target, signal, errorHtml) => {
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

/**
 * Shows or hides Pico's spinner on an element
 *
 * @param {HTMLElement} element
 * @param {boolean} busy
 */
export const setBusy = (element, busy) => {
    if (busy) element.setAttribute("aria-busy", "true");
    else element.removeAttribute("aria-busy");
};
