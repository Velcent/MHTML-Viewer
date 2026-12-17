using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

// Tipe hasil fetch di level atas (bukan nested) supaya DocsDownloader bisa pakai tanpa kualifikasi.
internal enum CatalogFetchStatus { Ok, Offline, NoData }
internal sealed record CatalogFetchResult(CatalogFetchStatus Status, DownloadCatalogEntry? Entry);

internal enum ManifestFetchStatus { Ok, Missing, Offline }
internal sealed record ManifestFetchResult(ManifestFetchStatus Status, ReleaseManifest? Manifest);

/// <summary>
/// Daftar download dari release GitHub — 100% URL langsung, TANPA REST API (tidak ada rate limit).
/// TagPatterns memilih release koleksi docs. URL part dibangun dari tag + nama file;
/// size & SHA-256 HANYA dari manifest.json yang di-upload di tiap release.
/// Nama tampilan = tag dengan '-' jadi spasi; Id = tag. Daftar di-cache ke disk untuk offline.
/// </summary>
internal static class DownloadCatalog {
	public static readonly string[] TagPatterns = {
		"UE-Docs-*",
		"Unity-Docs-*",
		"Blender-Docs-*",
		"ND-Docs-*",
	};

	const string RepoUrl = "https://github.com/Velcent/MHTML-Viewer";
	const string ReleasesPageUrl = RepoUrl + "/releases";
	const string ReleaseDownloadBase = RepoUrl + "/releases/download/";
	const int MaxReleasePages = 20;      // batas aman pagination HTML
	const long TagListTtlMs = 60_000;    // berbagi 1 scrape antara refresh katalog & cek update app

	static readonly Regex AssetNamePattern = new(@"^data\.7z(\.\d{3})?$", RegexOptions.IgnoreCase);
	static readonly Regex TagLinkPattern = new(@"href=""/Velcent/MHTML-Viewer/releases/tag/([^""?#]+)""", RegexOptions.IgnoreCase);
	static readonly Regex SafeTagPattern = new(@"^[A-Za-z0-9._-]+$");
	// Nama file maintenance: dukung "MAINTENANCE" dan "MAINTENANCE_" (yang dipakai di release saat ini).
	static readonly string[] MaintenanceNames = { "MAINTENANCE", "MAINTENANCE_" };

	static List<DownloadCatalogEntry> entries = new();
	static int isRefreshing;
	static readonly SemaphoreSlim tagListLock = new(1, 1);
	static List<string>? tagListCache;
	static long tagListCachedAt;

	public static List<DownloadCatalogEntry> Entries => entries;
	static string CachePath => Path.Combine(AppPaths.TempDirectory, "download-catalog.json");

	public static void LoadCache() {
		try {
			if (!File.Exists(CachePath)) return;
			var cached = JsonSerializer.Deserialize(File.ReadAllText(CachePath), AppJsonContext.Default.ListDownloadCatalogEntry);
			if (cached is { Count: > 0 }) entries = cached;
		} catch { /* best-effort */ }
	}

	static void SaveCache() {
		try {
			Directory.CreateDirectory(AppPaths.TempDirectory);
			File.WriteAllText(CachePath, JsonSerializer.Serialize(entries, AppJsonContext.Default.ListDownloadCatalogEntry));
		} catch { /* best-effort */ }
	}

	/// <summary>URL download aset langsung (bukan API).</summary>
	public static string AssetUrl(string tag, string name) =>
		ReleaseDownloadBase + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(name);

