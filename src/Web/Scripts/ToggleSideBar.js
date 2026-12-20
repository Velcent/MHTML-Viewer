/*
 * Injects the slim in-document handle used to toggle the native sidebar from inside the viewer WebView.
 */
(function(){
	// The helper is injected after each navigation, so make it idempotent.
	if (document.querySelector('.sidebarHandle')) return;

	const style = document.createElement('style');
	style.textContent = `
		.sidebarHandle {
			/* Palet dark — sinkron dengan SideBar.html */
			--sh-resize: #39525a;
			--sh-bg: #2a2a30;
			--sh-text: #ddd;
			--sh-border: #34363b;
			--sh-border2: #444;
			--sh-btn-hover: #343a45;
			--sh-shadow: rgba(0,0,0,.24);
			position: fixed;
			top: 0;
			left: -2px;
			width: 2px;
			height: 100%;
			cursor: ew-resize;
			z-index: 999999;
			background: transparent;
		}

		.sidebarHandle[data-theme="light"] {
			--sh-resize: #8fc6ea;
			--sh-bg: #e8ebf1;
			--sh-text: #1d2129;
			--sh-border: #d9dde5;
			--sh-border2: #c3c9d4;
			--sh-btn-hover: #dfe3ea;
			--sh-shadow: rgba(30,34,42,.18);
		}

		.sidebarHandle:hover {
			background: var(--sh-resize);
		}

		.sidebarHandle a {
			position: absolute;
			top: 50%;
			left: 12px;
			transform: translateY(-50%);
			width: 28px;
			height: 56px;
			display: flex;
			align-items: center;
			justify-content: center;
			background: var(--sh-bg);
			color: var(--sh-text);
			border: 1px solid var(--sh-border);
			border-right-color: var(--sh-border2);
			border-radius: 8px;
			cursor: pointer;
			box-shadow: 0 8px 18px var(--sh-shadow);
			text-decoration: none;
			line-height: 1;
			font-size: 18px;
			padding: 0;
			transition: background-color .15s ease, border-color .15s ease, color .15s ease;
		}

		.sidebarHandle a:hover {
			background: var(--sh-btn-hover);
			border-color: var(--sh-border2);
		}

		.sidebarHandle a svg {
			width: 16px;
			height: 16px;
			display: block;
		}
	`;
	document.head.appendChild(style);

	const handle = document.createElement('div');
	handle.className = 'sidebarHandle';

	// Navigation to this app:// URL is intercepted by WebView.cs and converted into a sidebar toggle.
	const btn = document.createElement('a');
	btn.title = 'Toggle sidebar';
	btn.href = 'app://toggleSidebar';

	handle.appendChild(btn);
	document.body.appendChild(handle);

	const ICON_COLLAPSE = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><path d="M15 6l-6 6 6 6"/></svg>';
	const ICON_EXPAND = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><path d="M9 6l6 6-6 6"/></svg>';
	window.setSidebarHandleCollapsed = function (collapsed) {
		btn.innerHTML = collapsed ? ICON_EXPAND : ICON_COLLAPSE;
	};

	let themeMode = 'system';
	const themeMq = window.matchMedia('(prefers-color-scheme: light)');
	function applyTheme() {
		const light = themeMode === 'light' || (themeMode === 'system' && themeMq.matches);
		handle.setAttribute('data-theme', light ? 'light' : 'dark');
	}
	window.setSidebarHandleTheme = function(mode) {
		themeMode = (mode === 'light' || mode === 'dark') ? mode : 'system';
		applyTheme();
	};
	themeMq.addEventListener('change', () => { if (themeMode === 'system') applyTheme(); });
	applyTheme();
})();