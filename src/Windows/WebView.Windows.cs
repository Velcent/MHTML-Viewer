using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

/// <summary>Partial khusus Win32/WebView2: window, WndProc, controller, adapter event, penyajian response.</summary>
internal sealed partial class WebView {
	const int InitialWidth = 1900;
	const int InitialHeight = 1000;
	const int ResizeBorder = 2;
	const uint WmCloseMessage = 0x0010;

	[DllImport("user32.dll", EntryPoint = "PostMessageW")]
	static extern bool PostWin32Message(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

	CoreWebView2Controller? navController, viewerController, titleController;
	IntPtr handle;
	IntPtr backgroundBrush, largeIcon, smallIcon;
	bool canPersistWindowState;
	Native.WndProcDelegate? wndProcDelegate;

	public IntPtr Handle => handle;

	public void Create() {
		wndProcDelegate = WndProc;
		Native.ExtractIconEx(Environment.ProcessPath!, 0, out largeIcon, out smallIcon, 1);
		backgroundBrush = Native.CreateSolidBrush(0x101010);
		var wc = new Native.WNDCLASS {
			lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProcDelegate),
			lpszClassName = "MHTMLViewerWindow",
			hInstance = Native.GetModuleHandle(null),
			hIcon = largeIcon,
			hbrBackground = backgroundBrush
		};
		Native.RegisterClass(ref wc);
		int screenWidth = Native.GetSystemMetrics(Native.SM_CXSCREEN);
		int screenHeight = Native.GetSystemMetrics(Native.SM_CYSCREEN);
		if (InitialWidth < screenWidth) {
			handle = Native.CreateWindowEx(0, wc.lpszClassName, AppTitle,
				Native.WS_OVERLAPPEDWINDOW | Native.WS_VISIBLE,
				(screenWidth - InitialWidth) / 2, (screenHeight - InitialHeight) / 2, InitialWidth, InitialHeight,
				IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
		} else {
			handle = Native.CreateWindowEx(0, wc.lpszClassName, AppTitle,
				Native.WS_POPUP | Native.WS_VISIBLE, 0, 0, screenWidth, screenHeight,
				IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
		}
		int style = Native.GetWindowLong(handle, Native.GWL_STYLE);
		style &= ~Native.WS_CAPTION;
		style |= Native.WS_THICKFRAME | Native.WS_MAXIMIZEBOX | Native.WS_MINIMIZEBOX;
		Native.SetWindowLong(handle, Native.GWL_STYLE, style);
		Native.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_FRAMECHANGED);
		if (State.Current.Maximized) Native.ShowWindow(handle, Native.SW_MAXIMIZE);
		canPersistWindowState = true;
	}

	IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam) {
		switch (msg) {
			case Native.WM_ACTIVATE:
				Native.InvalidateRect(hWnd, IntPtr.Zero, true);
				return IntPtr.Zero;
			case Native.WM_NCHITTEST:
				const int resizeBorder = ResizeBorder + 2;
				Native.GetWindowRect(hWnd, out var r);
				int x = (short)(lParam.ToInt32() & 0xFFFF);
				int y = (short)((lParam.ToInt32() >> 16) & 0xFFFF);
				bool onLeft = x >= r.Left && x < r.Left + resizeBorder;
				bool onRight = x <= r.Right && x > r.Right - resizeBorder;
				bool onTop = y >= r.Top && y < r.Top + resizeBorder;
				bool onBottom = y <= r.Bottom && y > r.Bottom - resizeBorder;
				if (onTop && onLeft) return Native.HTTOPLEFT;
				if (onTop && onRight) return Native.HTTOPRIGHT;
				if (onBottom && onLeft) return Native.HTBOTTOMLEFT;
				if (onBottom && onRight) return Native.HTBOTTOMRIGHT;
				if (onLeft) return Native.HTLEFT;
				if (onRight) return Native.HTRIGHT;
				if (onTop) return Native.HTTOP;
				if (onBottom) return Native.HTBOTTOM;
				return Native.HTCLIENT;
			case Native.WM_NCCALCSIZE:
				if (wParam != IntPtr.Zero) {
					var p = Marshal.PtrToStructure<Native.NCCALCSIZE_PARAMS>(lParam);
					p.rgrc0.Top += 1;
					Marshal.StructureToPtr(p, lParam, false);
					return IntPtr.Zero;
				}
				return Native.DefWindowProc(hWnd, msg, wParam, lParam);
			case Native.WM_SIZE:
				PersistMaximizedState(wParam);
				ResizeWebView();
				return IntPtr.Zero;
			case Native.WM_DESTROY:
				PersistMaximizedState();
				Native.PostQuitMessage(0);
				return IntPtr.Zero;
			case Native.WM_CUSTOM:
				SyncContext.DispatchQueuedCallbacks();
				return IntPtr.Zero;
			default:
				return Native.DefWindowProc(hWnd, msg, wParam, lParam);
		}
	}