	/// <summary>
	/// Semua tag release (terbaru dulu) dari halaman HTML releases — bukan API.
	/// Pagination ?page=N dibaca sampai halaman kosong. Cache TTL singkat supaya
	/// refresh katalog & cek update app tidak scrape dua kali saat startup.
	/// </summary>
	public static async Task<List<string>> ListReleaseTagsAsync(CancellationToken ct, bool fresh = false) {
		await tagListLock.WaitAsync(ct);
		try {
			if (!fresh && tagListCache != null && Environment.TickCount64 - tagListCachedAt < TagListTtlMs)
				return tagListCache;
			var tags = new List<string>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (int page = 1; page <= MaxReleasePages; page++) {
				ct.ThrowIfCancellationRequested();
				using var request = new HttpRequestMessage(HttpMethod.Get,
					ReleasesPageUrl + "?page=" + page + "&cb=" + Environment.TickCount64);
				request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
				using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, ct);
				if (!response.IsSuccessStatusCode)
					throw new IOException("GitHub releases page returned HTTP " + (int)response.StatusCode);
				string html = await response.Content.ReadAsStringAsync(ct);
				int before = seen.Count;
				foreach (Match match in TagLinkPattern.Matches(html)) {
					string tag = Uri.UnescapeDataString(match.Groups[1].Value);
					if (SafeTagPattern.IsMatch(tag) && seen.Add(tag)) tags.Add(tag);
				}
				if (seen.Count == before) break; // halaman kosong = tidak ada release lagi
			}
			tagListCache = tags;
			tagListCachedAt = Environment.TickCount64;
			return tags;
		} finally {
			tagListLock.Release();
		}
	}

	/// <summary>
	/// manifest.json satu release via URL download langsung (tanpa API/rate limit).
	/// Missing = 404 / isi tidak valid (belum dipublikasi). Offline = error jaringan/HTTP.
	/// cb = cache-buster: diabaikan route GitHub tapi masuk cache-key CDN, jadi 404/302 tak basi.
	/// </summary>
	public static async Task<ManifestFetchResult> FetchManifestAsync(string tag, CancellationToken ct) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(20));
			using var request = new HttpRequestMessage(HttpMethod.Get,
				AssetUrl(tag, "manifest.json") + "?cb=" + Environment.TickCount64);
			request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, cts.Token);
			if (response.StatusCode == HttpStatusCode.NotFound) return new(ManifestFetchStatus.Missing, null);
			if (!response.IsSuccessStatusCode) return new(ManifestFetchStatus.Offline, null);
			ReleaseManifest? manifest = JsonSerializer.Deserialize(
				await response.Content.ReadAsStringAsync(cts.Token), AppJsonContext.Default.ReleaseManifest);
			if (manifest == null || !IsValidManifest(manifest)) return new(ManifestFetchStatus.Missing, null);
			foreach (DocsManifestPart part in manifest.Parts) part.Sha256 = part.Sha256.ToLowerInvariant();
			return new(ManifestFetchStatus.Ok, manifest);
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		} catch {
			return new(ManifestFetchStatus.Offline, null);
		}
	}

	/// <summary>Manifest hanyausable kalau tiap part punya nama aman, size &gt; 0, dan SHA-256 64 hex.</summary>
	static bool IsValidManifest(ReleaseManifest manifest) =>
		manifest.Parts.Count > 0 && manifest.Parts.All(p =>
			!string.IsNullOrWhiteSpace(p.Name) &&
			p.Name.IndexOfAny(new[] { '/', '\\' }) < 0 &&
			p.Size > 0 &&
			p.Sha256.Length == 64 && p.Sha256.All(Uri.IsHexDigit));

	/// <summary>
	/// Keberadaan file MAINTENANCE lewat HEAD URL download (bukan API). 200 = ada,
	/// 404 = tidak ada, null = jaringan/error. Aman dipoll tiap 5 detik.
	/// </summary>
	public static async Task<bool?> IsMaintenancePresentAsync(string tag, CancellationToken ct) {
		bool anyUnknown = false;
		foreach (string name in MaintenanceNames) {
			try {
				using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
				cts.CancelAfter(TimeSpan.FromSeconds(15));
				string url = ReleaseDownloadBase + Uri.EscapeDataString(tag) + "/" + name + "?cb=" + Environment.TickCount64;
				using var request = new HttpRequestMessage(HttpMethod.Head, url);
				request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
				using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, cts.Token);
				if (response.StatusCode == HttpStatusCode.NotFound) continue;
				if (response.IsSuccessStatusCode) return true;
				anyUnknown = true; // 403/5xx: tidak diketahui
			} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
				throw;
			} catch {
				anyUnknown = true;
			}
		}
		return anyUnknown ? null : false;
	}

	/// <summary>Refresh seluruh katalog: daftar tag (HTML) + manifest.json + MAINTENANCE per release.</summary>
	public static async Task<bool> RefreshAsync(CancellationToken ct) {
		if (Interlocked.CompareExchange(ref isRefreshing, 1, 0) != 0) return false;
		try {
			List<string> tags = await ListReleaseTagsAsync(ct, fresh: true);
			var resolved = new List<DownloadCatalogEntry>();
			foreach (string tag in tags) {
				if (!TagPatterns.Any(p => MatchesPattern(tag, p))) continue;
				CatalogFetchResult result = await FetchEntryAsync(tag, ct);
				// Error jaringan: jangan adopsi daftar parsial — pertahankan katalog terakhir.
				if (result.Status == CatalogFetchStatus.Offline) return false;
				// NoData = release tanpa manifest.json (dan tanpa MAINTENANCE): lewati.
				if (result.Status == CatalogFetchStatus.Ok && result.Entry != null) resolved.Add(result.Entry);
			}
			if (resolved.Count == 0) return false;
			entries = resolved.OrderByDescending(e => e.Id, new NaturalComparer()).ToList();
			SaveCache();
			return true;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		} catch {
			return false; // offline / error GitHub: pakai snapshot/cache terakhir
		} finally {
			isRefreshing = 0;
		}
	}

	/// <summary>
	/// Satu release by tag: manifest.json (size + SHA-256) dan MAINTENANCE (HEAD). Tanpa API/ETag.
	/// Ok = entry usable (manifest valid, atau MAINTENANCE ada tapi manifest belum ada).
	/// NoData = tanpa manifest & tanpa maintenance. Offline = error jaringan.
	/// Manifest valid = publikasi lengkap; tidak perlu menunggu digest API.
	/// </summary>
	public static async Task<CatalogFetchResult> FetchEntryAsync(string id, CancellationToken ct) {
		bool? maintenance = await IsMaintenancePresentAsync(id, ct);
		if (maintenance == null) return new(CatalogFetchStatus.Offline, null);

		ManifestFetchResult result = await FetchManifestAsync(id, ct);
		if (result.Status == ManifestFetchStatus.Offline) return new(CatalogFetchStatus.Offline, null);

		List<DownloadPart> parts = result.Manifest == null
			? new List<DownloadPart>()
			: result.Manifest.Parts
				.Where(p => AssetNamePattern.IsMatch(p.Name))
				.OrderBy(p => p.Name, StringComparer.Ordinal)
				.Select(p => new DownloadPart(AssetUrl(id, p.Name), p.Size, p.Sha256))
				.ToList();

		if (parts.Count == 0) {
			// Tanpa part data usable: hanya laporkan entry kalau MAINTENANCE ada.
			return maintenance == true
				? new(CatalogFetchStatus.Ok, new DownloadCatalogEntry(id, id.Replace('-', ' '), parts, true))
				: new(CatalogFetchStatus.NoData, null);
		}
		return new(CatalogFetchStatus.Ok, new DownloadCatalogEntry(id, id.Replace('-', ' '), parts, maintenance == true));
	}

	/// <summary>Ganti satu entry di list + cache disk setelah update GitHub terjadi di tengah download.</summary>
	public static void AdoptEntry(DownloadCatalogEntry fresh) {
		int index = entries.FindIndex(e => e.Id.Equals(fresh.Id, StringComparison.OrdinalIgnoreCase));
		if (index >= 0) entries[index] = fresh;
		else entries.Add(fresh);
		SaveCache();
	}

	static bool MatchesPattern(string tag, string pattern) =>
		pattern.EndsWith('*')
			? tag.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
			: tag.Equals(pattern, StringComparison.OrdinalIgnoreCase);

	public static DownloadCatalogEntry? Find(string id) =>
		entries.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}