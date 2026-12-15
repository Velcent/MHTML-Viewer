using Android.Views;
using Android.Widget;
using AWebView = Android.Webkit.WebView;
using WebResourceResponse = Android.Webkit.WebResourceResponse;
using IWebResourceRequest = Android.Webkit.IWebResourceRequest;

/// <summary>Partial khusus Android: pembuatan WebView, layout dp, InterceptRequest, lifecycle.</summary>
internal sealed partial class WebView {
	ShellLayout? root;
	readonly List<Java.Lang.Object> bridges = new();
	View? customVideoView;
	Android.Webkit.WebChromeClient.ICustomViewCallback? customVideoCallback;

	public IntPtr Handle => IntPtr.Zero;

	public View Create() {
		root = new ShellLayout(this);
		navWeb = CreateWebView("nav", 80);
		viewerWeb = CreateWebView("viewer", 90);
		titleWeb = CreateWebView("title", 100);
		root.AddView(navWeb, new FrameLayout.LayoutParams(0, 0));
		root.AddView(viewerWeb, new FrameLayout.LayoutParams(0, 0));
		root.AddView(titleWeb, new FrameLayout.LayoutParams(0, 0));
		AWebView.SetWebContentsDebuggingEnabled(true);
		DownloadService.PauseRequested = PauseFromNotification;
		return root;
	}

	AWebView CreateWebView(string role, int zoomPercent) {
		var web = new AWebView(Native.Activity);
		var s = web.Settings!;
		s.JavaScriptEnabled = true;
		s.DomStorageEnabled = true;
		s.DatabaseEnabled = true;
		s.UseWideViewPort = false;
		s.LoadWithOverviewMode = false;
		s.SetSupportZoom(true);
		s.BuiltInZoomControls = true;
		s.DisplayZoomControls = false;
		s.MediaPlaybackRequiresUserGesture = false;
		s.AllowFileAccess = false;
		s.AllowContentAccess = false;
		s.SetGeolocationEnabled(false);
		s.SetSupportMultipleWindows(false);
		float density = Native.Activity.Resources!.DisplayMetrics!.Density;
		web.SetInitialScale((int)Math.Round(zoomPercent * density));
		web.SetBackgroundColor(Android.Graphics.Color.ParseColor(role == "viewer" ? "#ffffff" : "#1e1e22"));
		var bridge = new WebMessageBridge(this, role);
		bridges.Add(bridge);
		web.AddJavascriptInterface(bridge, "MhtmlHost");
		web.SetWebViewClient(new HostWebViewClient(this, role));
		web.SetWebChromeClient(new HostWebChromeClient(this));
		if (role != "viewer") {
			web.LongClickable = false;
			web.SetOnLongClickListener(new WebViewCompat.ConsumeLongClick());
		}
		return web;
	}

	Task CreateSurfacesAsync() => Task.CompletedTask; // surface sudah dibuat di Create()

	public void OnRootLayout() => ApplyWebViewLayout(GetTargetSidebarWidth());

	void ApplyWebViewLayout(int sidebarW, int navWidth) {
		if (root == null || navWeb == null || viewerWeb == null || titleWeb == null) return;
		int widthPx = root.Width - root.PaddingLeft - root.PaddingRight;
		int heightPx = root.Height - root.PaddingTop - root.PaddingBottom;
		if (widthPx <= 0 || heightPx <= 0) return;
		int maxSide = Math.Min(MaxSidebarWidth, Native.PxToDp(widthPx) * 3 / 4);
		sidebarW = Math.Clamp(sidebarW, 0, maxSide);
		navWidth = Math.Clamp(navWidth, 0, maxSide);
		int navXDp = -Math.Max(0, navWidth - sidebarW);
		int titleH = Native.Dp(TitleBarHeight);
		SetBounds(titleWeb, 0, 0, widthPx, titleH);

		float z = (float)CurrentZoom;
		float inv = 1f / z;
		int contentH = (int)Math.Round((heightPx - titleH) * inv);
		int navW = (int)Math.Round(Native.Dp(navWidth) * inv);
		int viewW = (int)Math.Round((widthPx - Native.Dp(sidebarW)) * inv);
		SetBounds(navWeb, Native.Dp(navXDp), titleH, navW, contentH);
		SetBounds(viewerWeb, Native.Dp(sidebarW), titleH, viewW, contentH);
		navWeb.PivotX = 0; navWeb.PivotY = 0; navWeb.ScaleX = z; navWeb.ScaleY = z;
		viewerWeb.PivotX = 0; viewerWeb.PivotY = 0; viewerWeb.ScaleX = z; viewerWeb.ScaleY = z;
	}

	static void SetBounds(View v, int x, int y, int w, int h) {
		var lp = (FrameLayout.LayoutParams)v.LayoutParameters!;
		lp.Width = Math.Max(0, w); lp.Height = Math.Max(0, h);
		lp.LeftMargin = x; lp.TopMargin = y;
		v.LayoutParameters = lp;
	}

