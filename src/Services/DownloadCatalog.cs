using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

// Tipe hasil fetch: di level atas (bukan nested di DownloadCatalog),
// supaya DocsDownloader bisa memakainya tanpa kualifikasi.
internal enum CatalogFetchStatus { Ok, RateLimited, Offline, NoData }
internal sealed record CatalogFetchResult(CatalogFetchStatus Status, DownloadCatalogEntry? Entry, int RetryAfterSeconds);

/// <summary>
/// Download list resolved from GitHub releases at runtime. TagPatterns select which
/// releases are docs collections ("UE-Docs-*" = every UE-Docs version). Part URLs,
/// sizes, and SHA-256 come from the release assets API ("digest" field), so nothing
/// is hardcoded. Display name = tag with '-' replaced by spaces; Id = tag itself.
/// The resolved list is cached on disk so it still works offline.
/// </summary>
internal static class DownloadCatalog {
	public static readonly string[] TagPatterns = {
		"UE-Docs-*",
		"Unity-Docs-*",
		"Blender-Docs-*",
	};

	const string ReleasesApi = "https://api.github.com/repos/Velcent/MHTML-Viewer/releases?per_page=100";
	const string ReleaseByTagApi = "https://api.github.com/repos/Velcent/MHTML-Viewer/releases/tags/";
	const string ReleaseDownloadBase = "https://github.com/Velcent/MHTML-Viewer/releases/download/";
	static readonly Regex AssetNamePattern = new(@"^data\.7z(\.\d{3})?$", RegexOptions.IgnoreCase);
	static readonly Regex MaintenanceNamePattern = new(@"^MAINTENANCE$", RegexOptions.IgnoreCase);

	static List<DownloadCatalogEntry> entries = new();
	static int isRefreshing;
	// ETag per tag; entry boleh null (release ada tapi belum punya data part).
	static readonly Dictionary<string, (string ETag, DownloadCatalogEntry? Entry)> tagCache = new(StringComparer.OrdinalIgnoreCase);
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
	/// Cek file MAINTENANCE lewat URL download berbasis nama (HEAD, bukan REST API).
	/// 200 = ada, 404 = sudah dihapus, null = jaringan/error. Tidak kena rate limit API,
	/// jadi aman dipoll tiap 5 detik selama download aktif.
	/// Query cb = cache-buster: diabaikan route GitHub, tapi masuk cache-key CDN,
	/// supaya jawaban 404/302 tidak pernah basi dari edge cache.
	/// </summary>
	public static async Task<bool?> IsMaintenancePresentAsync(string tag, CancellationToken ct) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(15));
			string url = ReleaseDownloadBase + Uri.EscapeDataString(tag) + "/MAINTENANCE?cb=" + Environment.TickCount64;
			using var request = new HttpRequestMessage(HttpMethod.Head, url);
			request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, cts.Token);
			if (response.StatusCode == HttpStatusCode.NotFound) return false;
			if (response.IsSuccessStatusCode) return true;
			return null; // 403/5xx: tidak diketahui, jangan ubah state
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		} catch {
			return null;
		}
	}

	/// <summary>
	/// Ambil satu release by tag untuk cek hash SETELAH maintenance selesai.
	/// 403/429 dilaporkan sebagai RateLimited (bukan null/offline) supaya pemanggil backoff,
	/// bukan stuck "cannot reach GitHub". ETag tetap dipakai agar 304 hemat.
	/// bustCache = true hanya untuk jendela transisi (HEAD baru flip): paksa jawaban segar
	/// dari API, jangan pakai ETag/304 yang bisa mengunci entry basi.
	/// </summary>
	public static async Task<CatalogFetchResult> FetchEntryAsync(string id, CancellationToken ct, bool bustCache = false) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(20));
			string url = ReleaseByTagApi + Uri.EscapeDataString(id) + (bustCache ? "?cb=" + Environment.TickCount64 : "");
			using var request = new HttpRequestMessage(HttpMethod.Get, url);
			request.Headers.Accept.ParseAdd("application/vnd.github+json");
			if (bustCache) {
				request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
			} else {
				lock (tagGate) {
					if (tagCache.TryGetValue(id, out var cached) && cached.ETag.Length > 0)
						request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
				}
			}
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, cts.Token);

			if (response.StatusCode == HttpStatusCode.NotModified) {
				lock (tagGate) {
					return tagCache.TryGetValue(id, out var cached) && cached.Entry != null
						? new CatalogFetchResult(CatalogFetchStatus.Ok, cached.Entry, 0)
						: new CatalogFetchResult(CatalogFetchStatus.NoData, null, 0);
				}
			}
			if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)429)
				return new CatalogFetchResult(CatalogFetchStatus.RateLimited, null, ReadRetrySeconds(response));
			if (!response.IsSuccessStatusCode)
				return new CatalogFetchResult(CatalogFetchStatus.Offline, null, 0);

			string etag = response.Headers.ETag?.Tag ?? string.Empty;
			using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
			DownloadCatalogEntry? entry = ParseRelease(doc.RootElement);
			// Simpan ETag walau entry null, supaya 304 berikutnya tidak mengembalikan entry maintenance basi.
			lock (tagGate) tagCache[id] = (etag, entry);
			return entry == null
				? new CatalogFetchResult(CatalogFetchStatus.NoData, null, 0)
				: new CatalogFetchResult(CatalogFetchStatus.Ok, entry, 0);
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		} catch {
			return new CatalogFetchResult(CatalogFetchStatus.Offline, null, 0);
		}
	}

	static int ReadRetrySeconds(HttpResponseMessage response) {
		if (response.Headers.TryGetValues("Retry-After", out var values) &&
			int.TryParse(values.FirstOrDefault(), out int seconds) && seconds > 0)
			return Math.Min(seconds, 3600);
		if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var rem) && rem.FirstOrDefault() == "0" &&
			response.Headers.TryGetValues("X-RateLimit-Reset", out var reset) &&
			long.TryParse(reset.FirstOrDefault(), out long epoch)) {
			int wait = (int)(epoch - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
			if (wait > 0) return Math.Min(wait, 3600);
		}
		return 60;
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

		bool maintenance = false;
		var parts = new List<DownloadPart>();
		foreach (JsonElement asset in release.GetProperty("assets").EnumerateArray()) {
			string name = asset.GetProperty("name").GetString() ?? string.Empty;
			if (MaintenanceNamePattern.IsMatch(name)) { maintenance = true; continue; }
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
		if (parts.Count == 0) {
			if (!maintenance) return null;
			parts = Find(tag)?.Parts ?? new List<DownloadPart>();
		}

		parts = parts.OrderBy(p => p.Url.Split('/').Last(), StringComparer.Ordinal).ToList();
		return new DownloadCatalogEntry(tag, tag.Replace('-', ' '), parts, maintenance);
	}

	static bool MatchesPattern(string tag, string pattern) =>
		pattern.EndsWith('*')
			? tag.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
			: tag.Equals(pattern, StringComparison.OrdinalIgnoreCase);

	public static DownloadCatalogEntry? Find(string id) =>
		entries.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}