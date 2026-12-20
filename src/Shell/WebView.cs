using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
#if WINDOWS
using Microsoft.Web.WebView2.Core;
#elif ANDROID
using AWebView = Android.Webkit.WebView;
#endif

/// <summary>
/// Shell bersama Windows/Android: tiga surface WebView (title bar, sidebar, viewer).
/// Kontrak pesan JSON, nama fungsi JS, dan pipeline dokumen satu sumber untuk kedua platform.
/// Bagian yang benar-benar platform-specific ada di partial WebView.Windows.cs / WebView.Android.cs.
/// </summary>
internal sealed partial class WebView : IDisposable {
	const int MinSidebarWidth = 220;
	const int MaxSidebarWidth = 720;
	const int TitleBarHeight = 35;
	const int SidebarToggleAnimationMs = 220;
	const int SidebarToggleFrameMs = 16;

	const string AppTitle = "MHTML Viewer";
	const string IconRes = "app.ico";
	const string TitleBarRes = "TitleBar.html";
	const string SidebarRes = "SideBar.html";
	const string GetTitleRes = "GetTitle.js";
	const string EpicSwitchRes = "EpicSwitch.js";
	const string EpicCodeRes = "EpicCode.js";
	const string EpicBlueprintRes = "EpicBlueprint.js";
	const string EpicAccordionRes = "EpicAccordion.js";
	const string EpicComparisonSliderRes = "EpicComparisonSlider.js";
	const string EpicSliderSequenceRes = "EpicSliderSequence.js";
	const string EpicLearnStateRes = "EpicLearnState.js";
	const string EpicLearnListRes = "EpicLearnList.js";
	const string EpicLearnFiltersRes = "EpicLearnFilters.js";
	const string EpicFiltersToggleRes = "EpicFiltersToggle.js";
	const string ToggleSidebarRes = "ToggleSideBar.js";
	const string DocumentResourceHost = "mhtml.local";
	const string LocalMediaHost = "media.local";
	static readonly string[] FallbackLinkPrefixes = {
		"https://dev.epicgames.com/community/learning/courses/",
	};

	bool isTitleUpdated, isTitleInit, isLoading, titleLoopStarted;
	CancellationTokenSource? sidebarAnimationCts;

	string workspaceRoot = string.Empty;
	string baseRoot = string.Empty;
	Dictionary<string, OfflineAsset> offlineAssets = new(StringComparer.Ordinal);
	readonly ConcurrentDictionary<string, string> contentLocationMap = new(StringComparer.OrdinalIgnoreCase);
	readonly ConcurrentDictionary<string, LoadedDocument> documentCache = new(StringComparer.OrdinalIgnoreCase);

	// Satu-satunya deklarasi field yang beda tipe antar platform.
#if WINDOWS
	CoreWebView2? navWeb, viewerWeb, titleWeb;
#elif ANDROID
	AWebView? navWeb, viewerWeb, titleWeb;
#endif

	LoadedDocument? currentDocument;
	string currentFilePath = string.Empty;
	string pendingFragment = string.Empty;
	string pendingLocalHtmlNavigationPath = string.Empty; // dipakai jalur file:// Windows
	int documentNavigationVersion;
	List<Node> viewerTree = new();
	string firstFilePath = string.Empty;
	readonly Dictionary<string, string> titleCache = new(StringComparer.OrdinalIgnoreCase);
	readonly List<NavigationEntry> navigationHistory = new();
	int navigationIndex = -1;
	Func<Task>? pendingSidebarInit;

	// ===== Startup =====

	public async Task InitializeAsync() {
		Directory.CreateDirectory(AppPaths.TempDirectory); // privat app (CacheDir di Android) — aman sebelum grant
		await CreateSurfacesAsync(); // partial platform: WebView2 env+controller / Android no-op
		ResizeWebView();

		titleWeb!.NavigateToString(EmbeddedResourceLoader.LoadText(TitleBarRes));
		await SetIcon(AppIconUri);
		await PushTitleThemeAsync();

#if ANDROID
		// Grant storage + notification TEPAT sebelum homepage load (title bar sudah tampil).
		// ResolveHomeRoot sengaja setelah gate: jangan create folder fallback selagi izin belum granted.
		await WaitForHomePermissionsAsync();
#endif

		homeRoot = ResolveHomeRoot();
		DocsRegistry.HomeRoot = homeRoot;
		workspaceRoot = homeRoot;
		baseRoot = Path.Combine(workspaceRoot, "mhtml");
		DownloadCatalog.LoadCache();
		DocsRegistry.MigrateDownloadLayout();
		await ShowHomeAsync();
		RefreshDocsUpdates();
		_ = CheckForUpdatesAsync(manual: false);
		_ = RefreshDownloadCatalogAsync(manual: false);
		if (!titleLoopStarted) { titleLoopStarted = true; _ = GetTitleLoop(); }
	}

	static string ResolveHomeRoot() {
#if WINDOWS
		string appBase = Path.GetFullPath(AppContext.BaseDirectory);
		string current = Path.GetFullPath(Directory.GetCurrentDirectory());
		var candidates = new List<string>();
		AddCandidateAndParents(candidates, appBase);
		AddCandidateAndParents(candidates, current);
		foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase)) {
			if (LooksLikeWorkspaceRoot(candidate)) return candidate;
		}
		foreach (string candidate in new[] { appBase, current }.Distinct(StringComparer.OrdinalIgnoreCase)) {
			if (HasArchiveSiblings(candidate)) return candidate;
		}
		return appBase;
#elif ANDROID
		// Prioritas root (semua di shared storage, bukan folder privat app):
		//   1. SD card removable: /storage/<vol>/MHTMLViewer
		//   2. Shared storage bawaan ("internal"): /storage/emulated/0/MHTMLViewer
		// Keduanya butuh All-files access. Kalau izin ditolak → last resort app-specific external dir.
		if (Android.OS.Environment.IsExternalStorageManager) {
			foreach (string volRoot in AppPaths.RemovableStorageRoots()) {
				string sd = Path.Combine(volRoot, AppPaths.AppFolderName);
				try { Directory.CreateDirectory(sd); return sd; } catch { /* volume ini gagal, coba berikutnya */ }
			}
			try { Directory.CreateDirectory(AppPaths.SharedHomeRoot); return AppPaths.SharedHomeRoot; } catch { }
		}
		return AppPaths.AppExternalHomeRoot;