	/// <summary>Dipanggil InitializeAsync bersama: env + controller + settings + adapter event.</summary>
	async Task CreateSurfacesAsync() {
		var options = new CoreWebView2EnvironmentOptions("--allow-file-access-from-files --disable-web-security");
		var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.TempDirectory, options);
		navController = await env.CreateCoreWebView2ControllerAsync(handle);
		viewerController = await env.CreateCoreWebView2ControllerAsync(handle);
		titleController = await env.CreateCoreWebView2ControllerAsync(handle);
		navWeb = navController.CoreWebView2;
		viewerWeb = viewerController.CoreWebView2;
		titleWeb = titleController.CoreWebView2;
		viewerWeb.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);

		navWeb.Settings.AreDevToolsEnabled = false;
		viewerWeb.Settings.AreDevToolsEnabled = true;
		titleWeb.Settings.AreDevToolsEnabled = false;
		navWeb.Settings.AreDefaultContextMenusEnabled = false;
		viewerWeb.Settings.AreDefaultContextMenusEnabled = true;
		titleWeb.Settings.AreDefaultContextMenusEnabled = false;
		titleController.ZoomFactor = 1.0;
		// Zoom bawaan (ctrl+wheel / ctrl+-) dimatikan: satu pintu lewat tombol title bar,
		// supaya sidebar + viewer + homepage + label persen selalu sinkron.
		navWeb.Settings.IsZoomControlEnabled = false;
		viewerWeb.Settings.IsZoomControlEnabled = false;
		titleWeb.Settings.IsZoomControlEnabled = false;
		ApplyZoom();

		// Adapter tipis: event WebView2 → method bersama.
		titleWeb.WebMessageReceived += (_, e) => TitleWebMessageReceived(e.WebMessageAsJson);
		titleWeb.NavigationCompleted += async (_, _) => await UpdateMaximizeState();
		navWeb.WebMessageReceived += (_, e) => NavWebMessageReceived(e.WebMessageAsJson);
		navWeb.NavigationCompleted += (_, _) => {
			ApplyZoom();
			var init = pendingSidebarInit;
			pendingSidebarInit = null;
			if (init != null) _ = init();
		};
		viewerWeb.WebMessageReceived += (_, e) => ViewerWebMessageReceived(e.WebMessageAsJson);
		viewerWeb.NavigationStarting += (_, e) => {
			bool cancel = ShouldOverrideUrl(e.Uri, isMainFrame: true);
			e.Cancel = cancel;
			if (cancel) {
				zoomRestorePending = true;
			} else if (zoomRestorePending) {
				zoomRestorePending = false;
				if (viewerController != null) viewerController.ZoomFactor = ViewerBaseZoom * CurrentZoom;
			}
		};
		viewerWeb.FrameNavigationStarting += ViewerFrameNavigationStarting;
		viewerWeb.NavigationCompleted += (_, _) => _ = ViewerNavigationCompleted(viewerWeb?.Source ?? "");
		viewerWeb.NewWindowRequested += ViewerNewWindowRequested;
		viewerWeb.WebResourceRequested += ViewerWebResourceRequested;
	}

	void ApplyWebViewLayout(int sidebarW, int navWidth) {
		if (navController == null || viewerController == null || titleController == null || handle == IntPtr.Zero) return;
		Native.GetClientRect(handle, out var rect);
		int width = Math.Max(0, rect.Right - rect.Left);
		int height = Math.Max(0, rect.Bottom - rect.Top);
		int contentHeight = height - TitleBarHeight;
		int border = GetLayoutBorder();
		sidebarW = Math.Clamp(sidebarW, 0, Math.Max(0, width - (border * 2)));
		navWidth = Math.Clamp(navWidth, 0, Math.Max(0, width - (border * 2)));
		int navX = border - Math.Max(0, navWidth - sidebarW);
		titleController.Bounds = new Rectangle(border, Native.IsZoomed(handle) ? border : 0, width - (border * 2), TitleBarHeight);
		navController.Bounds = new Rectangle(navX, Native.IsZoomed(handle) ? TitleBarHeight + border : TitleBarHeight, navWidth, contentHeight - border);
		viewerController.Bounds = new Rectangle(sidebarW + border, Native.IsZoomed(handle) ? TitleBarHeight + border : TitleBarHeight,
			width - sidebarW - (border * 2), contentHeight - border);
	}
	int GetLayoutBorder() => handle != IntPtr.Zero && Native.IsZoomed(handle) ? ResizeBorder + 5 : ResizeBorder;

	void PersistMaximizedState(IntPtr sizeMessageWParam) {
		if (sizeMessageWParam.ToInt32() == Native.SIZE_MINIMIZED) return;
		PersistMaximizedState();
	}
	void PersistMaximizedState() {
		if (!canPersistWindowState || handle == IntPtr.Zero) return;
		if (Native.IsIconic(handle)) return;
		PersistMaximizedState(Native.IsZoomed(handle));
	}

	async void ViewerFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e) {
		if (IsDocumentResourceUrl(e.Uri)) return;
		if (!IsLocalMediaUrl(e.Uri)) return;
		e.Cancel = true;
		await OpenLocalMedia(e.Uri);
	}
	async void ViewerNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e) {
		if (IsDocumentResourceUrl(e.Uri)) return;
		if (!IsLocalMediaUrl(e.Uri)) return;
		e.Handled = true;
		await OpenLocalMedia(e.Uri);
	}

	static bool HasArchiveSiblings(string path) {
		try {
			foreach (string dir in Directory.EnumerateDirectories(path)) {
				string name = Path.GetFileName(dir);
				if (name.Equals("data", StringComparison.OrdinalIgnoreCase) ||
					name.Equals("download", StringComparison.OrdinalIgnoreCase)) continue;
				if (Directory.Exists(Path.Combine(dir, "mhtml"))) return true;
				if (DocsRegistry.HasArchive(dir)) return true;
			}
		} catch { }
		return false;
	}
	static void AddCandidateAndParents(List<string> candidates, string? start) {
		if (string.IsNullOrWhiteSpace(start)) return;
		var dir = new DirectoryInfo(Path.GetFullPath(start));
		while (dir != null) { candidates.Add(dir.FullName); dir = dir.Parent; }
	}

	// ===== Penyajian response WebView2 (deferral + CreateWebResourceResponse) =====

	async void ViewerWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e) {
		if (viewerWeb == null) return;
		string url = e.Request.Uri;
		if (IsLocalMediaUrl(url) && archiveSource == null) return; // folder mapping

		bool isVirtualHost = false;
		if (Uri.TryCreate(url, UriKind.Absolute, out var u) &&
			u.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase)) {
			isVirtualHost = true;
			if (!IsCurrentRootUrl(url) && !u.AbsolutePath.StartsWith("/cid/", StringComparison.OrdinalIgnoreCase)) {
				// 1) part capture / workspace ter-anchor, 2) baru tebak ancestor (aset runtime Astro dkk), 3) 404.
				if (TryResolveResource(url, out var partPayload)) {
					if (partPayload.ArchivePath != null) { await ServeArchiveEntryAsync(e, partPayload.ArchivePath, partPayload.ContentType); return; }
					RespondWithStream(e, partPayload.Data!, partPayload.ContentType); return;
				}
				if (TryResolveWorkspaceAssetUrl(url, out string rel, out string mime)) {
					if (archiveSource != null) { await ServeArchiveEntryAsync(e, rel, mime); return; }
					if (TryResolveWorkspacePath(rel, out string full)) { RespondWithStream(e, File.OpenRead(full), mime); return; }
				}
				RespondNotFound(e); // jangan pernah lepas ke jaringan
				return;
			}
		}

		if (!TryResolveResource(url, out var payload)) {
			if (isVirtualHost || IsLocalMediaUrl(url)) RespondNotFound(e);
			return;
		}
		if (payload.ArchivePath != null) { await ServeArchiveEntryAsync(e, payload.ArchivePath, payload.ContentType); return; }
		RespondWithStream(e, payload.Data!, payload.ContentType);
	}

	void RespondNotFound(CoreWebView2WebResourceRequestedEventArgs e) {
		e.Response = viewerWeb!.Environment.CreateWebResourceResponse(
			new MemoryStream(Array.Empty<byte>()), 404, "Not Found", "Content-Type: text/plain");
	}

	async Task ServeArchiveEntryAsync(CoreWebView2WebResourceRequestedEventArgs e, string relativePath, string contentType) {
		CoreWebView2Deferral deferral = e.GetDeferral();
		try {
			Stream stream = await Task.Run(() => archiveSource!.OpenRead(relativePath));
			RespondWithStream(e, stream, contentType);
		} catch {
			e.Response = viewerWeb!.Environment.CreateWebResourceResponse(
				new MemoryStream(Array.Empty<byte>(), writable: false), 404, "Not Found", "Content-Type: text/plain");
		} finally {
			deferral.Complete();
		}
	}

	void RespondWithStream(CoreWebView2WebResourceRequestedEventArgs e, Stream stream, string contentType) {
		long length = stream.Length;
		string? rangeHeader = null;
		try {
			if (e.Request.Headers.Contains("Range")) rangeHeader = e.Request.Headers.GetHeader("Range");
		} catch { }
		if (TryParseRange(rangeHeader, length, out long start, out long end)) {
			long count = end - start + 1;
			string headers = $"Content-Type: {contentType}\r\nAccess-Control-Allow-Origin: *\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {start}-{end}/{length}\r\nContent-Length: {count}";
			e.Response = viewerWeb!.Environment.CreateWebResourceResponse(new PartialReadStream(stream, start, count), 206, "Partial Content", headers);
		} else {
			string headers = $"Content-Type: {contentType}\r\nAccess-Control-Allow-Origin: *\r\nAccept-Ranges: bytes\r\nContent-Length: {length}";
			e.Response = viewerWeb!.Environment.CreateWebResourceResponse(stream, 200, "OK", headers);
		}
	}

	public void Dispose() {
		foreach (var job in downloadJobs.Values) job.Cts?.Cancel();
		appUpdateCts?.Cancel();
		viewerController?.Close();
		navController?.Close();
		titleController?.Close();
		archiveSource?.Dispose();
		if (backgroundBrush != IntPtr.Zero) { Native.DeleteObject(backgroundBrush); backgroundBrush = IntPtr.Zero; }
		if (largeIcon != IntPtr.Zero) { Native.DestroyIcon(largeIcon); largeIcon = IntPtr.Zero; }
		if (smallIcon != IntPtr.Zero) { Native.DestroyIcon(smallIcon); smallIcon = IntPtr.Zero; }
	}
}