	// ===== Adapter callback Android → method bersama =====

	public void OnWebMessage(string source, string json) {
		try {
			switch (source) {
				case "title": TitleWebMessageReceived(json); break;
				case "nav": NavWebMessageReceived(json); break;
				case "viewer": ViewerWebMessageReceived(json); break;
			}
		} catch (Exception ex) {
			Android.Util.Log.Error("MHTMLViewer", $"WebMessage '{source}' failed: {ex}");
		}
	}

	public void OnPageFinished(string role, string url) {
		switch (role) {
			case "title": _ = UpdateMaximizeState(); break;
			case "nav":
				ApplyZoom();
				var init = pendingSidebarInit;
				pendingSidebarInit = null;
				if (init != null) _ = init();
				break;
			case "viewer": _ = ViewerNavigationCompleted(url); break;
		}
	}

	// ShouldOverrideUrl sudah ada di Shell/WebView.cs (dipakai kedua platform).

	internal WebResourceResponse? InterceptRequest(IWebResourceRequest? request) {
		string url = request?.Url?.ToString() ?? string.Empty;
		if (string.IsNullOrEmpty(url)) return null;

		// 1) [BARU] Aset virtual (css/js/woff/gambar) dari URL mirrored -> entri workspace/archive.
		//    Di dalamnya root dokumen & /cid/ return null, jadi lanjut ke pipeline lama di bawah.
		//    Aset virtual yang tak ada di capture langsung 404 lokal (tidak pernah null ke jaringan).
		WebResourceResponse? virtualAsset = BuildVirtualAssetResponse(url);
		if (virtualAsset != null) return virtualAsset;

		// 2) Media (video/audio) dilayani lokal di kedua mode: archive = stream, loose = disk.
		if (IsLocalMediaUrl(url)) {
			if (TryResolveLocalMediaPath(url, out string mediaFull)) {
				try {
					Stream media = archiveSource != null
						? archiveSource.OpenRead(ToWorkspacePath(mediaFull))
						: File.OpenRead(mediaFull);
					return CreateAssetResponse(GetMime(mediaFull), media);
				} catch { /* jatuh ke 404 di bawah */ }
			}
			return NotFoundResponse();
		}

		// 3) Pipeline lama: root dokumen, /cid/, dan aset absolut hasil capture MHTML.
		if (!TryResolveResource(url, out var payload))
			return IsVirtualOrMediaHost(url) ? NotFoundResponse() : null;

		if (payload.ArchivePath != null) {
			try {
				Stream? archiveStream = archiveSource!.OpenRead(payload.ArchivePath);
				return archiveStream != null
					? CreateAssetResponse(payload.ContentType, archiveStream)
					: NotFoundResponse();
			} catch { return NotFoundResponse(); }
		}
		return payload.Data != null
			? CreateAssetResponse(payload.ContentType, payload.Data)
			: NotFoundResponse();
	}

	/// <summary>True kalau izin sudah ada tapi root masih fallback → perlu restart untuk naik ke shared root.</summary>
	public bool ShouldRestartForStorageUpgrade() =>
		Android.OS.Environment.IsExternalStorageManager &&
		homeRoot.Equals(AppPaths.AppExternalHomeRoot, StringComparison.OrdinalIgnoreCase);

	/// <summary>Gate izin MainActivity: selesai hanya setelah storage + notification granted.</summary>
	internal Task WaitForHomePermissionsAsync() => ((MainActivity)Native.Activity).WaitForStartupPermissionsAsync();

	static WebResourceResponse RespondWithStream(Stream stream, string contentType, IDictionary<string, string>? requestHeaders) {
		(string mime, string? encoding) = WebViewCompat.SplitContentType(contentType);
		long length = stream.Length;
		string? rangeHeader = null;
		if (requestHeaders != null) {
			foreach (var kv in requestHeaders)
				if (kv.Key.Equals("Range", StringComparison.OrdinalIgnoreCase)) { rangeHeader = kv.Value; break; }
		}
		var headers = new Dictionary<string, string> {
			["Access-Control-Allow-Origin"] = "*",
			["Accept-Ranges"] = "bytes",
			["Cache-Control"] = "no-store"
		};
		if (TryParseRange(rangeHeader, length, out long start, out long end)) {
			long count = end - start + 1;
			headers["Content-Range"] = $"bytes {start}-{end}/{length}";
			headers["Content-Length"] = count.ToString();
			return new WebResourceResponse(mime, encoding, 206, "Partial Content", headers, new PartialReadStream(stream, start, count));
		}
		headers["Content-Length"] = length.ToString();
		return new WebResourceResponse(mime, encoding, 200, "OK", headers, stream);
	}

