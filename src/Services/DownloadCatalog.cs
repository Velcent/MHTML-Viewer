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
	static readonly Regex AssetNamePattern = new(@"^data\.7z(\.\d{3})?$", RegexOptions.IgnoreCase);

	static List<DownloadCatalogEntry> entries = new();
	static int isRefreshing;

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
				string tag = release.GetProperty("tag_name").GetString() ?? string.Empty;
				if (!TagPatterns.Any(p => MatchesPattern(tag, p))) continue;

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
				if (parts.Count == 0) continue;

				parts = parts.OrderBy(p => p.Url.Split('/').Last(), StringComparer.Ordinal).ToList();
				resolved.Add(new DownloadCatalogEntry(tag, tag.Replace('-', ' '), parts));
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

	static bool MatchesPattern(string tag, string pattern) =>
		pattern.EndsWith('*')
			? tag.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
			: tag.Equals(pattern, StringComparison.OrdinalIgnoreCase);

	public static DownloadCatalogEntry? Find(string id) =>
		entries.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}