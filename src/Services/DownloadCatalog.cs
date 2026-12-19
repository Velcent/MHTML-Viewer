using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

internal enum CatalogFetchStatus { Ok, Offline, NoData }
internal sealed record CatalogFetchResult(CatalogFetchStatus Status, DownloadCatalogEntry? Entry);
internal enum ManifestFetchStatus { Ok, Missing, Offline }
internal sealed record ManifestFetchResult(ManifestFetchStatus Status, ReleaseManifest? Manifest);
internal sealed record CatalogGroupDef(string Pattern, string Id, string Name, string? ParentId = null);

internal static class DownloadCatalog {
	public static readonly CatalogGroupDef[] GroupDefs = {
		new("UE-Docs-*", "UE-Docs", "Unreal Engine"),
			new("OpenRigLogic-Docs-*", "OpenRigLogic-Docs", "OpenRigLogic API", "UE-Docs"),
			new("NinjaGAS-Docs-*", "NinjaGAS-Docs", "NinjaGAS Plugin", "UE-Docs"),
			new("PCGEx-Docs-*", "PCGEx-Docs", "PCGEx Toolkit", "UE-Docs"),
			new("Verse-Docs-*", "Verse-Docs", "Verse Language", "UE-Docs"),
		new("Unity-Docs-*", "Unity-Docs", "Unity Engine"),
			new("Alchemy-Docs-*", "Alchemy-Docs", "Alchemy Inspector", "Unity-Docs"),
			new("LitMotion-Docs-*", "LitMotion-Docs", "LitMotion Tween Library", "Unity-Docs"),
			new("LilToon-Docs-*", "LilToon-Docs", "LilToon Shaders", "Unity-Docs"),
		new("Godot-Docs-*", "Godot-Docs", "Godot Engine"),
			new("Hengo-Docs-*", "Hengo-Docs", "Hengo Visual Scripting", "Godot-Docs"),
			new("Orchestrator-Docs-*", "Orchestrator-Docs", "Orchestrator Visual Scripting", "Godot-Docs"),
			new("Terrain3D-Docs-*", "Terrain3D-Docs", "Terrain3D", "Godot-Docs"),
		new("Blender-Docs-*", "Blender-Docs", "Blender"),
			new("ND-Docs-*", "ND-Docs", "ND Blender Addons", "Blender-Docs"),
		new("LMMS-Docs-*", "LMMS-Docs", "LMMS"),
		new("SHADERed-Docs-*", "SHADERed-Docs", "SHADERed"),
	};

	const string RepoUrl = "https://github.com/Velcent/MHTML-Viewer";
	const string ReleasesPageUrl = RepoUrl + "/releases";
	const string ReleaseDownloadBase = RepoUrl + "/releases/download/";
	const string LatestReleaseUrl = RepoUrl + "/releases/latest";
	const string TagPathMarker = "/releases/tag/";
	const int TagProbeConcurrency = 6;
	const int MaxQueryPages = 10;
	static readonly Regex ResultCountPattern = new(@"([\d,]+)\s+releases?\s+found", RegexOptions.IgnoreCase);

	static readonly Regex AssetNamePattern = new(@"^data\.7z(\.\d{3})?$", RegexOptions.IgnoreCase);
	static readonly Regex TagLinkPattern = new(@"href=""/Velcent/MHTML-Viewer/releases/tag/([^""?#]+)""", RegexOptions.IgnoreCase);
	static readonly Regex SafeTagPattern = new(@"^[A-Za-z0-9._-]+$");
	static readonly string[] MaintenanceNames = { "MAINTENANCE" };

