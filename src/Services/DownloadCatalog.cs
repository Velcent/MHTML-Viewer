using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

internal enum CatalogFetchStatus { Ok, Offline, NoData }
internal sealed record CatalogFetchResult(CatalogFetchStatus Status, DownloadCatalogEntry? Entry);
internal enum ManifestFetchStatus { Ok, Missing, Offline }
internal sealed record ManifestFetchResult(ManifestFetchStatus Status, ReleaseManifest? Manifest);

/// <summary>Definisi grup: pattern tag, id folder, nama tampilan, dan parent (nesting UI).</summary>
internal sealed record CatalogGroupDef(string Pattern, string Id, string Name, string? ParentId = null);

/// <summary>
/// Katalog download dari release GitHub — 100% URL langsung, tanpa REST API.
/// Tiap grup punya nama tampilan (bukan tag dengan '-' jadi spasi) dan bisa nesting.
/// Size + SHA-256 dari manifest.json; ikon dari release versi terbaru (svg didahulukan).
/// </summary>
internal static class DownloadCatalog {
	// Tambah entri di sini untuk koleksi baru. ParentId membuat nesting di halaman Download Docs.
	public static readonly CatalogGroupDef[] GroupDefs = {
		new("UE-Docs-*", "UE-Docs", "Unreal Engine"),
		new("PCGEx-*", "PCGEx", "PCGEx", "UE-Docs"),
		new("Unity-Docs-*", "Unity-Docs", "Unity Engine"),
		new("Godot-Docs-*", "Godot-Docs", "Godot Engine"),
		new("Blender-Docs-*", "Blender-Docs", "Blender"),
		new("ND-Docs-*", "ND-Docs", "ND Blender Addons", "Blender-Docs"),
	};

	const string RepoUrl = "https://github.com/Velcent/MHTML-Viewer";
	const string ReleasesPageUrl = RepoUrl + "/releases";
	const string ReleaseDownloadBase = RepoUrl + "/releases/download/";
	const int MaxReleasePages = 20;
	const long TagListTtlMs = 60_000;

