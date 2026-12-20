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
	const string ToggleSidebarRes = "ToggleSideBar.js";
	const string LinkInterceptRes = "LinkIntercept.js";
	const string DocfxCompatRes = "DocfxCompat.js";
	const string NavigateToFragmentRes = "NavigateToFragment.js";
	const string RootRelativeLinksRes = "RootRelativeLinks.js";
	const string LoadingOverlayRes = "LoadingOverlay.js";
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
	int documentNavigationVersion;
	List<Node> viewerTree = new();
	string firstFilePath = string.Empty;
	readonly Dictionary<string, string> titleCache = new(StringComparer.OrdinalIgnoreCase);
	readonly List<NavigationEntry> navigationHistory = new();
	int navigationIndex = -1;
	Func<Task>? pendingSidebarInit;

	// ===== Startup =====

	public async Task InitializeAsync() {
		Directory.CreateDirectory(AppPaths.TempDirectory);
		await CreateSurfacesAsync();
		ResizeWebView();

		titleWeb!.NavigateToString(EmbeddedResourceLoader.LoadText(TitleBarRes));
		await SetIcon(AppIconUri);
		await PushTitleThemeAsync();

#if ANDROID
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
		if (!titleLoopStarted) { titleLoopStarted = true; _ = TitlePollLoopAsync(); }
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
	async Task TitlePollLoopAsync() {
		try {
			while (!shutdownCts.IsCancellationRequested) {
				if (isTitleInit) await UpdateJsTitle();
				await Task.Delay(200, shutdownCts.Token);
				if (!isTitleInit) continue;
				if (isLoading) isTitleUpdated = true;
				if (!isTitleUpdated) await SetTitle(BuildTitle(currentFilePath), false);
				isTitleUpdated = false;
			}
		} catch (OperationCanceledException) { }
	}
	Task SetTitle(string title, bool isAnimate = true) {
		string titleJson = JsonSerializer.Serialize(FixTitleArrows(title), AppJsonContext.Default.String);
		return ExecuteScriptSafeAsync(titleWeb, $"setTitle({titleJson}, {JsBool(isAnimate)})");
	}
	string ThemeJson => JsonSerializer.Serialize(State.Current.Theme, AppJsonContext.Default.String);
	Task PushTitleThemeAsync() => ExecuteScriptSafeAsync(titleWeb, $"setTheme({ThemeJson});");
	Task PushSidebarThemeAsync() => ExecuteScriptSafeAsync(navWeb, $"setTheme({ThemeJson});");
	Task PushToggleThemeAsync() => ExecuteScriptSafeAsync(viewerWeb, $"if (typeof setSidebarHandleTheme === 'function') setSidebarHandleTheme({ThemeJson});");
	Task PushThemeAsync() => Task.WhenAll(PushTitleThemeAsync(), PushSidebarThemeAsync(), PushToggleThemeAsync());
	static string FixTitleArrows(string html) => html.Replace("\u2b9e", TitleSepSvg).Replace("\u2b9f", TitleSepSvg);

	Task UpdateJsTitle(bool animate = true) => ExecuteScriptSafeAsync(viewerWeb, $"if (typeof getTitle === 'function') getTitle({JsBool(animate)});");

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
	Task SetIcon(string uri) {
		string url = uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? uri : new Uri(uri).AbsoluteUri;
		string json = JsonSerializer.Serialize(url, AppJsonContext.Default.String);
		return ExecuteScriptSafeAsync(titleWeb, $"setIcon({json});");
	}

	string? appIconUri;
	string AppIconUri => appIconUri ??= "data:" + MimeTypes.FromFileName(IconRes) + ";base64,"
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
	Task ShowTitleLoading(int percent, string status) {
		string json = JsonSerializer.Serialize($"Loading {percent}% - {status}", AppJsonContext.Default.String);
		return ExecuteScriptSafeAsync(titleWeb, $"showLoading({json});");
	}
	Task HideTitleLoading() => ExecuteScriptSafeAsync(titleWeb, "hideLoading()");

	// ===== Injeksi script viewer =====
	// Semua logika JS hidup di src/Web/Scripts/*.js; C# hanya mengirim opsi lalu mengeksekusi file.

	async Task InjectScriptAsync(string resource, string? setupScript = null) {
		string script = EmbeddedResourceLoader.LoadText(resource);
		await viewerWeb!.ExecuteScriptAsync(setupScript == null ? script : setupScript + "\n" + script);
	}

	async Task InjectViewerScriptsAsync() {
		await InjectScriptAsync(GetTitleRes);
		await InjectScriptAsync(ToggleSidebarRes);
		await UpdateToggleSidebar();
		await PushToggleThemeAsync();

		string switchOptionsJson = JsonSerializer.Serialize(BuildSwitchVariantOptions(currentFilePath), AppJsonContext.Default.ListSwitchVariantOption);
		await InjectScriptAsync("EpicSwitch.js", $"window.__mhtmlSwitchOptions = {switchOptionsJson};");

		await InjectScriptAsync("EpicCode.js");
		await InjectScriptAsync("EpicBlueprint.js");
		await InjectScriptAsync("EpicAccordion.js");
		await InjectScriptAsync("EpicComparisonSlider.js");
		await InjectScriptAsync("EpicSliderSequence.js");

		string learnSource = BuildLearnListSource(currentFilePath);
		string learnSourceJson = JsonSerializer.Serialize(learnSource, AppJsonContext.Default.String);
		await InjectScriptAsync("EpicLearnState.js", $"window.__mhtmlLearnStateOptions = {{ key: {learnSourceJson} }};");
		if (!string.IsNullOrEmpty(learnSource))
			await InjectScriptAsync("EpicLearnList.js", $"window.__mhtmlLearnListOptions = {{ source: {learnSourceJson}, perPage: 20 }};");

		await InjectScriptAsync("EpicLearnFilters.js");
		await InjectScriptAsync("EpicFiltersToggle.js");
	}
	string BuildLearnListSource(string file) {
		if (string.IsNullOrWhiteSpace(file)) return string.Empty;
		if (!TryResolveWorkspacePath(file, out string fullPath)) return string.Empty;
		string sidecar = Path.ChangeExtension(fullPath, ".xml");
		if (!WorkspaceFileExists(sidecar)) return string.Empty;
		return ToWorkspacePath(sidecar);
	}

	// ===== Loading overlay konten viewer =====

	string LoadingOverlayScript =>
		$"window.__mhtmlLoadingTheme = {ThemeJson};\n" + EmbeddedResourceLoader.LoadText(LoadingOverlayRes);

	async Task BeginContentLoadingAsync() {
		isLoading = true;
		ObserveScriptFault(ExecuteScriptSafeAsync(navWeb, "showLoading()"));
		await ExecuteScriptSafeAsync(viewerWeb, LoadingOverlayScript);
	}

	Task HideContentLoading() => ExecuteScriptSafeAsync(viewerWeb,
		"if (typeof __mhtmlHideContentLoading === 'function') __mhtmlHideContentLoading();");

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
	Task UpdateToggleHandle() =>
		ExecuteScriptSafeAsync(viewerWeb, $"setSidebarHandleCollapsed({JsBool(State.Current.Collapsed)});");
	Task SetNavCollapsed(bool collapsed) =>
		ExecuteScriptSafeAsync(navWeb, $"setCollapsed({JsBool(collapsed)})");
	static void ObserveScriptFault(Task task) {
		_ = task.ContinueWith(faulted => { _ = faulted.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
	}
	readonly CancellationTokenSource shutdownCts = new();
	static string JsBool(bool value) => value ? "true" : "false";

	/// <summary>Eksekusi script di surface mana pun; surface null/sudah ditutup diabaikan (fire-and-forget UI).</summary>
	static async Task ExecuteScriptSafeAsync(
#if WINDOWS
		CoreWebView2? web,
#elif ANDROID
		AWebView? web,
#endif
		string script) {
		if (web == null) return;
		try { await web.ExecuteScriptAsync(script); } catch { }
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
		await ExecuteScriptSafeAsync(titleWeb, $"setMaximized({JsBool(isMax)});");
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
	Task UpdateZoomLabel(bool show = false) {
		int percent = (int)Math.Round(CurrentZoom * 100);
		return ExecuteScriptSafeAsync(titleWeb, $"setZoom({percent}, {JsBool(show)})");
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
				else OpenLinkByUri(url);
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
				OpenOrFocusDocument(siblingFile, siblingFragment);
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

	/// <summary>Dedupe 4 blok identik: dokumen yang sama → scroll fragment; lainnya buka dokumen.</summary>
	void OpenOrFocusDocument(string file, string fragment) {
		if (IsCurrentDocument(file)) {
			AddHistory(NavigationEntry.Document(ToWorkspacePath(file), fragment));
			ObserveScriptFault(NavigateToFragment(fragment));
		} else {
			ObserveScriptFault(OpenDocument(file, fragment));
		}
	}

	/// <summary>Satu pintu semua link (viewer, title bar, sidebar): virtual host, path dokumen, file://, http capture.</summary>
	bool OpenLinkByUri(string url) {
		if (TryResolveSiteRootDocument(url, out string siteFile, out string siteFragment)) {
			OpenOrFocusDocument(siteFile, siteFragment);
			return true;
		}
		if (TryResolveDocumentPath(url, out string localFile, out string localFragment)) {
			if (IsCurrentDocument(localFile)) {
				AddHistory(NavigationEntry.Document(ToWorkspacePath(localFile), localFragment));
				ObserveScriptFault(NavigateToFragment(localFragment));
			} else if (IsHtmlFile(localFile)) {
				// Semua platform & mode: OpenHtml navigate ke virtual host, navigasi asli di-cancel biar tidak dobel.
				ObserveScriptFault(OpenHtml(localFile, localFragment));
			} else {
				ObserveScriptFault(OpenMhtml(localFile, localFragment));
			}
			return true;
		}
		if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) {
			ObserveScriptFault(BeginContentLoadingAsync());
	#if WINDOWS
			return false;
	#elif ANDROID
			return true;
	#endif
		}
		if (TryResolveMhtml(url, out string file, out string fragment)) OpenOrFocusDocument(file, fragment);
		return true;
	}

	bool IsCurrentDocument(string file) =>
		viewerWeb != null && ToWorkspacePath(file).Equals(currentFilePath, StringComparison.OrdinalIgnoreCase);

	async Task ViewerNavigationCompleted(string url) {
		try {
			ApplyZoom();
			if (isHomeVisible) { await OnHomeNavigatedAsync(); return; }
			if (!string.IsNullOrEmpty(url) && IsLocalMediaUrl(url)) {
				string title = Path.GetFileName(new Uri(url).LocalPath);
				await SetTitle(title, false);
				await HideTitleLoading();
				return;
			}
			if (string.IsNullOrEmpty(currentFilePath)) return;
			string pathJson = JsonSerializer.Serialize(currentFilePath, AppJsonContext.Default.String);
			await navWeb!.ExecuteScriptAsync($"setActiveByPath({pathJson}); hideLoading();");
			await InjectViewerScriptsAsync();
			string rootPrefixJson = JsonSerializer.Serialize(BuildDocumentRootPrefix(currentFilePath), AppJsonContext.Default.String);
			await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(RootRelativeLinksRes) + $"\n__mhtmlRewriteRootLinks({rootPrefixJson});");
			if (!string.IsNullOrWhiteSpace(pendingFragment)) {
				string fragment = pendingFragment;
				pendingFragment = string.Empty;
				await NavigateToFragment(fragment);
			}
			await HideTitleLoading();
			if (!isTitleInit) { isTitleInit = true; await UpdateJsTitle(false); }
		} catch { }
		finally {
			isLoading = false;
			await HideContentLoading();
		}
	}

	async Task<bool> TryNavigateCurrentDocumentFragment(string file, string fragment, bool addHistory = true) {
		if (!IsCurrentDocument(file)) return false;
		if (addHistory) AddHistory(NavigationEntry.Document(ToWorkspacePath(file), fragment));
		await NavigateToFragment(fragment);
		return true;
	}
	async Task NavigateToFragment(string fragment) {
		string fragmentJson = JsonSerializer.Serialize(fragment, AppJsonContext.Default.String);
		await viewerWeb!.ExecuteScriptAsync(EmbeddedResourceLoader.LoadText(NavigateToFragmentRes) + $"\n__mhtmlNavigateToFragment({fragmentJson});");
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
		await BeginContentLoadingAsync();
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
	LoadedDocument LoadDocument(string file) {
		if (!TryResolveWorkspacePath(file, out string fullPath))
			throw new InvalidOperationException($"Document path is outside the workspace: {file}");
		string rootPrefix = BuildDocumentRootPrefix(file);
		string headScript = BuildSitePathScript(file) + LoadingOverlayScript + EmbeddedResourceLoader.LoadText(LinkInterceptRes);
		LoadedDocument doc;
		if (archiveSource != null) {
			using var stream = new MemoryStream(archiveSource.ReadAllBytes(file), writable: false);
			doc = MhtmlDocumentLoader.Load(stream, offlineAssets, DocumentResourceHost, rootPrefix, headScript);
		} else {
			doc = MhtmlDocumentLoader.Load(fullPath, offlineAssets, DocumentResourceHost, rootPrefix, headScript);
		}
		return ApplyDocfxCompat(doc);
	}

	async Task OpenHtml(string file, string fragment, bool addHistory = true) {
		if (!TryResolveWorkspacePath(file, out string fullPath)) return;
		file = ToWorkspacePath(fullPath);
		await BeginContentLoadingAsync();
		currentFilePath = file;
		pendingFragment = fragment;
		currentDocument = null;
		State.Current.LastFile = file;
		RememberLastFile(file);
		State.Save(State.Current);
		if (addHistory) AddHistory(NavigationEntry.Document(file, fragment));
		try {
			byte[] bytes = await Task.Run(() => archiveSource != null ? archiveSource!.ReadAllBytes(file) : File.ReadAllBytes(fullPath));
			string html = MhtmlDocumentLoader.RewriteRootRelativeLinks(
				System.Text.Encoding.UTF8.GetString(bytes), BuildDocumentRootPrefix(file));
			html = MhtmlDocumentLoader.InjectHeadScript(html,
				BuildSitePathScript(file) + LoadingOverlayScript + EmbeddedResourceLoader.LoadText(LinkInterceptRes) +
				(html.Contains("docfx:navrel", StringComparison.OrdinalIgnoreCase) ? EmbeddedResourceLoader.LoadText(DocfxCompatRes) : ""));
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
		await BeginContentLoadingAsync();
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
	static int DocumentRootDepth(string workspaceRel) =>
		workspaceRel.StartsWith("mhtml/", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
	string BuildDocumentRootPrefix(string file) {
		string rel = ToWorkspacePath(file);
		int segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
		if (segments < 2) return "./";
		int up = Math.Max(0, segments - 1 - DocumentRootDepth(rel));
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
	static LoadedDocument ApplyDocfxCompat(LoadedDocument doc) {
		if (!doc.Html.Contains("docfx:navrel", StringComparison.OrdinalIgnoreCase)) return doc;
		string html = MhtmlDocumentLoader.InjectHeadScript(doc.Html, EmbeddedResourceLoader.LoadText(DocfxCompatRes));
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
		mime = MimeTypes.FromFileName(workspaceRel);
		return true;
	}
	string GetDocumentRootFolder(string file) {
		string rel = ToWorkspacePath(file);
		string[] segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length < 2) return string.Empty;
		return string.Join('/', segments.Take(Math.Min(DocumentRootDepth(rel), segments.Length - 1)));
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
		isLoading = false;
		ObserveScriptFault(ExecuteScriptSafeAsync(navWeb, "hideLoading()"));
		await HideContentLoading();
		if (isHomeVisible) { await HomeError(message); return; }
		string json = JsonSerializer.Serialize(message, AppJsonContext.Default.String);
		if (navWeb != null) await ExecuteScriptSafeAsync(navWeb, $"showError({json});");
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