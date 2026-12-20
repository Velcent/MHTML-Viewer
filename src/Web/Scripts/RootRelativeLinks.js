/* Rewrite anchor root-relative yang dibuat runtime (Astro/webpack) setelah halaman load. */
window.__mhtmlRewriteRootLinks = function (prefix) {
	for (const a of document.querySelectorAll('a[href^="/"]:not([href^="//"])')) {
		a.setAttribute('href', prefix + a.getAttribute('href').slice(1));
	}
};