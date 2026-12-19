/// <summary>Hasil resolve resource netral-platform: stream langsung, atau path entri arsip.</summary>
internal sealed record ResourcePayload(string ContentType, Stream? Data, string? ArchivePath);

/// <summary>
/// Workspace berbasis arsip + resolver resource. Glue penyajian response (deferral WebView2 vs
/// WebResourceResponse Android) ada di partial platform; logika resolve SATU di sini.
/// </summary>
internal sealed partial class WebView {
	SevenZipDataSource? archiveSource;

	bool WorkspaceFileExists(string fullPath) {
		return archiveSource != null
			? archiveSource.Contains(ToWorkspacePath(fullPath))
			: File.Exists(fullPath);
	}

	Dictionary<string, OfflineAsset> LoadOfflineAssets() {
		if (archiveSource != null) {
			foreach (string candidate in new[] { "assets/mhtml-uuid.tsv", "mhtml/mhtml-uuid.tsv" }) {
				if (archiveSource.Contains(candidate)) {
					using var stream = new MemoryStream(archiveSource.ReadAllBytes(candidate), writable: false);
					return OfflineAssetIndex.Load(stream, workspaceRoot);
				}
			}
			return new Dictionary<string, OfflineAsset>(StringComparer.Ordinal);
		}
		return OfflineAssetIndex.Load(Path.Combine(workspaceRoot, "assets", "mhtml-uuid.tsv"), workspaceRoot);
	}

	bool TryLoadArchiveCache(out ViewerCacheData cache) {
		cache = default!;
		if (archiveSource == null) return false;
		const string archiveCachePath = "assets/viewer-cache.bin";
		if (!archiveSource.Contains(archiveCachePath)) return false;
		try {
			using var stream = new MemoryStream(archiveSource.ReadAllBytes(archiveCachePath), writable: false);
			if (!ViewerCacheStore.TryLoad(stream, out cache)) return false;
			if (!string.IsNullOrWhiteSpace(cache.FirstFile) && !archiveSource.Contains(cache.FirstFile)) {
				cache = default!;
				return false;
			}
			return true;
		} catch { cache = default!; return false; }
	}

