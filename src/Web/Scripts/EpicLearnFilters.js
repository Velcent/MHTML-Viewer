/*
 * Wires the captured filter sidebar to the learning grid: source facets cascade into
 * Type facets, Type facets filter the cards, and Clear resets the whole facet state.
 */
(function () {
	if (window.__mhtmlEpicLearnFiltersReady) return;
	window.__mhtmlEpicLearnFiltersReady = true;

	const defaults = {
		panelSelector: ".content-filters.learning-content-filters, .content-filters",
		keywordSelector: "filters-bar input[name='query']",
		listSelector: "learning-list",
		countSelector: "filters-bar span.fs-sm",
		chips: true,
		updateCounts: true,
		markUnavailable: true,
		debug: false
	};

	const options = Object.assign({}, defaults, window.__mhtmlLearnFiltersOptions || {});
	const panel = document.querySelector(options.panelSelector);
	if (!panel) return;

	const CASCADE = {
		"epic-games": ["courses", "learning-paths", "tutorials", "livestreams", "talks-demos", "knowledge-base", "lesson-plans"],
		"community": ["community-tutorials", "recommended-tutorials"]
	};

	const TYPE_RULES = [
		{ key: "community-tutorials", test: /community\s+tutorial/ },
		{ key: "recommended-tutorials", test: /recommended/ },
		{ key: "learning-paths", test: /learning\s+path/ },
		{ key: "lesson-plans", test: /lesson\s+plan/ },
		{ key: "knowledge-base", test: /knowledge\s*base/ },
		{ key: "livestreams", test: /live\s*stream/ },
		{ key: "talks-demos", test: /\btalk|\bdemo/ },
		{ key: "courses", test: /\bcourse/ },
		{ key: "tutorials", test: /\btutorial/ }
	];

	const CROSS = `<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M4 4l8 8M12 4l-8 8"/></svg>`;

	const state = {
		sources: new Set(),
		types: new Set(),
		manual: new Set(),
		suppressed: new Set(),
		apps: new Set(),
		keyword: ""
	};

	const groups = { source: [], type: [], applications: [], categories: [], language: [] };
	let engine = null;
	let chipBar = null;
	let keywordTimer = 0;

	document.documentElement.classList.add("mhtml-filters-theme");
	panel.classList.add("mhtml-filters-ready");
	injectStyle();
	collectRows();

	const header = panel.querySelector(".content-items-filters-header");
	const badge = header ? header.querySelector(".filters-count") : null;
	const clearButton = header ? header.querySelector("button") : null;
	if (clearButton) {
		decorateClear(clearButton);
		clearButton.addEventListener("click", onClear, true);
	}

	panel.addEventListener("change", onFacetChange, true);
	document.addEventListener("mhtml:learn-clear-filters", onClear);

	const keywordInput = document.querySelector(options.keywordSelector);
	if (keywordInput) {
		const form = keywordInput.closest("form");
		if (form) form.addEventListener("submit", event => event.preventDefault(), true);
		keywordInput.addEventListener("input", () => {
			clearTimeout(keywordTimer);
			keywordTimer = setTimeout(() => {
				state.keyword = keywordInput.value.trim().toLowerCase();
				apply();
			}, 120);
		});
		keywordInput.addEventListener("keydown", event => {
			if (event.key !== "Escape") return;
			keywordInput.value = "";
			state.keyword = "";
			apply();
		});
	}

	if (options.chips) {
		const host = document.querySelector(options.listSelector);
		if (host && host.parentNode) {
			chipBar = document.createElement("div");
			chipBar.className = "mhtml-filter-chips";
			chipBar.setAttribute("role", "status");
			host.parentNode.insertBefore(chipBar, host);
			chipBar.addEventListener("click", onChipClick, true);
		}
	}

	exposeStateApi();
	sync();
	startEngine();
	document.dispatchEvent(new Event("mhtml:learnfilters-ready"));

	function exposeStateApi() {
		window.__mhtmlEpicLearnFilters = {
			getState() {
				return {
					sources: Array.from(state.sources),
					manual: Array.from(state.manual),
					suppressed: Array.from(state.suppressed),
					apps: Array.from(state.apps),
					keyword: state.keyword
				};
			},
			setState(next) {
				if (!next) return;
				state.sources = new Set(Array.isArray(next.sources) ? next.sources : []);
				state.manual = new Set(Array.isArray(next.manual) ? next.manual : []);
				state.suppressed = new Set(Array.isArray(next.suppressed) ? next.suppressed : []);
				state.apps = new Set(Array.isArray(next.apps) ? next.apps : []);
				state.keyword = typeof next.keyword === "string" ? next.keyword : "";
				if (keywordInput) keywordInput.value = state.keyword;
				apply();
			},
			clear() { onClear(); }
		};
	}

	function collectRows() {
		for (const item of panel.querySelectorAll("li.filter-item")) {
			const kind = item.classList.contains("is-source") ? "source"
				: item.classList.contains("is-type") ? "type"
				: item.classList.contains("is-applications") ? "applications"
				: item.classList.contains("is-categories") ? "categories"
				: item.classList.contains("is-language") ? "language" : "";
			if (!kind) continue;

			const unavailable = (kind === "categories" || kind === "language") && options.markUnavailable;
			for (const row of item.querySelectorAll("li.list-item")) {
				const input = row.querySelector("input[type='checkbox']");
				const labelEl = row.querySelector(".form-check-label");
				if (!input || !labelEl) continue;

				const countEl = labelEl.querySelector(".form-check-count");
				const label = (countEl ? labelEl.textContent.replace(countEl.textContent, "") : labelEl.textContent)
					.replace(/\s+/g, " ").trim();
				const entry = { kind, key: slug(label), label, input, row, labelEl, countEl };
				input.dataset.mhtmlFilter = `${kind}:${entry.key}`;
				groups[kind].push(entry);

				if (unavailable) {
					input.disabled = true;
					input.checked = false;
					row.classList.add("is-unavailable");
					row.title = "This facet is not stored in the offline capture.";
				}
			}

			if (unavailable) {
				const title = item.querySelector(".filter-item-title");
				if (title && !title.querySelector(".mhtml-facet-note")) {
					const note = document.createElement("span");
					note.className = "mhtml-facet-note";
					note.textContent = "unavailable offline";
					title.appendChild(note);
				}
			}
		}
	}

	function decorateClear(button) {
		button.classList.add("mhtml-clear");
		button.setAttribute("type", "button");
		const icon = button.querySelector("i.icon-x-mark");
		if (icon) icon.outerHTML = CROSS;
		else if (!button.querySelector("svg")) button.insertAdjacentHTML("beforeend", CROSS);
	}

	function onFacetChange(event) {
		const input = event.target;
		if (!(input instanceof HTMLInputElement) || input.type !== "checkbox") return;
		const tag = input.dataset.mhtmlFilter || "";
		const split = tag.indexOf(":");
		if (split < 0) return;
		const kind = tag.slice(0, split);
		const key = tag.slice(split + 1);

		if (kind === "source") {
			if (input.checked) state.sources.add(key);
			else state.sources.delete(key);
			state.suppressed.clear();
		} else if (kind === "type") {
			if (input.checked) { state.manual.add(key); state.suppressed.delete(key); }
			else { state.manual.delete(key); state.suppressed.add(key); }
		} else if (kind === "applications") {
			if (input.checked) state.apps.add(key);
			else state.apps.delete(key);
		} else {
			input.checked = false;
			return;
		}

		apply();
	}

	function autoTypes() {
		const auto = new Set();
		for (const source of state.sources) {
			for (const key of CASCADE[source] || []) auto.add(key);
		}
		return auto;
	}

	function sync() {
		const auto = autoTypes();
		const types = new Set();
		for (const key of auto) if (!state.suppressed.has(key)) types.add(key);
		for (const key of state.manual) types.add(key);
		state.types = types;

		for (const row of groups.type) row.input.checked = types.has(row.key);
		for (const row of groups.applications) row.input.checked = state.apps.has(row.key);
		for (const row of groups.source) {
			const on = state.sources.has(row.key);
			row.input.checked = on;
			const cascade = CASCADE[row.key] || [];
			const hit = cascade.filter(key => types.has(key)).length;
			row.input.indeterminate = on && hit > 0 && hit < cascade.length;
			row.row.classList.toggle("is-active", on);
		}
		for (const row of groups.type) row.row.classList.toggle("is-active", types.has(row.key));

		const extra = Array.from(types).filter(key => !auto.has(key)).length;
		const count = state.sources.size + state.apps.size + extra;
		const active = count > 0 || state.keyword.length > 0;

		if (badge) {
			badge.textContent = String(count);
			badge.classList.toggle("invisible", count === 0);
		}
		if (clearButton) {
			clearButton.classList.toggle("invisible", !active);
			clearButton.disabled = !active;
		}
		renderChips();
		return count;
	}

	function apply() {
		sync();
		const types = state.types;
		const apps = state.apps;
		const keyword = state.keyword;
		const restrictTypes = types.size > 0 || state.sources.size > 0;
		const active = restrictTypes || apps.size > 0 || keyword.length > 0;

		if (engine && engine.hasData) {
			engine.setFilter(active ? item => {
				if (restrictTypes && !types.has(item.typeKey)) return false;
				if (apps.size && !item.apps.some(app => apps.has(app))) return false;
				if (keyword && item.haystack.indexOf(keyword) < 0) return false;
				return true;
			} : null);
			if (options.debug) console.info("[EpicLearnFilters]", engine.matched, "/", engine.total);
			return;
		}
		applyDomFilter(active, restrictTypes, types, apps, keyword);
	}

	// Fallback for captures that already contain cards but ship no sidecar list.
	function applyDomFilter(active, restrictTypes, types, apps, keyword) {
		const list = document.querySelector("learning-list > ul");
		if (!list) return;
		let shown = 0;
		for (const card of list.querySelectorAll(":scope > li")) {
			if (card.classList.contains("mhtml-learn-empty")) continue;
			const kickerNode = card.querySelector(".card-body-kicker");
			const kicker = (kickerNode ? kickerNode.textContent : "").replace(/\s+/g, " ").trim().toLowerCase();
			let typeKey = "";
			for (const rule of TYPE_RULES) {
				if (rule.test.test(kicker)) { typeKey = rule.key; break; }
			}
			const cardApps = Array.from(card.querySelectorAll("[data-tooltip-right]"))
				.map(node => slug((node.getAttribute("data-tooltip-right") || "").split(":")[0]));
			const haystack = `${card.textContent} ${cardApps.join(" ")}`.toLowerCase();
			const keep = !active
				|| ((!restrictTypes || types.has(typeKey))
					&& (!apps.size || cardApps.some(app => apps.has(app)))
					&& (!keyword || haystack.indexOf(keyword) >= 0));
			card.hidden = !keep;
			if (keep) shown++;
		}
		const label = document.querySelector(options.countSelector);
		if (label) label.textContent = `${shown} ${shown === 1 ? "result" : "results"}`;
	}

	function onClear(event) {
		if (event) {
			event.preventDefault();
			event.stopPropagation();
		}
		state.sources.clear();
		state.types.clear();
		state.manual.clear();
		state.suppressed.clear();
		state.apps.clear();
		state.keyword = "";
		if (keywordInput) keywordInput.value = "";
		clearTimeout(keywordTimer);
		apply();
	}

	function renderChips() {
		if (!chipBar) return;
		const chips = [];
		for (const row of groups.source) if (state.sources.has(row.key)) chips.push({ kind: "source", key: row.key, label: row.label });
		for (const row of groups.type) if (state.types.has(row.key)) chips.push({ kind: "type", key: row.key, label: row.label });
		for (const row of groups.applications) if (state.apps.has(row.key)) chips.push({ kind: "applications", key: row.key, label: row.label });
		if (state.keyword) chips.push({ kind: "keyword", key: "query", label: `“${state.keyword}”` });

		if (!chips.length) {
			chipBar.replaceChildren();
			chipBar.hidden = true;
			return;
		}

		const nodes = chips.map(chip => {
			const button = document.createElement("button");
			button.type = "button";
			button.className = "mhtml-chip";
			button.dataset.kind = chip.kind;
			button.dataset.key = chip.key;
			button.title = `Remove ${chip.label}`;
			const text = document.createElement("span");
			text.textContent = chip.label;
			button.appendChild(text);
			button.insertAdjacentHTML("beforeend", CROSS);
			return button;
		});

		if (chips.length > 1) {
			const clear = document.createElement("button");
			clear.type = "button";
			clear.className = "mhtml-chip mhtml-chip-clear";
			clear.dataset.kind = "clear";
			clear.dataset.key = "all";
			clear.textContent = "Clear all";
			nodes.push(clear);
		}

		chipBar.hidden = false;
		chipBar.replaceChildren(...nodes);
	}

	function onChipClick(event) {
		const target = event.target;
		if (!(target instanceof Element)) return;
		const chip = target.closest(".mhtml-chip");
		if (!chip) return;
		event.preventDefault();
		event.stopPropagation();

		const kind = chip.dataset.kind;
		const key = chip.dataset.key;
		if (kind === "clear") { onClear(); return; }
		if (kind === "source") { state.sources.delete(key); state.suppressed.clear(); }
		else if (kind === "type") { state.manual.delete(key); state.suppressed.add(key); }
		else if (kind === "applications") state.apps.delete(key);
		else if (kind === "keyword") {
			state.keyword = "";
			if (keywordInput) keywordInput.value = "";
		}
		apply();
	}

	function updateFacetCounts() {
		if (!options.updateCounts || !engine || !engine.hasData) return;
		const items = engine.metadata();
		const typeCounts = new Map();
		const appCounts = new Map();
		for (const item of items) {
			typeCounts.set(item.typeKey, (typeCounts.get(item.typeKey) || 0) + 1);
			for (const app of item.apps) appCounts.set(app, (appCounts.get(app) || 0) + 1);
		}
		for (const row of groups.type) setCount(row, typeCounts.get(row.key) || 0);
		for (const row of groups.applications) setCount(row, appCounts.get(row.key) || 0);
		for (const row of groups.source) {
			let sum = 0;
			for (const key of CASCADE[row.key] || []) sum += typeCounts.get(key) || 0;
			setCount(row, sum);
		}
	}

	function setCount(row, value) {
		let node = row.countEl;
		if (!node) {
			node = document.createElement("span");
			node.className = "form-check-count";
			row.labelEl.appendChild(node);
			row.countEl = node;
		}
		node.textContent = `(${value})`;
		row.row.classList.toggle("is-empty", value === 0);
	}

	function startEngine() {
		let settled = false;
		const start = api => {
			if (settled) return;
			settled = true;
			engine = api && api.hasData ? api : null;
			updateFacetCounts();
			apply();
		};
		const existing = window.__mhtmlEpicLearnList;
		if (existing && existing.ready) {
			existing.ready.then(() => start(existing));
			return;
		}
		document.addEventListener("mhtml:learnlist-ready", () => start(window.__mhtmlEpicLearnList), { once: true });
		setTimeout(() => start(null), 800);
	}

	function slug(value) {
		return String(value || "")
			.normalize("NFD")
			.replace(/[\u0300-\u036f]/g, "")
			.toLowerCase()
			.replace(/&/g, " ")
			.replace(/[^a-z0-9]+/g, "-")
			.replace(/^-+|-+$/g, "");
	}

	function injectStyle() {
		const style = document.createElement("style");
		style.textContent = `
			html.mhtml-filters-theme {
				--mf-text: #eef2f7; --mf-muted: #98a1b0; --mf-dim: #6b7381;
				--mf-line: #252a33; --mf-track: #0f1217;
				--mf-accent: #2f9bff; --mf-violet: #8b5cf6; --mf-amber: #ffb020; --mf-green: #3ddc97;
			}
			.mhtml-filters-ready .invisible { visibility: hidden !important; opacity: 0; pointer-events: none; }
			.mhtml-filters-ready ul { list-style: none; margin: 0; padding: 0; }
			.mhtml-filters-ready .content-items-filters {
				max-height: calc(100vh - 130px); overflow: auto; padding-right: 8px;
				scrollbar-width: thin; scrollbar-color: #2f9bff var(--mf-track);
			}
			.mhtml-filters-ready .content-items-filters::-webkit-scrollbar { width: 10px; }
			.mhtml-filters-ready .content-items-filters::-webkit-scrollbar-track { background: var(--mf-track); border-radius: 8px; }
			.mhtml-filters-ready .content-items-filters::-webkit-scrollbar-thumb {
				border-radius: 8px; border: 2px solid var(--mf-track);
				background: linear-gradient(180deg, #4aa8ff, #1f6fd0);
			}
			.mhtml-filters-ready .content-items-filters::-webkit-scrollbar-thumb:hover { background: linear-gradient(180deg, #6fbcff, #2f9bff); }
			.mhtml-filters-ready .content-items-filters-header { display: flex; align-items: center; gap: 10px; padding-bottom: 14px; }
			.mhtml-filters-ready .content-items-filters-header .title { font-size: 18px; font-weight: 700; color: var(--mf-text); }
			.mhtml-filters-ready .filters-count {
				display: inline-flex; align-items: center; justify-content: center; min-width: 24px; height: 22px;
				padding: 0 8px; border-radius: 999px; font: 700 12px/1 system-ui, sans-serif; color: #04121f;
				background: linear-gradient(180deg, #63b6ff, #2f9bff); box-shadow: 0 4px 14px rgba(47, 155, 255, .35);
				transition: opacity .16s ease;
			}
			.mhtml-filters-ready .mhtml-clear {
				margin-left: auto; display: inline-flex; align-items: center; gap: 7px;
				padding: 6px 10px; border: 1px solid transparent; border-radius: 8px; background: transparent;
				color: var(--mf-text); font: 600 14px/1 system-ui, sans-serif; cursor: pointer;
				transition: opacity .16s ease, background .14s ease, border-color .14s ease, transform .12s ease;
			}
			.mhtml-filters-ready .mhtml-clear:hover { background: rgba(255, 95, 86, .12); border-color: rgba(255, 95, 86, .4); color: #ff8a80; }
			.mhtml-filters-ready .mhtml-clear:active { transform: scale(.97); }
			.mhtml-filters-ready .mhtml-clear svg { width: 13px; height: 13px; fill: none; stroke: currentColor; stroke-width: 1.9; stroke-linecap: round; }
			.mhtml-filters-ready .filter-item-title {
				display: flex; align-items: baseline; gap: 8px;
				margin: 20px 0 8px; font-size: 15px; font-weight: 700; color: var(--mf-text);
			}
			.mhtml-filters-ready .mhtml-facet-note { font: 500 10.5px/1 system-ui, sans-serif; letter-spacing: .4px; text-transform: uppercase; color: var(--mf-dim); }
			.mhtml-filters-ready .form-check { margin: 0; padding: 0; }
			.mhtml-filters-ready .checkbox label {
				display: flex; align-items: center; gap: 10px; margin: 0 -8px; padding: 6px 8px;
				border-radius: 8px; cursor: pointer; transition: background .14s ease;
			}
			.mhtml-filters-ready .checkbox label:hover { background: rgba(255, 255, 255, .05); }
			.mhtml-filters-ready input.form-check-input {
				appearance: none; -webkit-appearance: none; position: relative; flex: 0 0 18px;
				width: 18px; height: 18px; margin: 0; border-radius: 5px; cursor: pointer;
				border: 1.5px solid #39404d; background: #0f1217;
				transition: background .14s ease, border-color .14s ease, box-shadow .14s ease;
			}
			.mhtml-filters-ready input.form-check-input:hover { border-color: #55606f; }
			.mhtml-filters-ready input.form-check-input:checked {
				border-color: #4aa8ff; background: linear-gradient(180deg, #4aa8ff, #1f86f0);
				box-shadow: 0 0 0 3px rgba(47, 155, 255, .15);
			}
			.mhtml-filters-ready input.form-check-input:checked::after {
				content: ""; position: absolute; left: 5px; top: 1px; width: 5px; height: 9px;
				border: solid #fff; border-width: 0 2px 2px 0; transform: rotate(42deg);
			}
			.mhtml-filters-ready input.form-check-input:indeterminate {
				border-color: #4aa8ff; background: linear-gradient(180deg, #2b6ea8, #1b4f80);
			}
			.mhtml-filters-ready input.form-check-input:indeterminate::after {
				content: ""; position: absolute; left: 3px; top: 6.5px; width: 9px; height: 2px; border: 0; border-radius: 1px; background: #cfe6ff; transform: none;
			}
			.mhtml-filters-ready input.form-check-input:focus-visible { outline: 2px solid var(--mf-accent); outline-offset: 2px; }
			.mhtml-filters-ready .form-check-label { color: var(--mf-muted); font-size: 14px; line-height: 1.35; transition: color .14s ease; }
			.mhtml-filters-ready input.form-check-input:checked + .form-check-label { color: var(--mf-text); font-weight: 600; }
			.mhtml-filters-ready .form-check-count { margin-left: 6px; color: var(--mf-dim); font-variant-numeric: tabular-nums; }
			.mhtml-filters-ready li.is-empty .form-check-label { opacity: .72; }
			.mhtml-filters-ready li.is-unavailable label { opacity: .4; cursor: not-allowed; }
			.mhtml-filters-ready li.is-unavailable input { cursor: not-allowed; }
			.mhtml-filter-chips { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin: 0 0 14px; }
			.mhtml-filter-chips[hidden] { display: none; }
			.mhtml-chip {
				display: inline-flex; align-items: center; gap: 8px; height: 30px; padding: 0 10px 0 13px;
				border-radius: 999px; cursor: pointer; font: 600 12.5px/1 system-ui, sans-serif;
				color: #dbe7f5; border: 1px solid rgba(47, 155, 255, .45); background: rgba(47, 155, 255, .14);
				transition: transform .12s ease, box-shadow .12s ease, background .12s ease;
			}
			.mhtml-chip[data-kind="source"] { border-color: rgba(139, 92, 246, .5); background: rgba(139, 92, 246, .16); color: #e3dbff; }
			.mhtml-chip[data-kind="applications"] { border-color: rgba(61, 220, 151, .45); background: rgba(61, 220, 151, .14); color: #d3f7e6; }
			.mhtml-chip[data-kind="keyword"] { border-color: rgba(255, 176, 32, .45); background: rgba(255, 176, 32, .14); color: #ffe6bd; }
			.mhtml-chip:hover { transform: translateY(-1px); box-shadow: 0 8px 18px rgba(0, 0, 0, .4); }
			.mhtml-chip svg { width: 12px; height: 12px; fill: none; stroke: currentColor; stroke-width: 2; stroke-linecap: round; opacity: .85; }
			.mhtml-chip-clear { border-style: dashed; border-color: #3a414d; background: transparent; color: var(--mf-muted); padding: 0 14px; }
			.mhtml-chip-clear:hover { color: #ff8a80; border-color: rgba(255, 95, 86, .5); }
			@media (prefers-reduced-motion: no-preference) {
				.mhtml-chip { animation: mhtml-chip-in .22s ease-out both; }
				@keyframes mhtml-chip-in { from { opacity: 0; transform: translateY(-4px) scale(.96); } to { opacity: 1; transform: none; } }
			}
		`;
		document.head.appendChild(style);
	}
})();