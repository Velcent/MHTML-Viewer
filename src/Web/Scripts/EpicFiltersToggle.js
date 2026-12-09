/*
 * Restores the learning page "Filters" button: toggles the filter sidebar the
 * same way the live page toggles main.content-container.are-filters-visible.
 */
(function () {
	if (window.__mhtmlEpicFiltersReady) return;
	window.__mhtmlEpicFiltersReady = true;

	const defaults = {
		buttonSelector: "",
		panelSelector: ".content-filters.learning-content-filters, .content-filters",
		containerSelector: "main.content-container",
		visibleClass: "are-filters-visible",
		initial: null,          // null = follow captured state | "visible" | "hidden"
		animate: true,
		closeOnEscape: true,
		fallbackLayout: true,
		debug: false
	};

	const options = Object.assign({}, defaults, window.__mhtmlFiltersOptions || {});
	const panel = document.querySelector(options.panelSelector);
	if (!panel) return;

	const button = findButton();
	if (!button) return;

	const container = panel.closest(options.containerSelector)
		|| document.querySelector(options.containerSelector)
		|| panel.parentElement;

	let visible = options.initial
		? options.initial === "visible"
		: container.classList.contains(options.visibleClass);

	if (!panel.id) panel.id = "mhtml-content-filters";
	button.setAttribute("aria-controls", panel.id);
	button.addEventListener("click", onClick, true);
	if (options.closeOnEscape) document.addEventListener("keydown", onKeydown, true);

	applyFallbackLayout();
	apply(visible, false);

	window.__mhtmlEpicFilters = {
		toggle,
		show() { apply(true, true); },
		hide() { apply(false, true); },
		get visible() { return visible; }
	};

	function findButton() {
		if (options.buttonSelector) return document.querySelector(options.buttonSelector);
		const scope = document.querySelector("filters-bar")
			|| document.querySelector(".filter-bar-wrapper")
			|| document;
		const buttons = Array.from(scope.querySelectorAll("button"));
		// Icon first, label second: survives localized captures where "Filters" is translated.
		return buttons.find(item => item.querySelector("i[class*='icon-three-lines-horizontal']"))
			|| buttons.find(item => /^filters?$/i.test((item.textContent || "").trim()))
			|| null;
	}

	function onClick(event) {
		event.preventDefault();
		event.stopPropagation();
		toggle();
	}

	function onKeydown(event) {
		if (event.key !== "Escape" || !visible) return;
		apply(false, true);
		button.focus();
	}

	function toggle() {
		apply(!visible, true);
	}

	function apply(next, animate) {
		visible = next;

		// State class drives the original layout (content column widens when filters close).
		container.classList.toggle(options.visibleClass, visible);
		container.classList.toggle("mhtml-filters-hidden", !visible);
		panel.classList.toggle("mhtml-filters-open", visible);
		button.classList.toggle("is-active", visible);
		button.setAttribute("aria-expanded", visible ? "true" : "false");
		panel.setAttribute("aria-hidden", visible ? "false" : "true");

		// Inline display outranks the captured stylesheet, so the toggle still works
		// when styles.css was archived with an empty body.
		panel.style.display = visible ? "" : "none";

		if (visible && animate && options.animate && panel.animate) {
			panel.animate(
				[{ opacity: 0, transform: "translateX(10px)" }, { opacity: 1, transform: "none" }],
				{ duration: 160, easing: "ease-out" }
			);
		}

		if (options.debug) console.info("[EpicFilters]", visible ? "shown" : "hidden");
	}

	function applyFallbackLayout() {
		if (!options.fallbackLayout) return;
		if (!window.matchMedia("(min-width: 992px)").matches) return;
		// Only supply the two-column layout when the archive lost the original stylesheet.
		if (getComputedStyle(container).display !== "block") return;

		container.classList.add("mhtml-filters-fallback");
		const style = document.createElement("style");
		style.textContent = `
			main.content-container.mhtml-filters-fallback { display: flex; align-items: flex-start; gap: 24px; }
			main.content-container.mhtml-filters-fallback > .content-main { flex: 1 1 auto; min-width: 0; }
			main.content-container.mhtml-filters-fallback > .content-filters { flex: 0 0 300px; }
		`;
		document.head.appendChild(style);
	}
})();