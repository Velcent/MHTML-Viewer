/* Scroll ke anchor dokumen; dipanggil host dengan fragmen ter-serialize. */
window.__mhtmlNavigateToFragment = function (raw) {
	if (!raw) {
		history.replaceState(null, '', location.pathname + location.search);
		window.scrollTo(0, 0);
		return;
	}
	const decoded = decodeURIComponent(raw);
	const target = document.getElementById(decoded)
		|| document.getElementById(raw)
		|| document.querySelector(`[name="${CSS.escape(decoded)}"]`)
		|| document.querySelector(`[name="${CSS.escape(raw)}"]`);
	if (target) target.scrollIntoView();
	location.hash = raw;
};