/* Intercept klik link dokumen; diteruskan ke host via chrome.webview.postMessage. */
(function () {
	if (window.__mhtmlLinkIntercept) return;
	window.__mhtmlLinkIntercept = true;
	document.addEventListener('click', function (e) {
		if (e.defaultPrevented || e.button !== 0 || e.ctrlKey || e.shiftKey || e.altKey || e.metaKey) return;
		var t = e.target;
		var a = t && t.closest ? t.closest('a[href]') : null;
		if (!a) return;
		if (a.hasAttribute('download') || a.hasAttribute('data-toggle') || a.hasAttribute('data-tab') || a.getAttribute('role') === 'tab') return;
		var target = a.getAttribute('target');
		if (target && target !== '_self') return;
		var raw = a.getAttribute('href') || '';
		if (!raw || raw.charAt(0) === '#' || /^(javascript|mailto|tel|data|blob|app):/i.test(raw)) return;
		var url;
		try { url = new URL(raw, location.href); } catch (err) { return; }
		if (url.protocol !== 'http:' && url.protocol !== 'https:') return;
		// Anchor dalam dokumen yang sama: biarkan native (scroll halus, tanpa reload).
		if (url.origin === location.origin && url.pathname === location.pathname && url.search === location.search) return;
		if (!window.chrome || !window.chrome.webview || !window.chrome.webview.postMessage) return;
		e.preventDefault();
		window.chrome.webview.postMessage({ type: 'OpenViewerLink', url: url.href });
	}, true);
})();