/*
 * Rebuilds Epic's learning grid and pagination from a sidecar .xml file
 * that stores the raw <li class="card"> markup of every learning item.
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
		scrollOnChange: true,
		updateCount: true,
		prefetch: true,
		hideBrokenImages: true,
		debug: false,
		encoding: "quoted-printable",   // "auto" | "quoted-printable" | "raw"
	};

	const options = Object.assign({}, defaults, window.__mhtmlLearnListOptions || {});
	const list = document.querySelector(options.listSelector);
	if (!list) return;

	const pagination = document.querySelector(options.paginationSelector);
	const source = resolveSource();
	if (!source) return;

	// Raw text is cached per URL so re-entering a document never re-reads the sidecar.
	const textCache = window.__mhtmlLearnListTextCache || (window.__mhtmlLearnListTextCache = new Map());
	const pageCache = new Map();
	const perPage = Math.max(1, options.perPage | 0);
	let raw = "";
	let starts = [];
	let ends = [];
	let total = 0;
	let pages = 0;
	let current = 1;

	injectStyle();

	if (options.hideBrokenImages) {
		// Offline captures often miss thumbnails; hide the broken-image glyph instead of showing it.
		list.addEventListener("error", event => {
			if (event.target instanceof HTMLImageElement) event.target.classList.add("mhtml-image-missing");
		}, true);
	}

	loadSource().then(boot).catch(error => console.warn("[EpicLearnList]", error));

	function resolveSource() {
		if (typeof options.text === "string" && options.text.length) return { text: options.text };
		if (typeof options.url === "string" && options.url) return { url: options.url };
		if (typeof options.source === "string" && options.source) return { url: mediaUrl(options.source) };
		// Fallback for documents opened straight from disk: <name>.mhtml -> <name>.xml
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

	function loadSource() {
		if (source.text !== undefined) return Promise.resolve(source.text);
		const hit = textCache.get(source.url);
		if (hit !== undefined) return Promise.resolve(hit);
		return readText(source.url).then(text => {
			textCache.set(source.url, text);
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

	// Sidecars are usually saved straight from the MHTML part body, so they are still
	// quoted-printable. fetch() undoes charset only, never transfer encoding.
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
		// Strong QP markers: an escaped attribute quote or a soft line break.
		if (/=3D\s*["']/.test(text) || /=\r?\n/.test(text)) return "quoted-printable";
		// Already-decoded markup must never be decoded twice; URLs may legitimately contain "=3D".
		if (/<li[\s>]/i.test(text)) return "raw";
		return /=[0-9A-F]{2}/i.test(text) ? "quoted-printable" : "raw";
	}

	function decodeQuotedPrintable(text) {
		if (text.indexOf("=") < 0) return text;
		const decoder = new TextDecoder("utf-8");
		const memo = new Map();
		// Soft breaks are transport-only newlines, not content.
		const joined = text.replace(/=\r?\n/g, "");
		// Consecutive escapes decode as one byte run so multi-byte UTF-8 (=C3=A9, =E6=97=A5) survives.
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
		// Single linear pass; only offsets are stored, so no card markup is copied or parsed here.
		// Depth tracking is required because each card contains nested <li> icon/menu nodes.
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

	function boot(text) {
		const began = performance.now();
		raw = prepare(text);
		const index = indexCards(raw);
		starts = index.open;
		ends = index.close;
		total = starts.length;
		if (!total) return;

		pages = Math.ceil(total / perPage);
		current = clamp(parseInt(options.page, 10) || 1, 1, pages);

		list.classList.add("mhtml-learn-list");
		if (pagination) {
			pagination.classList.add("mhtml-learn-pagination");
			pagination.addEventListener("click", onPageClick, true);
		}

		render(current, false);
		updateCount();

		window.__mhtmlEpicLearnList = {
			total, pages, perPage,
			get page() { return current; },
			go(page) { render(clamp(page | 0, 1, pages), true); }
		};

		if (options.debug) {
			console.info(`[EpicLearnList] ${total} cards / ${pages} pages in ${(performance.now() - began).toFixed(1)} ms`);
		}
	}

	function pageHtml(page) {
		const from = (page - 1) * perPage;
		const to = Math.min(from + perPage, total);
		let html = "";
		for (let i = from; i < to; i++) html += raw.slice(starts[i], ends[i]);
		return html;
	}

	function pageTemplate(page) {
		let template = pageCache.get(page);
		if (template) return template;
		// Template content is inert: parsing a page never triggers image requests.
		template = document.createElement("template");
		template.innerHTML = pageHtml(page);
		pageCache.set(page, template);
		return template;
	}

	function render(page, scroll) {
		current = clamp(page, 1, pages);
		list.replaceChildren(pageTemplate(current).content.cloneNode(true));
		renderPagination();
		if (scroll && options.scrollOnChange) scrollToList();
		if (options.prefetch) prefetch(current);
	}

	function renderPagination() {
		if (!pagination) return;
		const parts = [];
		parts.push(navItem(
			"is-previous", "previous-page", current - 1, current === 1,
			`<i class="eds-icon icon-chevron-left icon-pad-right fs-lg align-middle"></i><div class="d-none d-lg-inline">Previous</div>`
		));

		for (const entry of pageNumbers()) {
			if (entry === "...") {
				parts.push(`<li class="page-item disabled"><a class="page-link" href="#" aria-disabled="true" tabindex="-1">...</a></li>`);
			} else if (entry === current) {
				parts.push(`<li class="page-item active"><span class="page-link">${entry}</span></li>`);
			} else {
				parts.push(`<li class="page-item"><a class="page-link" href="#" data-page="${entry}">${entry}</a></li>`);
			}
		}

		parts.push(navItem(
			"is-next", "next-page", current + 1, current === pages,
			`<div class="d-none d-lg-inline">Next</div><i class="eds-icon icon-chevron-right icon-pad-left fs-lg align-middle"></i>`
		));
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
			const all = [];
			for (let i = 1; i <= pages; i++) all.push(i);
			return all;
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
		// Capture + preventDefault keeps the host from treating pagination as a document navigation.
		const target = event.target;
		if (!(target instanceof Element)) return;
		const link = target.closest("a.page-link");
		if (!link || !pagination.contains(link)) return;

		event.preventDefault();
		event.stopPropagation();

		const page = parseInt(link.dataset.page, 10);
		if (!page || page === current || page < 1 || page > pages) return;
		render(page, true);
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
		if (label && /results?/i.test(label.textContent || "")) label.textContent = `${total} results`;
	}

	function scrollToList() {
		const anchor = list.closest("main") || list;
		const top = anchor.getBoundingClientRect().top + window.scrollY - 16;
		window.scrollTo({ top: Math.max(0, top), behavior: "smooth" });
	}

	function clamp(value, min, max) {
		return value < min ? min : value > max ? max : value;
	}

	function injectStyle() {
		const style = document.createElement("style");
		style.textContent = `
			ul.pagination.mhtml-learn-pagination .page-link { cursor: pointer; }
			ul.pagination.mhtml-learn-pagination .page-item.disabled .page-link { cursor: default; }
			.mhtml-learn-list .mhtml-image-missing { visibility: hidden; }
		`;
		document.head.appendChild(style);
	}
})();