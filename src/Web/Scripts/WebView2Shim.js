/* Shim chrome.webview.postMessage → MhtmlHost (Android WebView tidak punya chrome.webview). */
(function () {
	if (window.chrome && window.chrome.webview && window.chrome.webview.__mhtml) return;
	var c = window.chrome || {};
	c.webview = {
		__mhtml: true,
		postMessage: function (m) {
			try { MhtmlHost.postMessage(typeof m === 'string' ? m : JSON.stringify(m)); }
			catch (e) { console.error('MhtmlHost.postMessage failed:', e); }
		},
		addEventListener: function () { },
		removeEventListener: function () { }
	};
	window.chrome = c;
})();