using System.Text.Json;
using Microsoft.Web.WebView2.Core;

/// <summary>
/// Homepage shell: collection cards, Add Docs (local/download), downloads, and deletion.
/// The classic assets/cache/sidebar pipeline only runs after a collection card is opened.
/// </summary>
internal sealed partial class WebView {
	const string HomeRes = "HomePage.html";

	bool isHomeVisible;
	bool isOpeningCollection;
	bool homePageReady;
	int collectionVersion;
	string homeRoot = string.Empty;
	string? pendingHomeToast;
	bool pendingHomeToastIsError;
	DocEntry? activeCollection;
	CancellationTokenSource? downloadCts;
	DownloadProgress? lastDownloadProgress;

	/// <summary>Shows the homepage and detaches any open collection.</summary>
	public async Task ShowHomeAsync() {
		collectionVersion++;
		isOpeningCollection = false;
		isHomeVisible = true;
		homePageReady = false;
		activeCollection = null;
		ResetCollectionState();
		workspaceRoot = homeRoot;
		baseRoot = Path.Combine(workspaceRoot, "mhtml");
		try { viewerWeb!.ClearVirtualHostNameToFolderMapping(LocalMediaHost); } catch { /* not mapped */ }
		ApplyWebViewLayout(0, 0);
		await SetTitle(AppTitle, false);
		await HideTitleLoading();
		viewerWeb!.NavigateToString(EmbeddedResourceLoader.LoadText(HomeRes));
	}

	void ResetCollectionState() {
		archiveSource?.Dispose();
		archiveSource = null;
		offlineAssets = new Dictionary<string, OfflineAsset>(StringComparer.Ordinal);
		contentLocationMap.Clear();
		documentCache.Clear();
		titleCache.Clear();
		viewerTree = new List<Node>();
		firstFilePath = string.Empty;
		currentDocument = null;
		currentFilePath = string.Empty;
		pendingFragment = string.Empty;
		pendingLocalHtmlNavigationPath = string.Empty;
		navigationHistory.Clear();
		navigationIndex = -1;
		isTitleInit = false;
		isTitleUpdated = false;
		isLoading = false;
	}

	/// <summary>Called from ViewerNavigationCompleted when the homepage finished loading.</summary>
	async Task OnHomeNavigatedAsync() {
		RefreshDocsUpdates();
		string cardsJson = BuildCardsJson();
		string catalogJson = JsonSerializer.Serialize(DownloadCatalog.Entries, AppJsonContext.Default.ListDownloadCatalogEntry);
		string jobJson = lastDownloadProgress == null
			? "null"
			: JsonSerializer.Serialize(lastDownloadProgress, AppJsonContext.Default.DownloadProgress);
		string metaJson = BuildMetaJson();
		await viewerWeb!.ExecuteScriptAsync($"initHome({cardsJson}, {catalogJson}, {jobJson}, {metaJson});");
		homePageReady = true;
		await DeliverHomeToastAsync();
	}

	string BuildCardsJson() {
		var cards = new List<HomeCard> {
			new HomeCard("add", "Add Docs", "add", true, "internal", false, null, false)
		};
		foreach (DocEntry entry in DocsRegistry.GetAll()) {
			bool missing = entry.IsArchive
				? !DocsRegistry.HasArchive(entry.ArchiveDir ?? entry.Root)
				: !Directory.Exists(Path.Combine(entry.Root, "mhtml"));
			bool hasUpdate = docUpdates.Any(u => u.DocId.Equals(entry.Id, StringComparison.Ordinal));
			cards.Add(new HomeCard(entry.Id, entry.Name, entry.IsArchive ? "archive" : "folder",
				entry.IsInternal, entry.Source, missing, entry.CatalogId, hasUpdate));
		}
		return JsonSerializer.Serialize(cards, AppJsonContext.Default.ListHomeCard);
	}

	async Task RefreshCardsAsync() {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		try { await viewerWeb.ExecuteScriptAsync($"updateCards({BuildCardsJson()});"); } catch { }
	}

	async Task HomeError(string message) => await HomeToast(message, true);

	async Task HomeToast(string message, bool isError) {
		if (!isHomeVisible || viewerWeb == null) {
			if (isError) Native.ShowMessage(handle, message, "MHTML Viewer");
			return;
		}
		pendingHomeToast = message;
		pendingHomeToastIsError = isError;
		await DeliverHomeToastAsync();
	}