	/// <summary>
	/// Padanan cabang virtual-asset di ViewerWebResourceRequested (Windows).
	/// Return null = biar pipeline lama (TryResolveResource: root dokumen, cid:, media) yang menangani.
	/// Dipanggil dari background thread ShouldInterceptRequest; OpenRead sinkron aman di sini.
	/// </summary>
	internal WebResourceResponse? BuildVirtualAssetResponse(string url) {
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
		if (!uri.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase)) return null;
		if (IsCurrentRootUrl(url)) return null; // root HTML tetap lewat currentDocument
		if (uri.AbsolutePath.StartsWith("/cid/", StringComparison.OrdinalIgnoreCase)) return null; // part MHTML tetap lewat tabel cid

		if (TryResolveWorkspaceAssetUrl(url, out string rel, out string mime)) {
			Stream? data = null;
			try {
				data = archiveSource != null
					? archiveSource.OpenRead(rel)                                   // mode archive (.7z)
					: TryResolveWorkspacePath(rel, out string full) ? File.OpenRead(full) : null; // mode loose
			} catch { data = null; }
			if (data != null) return CreateAssetResponse(mime, data);
		}
		return NotFoundResponse(); // aset tak ada di capture: 404 lokal, jangan ke jaringan
	}

	internal static WebResourceResponse CreateAssetResponse(string mime, Stream data) {
		// WebResourceResponse minta mimeType dan encoding terpisah; GetMime gabung ("text/css; charset=utf-8").
		int sep = mime.IndexOf(';');
		string type = sep > 0 ? mime[..sep].Trim() : mime;
		string? encoding = type.StartsWith("text/", StringComparison.Ordinal)
			|| type is "application/json" or "application/javascript" or "image/svg+xml"
			? "utf-8"
			: null;
		return new WebResourceResponse(type, encoding, data);
	}

	internal static WebResourceResponse NotFoundResponse() {
		return new WebResourceResponse(
			"text/plain", "utf-8", 404, "Not Found",
			new Dictionary<string, string>(),
			new MemoryStream(Array.Empty<byte>()));
	}

	internal static bool IsVirtualOrMediaHost(string url) =>
		Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
		(uri.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase) ||
		uri.Host.Equals(LocalMediaHost, StringComparison.OrdinalIgnoreCase));

	// ===== Lifecycle & video fullscreen =====

	public bool HandleBack() {
		if (customVideoView != null) { HideCustomVideo(); return true; }
		if (homeRoot.Length == 0) return false; // homepage belum load (gate izin belum lewat) → minimize.
		if (!isHomeVisible) {
			if (navigationIndex > 0) _ = NavigateHistory(-1);
			else _ = ShowHomeAsync();
			return true;
		}
		return false;
	}
	public void PauseWebViews() { navWeb?.OnPause(); viewerWeb?.OnPause(); titleWeb?.OnPause(); }
	public void ResumeWebViews() { navWeb?.OnResume(); viewerWeb?.OnResume(); titleWeb?.OnResume(); }

	public void ShowCustomVideo(View view, Android.Webkit.WebChromeClient.ICustomViewCallback callback) {
		if (root == null || customVideoView != null) return;
		customVideoView = view;
		customVideoCallback = callback;
		root.AddView(view, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
		view.BringToFront();
		titleWeb!.Visibility = ViewStates.Gone;
		navWeb!.Visibility = ViewStates.Gone;
		viewerWeb!.Visibility = ViewStates.Gone;
	}
	public void HideCustomVideo() {
		if (root == null || customVideoView == null) return;
		root.RemoveView(customVideoView);
		customVideoView = null;
		titleWeb!.Visibility = ViewStates.Visible;
		navWeb!.Visibility = ViewStates.Visible;
		viewerWeb!.Visibility = ViewStates.Visible;
		customVideoCallback?.OnCustomViewHidden();
		customVideoCallback = null;
		ResizeWebView();
	}
	void PauseFromNotification() {
		if (activeDownloadId != null && downloadJobs.TryGetValue(activeDownloadId, out DownloadJob? job)) job.Cts?.Cancel();
		appUpdateCts?.Cancel();
	}

	/// <summary>Service hidup selama ada job aktif/antre atau unduh APK update; mati saat semuanya idle.</summary>
	internal void SyncDownloadService() {
		if (activeDownloadId != null || downloadQueue.Count > 0 || isDownloadingUpdate) DownloadService.Begin(Native.Activity);
		else DownloadService.End();
	}

	public void Dispose() {
		DownloadService.PauseRequested = null;
		DownloadService.End();
		foreach (var job in downloadJobs.Values) job.Cts?.Cancel();
		appUpdateCts?.Cancel();
		archiveSource?.Dispose();
		foreach (var web in new[] { navWeb, viewerWeb, titleWeb }) {
			if (web == null) continue;
			web.RemoveJavascriptInterface("MhtmlHost");
			web.Destroy();
		}
	}
}