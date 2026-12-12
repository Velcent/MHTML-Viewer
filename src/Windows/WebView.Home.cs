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
	DocEntry? activeCollection;sealed class DownloadJob {
		public required DownloadCatalogEntry Entry;
		public required string Root;
		public bool UpdateMode;
		public bool Deleting;
		public CancellationTokenSource? Cts;        // non-null hanya saat aktif berjalan
		public DownloadProgress? Progress;
		public string State = "queued";             // queued | downloading | paused
		public string Message = string.Empty;
		public string LastStatus = string.Empty; 
	}
	readonly Dictionary<string, DownloadJob> downloadJobs = new(StringComparer.OrdinalIgnoreCase);
	readonly List<string> downloadQueue = new();    // FIFO catalog id
	string? activeDownloadId;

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
		VerifyPendingUpdate();
		InstallLocation.RememberCurrentLocation();
		RefreshDocsUpdates();
		ScanIncompleteDownloads();
		string cardsJson = BuildCardsJson();
		string catalogJson = JsonSerializer.Serialize(DownloadCatalog.Entries, AppJsonContext.Default.ListDownloadCatalogEntry);
		string jobsJson = BuildJobsJson();
		string metaJson = BuildMetaJson();
		await viewerWeb!.ExecuteScriptAsync($"initHome({cardsJson}, {catalogJson}, {jobsJson}, {metaJson});");
		homePageReady = true;
		await DeliverHomeToastAsync();
		await PushJobsAsync();
		await PushMetaAsync();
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
			case "pauseDownload": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
				if (downloadJobs.TryGetValue(id, out DownloadJob? job)) job.Cts?.Cancel();
				break;
			}
			case "resumeDownload": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
				await ResumeDownloadAsync(id);
				break;
			}
			case "deleteDownload": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
				await DeleteDownloadJobAsync(id);
				break;
			}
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

	/// <summary>Request download: jalan langsung kalau idle, kalau tidak masuk antrean.
	/// Request pada job paused = resume.</summary>
	async Task StartDownloadAsync(string catalogId, bool updateMode = false) {
		DownloadCatalogEntry? entry = DownloadCatalog.Find(catalogId);
		if (entry == null) return;
		if (downloadJobs.TryGetValue(entry.Id, out DownloadJob? existing)) {
			if (existing.State == "paused") {
				existing.State = "queued";
				existing.Message = string.Empty;
				if (!downloadQueue.Contains(existing.Entry.Id)) downloadQueue.Add(existing.Entry.Id);
				await PushJobsAsync();
			}
			await PumpDownloadQueueAsync();
			return;
		}
		DocEntry? registered = State.Current.Docs.FirstOrDefault(d => string.Equals(d.CatalogId, entry.Id, StringComparison.OrdinalIgnoreCase));
		if (registered != null && !updateMode) {
			await HomeError("\"" + entry.Name + "\" is already in the list.");
			return;
		}
		downloadJobs[entry.Id] = new DownloadJob {
			Entry = entry,
			Root = registered?.Root ?? Path.Combine(DocsRegistry.DownloadRoot, entry.Name),
			UpdateMode = updateMode
		};
		downloadQueue.Add(entry.Id);
		await PushJobsAsync();
		await PumpDownloadQueueAsync();
	}

	async Task ResumeDownloadAsync(string catalogId) {
		if (!downloadJobs.TryGetValue(catalogId, out DownloadJob? job) || job.State != "paused") return;
		job.State = "queued";
		job.Message = string.Empty;
		if (!downloadQueue.Contains(catalogId)) downloadQueue.Add(catalogId);
		await PushJobsAsync();
		await PumpDownloadQueueAsync();
	}

	async Task PumpDownloadQueueAsync() {
		if (activeDownloadId != null) {
			// Self-heal: kalau job "aktif" sudah tidak benar-benar berjalan, lepas kuncinya.
			if (!downloadJobs.TryGetValue(activeDownloadId, out DownloadJob? active) || active.Cts == null)
				activeDownloadId = null;
			else
				return;
		}
		while (downloadQueue.Count > 0) {
			string id = downloadQueue[0];
			downloadQueue.RemoveAt(0);
			if (!downloadJobs.TryGetValue(id, out DownloadJob? job)) continue;
			activeDownloadId = id;
			ObserveScriptFault(RunDownloadJobAsync(job));
			return;
		}
		await PushJobsAsync();
	}

	async Task RunDownloadJobAsync(DownloadJob job) {
		using var cts = new CancellationTokenSource();
		job.Cts = cts;
		job.State = "downloading";
		job.Message = string.Empty;
		job.LastStatus = string.Empty;
		var progress = new Progress<DownloadProgress>(p => {
			if (!ReferenceEquals(job.Cts, cts) || cts.IsCancellationRequested) return;
			job.Progress = p;
			if (p.Status != job.LastStatus) {
				if (p.Status == "maintenance")
					ObserveScriptFault(HomeToast("\"" + job.Entry.Name + "\" is under maintenance on GitHub. Download pending - it resumes automatically when the update completes.", false));
				else if (job.LastStatus == "maintenance" && p.Status == "downloading")
					ObserveScriptFault(HomeToast("GitHub update complete - \"" + job.Entry.Name + "\" resumes with the new files.", false));
				job.LastStatus = p.Status;
			}
			ObserveScriptFault(PushJobsAsync());
		});
		await PushJobsAsync();

		DocEntry? doc = null;
		string? error = null;
		try {
			doc = await DocsDownloader.RunAsync(job.Entry, job.Root, progress, cts.Token, job.UpdateMode);
		} catch (OperationCanceledException) {
			error = "paused";
		} catch (Exception ex) {
			error = ex.Message;
		} finally {
			job.Cts = null;
			if (activeDownloadId == job.Entry.Id) activeDownloadId = null;
		}

		if (job.Deleting) {
			DeleteJobFolder(job.Root, job.UpdateMode);
		} else if (doc != null) {
			DocEntry? existing = State.Current.Docs.FirstOrDefault(d => string.Equals(d.CatalogId, job.Entry.Id, StringComparison.OrdinalIgnoreCase));
			if (existing != null) {
				string? oldArchiveDir = existing.ArchiveDir;
				existing.Name = job.Entry.Name;
				existing.ArchiveDir = doc.ArchiveDir;
				if (oldArchiveDir != null && !oldArchiveDir.Equals(doc.ArchiveDir, StringComparison.OrdinalIgnoreCase) &&
					IsPathInsideRoot(oldArchiveDir, job.Root) && Directory.Exists(oldArchiveDir)) {
					try { Directory.Delete(oldArchiveDir, true); } catch { }
				}
				State.Save(State.Current);
			} else {
				doc.Id = "user:" + Guid.NewGuid().ToString("N");
				DocsRegistry.AddUser(doc);
			}
			downloadJobs.Remove(job.Entry.Id);
			RefreshDocsUpdates();
			await PushJobsAsync();
			await PushDownloadDoneAsync(job.Entry.Name, null, job.Entry.Id, job.UpdateMode);
			await RefreshCardsAsync();
			await PushMetaAsync();
		} else {
			job.State = "paused";
			job.Message = error == "paused" ? "Paused. Partial files are kept for resume." : error ?? "Download failed.";
			if (job.Progress != null) job.Progress = job.Progress with { Status = "paused", Speed = 0, Message = job.Message };
			await PushDownloadDoneAsync(job.Entry.Name, error, job.Entry.Id, job.UpdateMode);
		}
		await PushJobsAsync();
		await PumpDownloadQueueAsync(); // pause/error/selesai -> antrean berikutnya otomatis jalan
	}

	async Task DeleteDownloadJobAsync(string catalogId) {
		if (!downloadJobs.TryGetValue(catalogId, out DownloadJob? job)) return;
		downloadQueue.Remove(catalogId);
		downloadJobs.Remove(catalogId);
		if (job.Cts != null) {
			job.Deleting = true;
			job.Cts.Cancel(); // folder dihapus setelah job benar-benar berhenti
		} else {
			DeleteJobFolder(job.Root, job.UpdateMode);
		}
		await PushJobsAsync();
		await PumpDownloadQueueAsync();
	}

	void DeleteJobFolder(string root, bool partialsOnly) {
		try {
			string full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
			string dlRoot = Path.GetFullPath(DocsRegistry.DownloadRoot).TrimEnd(Path.DirectorySeparatorChar);
			string parent = Path.GetFullPath(Path.GetDirectoryName(full) ?? string.Empty);
			// Hanya folder job tepat satu level di bawah download root yang boleh disentuh.
			if (!parent.Equals(dlRoot, StringComparison.OrdinalIgnoreCase)) return;
			if (!Directory.Exists(full)) return;
			if (partialsOnly) {
				// job update milik koleksi terdaftar: hapus partial saja, file final tetap
				foreach (string f in Directory.EnumerateFiles(full, "*.partial")) File.Delete(f);
			} else {
				DeleteDirectoryRecursive(full);
			}
		} catch (Exception ex) {
			ObserveScriptFault(HomeError("Failed to delete download files: " + ex.Message));
		}
	}

	/// <summary>Folder download yang belum lengkap (partial/tanpa manifest) dijadikan card paused.</summary>
	void ScanIncompleteDownloads() {
		string root = DocsRegistry.DownloadRoot;
		if (!Directory.Exists(root)) return;
		foreach (DownloadCatalogEntry entry in DownloadCatalog.Entries) {
			if (downloadJobs.ContainsKey(entry.Id)) continue;
			if (State.Current.Docs.Any(d => string.Equals(d.CatalogId, entry.Id, StringComparison.OrdinalIgnoreCase))) continue;
			string dir = Path.Combine(root, entry.Name);
			if (!Directory.Exists(dir)) continue;
			bool complete = DocsManifestStore.Load(dir) is { Complete: true } &&
				entry.Parts.All(p => File.Exists(Path.Combine(dir, p.Url.Split('/').Last())));
			if (complete) continue;
			long done = 0, total = 0;
			var parts = new List<DownloadPartProgress>();
			foreach (DownloadPart p in entry.Parts) {
				string name = p.Url.Split('/').Last();
				string final = Path.Combine(dir, name);
				long d = File.Exists(final) ? new FileInfo(final).Length
					: File.Exists(final + ".partial") ? new FileInfo(final + ".partial").Length : 0;
				done += d;
				total += p.Size > 0 ? p.Size : d;
				parts.Add(new DownloadPartProgress(name, p.Size, d, File.Exists(final) ? "done" : "pending"));
			}
			downloadJobs[entry.Id] = new DownloadJob {
				Entry = entry, Root = dir, State = "paused",
				Message = "Not finished yet. Resume to continue.",
				Progress = new DownloadProgress(entry.Id, entry.Name, total, done, 0, "paused", "Not finished yet. Resume to continue.", parts)
			};
		}
	}

	/// <summary>Katalog baru dari GitHub: job yang ada ikut memakai entry terbaru (size/hash baru).
	/// Job yang sedang berjalan mengambil entry baru saat Pause lalu Resume.</summary>
	void RebindDownloadJobEntries() {
		foreach (DownloadJob job in downloadJobs.Values) {
			DownloadCatalogEntry? fresh = DownloadCatalog.Find(job.Entry.Id);
			if (fresh != null) job.Entry = fresh;
		}
	}

	string BuildJobsJson() {
		var list = new List<DownloadJobInfo>();
		foreach (DownloadJob job in downloadJobs.Values) {
			int pos = downloadQueue.IndexOf(job.Entry.Id);
			list.Add(new DownloadJobInfo(job.Entry.Id, job.Entry.Name, job.State, pos + 1, job.Message, job.Progress));
		}
		return JsonSerializer.Serialize(list, AppJsonContext.Default.ListDownloadJobInfo);
	}

	async Task PushJobsAsync() {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		try { await viewerWeb.ExecuteScriptAsync($"updateJobs({BuildJobsJson()});"); } catch { }
	}

	async Task PushDownloadDoneAsync(string name, string? error, string catalogId, bool updateMode) {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		string nameJson = JsonSerializer.Serialize(name, AppJsonContext.Default.String);
		string errorJson = error == null ? "null" : JsonSerializer.Serialize(error, AppJsonContext.Default.String);
		string idJson = JsonSerializer.Serialize(catalogId, AppJsonContext.Default.String);
		string updateJson = updateMode ? "true" : "false";
		try { await viewerWeb.ExecuteScriptAsync($"downloadDone({nameJson}, {errorJson}, {idJson}, {updateJson});"); } catch { }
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