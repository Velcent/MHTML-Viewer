using System.Text;
using Microsoft.Web.WebView2.Core;

/// <summary>
/// Archive-backed workspace support for the shell: opens data/data.7z (or split volumes),
/// builds the data/data-cache.bin startup index, and streams documents/media to WebView2.
/// </summary>
internal sealed partial class WebView {
	SevenZipDataSource? archiveSource;

	/// <summary>
	/// Strict source selection: with an archive only archive entries exist; without one only loose files.
	/// </summary>
	bool WorkspaceFileExists(string fullPath) {
		return archiveSource != null
			? archiveSource.Contains(ToWorkspacePath(fullPath))
			: File.Exists(fullPath);
	}

	/// <summary>
	/// Opens the optional 7z data archive before WebView setup so media routing is known.
	/// </summary>
	void OpenDataArchive() {
		archiveSource = SevenZipDataSource.TryOpen(workspaceRoot, out string? error);
		if (error != null) {
			Native.ShowMessage(
				handle,
				"Failed to open the data archive:\n" + error + "\n\nCheck ArchiveKey.Password and that all data.7z.xxx volumes are present.",
				"Archive Error"
			);
		}
	}

	/// <summary>
	/// Loads the optional asset manifest from disk or from inside the archive.
	/// </summary>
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

	/// <summary>
	/// Loads the pre-built startup cache that ships inside the data archive at
	/// assets/viewer-cache.bin. The archive is treated as read-only: a miss rebuilds
	/// the index in memory instead of writing a cache file next to the volumes.
	/// </summary>
	bool TryLoadArchiveCache(out ViewerCacheData cache) {
		cache = default!;
		if (archiveSource == null) return false;

		const string archiveCachePath = "assets/viewer-cache.bin";
		if (!archiveSource.Contains(archiveCachePath)) return false;

		try {
			using var stream = new MemoryStream(archiveSource.ReadAllBytes(archiveCachePath), writable: false);
			if (!ViewerCacheStore.TryLoad(stream, out cache)) return false;

			// Cheap staleness guard: the cached first document must still exist in the archive.
			if (!string.IsNullOrWhiteSpace(cache.FirstFile) && !archiveSource.Contains(cache.FirstFile)) {
				cache = default!;
				return false;
			}
			return true;
		} catch {
			cache = default!;
			return false;
		}
	}

	/// <summary>
	/// First-run index build for archive mode: one sequential archive pass for snapshot headers,
	/// then the shared tree/link builders over the merged loose + archive file list.
	/// </summary>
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
		foreach (var kv in links) {
			contentLocationMap.TryAdd(kv.Key, kv.Value);
		}

		await ShowTitleLoading(93, "Building File Tree...");
		List<Node> tree = await Task.Run(() => DocumentTreeBuilder.BuildFromFiles(files, baseRoot, workspaceRoot));
		string first = DocumentTreeBuilder.FindFirstTreePath(tree);
		return new ViewerCacheData(
			first,
			tree,
			contentLocationMap.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
		);
	}

	/// <summary>
	/// Merged document list: loose files win over archive entries with the same relative path.
	/// </summary>
	IEnumerable<string> EnumerateWorkspaceDocuments() {
		if (archiveSource == null) yield break;
		foreach (string relative in archiveSource.EnumerateFiles()) {
			if (!IsDocumentFile(relative)) continue;
			if (!relative.StartsWith("mhtml/", StringComparison.OrdinalIgnoreCase)) continue;
			yield return Path.GetFullPath(Path.Combine(workspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
		}
	}

	string? ReadSnapshotPrefix(string file, Dictionary<string, string> archivePrefixes) {
		return archivePrefixes.TryGetValue(ToWorkspacePath(file), out string? prefix) ? prefix : null;
	}

	/// <summary>
	/// Resolves /document/{version}/{relative} URLs (relative links/assets inside archive-served
	/// HTML) against the current document's folder. Returns false for the synthetic root itself.
	/// </summary>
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

	/// <summary>
	/// Serves media.local in archive mode (no folder mapping): loose files first, then archive entries.
	/// </summary>
	async Task ServeLocalMediaAsync(CoreWebView2WebResourceRequestedEventArgs e) {
		if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri)) return;
		string relativePath = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar);
		if (!TryResolveWorkspacePath(relativePath, out string fullPath)) return;

		string relative = ToWorkspacePath(fullPath);
		if (archiveSource != null && archiveSource.Contains(relative)) {
			await ServeArchiveEntryAsync(e, relative, GetMime(fullPath));
			return;
		}

		e.Response = viewerWeb!.Environment.CreateWebResourceResponse(
			new MemoryStream(Array.Empty<byte>(), writable: false), 404, "Not Found", "Content-Type: text/plain");
	}

	/// <summary>
	/// Streams an archive entry into a WebView2 response. The deferral keeps the request alive
	/// while decompression runs on the thread pool instead of blocking the UI thread.
	/// </summary>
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
		} catch {
			// Header access is best-effort; fall back to a full response.
		}

		if (TryParseRange(rangeHeader, length, out long start, out long end)) {
			long count = end - start + 1;
			string headers = $"Content-Type: {contentType}\r\nAccess-Control-Allow-Origin: *\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {start}-{end}/{length}\r\nContent-Length: {count}";
			e.Response = viewerWeb!.Environment.CreateWebResourceResponse(new PartialReadStream(stream, start, count), 206, "Partial Content", headers);
		} else {
			string headers = $"Content-Type: {contentType}\r\nAccess-Control-Allow-Origin: *\r\nAccept-Ranges: bytes\r\nContent-Length: {length}";
			e.Response = viewerWeb!.Environment.CreateWebResourceResponse(stream, 200, "OK", headers);
		}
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