	async Task DeliverHomeToastAsync() {
		if (pendingHomeToast == null || !isHomeVisible || !homePageReady || viewerWeb == null) return;
		string json = JsonSerializer.Serialize(pendingHomeToast, AppJsonContext.Default.String);
		bool isError = pendingHomeToastIsError;
		pendingHomeToast = null;
		try { await viewerWeb.ExecuteScriptAsync($"homeToast({json}, {(isError ? "true" : "false")});"); } catch { }
	}

	/// <summary>Routes homepage messages from ViewerWebMessageReceived.</summary>
	internal async Task HandleHomeMessageAsync(string type, JsonElement msg) {
		switch (type) {
			case "openDoc": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
				DocEntry? doc = DocsRegistry.Find(id);
				if (doc != null) await OpenCollectionAsync(doc);
				break;
			}
			case "addLocal":
				await AddLocalAsync();
				break;
			case "startDownload": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
				await StartDownloadAsync(id);
				break;
			}
			case "cancelDownload":
				downloadCts?.Cancel();
				break;
			case "deleteDoc": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
				bool disk = msg.TryGetProperty("disk", out JsonElement diskElement) && diskElement.GetBoolean();
				await DeleteDocAsync(id, disk);
				break;
			}
			default:
				await HandleUpdateMessageAsync(type, msg);
				break;
		}
	}

	async Task AddLocalAsync() {
		string? folder = FolderPicker.Pick(handle, "Select a docs folder (data archive, or mhtml + assets)");
		if (folder == null) return;
		folder = Path.GetFullPath(folder);

		if (!DocsRegistry.TryDescribeFolder(folder, out bool archive, out string? archiveDir)) {
			await HomeError("The selected folder has no data.7z / data.7z.001 archive and no mhtml subfolder.");
			return;
		}
		if (DocsRegistry.IsDuplicate(folder, archive)) {
			await HomeError("That folder is already in the list.");
			return;
		}

		string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
		if (name.Length == 0) name = folder;
		DocsRegistry.AddUser(new DocEntry {
			Id = "user:" + Guid.NewGuid().ToString("N"),
			Name = name,
			Root = folder,
			ArchiveDir = archiveDir,
			IsArchive = archive,
			Source = "local"
		});
		await RefreshCardsAsync();
	}

	async Task StartDownloadAsync(string catalogId, bool updateMode = false) {
		if (downloadCts != null) {
			await HomeError("A download is already running.");
			return;
		}
		DownloadCatalogEntry? entry = DownloadCatalog.Find(catalogId);
		if (entry == null) return;
		DocEntry? existing = State.Current.Docs.FirstOrDefault(d => string.Equals(d.CatalogId, entry.Id, StringComparison.OrdinalIgnoreCase));
		if (existing != null && !updateMode) {
			await HomeError("\"" + entry.Name + "\" is already in the list.");
			return;
		}

		string collectionRoot = existing?.Root ?? Path.Combine(DocsRegistry.DownloadRoot, entry.Name);
		string? oldArchiveDir = existing?.ArchiveDir;
		using var cts = new CancellationTokenSource();
		downloadCts = cts;
		var progress = new Progress<DownloadProgress>(p => {
			// Tolak laporan dari job lama, atau job yang sudah dibatalkan.
			// Ini membunuh "ghost report" SetStatus("canceled") yang datang setelah downloadDone.
			if (!ReferenceEquals(downloadCts, cts) || cts.IsCancellationRequested) return;
			lastDownloadProgress = p;
			ObserveScriptFault(PushDownloadAsync(p));
		});

		try {
			DocEntry doc = await DocsDownloader.RunAsync(entry, collectionRoot, progress, cts.Token, updateMode);
			downloadCts = null;          // lepas kunci SEBELUM push apa pun ke UI
			lastDownloadProgress = null;
			if (existing != null) {
				existing.Name = entry.Name;
				existing.ArchiveDir = doc.ArchiveDir;
				if (oldArchiveDir != null &&
					!oldArchiveDir.Equals(doc.ArchiveDir, StringComparison.OrdinalIgnoreCase) &&
					IsPathInsideRoot(oldArchiveDir, collectionRoot) && Directory.Exists(oldArchiveDir)) {
					try { Directory.Delete(oldArchiveDir, true); } catch { }
				}
				State.Save(State.Current);
			} else {
				doc.Id = "user:" + Guid.NewGuid().ToString("N");
				DocsRegistry.AddUser(doc);
			}
			RefreshDocsUpdates();
			await PushDownloadDoneAsync(entry.Name, null);
			await RefreshCardsAsync();
			await PushMetaAsync();
		} catch (OperationCanceledException) {
			downloadCts = null;          // lepas kunci dulu, baru kabari UI
			lastDownloadProgress = null;
			await PushDownloadDoneAsync(entry.Name, "canceled");
		} catch (Exception ex) {
			downloadCts = null;
			lastDownloadProgress = null;
			await PushDownloadDoneAsync(entry.Name, ex.Message);
		} finally {
			// Jangan menimpa CTS milik download baru yang mungkin sudah dimulai.
			if (ReferenceEquals(downloadCts, cts)) downloadCts = null;
		}
	}

	async Task PushDownloadAsync(DownloadProgress progress) {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		string json = JsonSerializer.Serialize(progress, AppJsonContext.Default.DownloadProgress);
		await viewerWeb.ExecuteScriptAsync($"updateDownload({json});");
	}

	async Task PushDownloadDoneAsync(string name, string? error) {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		string nameJson = JsonSerializer.Serialize(name, AppJsonContext.Default.String);
		string errorJson = error == null ? "null" : JsonSerializer.Serialize(error, AppJsonContext.Default.String);
		try { await viewerWeb.ExecuteScriptAsync($"downloadDone({nameJson}, {errorJson});"); } catch { }
	}

	async Task DeleteDocAsync(string id, bool deleteFromDisk) {
		DocEntry? doc = State.Current.Docs.FirstOrDefault(d => d.Id.Equals(id, StringComparison.Ordinal));
		if (doc == null) return; // internal cards are never deletable

		DocsRegistry.RemoveUser(id);
		State.Current.LastFiles.Remove(doc.Root.ToLowerInvariant());
		if (activeCollection != null && activeCollection.Id.Equals(id, StringComparison.Ordinal)) {
			ResetCollectionState();
			activeCollection = null;
		}
		State.Save(State.Current);

		string? diskError = null;
		if (deleteFromDisk) {
			if (IsSafeToDeleteFromDisk(doc.Root)) {
				try { DeleteDirectoryRecursive(doc.Root); } catch (Exception ex) { diskError = ex.Message; }
			} else {
				diskError = "the folder contains the application itself";
			}
		}

		await RefreshCardsAsync();
		RefreshDocsUpdates();
		await PushMetaAsync();
		if (diskError != null) {
			await HomeError("Removed from the list, but deleting from disk failed: " + diskError);
		}
	}

	bool IsSafeToDeleteFromDisk(string root) {
		string full = Path.GetFullPath(root);
		if (Path.GetPathRoot(full)!.Equals(full, StringComparison.OrdinalIgnoreCase)) return false; // drive root
		if (full.Equals(homeRoot, StringComparison.OrdinalIgnoreCase)) return false;
		if (full.Equals(Path.Combine(homeRoot, "data"), StringComparison.OrdinalIgnoreCase)) return false;
		if (IsPathInsideRoot(homeRoot, full)) return false; // never delete an ancestor of the app
		return true;
	}

	static void DeleteDirectoryRecursive(string root) {
		foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) {
			File.SetAttributes(file, FileAttributes.Normal);
		}
		Directory.Delete(root, true);
	}

	/// <summary>
	/// The classic startup pipeline (assets, cache, sidebar) scoped to one collection.
	/// </summary>
	async Task OpenCollectionAsync(DocEntry doc) {
		if (isOpeningCollection) return;
		isOpeningCollection = true;
		int version = ++collectionVersion;
		try {
			await viewerWeb!.ExecuteScriptAsync("homeBusy(true);");
			ResetCollectionState();
			activeCollection = doc;
			workspaceRoot = Path.GetFullPath(doc.Root);
			baseRoot = Path.Combine(workspaceRoot, "mhtml");
			State.Current.LastCollection = doc.Id;
			State.Current.LastFile = State.Current.LastFiles.TryGetValue(LastFileKey(), out string? lastFile) ? lastFile : null;
			State.Save(State.Current);

			if (doc.IsArchive) {
				archiveSource = SevenZipDataSource.TryOpenAt(doc.ArchiveDir ?? workspaceRoot, out string? archiveError);
				if (archiveSource == null) {
					await ShowHomeAsync();
					await HomeError(archiveError != null
						? "Failed to open the data archive:\n" + archiveError
						: "No data.7z / data.7z.001 found in \"" + doc.Name + "\".");
					return;
				}
				try { viewerWeb.ClearVirtualHostNameToFolderMapping(LocalMediaHost); } catch { /* not mapped */ }
			} else {
				viewerWeb.SetVirtualHostNameToFolderMapping(LocalMediaHost, workspaceRoot, CoreWebView2HostResourceAccessKind.Allow);
			}

			await ShowTitleLoading(30, "Loading Assets...");
			offlineAssets = LoadOfflineAssets();
			if (version != collectionVersion) return;

			await ShowTitleLoading(60, "Loading Cache...");
			ViewerCacheData viewerCache;
			if (archiveSource != null) {
				// Archive mode: the startup cache ships INSIDE data.7z (assets/viewer-cache.bin).
				if (!TryLoadArchiveCache(out viewerCache)) {
					viewerCache = await BuildArchiveCacheAsync();
				}
			} else {
				string cachePath = Path.Combine(workspaceRoot, "assets", ViewerCacheStore.FileName);
				if (!ViewerCacheStore.TryLoad(cachePath, out viewerCache)) {
					await ShowTitleLoading(50, "Building Link Index...");
					foreach (var kv in ContentLocationIndexBuilder.Build(baseRoot, workspaceRoot)) {
						contentLocationMap.TryAdd(kv.Key, kv.Value);
					}
					await ShowTitleLoading(80, "Building File Tree...");
					List<Node> builtTree = DocumentTreeBuilder.Build(baseRoot, workspaceRoot);
					string builtFirst = DocumentTreeBuilder.FindFirstTreePath(builtTree);
					viewerCache = new ViewerCacheData(
						builtFirst,
						builtTree,
						contentLocationMap.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
					);
					ViewerCacheStore.Save(cachePath, viewerCache);
				}
			}
			if (version != collectionVersion) return;

			ApplyViewerCache(viewerCache);
			if (string.IsNullOrEmpty(firstFilePath)) {
				await ShowHomeAsync();
				await HomeError("No MHTML files found in \"" + doc.Name + "\".");
				return;
			}

			List<Node> tree = viewerCache.Tree;
			NormalizeTreePaths(tree);
			MarkSidecarListNodes(tree);
			viewerTree = tree;
			titleCache.Clear();
			NormalizePersistedState();
			string treeJson = JsonSerializer.Serialize(tree, AppJsonContext.Default.ListNode);
			string firstJson = JsonSerializer.Serialize(firstFilePath, AppJsonContext.Default.String);
			string stateJson = JsonSerializer.Serialize(State.Current, AppJsonContext.Default.AppState);

			isHomeVisible = false;
			ResizeWebView();

			async void OnSidebarReady(object? sender, CoreWebView2NavigationCompletedEventArgs e) {
				navWeb!.NavigationCompleted -= OnSidebarReady;
				if (version != collectionVersion) return;
				await navWeb.ExecuteScriptAsync($"initTree({treeJson}, {firstJson}, {stateJson});");
				await ShowTitleLoading(90, "Almost Ready...");
			}
			navWeb!.NavigationCompleted += OnSidebarReady;
			navWeb.NavigateToString(EmbeddedResourceLoader.LoadText(SidebarRes));
		} catch (Exception ex) {
			await ShowHomeAsync();
			await HomeError("Failed to open \"" + doc.Name + "\":\n" + ex.Message);
		} finally {
			if (version == collectionVersion) isOpeningCollection = false;
		}
	}

	string LastFileKey() => workspaceRoot.ToLowerInvariant();

	void RememberLastFile(string? file) {
		if (activeCollection == null) return;
		if (string.IsNullOrEmpty(file)) State.Current.LastFiles.Remove(LastFileKey());
		else State.Current.LastFiles[LastFileKey()] = file;
	}
}