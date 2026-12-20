/* Overlay loading konten viewer: blokir semua input sampai host melepasnya. */
(function () {
	if (window.__mhtmlContentLoading) {
		window.__mhtmlContentLoading.setTheme(window.__mhtmlLoadingTheme);
		window.__mhtmlContentLoading.show();
		return;
	}

	var EVENTS = ['click', 'auxclick', 'dblclick', 'contextmenu', 'mousedown', 'mouseup',
		'pointerdown', 'pointerup', 'touchstart', 'touchend', 'touchmove',
		'wheel', 'keydown', 'keyup', 'dragstart', 'selectstart'];

	var style = document.createElement('style');
	style.textContent = [
		'#__mhtmlLoadingOverlay{',
		'--cl-bg:#141417;--cl-text:#9aa0aa;--cl-ring:#2e3138;--cl-accent:#4f8cc9;',
		'position:fixed;top:0;left:0;right:0;bottom:0;z-index:2147483647;',
		'display:flex;flex-direction:column;align-items:center;justify-content:center;',
		'background:var(--cl-bg);color:var(--cl-text);',
		'font:13px/1.4 "Segoe UI",system-ui,sans-serif;',
		'cursor:progress;user-select:none;-webkit-user-select:none;touch-action:none;}',
		'#__mhtmlLoadingOverlay[data-theme="light"]{',
		'--cl-bg:#f4f6f9;--cl-text:#5a6472;--cl-ring:#dde3ea;--cl-accent:#3b82c4;}',
		'#__mhtmlLoadingOverlay .cl-spinner{width:34px;height:34px;margin-bottom:14px;',
		'border-radius:50%;border:3px solid var(--cl-ring);border-top-color:var(--cl-accent);',
		'animation:__mhtmlLoadingSpin .8s linear infinite;}',
		'@keyframes __mhtmlLoadingSpin{to{transform:rotate(360deg)}}'
	].join('');
	(document.head || document.documentElement).appendChild(style);

	var overlay = document.createElement('div');
	overlay.id = '__mhtmlLoadingOverlay';
	overlay.innerHTML = '<div class="cl-spinner"></div><div>Loading\u2026</div>';

	var active = false;
	var savedOverflow = '';
	function block(e) {
		e.stopPropagation();
		if (e.cancelable) e.preventDefault();
	}
	var api = {
		show: function () {
			if (active) return;
			active = true;
			// documentElement (bukan body): bisa dipasang saat <head> baru diparse (body belum ada),
			// dan kebal containing-block dari transform/filter milik halaman.
			document.documentElement.appendChild(overlay);
			savedOverflow = document.documentElement.style.overflow;
			document.documentElement.style.overflow = 'hidden'; // kunci scrollbar; scroll programmatic tetap jalan
			for (var i = 0; i < EVENTS.length; i++)
				window.addEventListener(EVENTS[i], block, { capture: true, passive: false });
		},
		hide: function () {
			if (!active) return;
			active = false;
			for (var i = 0; i < EVENTS.length; i++)
				window.removeEventListener(EVENTS[i], block, { capture: true });
			document.documentElement.style.overflow = savedOverflow;
			if (overlay.parentNode) overlay.parentNode.removeChild(overlay);
		},
		setTheme: function (mode) {
			var light = mode === 'light' ||
				(mode !== 'dark' && window.matchMedia('(prefers-color-scheme: light)').matches);
			overlay.setAttribute('data-theme', light ? 'light' : 'dark');
		}
	};
	window.__mhtmlContentLoading = api;
	window.__mhtmlShowContentLoading = api.show;
	window.__mhtmlHideContentLoading = api.hide;
	api.setTheme(window.__mhtmlLoadingTheme);
	api.show();
})();