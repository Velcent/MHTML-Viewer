/* Perbaikan navbar/sidetoc DocFX untuk dokumen offline. */
(function () {
	function sectionOf(path) {
		if (/\/api(\/|$)/i.test(path)) return 'api';
		if (/\/changelog(\/|$)/i.test(path)) return 'changelog';
		return 'manual';
	}
	function fix() {
		document.querySelectorAll('meta[property="docfx:navrel"]').forEach(m => m.remove());
		var nb = document.getElementById('navbar');
		if (nb) {
			nb.classList.remove('in'); nb.style.height = '';
			var cur = sectionOf(location.pathname);
			var items = [
				['manual', '/manual/introduction.html', 'Manual'],
				['api', '/api/index.html', 'Scripting API'],
				['changelog', '/changelog/CHANGELOG.html', 'Changelog']
			];
			var ul = nb.querySelector('ul.navbar-nav');
			if (!ul) {
				ul = document.createElement('ul');
				ul.className = 'nav navbar-nav';
				nb.insertBefore(ul, nb.firstChild);
			}
			ul.innerHTML = items.map(function (it) {
				return '<li class="' + (it[0] === cur ? 'active' : '') + '">' +
					'<a href="' + it[1] + '">' + it[2] + '</a></li>';
			}).join('');
		}

		if (!document.getElementById('mhtml-docfx-css')) {
			var s = document.createElement('style');
			s.id = 'mhtml-docfx-css';
			s.textContent =
				'.sidetoc{position:fixed!important;width:260px;top:150px;bottom:0;left:0;overflow-y:auto;overflow-x:hidden}' +
				'.sidefilter{position:fixed!important;width:260px;top:90px;left:0}' +
				'.article.grid-right{margin-left:280px!important}' +
				'@media(max-width:768px){.sidetoc,.sidefilter{position:static!important;width:auto}.article.grid-right{margin-left:0!important}}';
			document.head.appendChild(s);
		}
		document.querySelectorAll('#sidetoc li.in, #sidetoc li.filtered, .toc li.in, .toc li.filtered')
			.forEach(li => {
				if (!li.classList.contains('active') && !li.querySelector('a.active'))
					li.classList.remove('in', 'filtered');
			});
	}
	if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', fix);
	else fix();
	window.addEventListener('load', () => setTimeout(fix, 0));
	window.addEventListener('popstate', () => setTimeout(fix, 0));
})();