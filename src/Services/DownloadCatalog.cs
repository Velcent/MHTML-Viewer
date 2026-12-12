using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// Download list resolved from GitHub releases at runtime. TagPatterns select which
/// releases are docs collections ("UE-Docs-*" = every UE-Docs version). Part URLs,
/// sizes, and SHA-256 come from the release assets API ("digest" field), so nothing
/// is hardcoded. Display name = tag with '-' replaced by spaces; Id = tag itself.
/// The resolved list is cached on disk so it still works offline.
/// </summary>
internal static class DownloadCatalog {
	public static readonly string[] TagPatterns = { "UE-Docs-*" };

	const string ReleasesApi = "https://api.github.com/repos/Velcent/MHTML-Viewer/releases?per_page=100";
	const string ReleaseByTagApi = "https://api.github.com/repos/Velcent/MHTML-Viewer/releases/tags/";
	static readonly Regex AssetNamePattern = new(@"^data\.7z(\.\d{3})?$", RegexOptions.IgnoreCase);

	static List<DownloadCatalogEntry> entries = new();
	static int isRefreshing;
	// ETag per tag: polling dengan If-None-Match mendapat 304 (tidak memakan rate limit API)
	// selama rilis tidak berubah, jadi cek hash tiap 30 detik tetap aman.
	static readonly Dictionary<string, (string ETag, DownloadCatalogEntry Entry)> tagCache = new(StringComparer.OrdinalIgnoreCase);
	static readonly object tagGate = new();

	public static List<DownloadCatalogEntry> Entries => entries;

	static string CachePath => Path.Combine(AppPaths.TempDirectory, "download-catalog.json");

	public static void LoadCache() {
		try {
			if (!File.Exists(CachePath)) return;
			var cached = JsonSerializer.Deserialize(File.ReadAllText(CachePath), AppJsonContext.Default.ListDownloadCatalogEntry);
			if (cached is { Count: > 0 }) entries = cached;
		} catch {
			// Best-effort cache.
		}
	}

	static void SaveCache() {
		try {
			Directory.CreateDirectory(AppPaths.TempDirectory);
			File.WriteAllText(CachePath, JsonSerializer.Serialize(entries, AppJsonContext.Default.ListDownloadCatalogEntry));
		} catch {
			// Best-effort cache.
		}
	}

	public static async Task<bool> RefreshAsync(CancellationToken ct) {
		if (Interlocked.CompareExchange(ref isRefreshing, 1, 0) != 0) return false;
		try {
			using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
			request.Headers.Accept.ParseAdd("application/vnd.github+json");
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, ct);
			if (!response.IsSuccessStatusCode) return false;

			using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
			var resolved = new List<DownloadCatalogEntry>();
			foreach (JsonElement release in doc.RootElement.EnumerateArray()) {
				DownloadCatalogEntry? entry = ParseRelease(release);
				if (entry != null) resolved.Add(entry);
			}

			entries = resolved.OrderByDescending(e => e.Id, new NaturalComparer()).ToList();
			SaveCache();
			return true;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		} catch {
			return false; // offline / API error: pakai snapshot/cache terakhir
		} finally {
			isRefreshing = 0;
		}
	}

	/// <summary>
	/// Ambil satu release by tag untuk cek hash saat download berjalan (deteksi maintenance).
	/// Conditional request (If-None-Match): rilis yang tidak berubah dijawab 304 tanpa memakan
	/// rate limit API. Return null saat error jaringan/API supaya pemanggil mempertahankan state.
	/// </summary>
	public static async Task<DownloadCatalogEntry?> FetchEntryAsync(string id, CancellationToken ct) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(20));
			using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseByTagApi + Uri.EscapeDataString(id));
			request.Headers.Accept.ParseAdd("application/vnd.github+json");
			lock (tagGate) {
				if (tagCache.TryGetValue(id, out var cached) && cached.ETag.Length > 0)
					request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
			}
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, cts.Token);
			if (response.StatusCode == HttpStatusCode.NotModified) {
				lock (tagGate) return tagCache.TryGetValue(id, out var cached) ? cached.Entry : null;
			}
			if (!response.IsSuccessStatusCode) return null;
			string etag = response.Headers.ETag?.Tag ?? string.Empty;
			using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
			DownloadCatalogEntry? entry = ParseRelease(doc.RootElement);
			if (entry == null) return null;
			lock (tagGate) tagCache[id] = (etag, entry);
			return entry;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		} catch {
			return null;
		}
	}

	/// <summary>Ganti satu entry di list + cache disk setelah update GitHub terjadi di tengah download.</summary>
	public static void AdoptEntry(DownloadCatalogEntry fresh) {
		int index = entries.FindIndex(e => e.Id.Equals(fresh.Id, StringComparison.OrdinalIgnoreCase));
		if (index >= 0) entries[index] = fresh;
		else entries.Add(fresh);
		SaveCache();
	}

	static DownloadCatalogEntry? ParseRelease(JsonElement release) {
		string tag = release.GetProperty("tag_name").GetString() ?? string.Empty;
		if (!TagPatterns.Any(p => MatchesPattern(tag, p))) return null;

		var parts = new List<DownloadPart>();
		foreach (JsonElement asset in release.GetProperty("assets").EnumerateArray()) {
			string name = asset.GetProperty("name").GetString() ?? string.Empty;
			if (!AssetNamePattern.IsMatch(name)) continue;
			string url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
			if (url.Length == 0) continue;
			long size = asset.TryGetProperty("size", out JsonElement sizeEl) ? sizeEl.GetInt64() : 0;
			string? sha = null;
			if (asset.TryGetProperty("digest", out JsonElement digestEl) && digestEl.ValueKind == JsonValueKind.String) {
				string digest = digestEl.GetString() ?? string.Empty;
				if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = digest[7..].ToLowerInvariant();
			}
			parts.Add(new DownloadPart(url, size, sha));
		}
		if (parts.Count == 0) return null;

		parts = parts.OrderBy(p => p.Url.Split('/').Last(), StringComparer.Ordinal).ToList();
		return new DownloadCatalogEntry(tag, tag.Replace('-', ' '), parts);
	}

	static bool MatchesPattern(string tag, string pattern) =>
		pattern.EndsWith('*')
			? tag.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
			: tag.Equals(pattern, StringComparison.OrdinalIgnoreCase);

	public static DownloadCatalogEntry? Find(string id) =>
		entries.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}