	static readonly Regex AssetNamePattern = new(@"^data\.7z(\.\d{3})?$", RegexOptions.IgnoreCase);
	static readonly Regex TagLinkPattern = new(@"href=""/Velcent/MHTML-Viewer/releases/tag/([^""?#]+)""", RegexOptions.IgnoreCase);
	static readonly Regex SafeTagPattern = new(@"^[A-Za-z0-9._-]+$");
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
		} catch { }
	}
	static void SaveCache() {
		try {
			Directory.CreateDirectory(AppPaths.TempDirectory);
			File.WriteAllText(CachePath, JsonSerializer.Serialize(entries, AppJsonContext.Default.ListDownloadCatalogEntry));
		} catch { }
	}

	public static string AssetUrl(string tag, string name) =>
		ReleaseDownloadBase + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(name);

	/// <summary>Resolve tag -&gt; grup + versi. Prefix terpanjang menang (PCGEx vs UE-Docs).</summary>
	public static (string GroupId, string Version, string Name, string? ParentId)? ResolveTag(string tag) {
		if (string.IsNullOrWhiteSpace(tag)) return null;
		CatalogGroupDef? best = null; int bestLen = -1;
		foreach (var def in GroupDefs) {
			bool wild = def.Pattern.EndsWith('*');
			string prefix = wild ? def.Pattern[..^1] : def.Pattern;
			bool match = wild ? tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
				: tag.Equals(def.Pattern, StringComparison.OrdinalIgnoreCase);
			if (match && prefix.Length > bestLen) { best = def; bestLen = prefix.Length; }
		}
		if (best == null) return null;
		string p = best.Pattern.EndsWith('*') ? best.Pattern[..^1] : best.Pattern;
		string version = best.Pattern.EndsWith('*') ? tag[p.Length..] : string.Empty;
		return (best.Id, version, best.Name, best.ParentId);
	}

	public static async Task<List<string>> ListReleaseTagsAsync(CancellationToken ct, bool fresh = false) {
		await tagListLock.WaitAsync(ct);
		try {
			if (!fresh && tagListCache != null && Environment.TickCount64 - tagListCachedAt < TagListTtlMs)
				return tagListCache;
			var tags = new List<string>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (int page = 1; page <= MaxReleasePages; page++) {
				ct.ThrowIfCancellationRequested();
				using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesPageUrl + "?page=" + page + "&cb=" + Environment.TickCount64);
				request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
				using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, ct);
				if (!response.IsSuccessStatusCode) throw new IOException("GitHub releases page returned HTTP " + (int)response.StatusCode);
				string html = await response.Content.ReadAsStringAsync(ct);
				int before = seen.Count;
				foreach (Match m in TagLinkPattern.Matches(html)) {
					string tag = Uri.UnescapeDataString(m.Groups[1].Value);
					if (SafeTagPattern.IsMatch(tag) && seen.Add(tag)) tags.Add(tag);
				}
				if (seen.Count == before) break;
			}
			tagListCache = tags; tagListCachedAt = Environment.TickCount64;
			return tags;
		} finally { tagListLock.Release(); }
	}

	public static async Task<ManifestFetchResult> FetchManifestAsync(string tag, CancellationToken ct) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(20));
			using var request = new HttpRequestMessage(HttpMethod.Get, AssetUrl(tag, "manifest.json") + "?cb=" + Environment.TickCount64);
			request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, cts.Token);
			if (response.StatusCode == HttpStatusCode.NotFound) return new(ManifestFetchStatus.Missing, null);
			if (!response.IsSuccessStatusCode) return new(ManifestFetchStatus.Offline, null);
			ReleaseManifest? manifest = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(cts.Token), AppJsonContext.Default.ReleaseManifest);
			if (manifest == null || !IsValidManifest(manifest)) return new(ManifestFetchStatus.Missing, null);
			foreach (var part in manifest.Parts) part.Sha256 = part.Sha256.ToLowerInvariant();
			return new(ManifestFetchStatus.Ok, manifest);
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
		catch { return new(ManifestFetchStatus.Offline, null); }
	}

	static bool IsValidManifest(ReleaseManifest m) =>
		m.Parts.Count > 0 && m.Parts.All(p =>
			!string.IsNullOrWhiteSpace(p.Name) && p.Name.IndexOfAny(new[] { '/', '\\' }) < 0 &&
			p.Size > 0 && p.Sha256.Length == 64 && p.Sha256.All(Uri.IsHexDigit));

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
				anyUnknown = true;
			} catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
			catch { anyUnknown = true; }
		}
		return anyUnknown ? null : false;
	}

	public static async Task<bool> RefreshAsync(CancellationToken ct) {
		if (Interlocked.CompareExchange(ref isRefreshing, 1, 0) != 0) return false;
		try {
			List<string> tags = await ListReleaseTagsAsync(ct, fresh: true);
			var resolved = new List<DownloadCatalogEntry>();
			foreach (string tag in tags) {
				if (ResolveTag(tag) == null) continue;
				CatalogFetchResult result = await FetchEntryAsync(tag, ct);
				if (result.Status == CatalogFetchStatus.Offline) return false;
				if (result.Status == CatalogFetchStatus.Ok && result.Entry != null) resolved.Add(result.Entry);
			}
			if (resolved.Count == 0) return false;
			entries = resolved.OrderByDescending(e => e.Id, new NaturalComparer()).ToList();
			SaveCache();
			// Ikon tiap grup dari versi terbaru (best-effort, tidak menggagalkan refresh).
			foreach (var g in entries.GroupBy(e => e.GroupId)) {
				var latest = g.OrderByDescending(e => e.Version, new NaturalComparer()).First();
				try { await EnsureGroupIconAsync(g.Key, latest.Id, ct); } catch { }
			}
			return true;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
		catch { return false; }
		finally { isRefreshing = 0; }
	}

	public static async Task<CatalogFetchResult> FetchEntryAsync(string id, CancellationToken ct) {
		var r = ResolveTag(id);
		if (r == null) return new(CatalogFetchStatus.NoData, null);
		bool? maintenance = await IsMaintenancePresentAsync(id, ct);
		if (maintenance == null) return new(CatalogFetchStatus.Offline, null);
		ManifestFetchResult result = await FetchManifestAsync(id, ct);
		if (result.Status == ManifestFetchStatus.Offline) return new(CatalogFetchStatus.Offline, null);
		List<DownloadPart> parts = result.Manifest == null ? new()
			: result.Manifest.Parts.Where(p => AssetNamePattern.IsMatch(p.Name))
				.OrderBy(p => p.Name, StringComparer.Ordinal)
				.Select(p => new DownloadPart(AssetUrl(id, p.Name), p.Size, p.Sha256)).ToList();
		if (parts.Count == 0)
			return maintenance == true
				? new(CatalogFetchStatus.Ok, new DownloadCatalogEntry(id, r.Value.GroupId, r.Value.Version, r.Value.Name, parts, true))
				: new(CatalogFetchStatus.NoData, null);
		return new(CatalogFetchStatus.Ok, new DownloadCatalogEntry(id, r.Value.GroupId, r.Value.Version, r.Value.Name, parts, maintenance == true));
	}

	public static void AdoptEntry(DownloadCatalogEntry fresh) {
		int index = entries.FindIndex(e => e.Id.Equals(fresh.Id, StringComparison.OrdinalIgnoreCase));
		if (index >= 0) entries[index] = fresh; else entries.Add(fresh);
		SaveCache();
	}

	public static DownloadCatalogEntry? Find(string id) =>
		entries.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

	/// <summary>Bangun pohon grup nesting untuk halaman Download Docs (ikon dari file lokal).</summary>
	public static List<CatalogGroup> BuildGroups() {
		var byGroup = entries.GroupBy(e => e.GroupId).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
		CatalogGroup? Build(CatalogGroupDef def) {
			if (!byGroup.TryGetValue(def.Id, out var list)) return null;
			var versions = list.OrderByDescending(e => e.Version, new NaturalComparer())
				.Select(e => new CatalogVersion(e.Id, e.Version, e.Parts.Sum(p => p.Size), e.Parts.Count, e.Maintenance)).ToList();
			var children = GroupDefs.Where(d => d.ParentId == def.Id).Select(Build).Where(x => x != null).Cast<CatalogGroup>().ToList();
			return new CatalogGroup(def.Id, def.Name, def.ParentId, ReadGroupIconDataUri(def.Id), children, versions);
		}
		return GroupDefs.Where(d => d.ParentId == null).Select(Build).Where(x => x != null).Cast<CatalogGroup>().ToList();
	}

	/// <summary>Data URI ikon grup dari file lokal (svg didahulukan). Tanpa network.</summary>
	public static string? ReadGroupIconDataUri(string groupId) {
		try {
			string dir = DocsRegistry.DownloadGroupDir(groupId);
			string svg = Path.Combine(dir, "icon.svg");
			if (File.Exists(svg)) return "data:image/svg+xml;base64," + Convert.ToBase64String(File.ReadAllBytes(svg));
			string png = Path.Combine(dir, "icon.png");
			if (File.Exists(png)) return "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(png));
		} catch { }
		return null;
	}

	/// <summary>Ambil ikon dari release versi terbaru, simpan di folder grup. svg lalu png.</summary>
	public static async Task EnsureGroupIconAsync(string groupId, string latestTag, CancellationToken ct) {
		string dir = DocsRegistry.DownloadGroupDir(groupId);
		Directory.CreateDirectory(dir);
		string tagFile = Path.Combine(dir, "icon.tag");
		string svg = Path.Combine(dir, "icon.svg");
		string png = Path.Combine(dir, "icon.png");
		string? currentTag = File.Exists(tagFile) ? File.ReadAllText(tagFile).Trim() : null;
		if (currentTag == latestTag && (File.Exists(svg) || File.Exists(png))) return;
		bool gotSvg = await TryDownloadIconAsync(latestTag, "icon.svg", svg, ct);
		bool gotPng = !gotSvg && await TryDownloadIconAsync(latestTag, "icon.png", png, ct);
		if (gotSvg || gotPng) {
			File.WriteAllText(tagFile, latestTag);
			if (gotSvg && File.Exists(png)) { try { File.Delete(png); } catch { } }
			if (gotPng && File.Exists(svg)) { try { File.Delete(svg); } catch { } }
		}
	}

	static async Task<bool> TryDownloadIconAsync(string tag, string name, string dest, CancellationToken ct) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(20));
			using var request = new HttpRequestMessage(HttpMethod.Get, AssetUrl(tag, name) + "?cb=" + Environment.TickCount64);
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, cts.Token);
			if (!response.IsSuccessStatusCode) return false;
			string media = response.Content.Headers.ContentType?.MediaType ?? "";
			if (media.Contains("html", StringComparison.OrdinalIgnoreCase)) return false;
			byte[] bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
			if (bytes.Length == 0) return false;
			File.WriteAllBytes(dest, bytes);
			return true;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
		catch { return false; }
	}
}