	async Task<ViewerCacheData> BuildArchiveCacheAsync() {
		await ShowTitleLoading(62, "Scanning Archive (first run)...");
		var progress = new Progress<int>(percent => {
			_ = ShowTitleLoading(62 + percent * 24 / 100, $"Scanning Archive... {percent}%");
		});
		Dictionary<string, string> prefixes = await Task.Run(() => archiveSource!.ScanSnapshotHeaders(progress));
		await ShowTitleLoading(87, "Building Link Index...");
		List<string> files = await Task.Run(() => EnumerateWorkspaceDocuments().ToList());
		Dictionary<string, string> links = await Task.Run(() =>
			ContentLocationIndexBuilder.BuildFromFiles(files, workspaceRoot, file => ReadSnapshotPrefix(file, prefixes)));
		foreach (var kv in links) contentLocationMap.TryAdd(kv.Key, kv.Value);
		await ShowTitleLoading(93, "Building File Tree...");
		List<Node> tree = await Task.Run(() => DocumentTreeBuilder.BuildFromFiles(files, baseRoot, workspaceRoot));
		string first = DocumentTreeBuilder.FindFirstTreePath(tree);
		return new ViewerCacheData(first, tree,
			contentLocationMap.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase));
	}

	IEnumerable<string> EnumerateWorkspaceDocuments() {
		if (archiveSource == null) yield break;
		foreach (string relative in archiveSource.EnumerateFiles()) {
			if (!IsDocumentFile(relative)) continue;
			if (!relative.StartsWith("mhtml/", StringComparison.OrdinalIgnoreCase)) continue;
			yield return Path.GetFullPath(Path.Combine(workspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
		}
	}

	string? ReadSnapshotPrefix(string file, Dictionary<string, string> archivePrefixes) =>
		archivePrefixes.TryGetValue(ToWorkspacePath(file), out string? prefix) ? prefix : null;

	bool TryResolveSiblingPath(string url, out string file, out string fragment) {
		file = string.Empty;
		fragment = string.Empty;
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		if (!uri.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase)) return false;
		const string prefix = "/document/";
		string path = uri.AbsolutePath;
		if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
		int slash = path.IndexOf('/', prefix.Length);
		if (slash < 0) return false;
		string rest = Uri.UnescapeDataString(path[(slash + 1)..]);
		if (rest.Length == 0 || rest.Equals("index.html", StringComparison.OrdinalIgnoreCase)) return false;
		fragment = uri.Fragment.Length > 1 ? uri.Fragment[1..] : string.Empty;
		string dir = string.Empty;
		if (currentFilePath.Length > 0) {
			dir = (Path.GetDirectoryName(currentFilePath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty)
				.Replace(Path.DirectorySeparatorChar, '/');
		}
		string candidate = dir.Length > 0 ? dir + "/" + rest : rest;
		if (!TryResolveWorkspacePath(candidate, out string fullPath)) return false;
		if (!WorkspaceFileExists(fullPath)) return false;
		file = ToWorkspacePath(fullPath);
		return true;
	}

	// ===== Resolver netral: dipakai event WebView2 (Windows) & InterceptRequest (Android) =====

	public bool TryResolveResource(string url, out ResourcePayload payload) {
		payload = default!;
		if (IsLocalMediaUrl(url)) return TryResolveMedia(url, out payload);
		var document = currentDocument;
		if (document == null) return false;
		if (!TryResolveDocumentResource(url, document, out var resource)) return false;

		if (resource.FilePath != null) {
			if (archiveSource != null) {
				if (!archiveSource.Contains(resource.FilePath)) return false;
				payload = new ResourcePayload(resource.ContentType, null, resource.FilePath);
				return true;
			}
			if (!TryResolveWorkspacePath(resource.FilePath, out string filePath) || !File.Exists(filePath)) return false;
#if ANDROID
			if (resource.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) {
				payload = new ResourcePayload(resource.ContentType,
					new MemoryStream(WebMessageBridge.InjectShimBytes(File.ReadAllBytes(filePath))), null);
				return true;
			}
#endif
			payload = new ResourcePayload(resource.ContentType,
				new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan), null);
			return true;
		}

		byte[] bytes = resource.Bytes!;
#if ANDROID
		if (resource.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
			bytes = WebMessageBridge.InjectShimBytes(bytes);
#endif
		payload = new ResourcePayload(resource.ContentType, new MemoryStream(bytes, writable: false), null);
		return true;
	}

	bool TryResolveMedia(string url, out ResourcePayload payload) {
		payload = default!;
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		string relativePath = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar);
		if (!TryResolveWorkspacePath(relativePath, out string fullPath)) return false;
		string relative = ToWorkspacePath(fullPath);
		if (archiveSource != null) {
			if (!archiveSource.Contains(relative)) return false;
			payload = new ResourcePayload(GetMime(fullPath), null, relative);
			return true;
		}
#if ANDROID
		if (!File.Exists(fullPath)) return false;
		payload = new ResourcePayload(GetMime(fullPath),
			new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan), null);
		return true;
#elif WINDOWS
		return false; // Windows loose mode: dilayani folder mapping media.local
#endif
	}

	bool TryResolveDocumentResource(string requestUrl, LoadedDocument document, out ResourceEntry resource) {
		resource = default!;
		int fragmentIndex = requestUrl.IndexOf('#');
		if (fragmentIndex >= 0) requestUrl = requestUrl[..fragmentIndex];
		if (Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri) &&
			uri.Host.Equals(DocumentResourceHost, StringComparison.OrdinalIgnoreCase) &&
			uri.AbsolutePath.StartsWith("/document/", StringComparison.OrdinalIgnoreCase)) {
			if (TryResolveSiblingPath(requestUrl, out string siblingFile, out _)) {
				resource = new ResourceEntry(GetMime(siblingFile), null, siblingFile);
				return true;
			}
			resource = new ResourceEntry("text/html; charset=utf-8", document.HtmlBytes, null);
			return true;
		}
		string cidPrefix = $"https://{DocumentResourceHost}/cid/";
		if (requestUrl.StartsWith(cidPrefix, StringComparison.OrdinalIgnoreCase)) {
			string cid = Uri.UnescapeDataString(requestUrl[cidPrefix.Length..]);
			return document.ResourcesByCid.TryGetValue(cid, out resource!);
		}
		return document.ResourcesByUrl.TryGetValue(requestUrl, out resource!);
	}

	LoadedDocument LoadDocument(string file) {
		if (!TryResolveWorkspacePath(file, out string fullPath))
			throw new InvalidOperationException($"Document path is outside the workspace: {file}");
		string rootPrefix = BuildDocumentRootPrefix(file);
		string headScript = BuildSitePathScript(file);
		if (archiveSource != null) {
			using var stream = new MemoryStream(archiveSource.ReadAllBytes(file), writable: false);
			return MhtmlDocumentLoader.Load(stream, offlineAssets, DocumentResourceHost, rootPrefix, headScript);
		}
		return MhtmlDocumentLoader.Load(fullPath, offlineAssets, DocumentResourceHost, rootPrefix, headScript);
	}

	static bool TryParseRange(string? rangeHeader, long length, out long start, out long end) {
		start = 0;
		end = length - 1;
		if (string.IsNullOrWhiteSpace(rangeHeader) || length <= 0) return false;
		if (!rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
		string spec = rangeHeader["bytes=".Length..].Trim();
		int comma = spec.IndexOf(',');
		if (comma >= 0) spec = spec[..comma];
		int dash = spec.IndexOf('-');
		if (dash < 0) return false;
		string from = spec[..dash].Trim();
		string to = spec[(dash + 1)..].Trim();
		if (from.Length == 0) {
			if (!long.TryParse(to, out long suffix) || suffix <= 0) return false;
			start = Math.Max(0, length - suffix);
			end = length - 1;
			return true;
		}
		if (!long.TryParse(from, out start) || start < 0 || start >= length) return false;
		end = to.Length == 0 ? length - 1 : Math.Min(long.TryParse(to, out long parsed) ? parsed : length - 1, length - 1);
		return end >= start;
	}
}