#endif
	}

	static bool LooksLikeWorkspaceRoot(string path) {
		return Directory.Exists(Path.Combine(path, "mhtml"))
			|| File.Exists(Path.Combine(path, "assets", "mhtml-uuid.tsv"))
			|| DocsRegistry.HasArchive(Path.Combine(path, "data"));
	}

	string GetMime(string fileName) {
		string ext = Path.GetExtension(fileName).ToLowerInvariant();
		return ext switch {
			".html" or ".htm" => "text/html; charset=utf-8",
			".mhtml" or ".mht" => "multipart/related",
			".css" => "text/css; charset=utf-8",
			".js" => "text/javascript; charset=utf-8",
			".xml" => "text/xml; charset=utf-8",
			".json" => "application/json",
			".txt" or ".tsv" => "text/plain; charset=utf-8",
			".mp4" => "video/mp4",
			".webm" => "video/webm",
			".mp3" => "audio/mpeg",
			".wav" => "audio/wav",
			".png" => "image/png",
			".jpg" or ".jpeg" => "image/jpeg",
			".gif" => "image/gif",
			".bmp" => "image/bmp",
			".svg" => "image/svg+xml",
			".ico" => "image/x-icon",
			".webp" => "image/webp",
			".woff" => "font/woff",
			".woff2" => "font/woff2",
			".ttf" => "font/ttf",
			".pdf" => "application/pdf",
			_ => "application/octet-stream"
		};
	}

	// ===== Layout: matematika bersama, penerapan bounds di partial platform =====

	void ResizeWebView() {
		CancelSidebarAnimation();
		int w = GetTargetSidebarWidth();
		ApplyWebViewLayout(w, w);
	}
	void ApplyWebViewLayout(int sidebarW) => ApplyWebViewLayout(sidebarW, sidebarW);

	int GetTargetSidebarWidth() {
		if (isHomeVisible || State.Current.Collapsed) return 0;
		return Math.Clamp(State.Current.SidebarWidth, MinSidebarWidth, MaxSidebarWidth);
	}
	int GetCurrentSidebarWidth() {
#if WINDOWS
		if (viewerController == null) return GetTargetSidebarWidth();
		return Math.Max(0, viewerController.Bounds.Left - GetLayoutBorder());
#elif ANDROID
		if (viewerWeb?.LayoutParameters is not Android.Widget.FrameLayout.LayoutParams lp) return GetTargetSidebarWidth();
		return Math.Max(0, Native.PxToDp(lp.LeftMargin));
#endif
	}
	void CancelSidebarAnimation() {
		if (sidebarAnimationCts is { IsCancellationRequested: false }) sidebarAnimationCts.Cancel();
	}

	// ===== Title bar =====
	const string TitleSepSvg = "<svg class=\"tsep\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M9 6l6 6-6 6\"/></svg>";
	const string NavCollapseSvg = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2.5\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M15 6l-6 6 6 6\"/></svg>";
	const string NavExpandSvg = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2.5\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M9 6l6 6-6 6\"/></svg>";

	async Task GetTitleLoop() {
		while (true) {
			if (isTitleInit) await UpdateJsTitle();
			await Task.Delay(200);
			if (!isTitleInit) continue;
			if (isLoading) isTitleUpdated = true;
			if (!isTitleUpdated) await SetTitle(BuildTitle(currentFilePath), false);
			isTitleUpdated = false;
		}
	}
	async Task SetTitle(string title, bool isAnimate = true) {
		string titleJson = JsonSerializer.Serialize(FixTitleArrows(title), AppJsonContext.Default.String);
		await titleWeb!.ExecuteScriptAsync($"setTitle({titleJson}, {isAnimate.ToString().ToLowerInvariant()})");
	}
	async Task PushTitleThemeAsync() {
		if (titleWeb == null) return;
		string json = JsonSerializer.Serialize(State.Current.Theme, AppJsonContext.Default.String);
		try { await titleWeb.ExecuteScriptAsync($"setTheme({json});"); } catch { }
	}
	async Task PushSidebarThemeAsync() {
		if (navWeb == null) return;
		string json = JsonSerializer.Serialize(State.Current.Theme, AppJsonContext.Default.String);
		try { await navWeb.ExecuteScriptAsync($"setTheme({json});"); } catch { }
	}
	async Task PushToggleThemeAsync() {
		if (viewerWeb == null) return;
		string json = JsonSerializer.Serialize(State.Current.Theme, AppJsonContext.Default.String);
		try { await viewerWeb.ExecuteScriptAsync($"if (typeof setSidebarHandleTheme === 'function') setSidebarHandleTheme({json});"); } catch { }
	}
	static string FixTitleArrows(string html) => html.Replace("\u2b9e", TitleSepSvg).Replace("\u2b9f", TitleSepSvg);

	async Task UpdateJsTitle(bool animate = true) {
		try {
			string animateJson = animate.ToString().ToLowerInvariant();
			await viewerWeb!.ExecuteScriptAsync($"if (typeof getTitle === 'function') getTitle({animateJson});");
		} catch { }
	}

	string BuildTitle(string file) {
		if (!string.IsNullOrWhiteSpace(file) && titleCache.TryGetValue(file, out string? cachedTitle)) return cachedTitle;
		string title;
		if (!string.IsNullOrWhiteSpace(file) && FindTitleNodeChain(viewerTree, file, out var chain)) {
			title = string.Join(TitleSepSvg, chain
				.Where(node => !string.IsNullOrWhiteSpace(node.Name))
				.Select(node => BuildTitleLink(CleanTreeTitle(node.Name), node.Path, file)));
		} else {
			string firstKnownFile = !string.IsNullOrWhiteSpace(firstFilePath)
				? firstFilePath
				: DocumentTreeBuilder.FindFirstFile(baseRoot, workspaceRoot);
			string fallback = !string.IsNullOrWhiteSpace(file)
				? Path.GetFileNameWithoutExtension(file)
				: Path.GetFileNameWithoutExtension(firstKnownFile);
			title = WebUtility.HtmlEncode(CleanTreeTitle(fallback));
		}
		if (!string.IsNullOrWhiteSpace(file)) titleCache[file] = title;
		return title;
	}
	static string BuildTitleLink(string title, string path, string currentFile) {
		string encodedTitle = WebUtility.HtmlEncode(title);
		if (string.IsNullOrWhiteSpace(path)) return encodedTitle;
		string href = path.Equals(currentFile, StringComparison.OrdinalIgnoreCase) ? "#" : path;
		return $"<span data-link=\"true\" href=\"{WebUtility.HtmlEncode(href)}\">{encodedTitle}</span>";
	}
	static string CleanTreeTitle(string title) => Regex.Replace(title, @"^\d+(\.\d+)*\.?\s*", "");
	static bool FindTitleNodeChain(List<Node> nodes, string file, out List<Node> chain) {
		List<Node>? best = null;
		var current = new List<Node>();
		foreach (var node in nodes) FindNodeChain(node, file, current, ref best);
		chain = best ?? new List<Node>();
		return best != null;
	}
	static void FindNodeChain(Node node, string file, List<Node> current, ref List<Node>? best) {
		current.Add(node);
		if (!string.IsNullOrWhiteSpace(node.Path) &&
			node.Path.Equals(file, StringComparison.OrdinalIgnoreCase) &&
			(best == null || current.Count > best.Count)) {
			best = current.ToList();
		}
		if (node.Children != null) foreach (var child in node.Children) FindNodeChain(child, file, current, ref best);
		current.RemoveAt(current.Count - 1);
	}
	async Task SetIcon(string uri) {
		// Data URI dikirim apa adanya; path file biasa tetap dinormalisasi.
		string url = uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? uri : new Uri(uri).AbsoluteUri;
		string json = JsonSerializer.Serialize(url, AppJsonContext.Default.String);
		await titleWeb!.ExecuteScriptAsync($"setIcon({json});");
	}

	string? appIconUri;
	string AppIconUri => appIconUri ??= "data:" + GetMime(IconRes) + ";base64,"
		+ Convert.ToBase64String(EmbeddedResourceLoader.LoadBytes(IconRes));

	string CollectionIconUri(DocEntry doc) {
		if (!string.IsNullOrEmpty(doc.CatalogId)) {
			var r = DownloadCatalog.ResolveTag(doc.CatalogId);
			if (r != null) {
				string? icon = DownloadCatalog.ReadGroupIconDataUri(r.Value.GroupId);
				if (!string.IsNullOrEmpty(icon)) return icon;
			}
		}
		return AppIconUri;
	}
	async Task ShowTitleLoading(int percent, string status) =>
		await titleWeb!.ExecuteScriptAsync($"showLoading('Loading {percent}% - {status}')");
	async Task HideTitleLoading() => await titleWeb!.ExecuteScriptAsync("hideLoading()");

	// ===== Injeksi script (identik kedua platform) =====

	async Task InjectGetTitle() => await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(GetTitleRes));
	async Task InjectToggleButton() {
		await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(ToggleSidebarRes));
		await UpdateToggleSidebar();
		await PushToggleThemeAsync();
	}
	async Task InjectEpicSwitch() {
		List<SwitchVariantOption> options = BuildSwitchVariantOptions(currentFilePath);
		string optionsJson = JsonSerializer.Serialize(options, AppJsonContext.Default.ListSwitchVariantOption);
		await viewerWeb!.ExecuteScriptAsync($"window.__mhtmlSwitchOptions = {optionsJson};");
		await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicSwitchRes));
	}
	async Task InjectEpicCode() => await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicCodeRes));
	async Task InjectEpicBlueprint() => await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicBlueprintRes));
	async Task InjectEpicAccordion() => await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicAccordionRes));
	async Task InjectEpicComparisonSlider() => await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicComparisonSliderRes));
	async Task InjectEpicSliderSequence() => await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicSliderSequenceRes));
	async Task InjectEpicLearnState() {
		string source = BuildLearnListSource(currentFilePath);
		string keyJson = JsonSerializer.Serialize(source, AppJsonContext.Default.String);
		await viewerWeb!.ExecuteScriptAsync($"window.__mhtmlLearnStateOptions = {{ key: {keyJson} }};");
		await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicLearnStateRes));
	}
	async Task InjectEpicLearnList() {
		string source = BuildLearnListSource(currentFilePath);
		if (string.IsNullOrEmpty(source)) return;
		string sourceJson = JsonSerializer.Serialize(source, AppJsonContext.Default.String);
		await viewerWeb!.ExecuteScriptAsync($"window.__mhtmlLearnListOptions = {{ source: {sourceJson}, perPage: 20 }};");
		await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicLearnListRes));
	}
	string BuildLearnListSource(string file) {
		if (string.IsNullOrWhiteSpace(file)) return string.Empty;
		if (!TryResolveWorkspacePath(file, out string fullPath)) return string.Empty;
		string sidecar = Path.ChangeExtension(fullPath, ".xml");
		if (!WorkspaceFileExists(sidecar)) return string.Empty;
		return ToWorkspacePath(sidecar);
	}
	async Task InjectEpicLearnFilters() => await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicLearnFiltersRes));
	async Task InjectEpicFiltersToggle() => await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(EpicFiltersToggleRes));

	// ===== Sidebar toggle + animasi =====

	async Task ToggleSidebar() {
		int startWidth = GetCurrentSidebarWidth();
		bool nextCollapsed = !State.Current.Collapsed;
		State.Current.SidebarWidth = Math.Clamp(State.Current.SidebarWidth, MinSidebarWidth, MaxSidebarWidth);
		State.Current.Collapsed = nextCollapsed;
		State.Save(State.Current);
		ObserveScriptFault(UpdateToggleHandle());
		int navWidth = State.Current.SidebarWidth;
		if (!nextCollapsed) {
			ApplyWebViewLayout(startWidth, navWidth);
			ObserveScriptFault(SetNavCollapsed(false));
		}
		bool completed = await AnimateSidebarToWidth(startWidth, GetTargetSidebarWidth(), navWidth);
		if (completed && nextCollapsed) {
			ApplyWebViewLayout(0, 0);
			await SetNavCollapsed(true);
		}
	}
	async Task UpdateToggleSidebar() {
		await UpdateToggleHandle();
		await SetNavCollapsed(State.Current.Collapsed);
	}
	async Task UpdateToggleHandle() {
		await viewerWeb!.ExecuteScriptAsync(@"
			document.querySelector('.sidebarHandle a').innerHTML = '" + (State.Current.Collapsed ? NavExpandSvg : NavCollapseSvg) + @"';
		");
	}
	async Task SetNavCollapsed(bool collapsed) =>
		await navWeb!.ExecuteScriptAsync($"setCollapsed({collapsed.ToString().ToLowerInvariant()})");
	static void ObserveScriptFault(Task task) {
		_ = task.ContinueWith(faulted => { _ = faulted.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
	}
	async Task<bool> AnimateSidebarToWidth(int startWidth, int targetWidth, int navWidth) {
		CancelSidebarAnimation();
		using var cts = new CancellationTokenSource();
		sidebarAnimationCts = cts;
		try {
			if (startWidth == targetWidth) { ApplyWebViewLayout(targetWidth, navWidth); return true; }
			long startedAt = Environment.TickCount64;
			while (true) {
				cts.Token.ThrowIfCancellationRequested();
				double elapsed = Environment.TickCount64 - startedAt;
				double progress = Math.Clamp(elapsed / SidebarToggleAnimationMs, 0d, 1d);
				int width = (int)Math.Round(startWidth + ((targetWidth - startWidth) * EaseOutCubic(progress)));
				ApplyWebViewLayout(width, navWidth);
				if (progress >= 1d) break;
				await Task.Delay(SidebarToggleFrameMs, cts.Token);
			}
			ApplyWebViewLayout(targetWidth, navWidth);
			return true;
		} catch (OperationCanceledException) {
			return false;
		} finally {
			if (ReferenceEquals(sidebarAnimationCts, cts)) sidebarAnimationCts = null;
		}
	}
	static double EaseOutCubic(double value) => 1d - Math.Pow(1d - value, 3d);

	async Task UpdateMaximizeState() {
#if WINDOWS
		bool isMax = Native.IsZoomed(handle);
#elif ANDROID
		bool isMax = Native.IsFullscreen;
#endif
		PersistMaximizedState(isMax);
		await titleWeb!.ExecuteScriptAsync($"setMaximized({isMax.ToString().ToLower()});");
	}
	void PersistMaximizedState(bool isMaximized) {
		if (State.Current.Maximized == isMaximized) return;
		State.Current.Maximized = isMaximized;
		State.Save(State.Current);
	}

	// ===== Zoom konten: semua surface (sidebar, viewer, homepage, media) =====
	const double ZoomMin = 0.5;        // 50%
	const double ZoomMax = 3.0;        // 300%
	const double ZoomStep = 0.1;       // 10% per klik
	const double NavBaseZoom = 0.8;    // faktor dasar sidebar (sebelumnya hardcode di partial Windows)
	const double ViewerBaseZoom = 0.9; // faktor dasar viewer

	double CurrentZoom {
		get {
			double z = State.Current.Zoom;
			if (z <= 0) return 1.0; // state lama/korup
			return Math.Clamp(z, ZoomMin, ZoomMax);
		}
	}

	void StepZoom(double direction) => SetZoom(CurrentZoom + direction * ZoomStep);

	void SetZoom(double zoom) {
		State.Current.Zoom = Math.Clamp(Math.Round(zoom, 2), ZoomMin, ZoomMax);
		State.Save(State.Current);
		ApplyZoom();
		ObserveScriptFault(UpdateZoomLabel(show: true));
	}

	/// <summary>Terapkan zoom ke semua surface konten. Title bar sengaja tetap 100%
	/// supaya tinggi bar dan tombol window stabil. Dipanggil ulang tiap navigasi selesai.</summary>
/// <summary>Terapkan zoom ke semua surface konten. Title bar sengaja tetap 100%
/// supaya tinggi bar dan tombol window stabil. Dipanggil ulang tiap navigasi selesai.</summary>
	void ApplyZoom() {
		double z = CurrentZoom;
	#if WINDOWS
		if (navController != null) navController.ZoomFactor = NavBaseZoom * z;
		if (viewerController != null) viewerController.ZoomFactor = ViewerBaseZoom * z;
	#elif ANDROID
		ApplyWebViewLayout(GetCurrentSidebarWidth());
	#endif
		ObserveScriptFault(UpdateZoomLabel());
	}

	async Task UpdateZoomLabel(bool show = false) {
		int percent = (int)Math.Round(CurrentZoom * 100);
		string showJson = show ? "true" : "false";
		await titleWeb!.ExecuteScriptAsync($"setZoom({percent}, {showJson})");
	}

	// ===== Pesan JS → C#: body SATU untuk kedua platform =====

	async void ViewerWebMessageReceived(string json) {
		try {
			using var doc = JsonDocument.Parse(json);
			JsonElement msg = doc.RootElement;
			string type = msg.GetProperty("type").GetString() ?? "";
			switch (type) {
				case "SetTitle":
					isTitleUpdated = true;
					await SetTitle(msg.GetProperty("data").GetString() ?? "", msg.GetProperty("anim").GetBoolean());
					break;
				case "UpdateTitle":
					isTitleUpdated = true;
					break;
				case "OpenDocument": {
					string path = msg.GetProperty("path").GetString() ?? "";
					string fragment = msg.TryGetProperty("fragment", out JsonElement f) ? f.GetString() ?? "" : "";
					if (string.IsNullOrWhiteSpace(path)) break;
					isLoading = true;
					if (navWeb != null) await navWeb.ExecuteScriptAsync("showLoading()");
					await OpenDocument(path, fragment);
					break;
				}
				case "OpenViewerLink": {
					string url = msg.GetProperty("url").GetString() ?? "";
					if (string.IsNullOrWhiteSpace(url)) break;
					if (!OpenLinkByUri(url)) viewerWeb!.Navigate(url);
					break;
				}
				default:
					try { await HandleHomeMessageAsync(type, msg); }
					catch (Exception ex) { await HomeError(ex.Message); }
					break;
			}
		} catch (Exception ex) {
			await ShowError(ex.Message);
		}
	}

	async void TitleWebMessageReceived(string json) {
		using var doc = JsonDocument.Parse(json);
		JsonElement msg = doc.RootElement;
		switch (msg.GetProperty("type").GetString() ?? "") {
			case "titleReady":
				await PushTitleThemeAsync();
				await SetIcon(activeCollection != null ? CollectionIconUri(activeCollection) : AppIconUri);
				break;
			case "home": await ShowHomeAsync(); break;
			case "zoomIn": StepZoom(+1); break;
			case "zoomOut": StepZoom(-1); break;
			case "zoomReset": SetZoom(1.0); break;
			case "zoomQuery": await UpdateZoomLabel(); break;
			case "OpenLink":
				string url = msg.GetProperty("url").GetString() ?? "";
				if (url == "#") await viewerWeb!.ExecuteScriptAsync("window.scrollTo(0, 0)");
				else await OpenLink(url);
				break;
			case "toggleMaximize":
#if WINDOWS
				if (Native.IsZoomed(handle)) Native.ShowWindow(handle, Native.SW_RESTORE);
				else Native.ShowWindow(handle, Native.SW_MAXIMIZE);
#elif ANDROID
				Native.ToggleFullscreen();
#endif
				await UpdateMaximizeState();
				break;
			case "drag":
#if WINDOWS
				Native.ReleaseCapture();
				Native.SendMessage(handle, Native.WM_NCLBUTTONDOWN, Native.HTCAPTION, 0);
#endif
				break;
			case "close":
#if WINDOWS
				Native.PostQuitMessage(0);
#elif ANDROID
				Native.CloseApp();
#endif
				break;
			case "minimize":
#if WINDOWS
				Native.ShowWindow(handle, Native.SW_MINIMIZE);
#elif ANDROID
				Native.Minimize();
#endif
				break;
		}
	}

	async void NavWebMessageReceived(string json) {
		try {
			using var doc = JsonDocument.Parse(json);
			JsonElement msg = doc.RootElement;
			switch (msg.GetProperty("type").GetString() ?? "") {
				case "setLastFile":
					if (isHomeVisible) break;
					string lastPath = msg.GetProperty("path").GetString() ?? "";
					if (TryResolveDocumentPath(lastPath, out string lastFile, out _)) {
						State.Current.LastFile = lastFile;
						RememberLastFile(lastFile);
					}
					break;
				case "open":
					if (isHomeVisible) break;
					string path = msg.GetProperty("path").GetString() ?? "";
					if (TryResolveDocumentPath(path, out string file, out string fragment)) await OpenDocument(file, fragment);
					else await ShowError("File not found:\n" + path);
					break;
				case "back": await NavigateHistory(-1); break;
				case "forward": await NavigateHistory(1); break;
				case "resizeSidebar":
					if (isHomeVisible) break;
					int requestedWidth = msg.GetProperty("width").GetInt32();
					State.Current.SidebarWidth = Math.Clamp(requestedWidth, MinSidebarWidth, MaxSidebarWidth);
					State.Current.Collapsed = false;
					if (msg.TryGetProperty("commit", out JsonElement commit) && commit.GetBoolean()) State.Save(State.Current);
					ResizeWebView();
					break;
			}
		} catch (Exception ex) {
			await ShowError(ex.Message);
		}
	}
	public bool ShouldOverrideUrl(string url, bool isMainFrame) {
		if (url == "app://toggleSidebar") { _ = ToggleSidebar(); return true; }
		if (IsDocumentResourceUrl(url)) {
			if (TryResolveVirtualDocument(url, out string siblingFile, out string siblingFragment) && IsDocumentFile(siblingFile)) {
				if (IsCurrentDocument(siblingFile)) {
					AddHistory(NavigationEntry.Document(ToWorkspacePath(siblingFile), siblingFragment));
					ObserveScriptFault(NavigateToFragment(siblingFragment));
				} else {
					_ = OpenDocument(siblingFile, siblingFragment);
				}
				return true;
			}
			return false;
		}
		if (IsLocalMediaUrl(url)) {
#if ANDROID
			if (!isMainFrame) { _ = OpenLocalMedia(url); return true; }
#endif
			return false;
		}
		if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return false;
#if ANDROID
		if (url.StartsWith("https://app.local/", StringComparison.OrdinalIgnoreCase)) return false;
		if (!isMainFrame) return false;
#endif
		return OpenLinkByUri(url);
	}

	bool OpenLinkByUri(string url) {
		if (TryResolveSiteRootDocument(url, out string siteFile, out string siteFragment)) {
			if (IsCurrentDocument(siteFile)) {
				AddHistory(NavigationEntry.Document(ToWorkspacePath(siteFile), siteFragment));
				ObserveScriptFault(NavigateToFragment(siteFragment));
				return true;
			}
			ObserveScriptFault(OpenDocument(siteFile, siteFragment));
			return true;
		}
		if (TryResolveLocalDocument(url, out string localFile, out string localFragment)) {
			if (IsCurrentDocument(localFile)) {
				AddHistory(NavigationEntry.Document(ToWorkspacePath(localFile), localFragment));
				ObserveScriptFault(NavigateToFragment(localFragment));
				return true;
			}
			if (IsHtmlFile(localFile)) {
				// Semua platform & mode: OpenHtml yang navigate ke virtual host,
				// navigasi asli di-cancel biar nggak dobel.
				ObserveScriptFault(OpenHtml(localFile, localFragment));
				return true;
			}
			ObserveScriptFault(OpenMhtml(localFile, localFragment));
			return true;
		}
		if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) {
			isLoading = true;
			ObserveScriptFault(navWeb!.ExecuteScriptAsync("showLoading()"));
#if WINDOWS
			return false;
#elif ANDROID
			return true;
#endif
		}
		if (!TryResolveMhtml(url, out string file, out string fragment)) return true;
		if (IsCurrentDocument(file)) {
			AddHistory(NavigationEntry.Document(ToWorkspacePath(file), fragment));
			ObserveScriptFault(NavigateToFragment(fragment));
			return true;
		}
		ObserveScriptFault(OpenDocument(file, fragment));
		return true;
	}

	bool IsCurrentDocument(string file) =>
		viewerWeb != null && ToWorkspacePath(file).Equals(currentFilePath, StringComparison.OrdinalIgnoreCase);

	/// <summary>Link dari title bar (bukan navigasi viewer).</summary>
	async Task OpenLink(string url) {
		if (TryResolveDocumentPath(url, out string localFile, out string localFragment)) {
			if (await TryNavigateCurrentDocumentFragment(localFile, localFragment)) return;
			await OpenDocument(localFile, localFragment);
			return;
		}
		if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) {
			isLoading = true;
			await navWeb!.ExecuteScriptAsync("showLoading()");
			return;
		}
		if (!TryResolveMhtml(url, out string file, out string fragment)) return;
		if (await TryNavigateCurrentDocumentFragment(file, fragment)) return;
		await OpenDocument(file, fragment);
	}

	async Task ViewerNavigationCompleted(string url) {
		try {
			ApplyZoom();
			if (isHomeVisible) { await OnHomeNavigatedAsync(); return; }
			if (!string.IsNullOrEmpty(url) && IsLocalMediaUrl(url)) {
				string title = Path.GetFileName(new Uri(url).LocalPath);
				await SetTitle(title, false);
				await HideTitleLoading();
				isLoading = false;
				return;
			}
			if (string.IsNullOrEmpty(currentFilePath)) return;
			string pathJson = JsonSerializer.Serialize(currentFilePath, AppJsonContext.Default.String);
			await navWeb!.ExecuteScriptAsync($"setActiveByPath({pathJson}); hideLoading();");
			await InjectGetTitle();
			await InjectToggleButton();
			await InjectEpicSwitch();
			await InjectEpicCode();
			await InjectEpicBlueprint();
			await InjectEpicAccordion();
			await InjectEpicComparisonSlider();
			await InjectEpicSliderSequence();
			await InjectEpicLearnState();
			await InjectEpicLearnList();
			await InjectEpicLearnFilters();
			await InjectEpicFiltersToggle();
			string rootPrefix = BuildDocumentRootPrefix(currentFilePath);
			await viewerWeb!.ExecuteScriptAsync($$"""
				for (const a of document.querySelectorAll('a[href^="/"]:not([href^="//"])')) {
					a.setAttribute('href', '{{rootPrefix}}' + a.getAttribute('href').slice(1));
				}
				""");
			if (!string.IsNullOrWhiteSpace(pendingFragment)) {
				string fragment = pendingFragment;
				pendingFragment = string.Empty;
				await NavigateToFragment(fragment);
			}
			await HideTitleLoading();
			isLoading = false;
			if (!isTitleInit) { isTitleInit = true; await UpdateJsTitle(false); }
		} catch { }
	}

	async Task<bool> TryNavigateCurrentDocumentFragment(string file, string fragment, bool addHistory = true) {
		if (!IsCurrentDocument(file)) return false;
		if (addHistory) AddHistory(NavigationEntry.Document(ToWorkspacePath(file), fragment));
		await NavigateToFragment(fragment);
		return true;
	}
	async Task NavigateToFragment(string fragment) {
		string fragmentJson = JsonSerializer.Serialize(fragment, AppJsonContext.Default.String);
		await viewerWeb!.ExecuteScriptAsync($@"
			(() => {{
				const raw = {fragmentJson};
				if (!raw) {{
					history.replaceState(null, '', location.pathname + location.search);
					window.scrollTo(0, 0);
					return;
				}}
				const decoded = decodeURIComponent(raw);
				const target = document.getElementById(decoded)
					|| document.getElementById(raw)
					|| document.querySelector(`[name=""${{CSS.escape(decoded)}}""]`)
					|| document.querySelector(`[name=""${{CSS.escape(raw)}}""]`);
				if (target) target.scrollIntoView();
				location.hash = raw;
			}})();
		");
	}
	bool IsLocalMediaUrl(string url) =>
		Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
		uri.Host.Equals(LocalMediaHost, StringComparison.OrdinalIgnoreCase);
	bool IsDocumentResourceUrl(string url) {
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		if (!uri.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase)) return false;
		return uri.AbsolutePath.StartsWith("/cid/", StringComparison.OrdinalIgnoreCase)
			|| uri.AbsolutePath.StartsWith("/document/", StringComparison.OrdinalIgnoreCase);
	}

	async Task OpenLocalMedia(string url, bool addHistory = true) {
		if (!TryResolveLocalMediaPath(url, out _)) {
			await ShowError("Media file not found:\n" + url);
			return;
		}
		if (addHistory) AddHistory(NavigationEntry.Media(url));
		viewerWeb!.Navigate(url);
	}
	bool TryResolveLocalMediaPath(string url, out string file) {
		file = string.Empty;
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		if (!uri.Host.Equals(LocalMediaHost, StringComparison.OrdinalIgnoreCase)) return false;
		string relativePath = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar);
		string fullPath = Path.GetFullPath(Path.Combine(workspaceRoot, relativePath));
		if (!IsPathInsideRoot(fullPath, workspaceRoot)) return false;
		if (!WorkspaceFileExists(fullPath)) return false;
		file = fullPath;
		return true;
	}
	bool TryResolveLocalDocument(string url, out string file, out string fragment) {
		file = string.Empty;
		fragment = string.Empty;
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		if (!uri.IsFile) return false;
		fragment = uri.Fragment.Length > 0 ? uri.Fragment[1..] : string.Empty;
		return TryResolveDocumentFullPath(Path.GetFullPath(uri.LocalPath), out file);
	}
	bool TryResolveDocumentPath(string pathOrUrl, out string file, out string fragment) {
		file = string.Empty;
		fragment = string.Empty;
		if (string.IsNullOrWhiteSpace(pathOrUrl)) return false;
		if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri) && uri.IsFile)
			return TryResolveLocalDocument(pathOrUrl, out file, out fragment);
		if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out _) && !Path.IsPathRooted(pathOrUrl)) return false;
		string path = pathOrUrl;
		if (TryResolveWorkspacePath(Uri.UnescapeDataString(path), out string fullPath) &&
			TryResolveDocumentFullPath(fullPath, out file)) return true;
		int hashIndex = path.IndexOf('#');
		if (hashIndex >= 0) { fragment = path[(hashIndex + 1)..]; path = path[..hashIndex]; }
		if (!TryResolveWorkspacePath(Uri.UnescapeDataString(path), out fullPath)) return false;
		return TryResolveDocumentFullPath(fullPath, out file);
	}
	bool TryResolveDocumentFullPath(string fullPath, out string file) {
		file = string.Empty;
		if (IsDocumentFile(fullPath) && IsPathInsideRoot(fullPath, workspaceRoot) && WorkspaceFileExists(fullPath)) {
			file = ToWorkspacePath(fullPath);
			return true;
		}
		return TryResolveDirectoryIndex(fullPath, out file);
	}
	static readonly string[] DirectoryIndexNames = { "index.html", "index.htm", "index.mhtml", "index.mht" };
	bool TryResolveDirectoryIndex(string dirFullPath, out string file) {
		file = string.Empty;
		if (!IsPathInsideRoot(dirFullPath, workspaceRoot)) return false;
		foreach (string name in DirectoryIndexNames) {
			string candidate = Path.Combine(dirFullPath, name);
			if (!WorkspaceFileExists(candidate)) continue;
			file = ToWorkspacePath(candidate);
			return true;
		}
		return false;
	}
	string ToWorkspacePath(string path) {
		if (string.IsNullOrWhiteSpace(path)) return string.Empty;
		if (!TryResolveWorkspacePath(path, out string fullPath)) return NormalizeRelativePath(path);
		return Path.GetRelativePath(workspaceRoot, fullPath)
			.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
	}
	bool TryResolveWorkspacePath(string workspacePath, out string fullPath) {
		fullPath = string.Empty;
		if (string.IsNullOrWhiteSpace(workspacePath)) return false;
		try {
			string normalized = workspacePath.Replace('/', Path.DirectorySeparatorChar);
			string candidate = Path.IsPathRooted(normalized)
				? Path.GetFullPath(normalized)
				: Path.GetFullPath(Path.Combine(workspaceRoot, normalized));
			if (!IsPathInsideRoot(candidate, workspaceRoot)) return false;
			fullPath = candidate;
			return true;
		} catch { return false; }
	}
	bool TryResolveFallbackLink(string baseUrl, out string mappedFile) {
		mappedFile = string.Empty;
		if (string.IsNullOrEmpty(baseUrl)) return false;
		foreach (string prefix in FallbackLinkPrefixes) {
			if (!baseUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
			if (baseUrl.Length <= prefix.Length) continue;
			string descendantPrefix = baseUrl + "/";
			string? best = contentLocationMap
				.Where(kv => kv.Key.StartsWith(descendantPrefix, StringComparison.OrdinalIgnoreCase))
				.OrderBy(kv => kv.Key[descendantPrefix.Length..].Split('/').Length)
				.ThenBy(kv => kv.Value, new NaturalComparer())
				.Select(kv => (string?)kv.Value)
				.FirstOrDefault();
			if (!string.IsNullOrEmpty(best)) { mappedFile = best; return true; }
		}
		return false;
	}
	static string NormalizeRelativePath(string path) => path.TrimStart('/', '\\').Replace('\\', '/');
	static bool IsHtmlFile(string file) {
		string ext = Path.GetExtension(file);
		return ext.Equals(".html", StringComparison.OrdinalIgnoreCase) || ext.Equals(".htm", StringComparison.OrdinalIgnoreCase);
	}
	static bool IsDocumentFile(string file) {
		string ext = Path.GetExtension(file);
		return IsHtmlFile(file) || ext.Equals(".mhtml", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mht", StringComparison.OrdinalIgnoreCase);
	}
	static bool IsPathInsideRoot(string path, string root) {
		string fullPath = Path.GetFullPath(path);
		string rootPath = Path.GetFullPath(root);
		if (!rootPath.EndsWith(Path.DirectorySeparatorChar)) rootPath += Path.DirectorySeparatorChar;
		return fullPath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase);
	}

	async Task OpenDocument(string file, string fragment, bool addHistory = true) {
		if (!TryResolveDocumentPath(file, out string relativeFile, out string resolvedFragment)) {
			await ShowError("File not found:\n" + file);
			return;
		}
		file = relativeFile;
		if (string.IsNullOrEmpty(fragment)) fragment = resolvedFragment;
		if (IsHtmlFile(file)) { await OpenHtml(file, fragment, addHistory); return; }
		await OpenMhtml(file, fragment, addHistory);
	}

#if WINDOWS
	bool zoomRestorePending;
#endif
	const string ViewerLinkInterceptScript = """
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
		""";
	LoadedDocument LoadDocument(string file) {
		if (!TryResolveWorkspacePath(file, out string fullPath))
			throw new InvalidOperationException($"Document path is outside the workspace: {file}");
		string rootPrefix = BuildDocumentRootPrefix(file);
		string headScript = BuildSitePathScript(file) + ViewerLinkInterceptScript;
		LoadedDocument doc;
		if (archiveSource != null) {
			using var stream = new MemoryStream(archiveSource.ReadAllBytes(file), writable: false);
			doc = MhtmlDocumentLoader.Load(stream, offlineAssets, DocumentResourceHost, rootPrefix, headScript);
		} else {
			doc = MhtmlDocumentLoader.Load(fullPath, offlineAssets, DocumentResourceHost, rootPrefix, headScript);
		}
		return ApplyDocfxCompat(doc);
	}

	async Task OpenHtml(string file, string fragment, bool addHistory = true, bool navigate = true) {
		if (!TryResolveWorkspacePath(file, out string fullPath)) return;
		file = ToWorkspacePath(fullPath);
		currentFilePath = file;
		pendingFragment = fragment;
		currentDocument = null;
		State.Current.LastFile = file;
		RememberLastFile(file);
		State.Save(State.Current);
		if (addHistory) AddHistory(NavigationEntry.Document(file, fragment));
		if (!navigate) return;
		try {
			byte[] bytes = await Task.Run(() => archiveSource != null ? archiveSource!.ReadAllBytes(file) : File.ReadAllBytes(fullPath));
			string html = MhtmlDocumentLoader.RewriteRootRelativeLinks(
				System.Text.Encoding.UTF8.GetString(bytes), BuildDocumentRootPrefix(file));
			html = MhtmlDocumentLoader.InjectHeadScript(html,
				BuildSitePathScript(file) + ViewerLinkInterceptScript +
				(html.Contains("docfx:navrel", StringComparison.OrdinalIgnoreCase) ? DocfxCompatScript : ""));
			bytes = System.Text.Encoding.UTF8.GetBytes(html);
			currentDocument = new LoadedDocument(string.Empty, bytes,
				new Dictionary<string, ResourceEntry>(StringComparer.Ordinal),
				new Dictionary<string, ResourceEntry>(StringComparer.OrdinalIgnoreCase));
			viewerWeb!.Navigate(BuildDocumentRootUrl());
		} catch (Exception ex) {
			await ShowError("Failed to open document:\n" + ex.Message);
		}
	}

	async Task OpenMhtml(string file, string fragment, bool addHistory = true) {
		file = ToWorkspacePath(file);
		currentFilePath = file;
		pendingFragment = fragment;
		try {
			currentDocument = await Task.Run(() => documentCache.GetOrAdd(file, LoadDocument));
		} catch (Exception ex) {
			await ShowError("Failed to open document:\n" + ex.Message);
			return;
		}
		State.Current.LastFile = file;
		RememberLastFile(file);
		State.Save(State.Current);
		if (addHistory) AddHistory(NavigationEntry.Document(file, fragment));
		viewerWeb!.Navigate(BuildDocumentRootUrl());
	}
	string currentRootUrl = string.Empty;
	string BuildDocumentRootUrl() {
		int version = ++documentNavigationVersion;
		currentRootUrl = $"https://{DocumentResourceHost}/document/{version}/{EscapeWorkspaceUrlPath(currentFilePath)}";
		return currentRootUrl;
	}
	string BuildDocumentRootPrefix(string file) {
		string rel = ToWorkspacePath(file);
		string[] segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length < 2) return "./";
		int rootDepth = rel.StartsWith("mhtml/", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
		int up = Math.Max(0, segments.Length - 1 - rootDepth);
		return up == 0 ? "./" : string.Concat(Enumerable.Repeat("../", up));
	}
	string BuildSitePathScript(string file) {
		string rel = ToWorkspacePath(file);
		string? sitePath = null;
		foreach (var kv in contentLocationMap) {
			if (kv.Value.Equals(rel, StringComparison.OrdinalIgnoreCase) &&
				Uri.TryCreate(kv.Key, UriKind.Absolute, out var original)) {
				sitePath = original.AbsolutePath + original.Query;
				break;
			}
		}
		if (sitePath == null) {
			string docRoot = GetDocumentRootFolder(rel);
			sitePath = docRoot.Length > 0 && rel.Length > docRoot.Length + 1
				? "/" + rel[(docRoot.Length + 1)..]
				: "/";
			if (sitePath.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase))
				sitePath = sitePath[..^"index.html".Length];
		}
		string pathJson = JsonSerializer.Serialize(sitePath, AppJsonContext.Default.String);
		return $"history.replaceState(null, '', {pathJson});";
	}
	static string EscapeWorkspaceUrlPath(string relative) =>
		string.Join('/', relative.Split('/').Select(Uri.EscapeDataString));

	bool IsCurrentRootUrl(string url) =>
		url.Equals(currentRootUrl, StringComparison.OrdinalIgnoreCase);

	bool TryGetDocumentVirtualPath(string url, out string workspaceRel) {
		workspaceRel = string.Empty;
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		if (!uri.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase)) return false;
		string path = Uri.UnescapeDataString(uri.AbsolutePath);
		if (!path.StartsWith("/document/", StringComparison.OrdinalIgnoreCase)) return false;
		string rest = path["/document/".Length..];
		int slash = rest.IndexOf('/');
		if (slash < 0 || slash == rest.Length - 1) return false;
		workspaceRel = rest[(slash + 1)..];
		return true;
	}
	bool TryResolveVirtualDocument(string url, out string file, out string fragment) {
		file = string.Empty; fragment = string.Empty;
		if (IsCurrentRootUrl(url)) return false;
		if (!TryGetDocumentVirtualPath(url, out string rel)) return false;
		if (!TryResolveDocumentPath(rel, out file, out fragment)) return false;
		if (fragment.Length == 0 && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Fragment.Length > 1)
			fragment = uri.Fragment[1..];
		return true;
	}
	bool TryResolveSiteRootDocument(string url, out string file, out string fragment) {
		file = string.Empty; fragment = string.Empty;
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		if (!uri.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase)) return false;
		string path = Uri.UnescapeDataString(uri.AbsolutePath);
		if (path.StartsWith("/document/", StringComparison.OrdinalIgnoreCase) ||
			path.StartsWith("/cid/", StringComparison.OrdinalIgnoreCase)) return false;
		string rel = path.TrimStart('/');
		if (rel.Length == 0) return false;
		fragment = uri.Fragment.Length > 1 ? uri.Fragment[1..] : string.Empty;
		// Anchor root situs + varian ekstensi capture (.html -> .mhtml/.mht)
		string docRoot = GetDocumentRootFolder(currentFilePath);
		string anchored = (docRoot.Length > 0 ? docRoot + "/" : "") + rel;
		foreach (string candidate in DocumentPathVariants(anchored)) {
			if (TryResolveDocumentPath(candidate, out file, out string f0)) {
				if (fragment.Length == 0) fragment = f0;
				return IsDocumentFile(file);
			}
		}
		// Index Content-Location dicocokkan per path situs (URL virtual != URL asli)
		foreach (var kv in contentLocationMap) {
			if (Uri.TryCreate(kv.Key, UriKind.Absolute, out var orig) &&
				string.Equals(Uri.UnescapeDataString(orig.AbsolutePath), path, StringComparison.OrdinalIgnoreCase) &&
				TryResolveDocumentPath(kv.Value, out file, out string f1)) {
				if (fragment.Length == 0) fragment = f1;
				return IsDocumentFile(file);
			}
		}
		foreach (string prefix in DocumentDirAncestors()) {
			string candidate = prefix.Length > 0 ? prefix + "/" + rel : rel;
			if (TryResolveDocumentPath(candidate, out file, out string f)) {
				if (fragment.Length == 0) fragment = f;
				return IsDocumentFile(file);
			}
		}
		return false;
	}
	static IEnumerable<string> DocumentPathVariants(string rel) {
		yield return rel;
		if (rel.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) {
			yield return rel[..^5] + ".mhtml";
			yield return rel[..^5] + ".mht";
		}
	}
	const string DocfxCompatScript = """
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
		""";

	static LoadedDocument ApplyDocfxCompat(LoadedDocument doc) {
		if (!doc.Html.Contains("docfx:navrel", StringComparison.OrdinalIgnoreCase)) return doc;
		string html = MhtmlDocumentLoader.InjectHeadScript(doc.Html, DocfxCompatScript);
		return doc with { Html = html, HtmlBytes = System.Text.Encoding.UTF8.GetBytes(html) };
	}
	IEnumerable<string> DocumentDirAncestors() {
		string dir = ToWorkspacePath(currentFilePath);
		int slash = dir.LastIndexOf('/');
		dir = slash > 0 ? dir[..slash] : string.Empty;
		while (dir.Length > 0) {
			yield return dir;
			slash = dir.LastIndexOf('/');
			dir = slash > 0 ? dir[..slash] : string.Empty;
		}
		yield return string.Empty;
	}

	bool TryResolveAssetAnywhere(string rel, out string full) {
		full = string.Empty;
		if (rel.Length == 0) return false;
		string tail = rel;
		while (true) {
			foreach (string prefix in DocumentDirAncestors()) {
				string candidate = prefix.Length > 0 ? prefix + "/" + tail : tail;
				if (TryResolveWorkspacePath(candidate, out full) && WorkspaceFileExists(full)) return true;
			}
			int slash = tail.IndexOf('/');
			if (slash <= 0 || slash >= tail.Length - 1) break;
			tail = tail[(slash + 1)..];
		}
		full = string.Empty;
		return false;
	}
	bool TryResolveWorkspaceAssetUrl(string url, out string workspaceRel, out string mime) {
		workspaceRel = string.Empty; mime = "application/octet-stream";
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		if (!uri.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase)) return false;
		string rel = TryGetDocumentVirtualPath(url, out string r)
			? r
			: Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/'); // site-root: /_astro/... (runtime Astro/webpack)
		if (!TryResolveAssetAnywhere(rel, out string full)) return false;
		workspaceRel = ToWorkspacePath(full);
		mime = GetMime(workspaceRel);
		return true;
	}
	string GetDocumentRootFolder(string file) {
		string rel = ToWorkspacePath(file);
		string[] segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length < 2) return string.Empty;
		int rootDepth = rel.StartsWith("mhtml/", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
		return string.Join('/', segments.Take(Math.Min(rootDepth, segments.Length - 1)));
	}
	bool TryResolveAssetPathWithFallback(string rel, out string full) {
		string current = rel;
		while (true) {
			if (TryResolveWorkspacePath(current, out full) && WorkspaceFileExists(full)) return true;
			int slash = current.IndexOf('/');
			if (slash < 0 || slash >= current.Length - 1) break;
			current = current[(slash + 1)..];
		}
		full = string.Empty;
		return false;
	}

	void AddHistory(NavigationEntry entry) {
		if (navigationIndex >= 0 && navigationIndex < navigationHistory.Count &&
			navigationHistory[navigationIndex].Equals(entry)) return;
		if (navigationIndex < navigationHistory.Count - 1)
			navigationHistory.RemoveRange(navigationIndex + 1, navigationHistory.Count - navigationIndex - 1);
		navigationHistory.Add(entry);
		navigationIndex = navigationHistory.Count - 1;
	}
	async Task NavigateHistory(int delta) {
		int nextIndex = navigationIndex + delta;
		if (nextIndex < 0 || nextIndex >= navigationHistory.Count) return;
		navigationIndex = nextIndex;
		NavigationEntry entry = navigationHistory[navigationIndex];
		if (!string.IsNullOrEmpty(entry.MediaUrl)) { await OpenLocalMedia(entry.MediaUrl, false); return; }
		if (await TryNavigateCurrentDocumentFragment(entry.FilePath, entry.Fragment, false)) return;
		await OpenDocument(entry.FilePath, entry.Fragment, false);
	}

	async Task ShowError(string message) {
		if (isHomeVisible) { await HomeError(message); return; }
		string json = JsonSerializer.Serialize(message, AppJsonContext.Default.String);
		if (navWeb != null) await navWeb.ExecuteScriptAsync($"showError({json});");
		else Native.ShowMessage(Handle, message, "Open Error");
	}

	void ApplyViewerCache(ViewerCacheData cache) {
		contentLocationMap.Clear();
		foreach (var kv in cache.ContentLocations) contentLocationMap[kv.Key] = ToWorkspacePath(kv.Value);
		firstFilePath = ToWorkspacePath(cache.FirstFile);
	}
	void NormalizePersistedState() {
		string? lastFile = State.Current.LastFile;
		if (string.IsNullOrWhiteSpace(lastFile)) return;
		if (TryResolveDocumentPath(lastFile, out string relativeFile, out _)) {
			if (!relativeFile.Equals(lastFile, StringComparison.OrdinalIgnoreCase)) {
				State.Current.LastFile = relativeFile;
				RememberLastFile(relativeFile);
				State.Save(State.Current);
			}
			return;
		}
		State.Current.LastFile = null;
		RememberLastFile(null);
		State.Save(State.Current);
	}
	void NormalizeTreePaths(List<Node> nodes) {
		foreach (Node node in nodes) {
			if (!string.IsNullOrWhiteSpace(node.Path)) node.Path = ToWorkspacePath(node.Path);
			if (node.Children != null) NormalizeTreePaths(node.Children);
		}
	}
	void MarkSidecarListNodes(List<Node> nodes) {
		foreach (Node node in nodes) {
			if (node.Children == null || node.Children.Count == 0) continue;
			node.HideChildren = !string.IsNullOrEmpty(BuildLearnListSource(node.Path));
			MarkSidecarListNodes(node.Children);
		}
	}
	List<SwitchVariantOption> BuildSwitchVariantOptions(string file) {
		var optionsByKey = new Dictionary<string, SwitchVariantOption>(StringComparer.OrdinalIgnoreCase);
		if (string.IsNullOrWhiteSpace(file)) return new List<SwitchVariantOption>();
		if (!TryResolveWorkspacePath(file, out string fullPath)) return new List<SwitchVariantOption>();
		if (!IsDocumentFile(fullPath)) return new List<SwitchVariantOption>();
		string? directory = Path.GetDirectoryName(fullPath);
		if (string.IsNullOrWhiteSpace(directory)) return new List<SwitchVariantOption>();
		string extension = Path.GetExtension(fullPath);
		if (!SwitchVariantNaming.TrySplitName(Path.GetFileNameWithoutExtension(fullPath), out string baseName, out _)) return new List<SwitchVariantOption>();
		try {
			IEnumerable<string> candidates;
			if (archiveSource != null) {
				string virtualDir = ToWorkspacePath(directory);
				candidates = archiveSource.EnumerateFilesInDirectory(virtualDir)
					.Select(relative => Path.GetFullPath(Path.Combine(workspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar))));
			} else {
				candidates = Directory.Exists(directory) ? Directory.EnumerateFiles(directory) : Enumerable.Empty<string>();
			}
			foreach (string candidate in candidates) {
				if (!IsDocumentFile(candidate)) continue;
				if (!Path.GetExtension(candidate).Equals(extension, StringComparison.OrdinalIgnoreCase)) continue;
				string candidateName = Path.GetFileNameWithoutExtension(candidate);
				if (!SwitchVariantNaming.TrySplitName(candidateName, out string candidateBaseName, out List<string> variants)) continue;
				if (!candidateBaseName.Equals(baseName, StringComparison.OrdinalIgnoreCase)) continue;
				string key = SwitchVariantNaming.BuildKey(variants);
				if (string.IsNullOrEmpty(key)) continue;
				string path = ToWorkspacePath(candidate);
				bool current = candidate.Equals(fullPath, StringComparison.OrdinalIgnoreCase);
				if (optionsByKey.TryGetValue(key, out SwitchVariantOption? existing) && !current) continue;
				optionsByKey[key] = new SwitchVariantOption(key, SwitchVariantNaming.BuildLabel(variants), path, current);
			}
		} catch { return new List<SwitchVariantOption>(); }
		return optionsByKey.Values
			.OrderBy(option => SwitchVariantNaming.GetDefaultRank(option.Key))
			.ThenBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	bool TryResolveMhtml(string url, out string file, out string fragment) {
		file = string.Empty;
		fragment = string.Empty;
		int hashIndex = url.IndexOf('#');
		if (hashIndex >= 0) fragment = url[(hashIndex + 1)..];
		string baseUrl = ContentLocationIndexBuilder.NormalizeUrl(url);
		if (contentLocationMap.TryGetValue(baseUrl, out string? mappedFile) &&
			TryResolveDocumentPath(mappedFile, out file, out _)) return true;
		if (TryResolveFallbackLink(baseUrl, out mappedFile) &&
			TryResolveDocumentPath(mappedFile, out file, out _)) return true;
		return false;
	}
}