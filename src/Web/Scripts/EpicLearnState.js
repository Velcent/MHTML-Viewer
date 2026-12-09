/*
 * Per-sidecar session memory: every .xml keeps its own filters, page, panel state and
 * scroll offset, so leaving a capture and returning lands exactly where you left it.
 */
(function () {
	if (window.__mhtmlLearnStateReady) return;
	window.__mhtmlLearnStateReady = true;

	const defaults = {
		persist: true,
		restoreFilters: true,
		restorePage: true,
		restorePanel: true,
		restoreScroll: true,
		toast: true,
		maxEntries: 200,
		waitTimeout: 1500,
		debug: false
	};

	const options = Object.assign({}, defaults, window.__mhtmlLearnStateOptions || {});
	const PREFIX = "mhtml.learn.v1:";
	const CROSS = `<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M4 4l8 8M12 4l-8 8"/></svg>`;

	const key = resolveKey();
	const backend = pickBackend();
	const record = loadRecord();
	const veilTarget = document.querySelector(".content-main") || document.querySelector("learning-list > ul");

	let engine = null;
	let restoring = true;
	let revealed = false;
	let saveTimer = 0;
	let scrollTimer = 0;

	injectStyle();
	veil();
	setTimeout(reveal, 1400);
	setTimeout(prune, 400);

	window.__mhtmlLearnState = {
		key,
		get enabled() { return options.persist && !!backend; },
		read() { return JSON.parse(JSON.stringify(record)); },
		save,
		clear,
		forget() {
			try { if (backend) backend.removeItem(PREFIX + key); } catch (error) { /* storage may be blocked */ }
		}
	};

	waitFor("__mhtmlEpicLearnList", "mhtml:learnlist-ready", api => {
		engine = api || null;
		if (!api) { reveal(); return; }

		waitFor("__mhtmlEpicLearnFilters", "mhtml:learnfilters-ready", filters => {
			const wanted = options.restoreFilters && filters && hasFacets(record.filters);
			if (wanted) filters.setState(record.filters);
			api.ready.then(() => finish(api, wanted));
		});
	});

	if (options.restorePanel && record.panelOpen === false) {
		waitFor("__mhtmlEpicFilters", "", panel => { if (panel) panel.hide(); });
	}

	function resolveKey() {
		const own = window.__mhtmlLearnStateOptions || {};
		if (typeof own.key === "string" && own.key) return "xml:" + own.key.replace(/\\/g, "/").toLowerCase();
		const list = window.__mhtmlLearnListOptions || {};
		if (typeof list.source === "string" && list.source) return "xml:" + list.source.replace(/\\/g, "/").toLowerCase();
		const canonical = document.querySelector("link[rel='canonical']");
		if (canonical && canonical.getAttribute("href")) return "page:" + canonical.getAttribute("href");
		return "doc:" + (document.title || location.pathname);
	}

	function pickBackend() {
		const probe = "__mhtml_learn_probe__";
		const candidates = [];
		try { candidates.push(window.localStorage); } catch (error) { /* blocked */ }
		try { candidates.push(window.sessionStorage); } catch (error) { /* blocked */ }
		for (const store of candidates) {
			try {
				store.setItem(probe, "1");
				store.removeItem(probe);
				return store;
			} catch (error) { /* try next */ }
		}
		return null;
	}

	function loadRecord() {
		const blank = { v: 1, key, updated: 0, page: 1, scroll: 0, panelOpen: true, filters: null };
		if (!backend) return blank;
		try {
			const raw = backend.getItem(PREFIX + key);
			if (!raw) return blank;
			const parsed = JSON.parse(raw);
			if (!parsed || parsed.v !== 1) return blank;
			return Object.assign(blank, parsed);
		} catch (error) {
			return blank;
		}
	}

	function persist() {
		if (!backend) return;
		try {
			backend.setItem(PREFIX + key, JSON.stringify(record));
		} catch (error) {
			prune(true);
			try { backend.setItem(PREFIX + key, JSON.stringify(record)); }
			catch (retryError) { if (options.debug) console.warn("[EpicLearnState] storage full", retryError); }
		}
	}

	function prune(aggressive) {
		if (!backend || typeof backend.length !== "number") return;
		const limit = aggressive ? Math.max(20, options.maxEntries >> 1) : options.maxEntries;
		const entries = [];
		try {
			for (let i = 0; i < backend.length; i++) {
				const name = backend.key(i);
				if (!name || name.indexOf(PREFIX) !== 0) continue;
				let updated = 0;
				try { updated = Number(JSON.parse(backend.getItem(name)).updated) || 0; } catch (error) { updated = 0; }
				entries.push({ name, updated });
			}
			if (entries.length <= limit) return;
			entries.sort((a, b) => b.updated - a.updated);
			for (const entry of entries.slice(limit)) backend.removeItem(entry.name);
		} catch (error) { /* storage may be blocked */ }
	}

	function hasFacets(filters) {
		if (!filters) return false;
		return (filters.sources || []).length > 0
			|| (filters.manual || []).length > 0
			|| (filters.apps || []).length > 0
			|| !!filters.keyword;
	}

	function finish(api, restoredFilters) {
		const target = Math.min(Math.max(1, record.page | 0 || 1), Math.max(1, api.pages));
		if (options.restorePage && target > 1 && api.page !== target) api.go(target, false);

		requestAnimationFrame(() => {
			if (options.restorePage && target <= api.pages && api.page !== target) api.go(target, false);
			if (options.restoreScroll) restoreScroll();
			reveal();
			watch(api);
			if (options.toast && (restoredFilters || target > 1)) showToast(target, restoredFilters);
			setTimeout(() => { restoring = false; }, 350);
			if (options.debug) console.info("[EpicLearnState]", key, "→ page", api.page, record.filters);
		});
	}

	function restoreScroll() {
		const top = Number(record.scroll) || 0;
		if (top <= 0 || location.hash) return;
		window.scrollTo(0, top);
		// Late-loading thumbnails can shorten the page during the first attempt.
		setTimeout(() => {
			if (!location.hash && Math.abs(window.scrollY - top) > 4) window.scrollTo(0, top);
		}, 220);
	}

	function watch(api) {
		api.onChange(schedule);
		document.addEventListener("change", schedule, true);
		document.addEventListener("click", schedule, true);
		document.addEventListener("input", schedule, true);
		window.addEventListener("scroll", onScroll, { passive: true });
		window.addEventListener("pagehide", save);
		document.addEventListener("visibilitychange", () => {
			if (document.visibilityState === "hidden") save();
		});
	}

	function schedule() {
		if (!options.persist || restoring) return;
		clearTimeout(saveTimer);
		saveTimer = setTimeout(save, 150);
	}

	function onScroll() {
		if (!options.persist || restoring || scrollTimer) return;
		scrollTimer = setTimeout(() => { scrollTimer = 0; save(); }, 400);
	}

	function save() {
		if (!options.persist || !engine) return;
		const filters = window.__mhtmlEpicLearnFilters;
		const panel = window.__mhtmlEpicFilters;
		record.page = engine.page || 1;
		record.scroll = Math.round(window.scrollY || 0);
		record.panelOpen = panel ? !!panel.visible : record.panelOpen;
		if (filters) record.filters = filters.getState();
		record.updated = Date.now();
		persist();
	}

	function clear() {
		record.page = 1;
		record.scroll = 0;
		record.filters = null;
		record.panelOpen = true;
		record.updated = Date.now();
		try { if (backend) backend.removeItem(PREFIX + key); } catch (error) { /* blocked */ }
		const filters = window.__mhtmlEpicLearnFilters;
		if (filters) filters.clear();
		if (engine) engine.go(1, false);
		window.scrollTo({ top: 0, behavior: "smooth" });
	}

	function waitFor(name, eventName, callback) {
		if (window[name]) { callback(window[name]); return; }
		let done = false;
		const started = Date.now();
		const timer = setInterval(() => {
			if (window[name]) finish(window[name]);
			else if (Date.now() - started > options.waitTimeout) finish(null);
		}, 25);
		function finish(value) {
			if (done) return;
			done = true;
			clearInterval(timer);
			callback(value);
		}
		if (eventName) document.addEventListener(eventName, () => finish(window[name]), { once: true });
	}

	function veil() {
		if (veilTarget) veilTarget.classList.add("mhtml-session-veiled");
	}

	function reveal() {
		if (revealed) return;
		revealed = true;
		if (veilTarget) veilTarget.classList.remove("mhtml-session-veiled");
	}

	function showToast(page, restoredFilters) {
		const badge = document.querySelector(".content-items-filters-header .filters-count");
		const count = badge ? parseInt(badge.textContent, 10) || 0 : 0;
		const toast = document.createElement("div");
		toast.className = "mhtml-session-toast";
		toast.setAttribute("role", "status");
		toast.innerHTML = `
			<span class="mhtml-session-dot"></span>
			<span class="mhtml-session-text"></span>
			<button type="button" class="mhtml-session-reset">Start fresh</button>
			<button type="button" class="mhtml-session-close" aria-label="Dismiss">${CROSS}</button>`;

		const parts = [`page ${page}`];
		if (restoredFilters && count) parts.push(`${count} filter${count === 1 ? "" : "s"}`);
		toast.querySelector(".mhtml-session-text").textContent = `Session restored · ${parts.join(" · ")}`;

		const dismiss = () => {
			toast.classList.add("is-leaving");
			setTimeout(() => toast.remove(), 220);
		};
		toast.querySelector(".mhtml-session-close").addEventListener("click", dismiss);
		toast.querySelector(".mhtml-session-reset").addEventListener("click", () => { clear(); dismiss(); });

		document.body.appendChild(toast);
		const timer = setTimeout(dismiss, 4600);
		toast.addEventListener("mouseenter", () => clearTimeout(timer));
	}

	function injectStyle() {
		const style = document.createElement("style");
		style.textContent = `
			.content-main.mhtml-session-veiled, learning-list > ul.mhtml-session-veiled { opacity: 0 !important; }
			.content-main, learning-list > ul { transition: opacity .18s ease; }
			.mhtml-session-toast {
				position: fixed; right: 20px; bottom: 20px; z-index: 10050;
				display: flex; align-items: center; gap: 12px; max-width: min(440px, calc(100vw - 40px));
				padding: 11px 12px 11px 15px; border-radius: 12px;
				border: 1px solid #2b313b; background: linear-gradient(180deg, #171b22, #101319);
				box-shadow: 0 18px 44px rgba(0, 0, 0, .55);
				font: 500 13px/1.3 system-ui, sans-serif; color: #dbe3ee;
			}
			.mhtml-session-dot {
				width: 8px; height: 8px; border-radius: 50%; flex: 0 0 8px;
				background: #3ddc97; box-shadow: 0 0 0 4px rgba(61, 220, 151, .16);
			}
			.mhtml-session-text { flex: 1 1 auto; }
			.mhtml-session-reset {
				border: 1px solid rgba(47, 155, 255, .45); background: rgba(47, 155, 255, .14);
				color: #cfe6ff; border-radius: 999px; padding: 6px 12px; cursor: pointer;
				font: 600 12px/1 system-ui, sans-serif; transition: background .14s ease, transform .12s ease;
			}
			.mhtml-session-reset:hover { background: rgba(47, 155, 255, .26); transform: translateY(-1px); }
			.mhtml-session-close {
				border: 0; background: transparent; color: #8b93a1; cursor: pointer; padding: 4px;
				display: inline-flex; border-radius: 6px;
			}
			.mhtml-session-close:hover { color: #ff8a80; background: rgba(255, 95, 86, .12); }
			.mhtml-session-close svg { width: 12px; height: 12px; fill: none; stroke: currentColor; stroke-width: 2; stroke-linecap: round; }
			.mhtml-session-toast.is-leaving { opacity: 0; transform: translateY(8px); transition: opacity .2s ease, transform .2s ease; }
			@media (prefers-reduced-motion: no-preference) {
				.mhtml-session-toast { animation: mhtml-toast-in .26s cubic-bezier(.2, .9, .3, 1.2) both; }
				@keyframes mhtml-toast-in { from { opacity: 0; transform: translateY(14px) scale(.97); } to { opacity: 1; transform: none; } }
			}
			@media (prefers-reduced-motion: reduce) {
				.content-main, learning-list > ul { transition: none; }
			}
		`;
		document.head.appendChild(style);
	}
})();