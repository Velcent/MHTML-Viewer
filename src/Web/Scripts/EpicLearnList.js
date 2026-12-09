/*
 * Offline learning grid: loads the sidecar card markup once, indexes every card,
 * then renders filtered, paginated pages into learning-list > ul.
 */
(function () {
	if (window.__mhtmlEpicLearnListReady) return;
	window.__mhtmlEpicLearnListReady = true;

	const defaults = {
		listSelector: "learning-list > ul",
		paginationSelector: "pagination ul.pagination, ul.pagination",
		countSelector: "filters-bar span.fs-sm",
		perPage: 20,
		page: 1,
		siblings: 2,
		edges: 1,
		maxButtons: 11,
		encoding: "auto",
		scrollOnChange: true,
		updateCount: true,
		prefetch: true,
		hideBrokenImages: true,
		animate: true,
		debug: false
	};

	const options = Object.assign({}, defaults, window.__mhtmlLearnListOptions || {});
	const list = document.querySelector(options.listSelector);
	const pagination = document.querySelector(options.paginationSelector);
	const perPage = Math.max(1, options.perPage | 0);

	// Kicker text ("Community Tutorial", "Course", ...) mapped to the sidebar Type facets.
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

	const CHEVRON = {
		left: `<svg class="mhtml-chevron" viewBox="0 0 16 16" aria-hidden="true"><path d="M10 3 5 8l5 5"/></svg>`,
		right: `<svg class="mhtml-chevron" viewBox="0 0 16 16" aria-hidden="true"><path d="m6 3 5 5-5 5"/></svg>`
	};

	let raw = "";
	let starts = [];
	let ends = [];
	let meta = null;
	let view = [];
	let pages = 1;
	let current = 1;
	let predicate = null;
	let isReady = false;
	let resolveReady;

	const ready = new Promise(resolve => { resolveReady = resolve; });
	const pageCache = new Map();
	const listeners = new Set();
	const textCache = window.__mhtmlLearnListTextCache || (window.__mhtmlLearnListTextCache = new Map());

	const api = {
		ready,
		perPage,
		get hasData() { return starts.length > 0; },
		get total() { return starts.length; },
		get matched() { return view.length; },
		get pages() { return pages; },
		get page() { return current; },
		metadata,
		go(page, scroll) { if (isReady && starts.length) render(clamp(page | 0, 1, pages), scroll !== false); },
		setFilter(fn) {
			predicate = typeof fn === "function" ? fn : null;
			if (isReady) applyFilter(true);
		},
		onChange(fn) { listeners.add(fn); return () => listeners.delete(fn); }
	};
	window.__mhtmlEpicLearnList = api;

	injectStyle();
	if (!list) { resolveReady(api); return; }

	if (options.hideBrokenImages) {
		list.addEventListener("error", event => {
			if (event.target instanceof HTMLImageElement) event.target.classList.add("mhtml-image-missing");
		}, true);
	}

	const source = resolveSource();
	if (!source) { resolveReady(api); return; }

	loadSource(source).then(boot).catch(error => {
		console.warn("[EpicLearnList]", error);
		resolveReady(api);
	});

	function resolveSource() {
		if (typeof options.text === "string" && options.text.length) return { text: options.text };
		if (typeof options.url === "string" && options.url) return { url: options.url };
		if (typeof options.source === "string" && options.source) return { url: mediaUrl(options.source) };
		if (location.protocol === "file:") {
			return { url: location.href.replace(/\.(mhtml?|html?)([?#].*)?$/i, ".xml") };
		}
		return null;
	}

	function mediaUrl(path) {
		if (/^[a-z][a-z0-9+.-]*:/i.test(path) || path.startsWith("//")) return path;
		const clean = String(path).replace(/\\/g, "/").replace(/^\/+/, "");
		return "https://media.local/" + clean.split("/").map(encodeURIComponent).join("/");
	}

	function loadSource(target) {
		if (target.text !== undefined) return Promise.resolve(target.text);
		const hit = textCache.get(target.url);
		if (hit !== undefined) return Promise.resolve(hit);
		return readText(target.url).then(text => {
			textCache.set(target.url, text);
			return text;
		});
	}

	function readText(url) {
		if (!window.fetch) return xhrText(url);
		return fetch(url, { credentials: "omit" })
			.then(response => {
				if (!response.ok) throw new Error("HTTP " + response.status);
				return response.text();
			})
			.catch(() => xhrText(url));
	}

	function xhrText(url) {
		return new Promise((resolve, reject) => {
			const xhr = new XMLHttpRequest();
			xhr.open("GET", url, true);
			xhr.onload = () => (xhr.status === 0 || (xhr.status >= 200 && xhr.status < 400))
				? resolve(xhr.responseText)
				: reject(new Error("HTTP " + xhr.status));
			xhr.onerror = () => reject(new Error("Network error"));
			xhr.send();
		});
	}

	// Sidecars are saved from the MHTML part body, so they are often still quoted-printable.
	function prepare(text) {
		if (text.charCodeAt(0) === 0xFEFF) text = text.slice(1);
		if (resolveEncoding(text) === "quoted-printable") text = decodeQuotedPrintable(text);
		if (text.indexOf("<!--") >= 0) text = text.replace(/<!--[\s\S]*?-->/g, "");
		if (text.indexOf("<![CDATA[") >= 0) text = text.replace(/<!\[CDATA\[([\s\S]*?)\]\]>/g, "$1");
		return text;
	}

	function resolveEncoding(text) {
		const forced = String(options.encoding || "auto").toLowerCase();
		if (forced !== "auto") return forced;
		if (/=3D\s*["']/.test(text) || /=\r?\n/.test(text)) return "quoted-printable";
		if (/<li[\s>]/i.test(text)) return "raw";
		return /=[0-9A-F]{2}/i.test(text) ? "quoted-printable" : "raw";
	}

	function decodeQuotedPrintable(text) {
		if (text.indexOf("=") < 0) return text;
		const decoder = new TextDecoder("utf-8");
		const memo = new Map();
		const joined = text.replace(/=\r?\n/g, "");
		return joined.replace(/(?:=[0-9A-Fa-f]{2})+/g, run => {
			const hit = memo.get(run);
			if (hit !== undefined) return hit;
			const bytes = new Uint8Array(run.length / 3);
			let ascii = true;
			for (let i = 0, j = 0; i < run.length; i += 3, j++) {
				const byte = parseInt(run.slice(i + 1, i + 3), 16);
				bytes[j] = byte;
				if (byte > 0x7F) ascii = false;
			}
			const value = ascii && bytes.length <= 256 ? String.fromCharCode(...bytes) : decoder.decode(bytes);
			memo.set(run, value);
			return value;
		});
	}

	function indexCards(text) {
		// One linear pass storing offsets only; depth tracking keeps nested <li> icons intact.
		const pattern = /<(\/?)li(?=[\s>/])/gi;
		const open = [];
		const close = [];
		let depth = 0;
		let start = -1;
		let match;
		while ((match = pattern.exec(text)) !== null) {
			if (match[1]) {
				if (depth === 0) continue;
				if (--depth === 0 && start >= 0) {
					const end = text.indexOf(">", pattern.lastIndex);
					open.push(start);
					close.push(end < 0 ? text.length : end + 1);
					start = -1;
				}
			} else {
				if (depth === 0) start = match.index;
				depth++;
			}
		}
		return { open, close };
	}

	function metadata() {
		if (meta) return meta;
		meta = new Array(starts.length);
		for (let i = 0; i < starts.length; i++) meta[i] = readMeta(raw.slice(starts[i], ends[i]));
		return meta;
	}

	function readMeta(html) {
		const kicker = plain(first(html, /class="card-body-kicker[^"]*"[^>]*>([\s\S]*?)<\/div>/));
		const title = plain(first(html, /class="card-body-title[^"]*"[^>]*>([\s\S]*?)<\/h6>/));
		const names = all(html, /class="author-name[^"]*"[^>]*>([\s\S]*?)<\/span>/);
		const author = names.length ? plain(names[names.length - 1]) : "";
		const apps = [];
		for (const tip of all(html, /data-tooltip-right="([^"]*)"/)) {
			const key = slug(tip.split(":")[0]);
			if (key && apps.indexOf(key) < 0) apps.push(key);
		}
		if (!apps.length) {
			for (const icon of all(html, /class="application-icon[^"]*?\bicon-([a-z0-9-]+)"/)) {
				const key = slug(icon);
				if (key && apps.indexOf(key) < 0) apps.push(key);
			}
		}

		const lowered = kicker.toLowerCase();
		let typeKey = "";
		for (const rule of TYPE_RULES) {
			if (rule.test.test(lowered)) { typeKey = rule.key; break; }
		}

		return {
			typeKey,
			kicker,
			title,
			author,
			apps,
			haystack: `${title} ${author} ${kicker} ${apps.join(" ")}`.toLowerCase()
		};
	}

	function first(text, pattern) {
		const match = text.match(pattern);
		return match ? match[1] : "";
	}

	function all(text, pattern) {
		const flags = pattern.flags.indexOf("g") < 0 ? pattern.flags + "g" : pattern.flags;
		const global = new RegExp(pattern.source, flags);
		const out = [];
		let match;
		while ((match = global.exec(text)) !== null) {
			out.push(match[1]);
			if (match.index === global.lastIndex) global.lastIndex++;
		}
		return out;
	}

	function plain(fragment) {
		return String(fragment || "")
			.replace(/<[^>]*>/g, " ")
			.replace(/&nbsp;/gi, " ")
			.replace(/&amp;/gi, "&")
			.replace(/&quot;/gi, "\"")
			.replace(/&#0?39;|&apos;/gi, "'")
			.replace(/&lt;/gi, "<")
			.replace(/&gt;/gi, ">")
			.replace(/\s+/g, " ")
			.trim();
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

	function boot(text) {
		const began = performance.now();
		raw = prepare(text);
		const index = indexCards(raw);
		starts = index.open;
		ends = index.close;
		view = starts.map((_, i) => i);
		pages = Math.max(1, Math.ceil(view.length / perPage));
		current = clamp(parseInt(options.page, 10) || 1, 1, pages);

		list.classList.add("mhtml-learn-list");
		if (pagination) {
			pagination.classList.add("mhtml-learn-pagination");
			pagination.addEventListener("click", onPageClick, true);
		}

		isReady = true;
		if (starts.length) render(current, false);
		resolveReady(api);
		document.dispatchEvent(new Event("mhtml:learnlist-ready"));
		emit();

		if (options.debug) {
			console.info(`[EpicLearnList] ${starts.length} cards / ${pages} pages in ${(performance.now() - began).toFixed(1)} ms`);
		}
	}

	function applyFilter(resetPage) {
		pageCache.clear();
		if (!starts.length) { emit(); return; }
		const items = metadata();
		view = [];
		for (let i = 0; i < starts.length; i++) {
			if (!predicate || predicate(items[i], i)) view.push(i);
		}
		pages = Math.max(1, Math.ceil(view.length / perPage));
		render(resetPage ? 1 : clamp(current, 1, pages), false);
		emit();
	}

	function render(page, scroll) {
		current = clamp(page, 1, pages);
		if (!view.length) renderEmpty();
		else list.replaceChildren(pageTemplate(current).content.cloneNode(true));
		renderPagination();
		updateCount();
		if (scroll && options.scrollOnChange) scrollToList();
		if (options.prefetch && view.length) prefetch(current);
	}

	function pageTemplate(page) {
		let template = pageCache.get(page);
		if (template) return template;

		const from = (page - 1) * perPage;
		const to = Math.min(from + perPage, view.length);
		let html = "";
		for (let i = from; i < to; i++) {
			const index = view[i];
			html += raw.slice(starts[index], ends[index]);
		}

		template = document.createElement("template");
		template.innerHTML = html;
		const items = template.content.children;
		for (let i = 0; i < items.length; i++) {
			items[i].style.setProperty("--mhtml-stagger", `${Math.min(i * 18, 220)}ms`);
		}
		pageCache.set(page, template);
		return template;
	}

	function renderEmpty() {
		const item = document.createElement("li");
		item.className = "mhtml-learn-empty";
		item.innerHTML = `
			<div class="mhtml-empty-card">
				<svg viewBox="0 0 24 24" class="mhtml-empty-icon" aria-hidden="true">
					<circle cx="10.5" cy="10.5" r="6.5"/><path d="m15.5 15.5 4.5 4.5"/>
				</svg>
				<h6>No learning items match these filters</h6>
				<p>Remove a type, or clear every filter to bring the whole library back.</p>
				<button type="button" class="btn btn-md btn-primary mhtml-empty-clear">Clear filters</button>
			</div>`;
		item.querySelector("button").addEventListener("click", () => {
			document.dispatchEvent(new CustomEvent("mhtml:learn-clear-filters"));
		});
		list.replaceChildren(item);
	}

	function renderPagination() {
		if (!pagination) return;
		pagination.hidden = view.length === 0;
		if (pagination.hidden) return;

		const parts = [];
		parts.push(navItem("is-previous", "previous-page", current - 1, current === 1,
			`${CHEVRON.left}<span class="d-none d-lg-inline">Previous</span>`));

		for (const entry of pageNumbers()) {
			if (entry === "...") {
				parts.push(`<li class="page-item disabled"><a class="page-link" href="#" aria-disabled="true" tabindex="-1">...</a></li>`);
			} else if (entry === current) {
				parts.push(`<li class="page-item active"><span class="page-link">${entry}</span></li>`);
			} else {
				parts.push(`<li class="page-item"><a class="page-link" href="#" data-page="${entry}">${entry}</a></li>`);
			}
		}

		parts.push(navItem("is-next", "next-page", current + 1, current === pages,
			`<span class="d-none d-lg-inline">Next</span>${CHEVRON.right}`));
		pagination.innerHTML = parts.join("");
	}

	function navItem(extra, linkClass, page, disabled, inner) {
		if (disabled) {
			return `<li class="page-item ${extra} disabled"><a class="page-link ${linkClass}" href="#" aria-disabled="true" tabindex="-1">${inner}</a></li>`;
		}
		return `<li class="page-item ${extra}"><a class="page-link ${linkClass}" href="#" data-page="${page}">${inner}</a></li>`;
	}

	function pageNumbers() {
		if (pages <= options.maxButtons) {
			const every = [];
			for (let i = 1; i <= pages; i++) every.push(i);
			return every;
		}
		const keep = new Set([1, pages, current]);
		for (let i = 1; i <= options.siblings; i++) {
			if (current - i >= 1) keep.add(current - i);
			if (current + i <= pages) keep.add(current + i);
		}
		for (let i = 1; i <= options.edges; i++) {
			keep.add(i);
			keep.add(pages - i + 1);
		}
		const numbers = Array.from(keep).filter(n => n >= 1 && n <= pages).sort((a, b) => a - b);
		const output = [];
		let previous = 0;
		for (const value of numbers) {
			if (previous) {
				const gap = value - previous;
				if (gap === 2) output.push(previous + 1);
				else if (gap > 2) output.push("...");
			}
			output.push(value);
			previous = value;
		}
		return output;
	}

	function onPageClick(event) {
		const target = event.target;
		if (!(target instanceof Element)) return;
		const link = target.closest("a.page-link");
		if (!link || !pagination.contains(link)) return;
		event.preventDefault();
		event.stopPropagation();
		const page = parseInt(link.dataset.page, 10);
		if (!page || page === current || page < 1 || page > pages) return;
		render(page, true);
		emit();
	}

	function prefetch(page) {
		const idle = window.requestIdleCallback || (callback => setTimeout(callback, 60));
		idle(() => {
			if (page < pages) pageTemplate(page + 1);
			if (page > 1) pageTemplate(page - 1);
		});
	}

	function updateCount() {
		if (!options.updateCount) return;
		const label = document.querySelector(options.countSelector);
		if (!label) return;
		const text = `${view.length} ${view.length === 1 ? "result" : "results"}`;
		if (label.textContent === text) return;
		label.textContent = text;
		label.setAttribute("aria-live", "polite");
		label.classList.remove("mhtml-count-pulse");
		void label.offsetWidth;
		label.classList.add("mhtml-count-pulse");
	}

	function scrollToList() {
		const anchor = list.closest("main") || list;
		const top = anchor.getBoundingClientRect().top + window.scrollY - 16;
		window.scrollTo({ top: Math.max(0, top), behavior: "smooth" });
	}

	function emit() {
		const snapshot = { total: starts.length, matched: view.length, pages, page: current };
		for (const listener of listeners) {
			try { listener(snapshot); } catch (error) { console.warn("[EpicLearnList]", error); }
		}
	}

	function clamp(value, min, max) {
		return value < min ? min : value > max ? max : value;
	}

	function injectStyle() {
		const style = document.createElement("style");
		style.textContent = `
			.mhtml-learn-list .mhtml-image-missing { visibility: hidden; }
			ul.pagination.mhtml-learn-pagination .page-link { cursor: pointer; display: inline-flex; align-items: center; gap: 6px; }
			ul.pagination.mhtml-learn-pagination .page-item.disabled .page-link { cursor: default; opacity: .45; }
			.mhtml-chevron { width: 14px; height: 14px; fill: none; stroke: currentColor; stroke-width: 1.9; stroke-linecap: round; stroke-linejoin: round; }
			.mhtml-count-pulse { animation: mhtml-count-pulse .45s ease-out; }
			@keyframes mhtml-count-pulse {
				0% { color: #2f9bff; transform: translateY(-2px); }
				100% { color: inherit; transform: none; }
			}
			.mhtml-learn-empty { grid-column: 1 / -1; width: 100%; list-style: none; }
			.mhtml-empty-card {
				display: flex; flex-direction: column; align-items: center; gap: 10px;
				padding: 46px 24px; text-align: center; border-radius: 14px;
				border: 1px dashed #2b313b; background: linear-gradient(180deg, #14171d, #0e1116);
			}
			.mhtml-empty-card h6 { margin: 0; font-size: 17px; font-weight: 700; color: #eef2f7; }
			.mhtml-empty-card p { margin: 0; max-width: 44ch; font-size: 13.5px; color: #98a1b0; }
			.mhtml-empty-icon { width: 34px; height: 34px; fill: none; stroke: #2f9bff; stroke-width: 1.7; stroke-linecap: round; }
			.mhtml-empty-clear {
				margin-top: 6px; padding: 9px 18px; border: 0; border-radius: 8px; cursor: pointer;
				font: 600 13.5px/1 system-ui, sans-serif; color: #fff;
				background: linear-gradient(180deg, #4aa8ff, #1f86f0);
				box-shadow: 0 8px 20px rgba(31, 134, 240, .28);
			}
			.mhtml-empty-clear:hover { filter: brightness(1.08); }
			@media (prefers-reduced-motion: no-preference) {
				.mhtml-learn-list > li { animation: mhtml-card-in .3s ease-out both; animation-delay: var(--mhtml-stagger, 0ms); }
				@keyframes mhtml-card-in {
					from { opacity: 0; transform: translateY(10px) scale(.985); }
					to { opacity: 1; transform: none; }
				}
			}
		`;
		document.head.appendChild(style);
	}
})();