	static List<DownloadCatalogEntry> entries = new();
	static int isRefreshing;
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
	public static async Task<List<string>> ListDocsTagsAsync(CancellationToken ct) {
		var tags = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		for (int page = 1; page <= MaxQueryPages; page++) {
			ct.ThrowIfCancellationRequested();
			string url = ReleasesPageUrl + "?q=Docs&page=" + page + "&cb=" + Environment.TickCount64;
			using var request = new HttpRequestMessage(HttpMethod.Get, url);
			request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, ct);
			if (!response.IsSuccessStatusCode) throw new IOException("GitHub releases query returned HTTP " + (int)response.StatusCode);
			string html = await response.Content.ReadAsStringAsync(ct);
			int before = seen.Count;
			foreach (Match m in TagLinkPattern.Matches(html)) {
				string tag = Uri.UnescapeDataString(m.Groups[1].Value);
				if (SafeTagPattern.IsMatch(tag) && seen.Add(tag) && ResolveTag(tag) != null) tags.Add(tag);
			}
			if (seen.Count == before) break;
			Match count = ResultCountPattern.Match(html);
			if (count.Success && int.TryParse(count.Groups[1].Value.Replace(",", ""), out int total) && seen.Count >= total) break;
		}
		return tags;
	}
	public static async Task<string?> GetLatestReleaseTagAsync(CancellationToken ct) {
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		cts.CancelAfter(TimeSpan.FromSeconds(15));
		using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
		request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
		using HttpResponseMessage response = await DocsDownloader.HttpNoRedirect.SendAsync(
			request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
		if (response.StatusCode == HttpStatusCode.NotFound) return null; // belum ada release
		string? location = response.Headers.Location?.ToString();
		if (location == null) {
			if (!response.IsSuccessStatusCode)
				throw new IOException("GitHub /releases/latest returned HTTP " + (int)response.StatusCode);
			return null;
		}
		int i = location.IndexOf(TagPathMarker, StringComparison.OrdinalIgnoreCase);
		if (i < 0) return null;
		string tag = Uri.UnescapeDataString(location[(i + TagPathMarker.Length)..].Split('?', '#')[0]);
		return SafeTagPattern.IsMatch(tag) ? tag : null;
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
		bool?[] results = await Task.WhenAll(MaintenanceNames.Select(name => ProbeMaintenanceAsync(tag, name, ct)));
		if (results.Any(r => r == true)) return true;
		return results.Any(r => r == null) ? null : false;
	}

	static async Task<bool?> ProbeMaintenanceAsync(string tag, string name, CancellationToken ct) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(15));
			string url = ReleaseDownloadBase + Uri.EscapeDataString(tag) + "/" + name + "?cb=" + Environment.TickCount64;
			using var request = new HttpRequestMessage(HttpMethod.Head, url);
			request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
			using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, cts.Token);
			if (response.StatusCode == HttpStatusCode.NotFound) return false;
			if (response.IsSuccessStatusCode) return true;
			return null;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
		catch { return null; }
	}

	public static async Task<bool> RefreshAsync(CancellationToken ct) {
		if (Interlocked.CompareExchange(ref isRefreshing, 1, 0) != 0) return false;
		try {
			List<string> tags = await ListDocsTagsAsync(ct);
			string[] docTags = tags.ToArray();
			if (docTags.Length == 0) return false;

			var results = new CatalogFetchResult?[docTags.Length];
			int offline = 0;
			using (var workCts = CancellationTokenSource.CreateLinkedTokenSource(ct)) {
				try {
					await Parallel.ForEachAsync(Enumerable.Range(0, docTags.Length),
						new ParallelOptions { MaxDegreeOfParallelism = TagProbeConcurrency, CancellationToken = workCts.Token },
						async (i, token) => {
							CatalogFetchResult result = await FetchEntryAsync(docTags[i], token);
							if (result.Status == CatalogFetchStatus.Offline) {
								Interlocked.Exchange(ref offline, 1);
								workCts.Cancel();
								return;
							}
							results[i] = result;
						});
				} catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* offline */ }
			}
			if (Volatile.Read(ref offline) != 0) return false;

			List<DownloadCatalogEntry> resolved = results
				.Where(r => r is { Status: CatalogFetchStatus.Ok, Entry: not null })
				.Select(r => r!.Entry!).ToList();
			if (resolved.Count == 0) return false;
			entries = resolved.OrderByDescending(e => e.Id, new NaturalComparer()).ToList();
			SaveCache();
			await Parallel.ForEachAsync(entries.GroupBy(e => e.GroupId),
				new ParallelOptions { MaxDegreeOfParallelism = TagProbeConcurrency, CancellationToken = ct },
				async (g, token) => {
					var latest = g.OrderByDescending(e => e.Version, new NaturalComparer()).First();
					try { await EnsureGroupIconAsync(g.Key, latest.Id, token); } catch { }
				});
			return true;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
		catch { return false; }
		finally { isRefreshing = 0; }
	}

	public static async Task<CatalogFetchResult> FetchEntryAsync(string id, CancellationToken ct) {
		var r = ResolveTag(id);
		if (r == null) return new(CatalogFetchStatus.NoData, null);
		Task<bool?> maintenanceTask = IsMaintenancePresentAsync(id, ct);
		Task<ManifestFetchResult> manifestTask = FetchManifestAsync(id, ct);
		await Task.WhenAll(maintenanceTask, manifestTask); // keduanya menelan error non-cancel
		bool? maintenance = maintenanceTask.Result;
		if (maintenance == null) return new(CatalogFetchStatus.Offline, null);
		ManifestFetchResult result = manifestTask.Result;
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