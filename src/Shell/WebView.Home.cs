using System.Text.Json;
#if WINDOWS
using Microsoft.Web.WebView2.Core;
#endif

/// <summary>Homepage: kartu koleksi, Add Docs, antrean download, hapus. Satu sumber kedua platform.</summary>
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

	sealed class DownloadJob {
		public required DownloadCatalogEntry Entry;
		public required string Root;
		public bool UpdateMode;
		public bool Deleting;
		public CancellationTokenSource? Cts;
		public DownloadProgress? Progress;
		public string State = "queued";
		public string Message = string.Empty;
		public string LastStatus = string.Empty;
	}
	readonly Dictionary<string, DownloadJob> downloadJobs = new(StringComparer.OrdinalIgnoreCase);
	readonly List<string> downloadQueue = new();
	string? activeDownloadId;

	bool HomeReady => isHomeVisible && homePageReady && viewerWeb != null;
	Task PushHomeScriptAsync(Func<string> script) =>
		HomeReady ? ExecuteScriptSafeAsync(viewerWeb, script()) : Task.CompletedTask;

	Task RefreshCardsAsync() => PushHomeScriptAsync(() => $"updateCards({BuildCardsJson()});");

	Task PushJobsAsync() => PushHomeScriptAsync(() => $"updateJobs({BuildJobsJson()});");

	Task PushMetaAsync() => PushHomeScriptAsync(() => $"updateMeta({BuildMetaJson()}, {JsBool(UpdateReady)});");

	Task PushCatalogAsync() => PushHomeScriptAsync(() =>
		$"updateCatalog({JsonSerializer.Serialize(DownloadCatalog.BuildGroups(), AppJsonContext.Default.ListCatalogGroup)});");

	public async Task ShowHomeAsync() {
		if (homeRoot.Length == 0) return;
		collectionVersion++;
		isOpeningCollection = false;
		isHomeVisible = true;
		homePageReady = false;
		activeCollection = null;
		pendingSidebarInit = null;
		ResetCollectionState();
		workspaceRoot = homeRoot;
		baseRoot = Path.Combine(workspaceRoot, "mhtml");
#if WINDOWS
		try { viewerWeb!.ClearVirtualHostNameToFolderMapping(LocalMediaHost); } catch { }
#endif
		ApplyWebViewLayout(0, 0);
		await SetTitle(AppTitle, false);
		await SetIcon(AppIconUri);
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
		navigationHistory.Clear();
		navigationIndex = -1;
		isTitleInit = false;
		isTitleUpdated = false;
		isLoading = false;
	}

	async Task OnHomeNavigatedAsync() {
		VerifyPendingUpdate();
		InstallLocation.RememberCurrentLocation();
		ScanIncompleteDownloads();
		RefreshDocsUpdates();
		string cardsJson = BuildCardsJson();
		string groupsJson = JsonSerializer.Serialize(DownloadCatalog.BuildGroups(), AppJsonContext.Default.ListCatalogGroup);
		string jobsJson = BuildJobsJson();
		string metaJson = BuildMetaJson();
		await viewerWeb!.ExecuteScriptAsync($"initHome({cardsJson}, {groupsJson}, {jobsJson}, {metaJson});");
		homePageReady = true;
		await DeliverHomeToastAsync();
		await PushJobsAsync();
		await PushMetaAsync();
	}

	string BuildCardsJson() {
		var cards = new List<HomeCard> {
			new HomeCard("add", "Add Docs", "add", true, "internal", false, null, false, null, null, null)
		};
		foreach (DocEntry entry in DocsRegistry.GetAll()) {
			bool missing = entry.IsArchive
				? !DocsRegistry.HasArchive(entry.ArchiveDir ?? entry.Root)
				: !Directory.Exists(Path.Combine(entry.Root, "mhtml"));
			bool hasUpdate = docUpdates.Any(u => u.DocId.Equals(entry.Id, StringComparison.Ordinal));
			string? groupId = null, icon = null;
			if (entry.CatalogId != null) {
				var r = DownloadCatalog.ResolveTag(entry.CatalogId);
				groupId = r?.GroupId;
				if (groupId != null) icon = DownloadCatalog.ReadGroupIconDataUri(groupId);
			}
			cards.Add(new HomeCard(entry.Id, entry.Name, entry.IsArchive ? "archive" : "folder",
				entry.IsInternal, entry.Source, missing, entry.CatalogId, hasUpdate,
				string.IsNullOrEmpty(entry.Version) ? null : entry.Version, icon, groupId));
		}
		return JsonSerializer.Serialize(cards, AppJsonContext.Default.ListHomeCard);
	}

	async Task HomeError(string message) => await HomeToast(message, true);

	async Task HomeToast(string message, bool isError) {
		if (!isHomeVisible || viewerWeb == null) {
			if (isError) Native.ShowMessage(Handle, message, "MHTML Viewer");
			return;
		}
		pendingHomeToast = message;
		pendingHomeToastIsError = isError;
		await DeliverHomeToastAsync();
	}

	async Task DeliverHomeToastAsync() {
		if (pendingHomeToast == null || !HomeReady) return;
		string json = JsonSerializer.Serialize(pendingHomeToast, AppJsonContext.Default.String);
		bool isError = pendingHomeToastIsError;
		pendingHomeToast = null;
		await PushHomeScriptAsync(() => $"homeToast({json}, {JsBool(isError)});");
	}

	internal async Task HandleHomeMessageAsync(string type, JsonElement msg) {
		switch (type) {
			case "openDoc": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
				DocEntry? doc = DocsRegistry.Find(id);
				if (doc != null) await OpenCollectionAsync(doc);
				break;
			}
			case "addLocal": await AddLocalAsync(); break;
			case "startDownload": await StartDownloadAsync(msg.GetProperty("id").GetString() ?? ""); break;
			case "pauseDownload":
				if (downloadJobs.TryGetValue(msg.GetProperty("id").GetString() ?? "", out DownloadJob? job)) job.Cts?.Cancel();
				break;
			case "resumeDownload": await ResumeDownloadAsync(msg.GetProperty("id").GetString() ?? ""); break;
			case "deleteDownload": await DeleteDownloadJobAsync(msg.GetProperty("id").GetString() ?? ""); break;
			case "deleteDoc": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
				bool disk = msg.TryGetProperty("disk", out JsonElement diskElement) && diskElement.GetBoolean();
				await DeleteDocAsync(id, disk);
				break;
			}
			default: await HandleUpdateMessageAsync(type, msg); break;
		}
	}

	async Task AddLocalAsync() {
#if WINDOWS
		string? folder = FolderPicker.Pick(Handle, "Select a docs folder (data archive, or mhtml + assets)");
#elif ANDROID
		string? folder = await FolderPicker.PickAsync(Native.Activity, "Select a docs folder (data archive, or mhtml + assets)");
#endif
		if (folder == null) return;
		folder = Path.GetFullPath(folder);
		if (!DocsRegistry.TryDescribeFolder(folder, out bool archive, out string? archiveDir)) {
			await HomeError("The selected folder has no data.7z / data.7z.001 archive and no mhtml subfolder.");
			return;
		}
		if (DocsRegistry.IsDuplicate(folder, archive)) { await HomeError("That folder is already in the list."); return; }
		string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
		if (name.Length == 0) name = folder;
		DocsRegistry.AddUser(new DocEntry {
			Id = "user:" + Guid.NewGuid().ToString("N"),
			Name = name, Root = folder, ArchiveDir = archiveDir, IsArchive = archive, Source = "local"
		});
		await RefreshCardsAsync();
	}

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
		if (registered != null && !updateMode) { await HomeError("\"" + entry.Name + " " + entry.Version + "\" is already in the list."); return; }
		downloadJobs[entry.Id] = new DownloadJob {
			Entry = entry,
			Root = registered?.Root ?? DocsRegistry.DownloadVersionDir(entry.GroupId, entry.Version),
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
			if (!downloadJobs.TryGetValue(activeDownloadId, out DownloadJob? active) || active.Cts == null) activeDownloadId = null;
			else return;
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
#if ANDROID
		DownloadService.Begin(Native.Activity);
#endif
		var progress = new Progress<DownloadProgress>(p => {
			if (!ReferenceEquals(job.Cts, cts) || cts.IsCancellationRequested) return;
			job.Progress = p;
#if ANDROID
			DownloadService.PublishDocs(job.Entry.Name, p);
#endif
			if (p.Status != job.LastStatus) {
				if (p.Status == "maintenance")
					ObserveScriptFault(HomeToast("\"" + job.Entry.Name + "\" is under maintenance. It resumes automatically when maintenance ends.", false));
				else if (job.LastStatus == "maintenance" && p.Status == "downloading")
					ObserveScriptFault(HomeToast("Maintenance ended - \"" + job.Entry.Name + "\" resumes.", false));
				job.LastStatus = p.Status;
			}
			ObserveScriptFault(PushJobsAsync());
		});
		await PushJobsAsync();

		DocEntry? doc = null;
		string? error = null;
		try {
			doc = await Task.Run(() => DocsDownloader.RunAsync(job.Entry, job.Root, progress, cts.Token, job.UpdateMode));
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
#if ANDROID
			DownloadService.ShowResult(job.Entry.Name, job.UpdateMode ? "Update complete." : "Download complete.");
#endif
			await RefreshCardsAsync();
			await PushMetaAsync();
		} else {
			job.State = "paused";
			job.Message = error == "paused" ? "Paused. Partial files are kept for resume." : error ?? "Download failed.";
			if (job.Progress != null) job.Progress = job.Progress with { Status = "paused", Speed = 0, Message = job.Message };
			await PushDownloadDoneAsync(job.Entry.Name, error, job.Entry.Id, job.UpdateMode);
		}
		await PushJobsAsync();
		await PumpDownloadQueueAsync();
#if ANDROID
		SyncDownloadService();
#endif
	}

	async Task DeleteDownloadJobAsync(string catalogId) {
		if (!downloadJobs.TryGetValue(catalogId, out DownloadJob? job)) return;
		downloadQueue.Remove(catalogId);
		downloadJobs.Remove(catalogId);
		if (job.Cts != null) { job.Deleting = true; job.Cts.Cancel(); }
		else DeleteJobFolder(job.Root, job.UpdateMode);
		await PushJobsAsync();
		await PumpDownloadQueueAsync();
	}

	/// <summary>State privat ikut terhapus saat uninstall; arsip lengkap di shared storage
	/// didaftarkan ulang dari data.json-nya supaya card-nya muncul lagi (tanpa katalog/network).
	/// Daftarkan ulang download selesai dari layout baru download/&lt;grup&gt;/&lt;versi&gt;/.</summary>
	void ReRegisterCompletedDownloads() {
		string root = DocsRegistry.DownloadRoot;
		if (!Directory.Exists(root)) return;
		foreach (string groupDir in Directory.EnumerateDirectories(root)) {
			foreach (string dir in Directory.EnumerateDirectories(groupDir)) {
				DocsManifest? manifest = DocsManifestStore.Load(dir);
				if (manifest is not { Complete: true, Parts.Count: > 0 }) continue;
				if (!manifest.Parts.All(p => File.Exists(Path.Combine(dir, p.Name)))) continue;
				string full = Path.GetFullPath(dir);
				if (State.Current.Docs.Any(d =>
					Path.GetFullPath(d.Root).Equals(full, StringComparison.OrdinalIgnoreCase) ||
					(!string.IsNullOrEmpty(manifest.CatalogId) &&
					 string.Equals(d.CatalogId, manifest.CatalogId, StringComparison.OrdinalIgnoreCase)))) continue;
				var r = DownloadCatalog.ResolveTag(manifest.CatalogId);
				DocsRegistry.AddUser(new DocEntry {
					Id = "user:" + Guid.NewGuid().ToString("N"),
					Name = manifest.Name, Root = full, ArchiveDir = full,
					IsArchive = true, Source = "download", CatalogId = manifest.CatalogId,
					Version = r?.Version ?? string.Empty
				});
			}
		}
	}

	void DeleteJobFolder(string root, bool partialsOnly) {
		try {
			string full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
			string dlRoot = Path.GetFullPath(DocsRegistry.DownloadRoot).TrimEnd(Path.DirectorySeparatorChar);
			if (!IsPathInsideRoot(full, dlRoot) || full.Equals(dlRoot, StringComparison.OrdinalIgnoreCase)) return;
			if (!Directory.Exists(full)) return;
			if (partialsOnly) { foreach (string f in Directory.EnumerateFiles(full, "*.partial")) File.Delete(f); }
			else DeleteDirectoryRecursive(full);
		} catch (Exception ex) {
			ObserveScriptFault(HomeError("Failed to delete download files: " + ex.Message));
		}
	}

	void ScanIncompleteDownloads() {
		ReRegisterCompletedDownloads();
		string root = DocsRegistry.DownloadRoot;
		if (!Directory.Exists(root)) return;
		foreach (DownloadCatalogEntry entry in DownloadCatalog.Entries) {
			if (downloadJobs.ContainsKey(entry.Id)) continue;
			if (State.Current.Docs.Any(d => string.Equals(d.CatalogId, entry.Id, StringComparison.OrdinalIgnoreCase))) continue;
			string dir = DocsRegistry.DownloadVersionDir(entry.GroupId, entry.Version);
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
				done += d; total += p.Size > 0 ? p.Size : d;
				parts.Add(new DownloadPartProgress(name, p.Size, d, File.Exists(final) ? "done" : "pending"));
			}
			downloadJobs[entry.Id] = new DownloadJob {
				Entry = entry, Root = dir, State = "paused",
				Message = "Not finished yet. Resume to continue.",
				Progress = new DownloadProgress(entry.Id, entry.Name, total, done, 0, "paused", "Not finished yet. Resume to continue.", parts)
			};
		}
	}

	/// <summary>Katalog baru dari GitHub: job yang ada ikut memakai entry terbaru (size/hash baru).</summary>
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
			list.Add(new DownloadJobInfo(job.Entry.Id, job.Entry.Name, job.State, pos + 1, job.Message, job.Progress,
				job.Entry.GroupId, job.Entry.Version));
		}
		return JsonSerializer.Serialize(list, AppJsonContext.Default.ListDownloadJobInfo);
	}

	Task PushDownloadDoneAsync(string name, string? error, string catalogId, bool updateMode) {
		string nameJson = JsonSerializer.Serialize(name, AppJsonContext.Default.String);
		string errorJson = error == null ? "null" : JsonSerializer.Serialize(error, AppJsonContext.Default.String);
		string idJson = JsonSerializer.Serialize(catalogId, AppJsonContext.Default.String);
		return PushHomeScriptAsync(() => $"downloadDone({nameJson}, {errorJson}, {idJson}, {JsBool(updateMode)});");
	}

	async Task DeleteDocAsync(string id, bool deleteFromDisk) {
		DocEntry? doc = State.Current.Docs.FirstOrDefault(d => d.Id.Equals(id, StringComparison.Ordinal));
		if (doc == null) return;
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
			} else diskError = "the folder contains the application itself";
		}
		await RefreshCardsAsync();
		RefreshDocsUpdates();
		await PushMetaAsync();
		if (diskError != null) await HomeError("Removed from the list, but deleting from disk failed: " + diskError);
	}

	bool IsSafeToDeleteFromDisk(string root) {
		string full = Path.GetFullPath(root);
		if (Path.GetPathRoot(full)!.Equals(full, StringComparison.OrdinalIgnoreCase)) return false;
		if (full.Equals(homeRoot, StringComparison.OrdinalIgnoreCase)) return false;
		if (full.Equals(Path.Combine(homeRoot, "data"), StringComparison.OrdinalIgnoreCase)) return false;
		if (IsPathInsideRoot(homeRoot, full)) return false;
		return true;
	}

	static void DeleteDirectoryRecursive(string root) {
		foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
			File.SetAttributes(file, FileAttributes.Normal);
		Directory.Delete(root, true);
	}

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
			await SetIcon(CollectionIconUri(doc));

			if (doc.IsArchive) {
				var opened = await Task.Run(() => {
					var src = SevenZipDataSource.TryOpenAt(doc.ArchiveDir ?? workspaceRoot, out string? err);
					return (Src: src, Error: err);
				});
				archiveSource = opened.Src;
				string? archiveError = opened.Error;
				if (archiveSource == null) {
					await ShowHomeAsync();
					await HomeError(archiveError != null
						? "Failed to open the data archive:\n" + archiveError
						: "No data.7z / data.7z.001 found in \"" + doc.Name + "\".");
					return;
				}
#if WINDOWS
				try { viewerWeb.ClearVirtualHostNameToFolderMapping(LocalMediaHost); } catch { }
#endif
			} else {
#if WINDOWS
				viewerWeb.SetVirtualHostNameToFolderMapping(LocalMediaHost, workspaceRoot, CoreWebView2HostResourceAccessKind.Allow);
#endif
				// Android: media.local selalu dilayani InterceptRequest, tidak perlu mapping.
			}

			await ShowTitleLoading(30, "Loading Assets...");
			offlineAssets = LoadOfflineAssets();
			if (version != collectionVersion) return;

			await ShowTitleLoading(60, "Loading Cache...");
			ViewerCacheData viewerCache;
			if (archiveSource != null) {
				if (!TryLoadArchiveCache(out viewerCache)) viewerCache = await BuildArchiveCacheAsync();
			} else {
				string cachePath = Path.Combine(workspaceRoot, "assets", ViewerCacheStore.FileName);
				if (!ViewerCacheStore.TryLoad(cachePath, out viewerCache)) {
					await ShowTitleLoading(70, "Building Link Index...");
					await Task.Run(() => {
						foreach (var kv in ContentLocationIndexBuilder.Build(baseRoot, workspaceRoot)) contentLocationMap.TryAdd(kv.Key, kv.Value);
					});
					await ShowTitleLoading(80, "Building File Tree...");
					List<Node> builtTree = await Task.Run(() => DocumentTreeBuilder.Build(baseRoot, workspaceRoot));
					string builtFirst = DocumentTreeBuilder.FindFirstTreePath(builtTree);
					viewerCache = new ViewerCacheData(builtFirst, builtTree,
						contentLocationMap.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase));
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

			// Kedua platform: handler "nav page finished" (partial platform) menjalankan callback ini sekali.
			pendingSidebarInit = async () => {
				if (version != collectionVersion) return;
				await navWeb!.ExecuteScriptAsync($"initTree({treeJson}, {firstJson}, {stateJson});");
				await ShowTitleLoading(90, "Almost Ready...");
			};
			navWeb!.NavigateToString(EmbeddedResourceLoader.LoadText(SidebarRes));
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