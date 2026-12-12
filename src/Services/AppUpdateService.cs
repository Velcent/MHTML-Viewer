using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

/// <summary>Latest app release info resolved from GitHub (asset MHTML-Viewer.msi).</summary>
internal sealed record AppUpdateInfo(string Version, string Tag, string MsiUrl, long MsiSize, string? MsiSha256);

/// <summary>
/// Checks GitHub releases/latest for a newer app version, downloads the MSI with
/// resume + auto-retry, and launches it. Reuses DocsDownloader's HTTP client/helpers.
/// </summary>
internal static class AppUpdateService {
	const string LatestReleaseApi = "https://api.github.com/repos/Velcent/MHTML-Viewer/releases/latest";
	const string MsiAssetName = "MHTML-Viewer.msi";

	public static async Task<AppUpdateInfo?> CheckAsync(string currentVersion, CancellationToken ct) {
		using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
		request.Headers.Accept.ParseAdd("application/vnd.github+json");
		using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, ct);
		if (!response.IsSuccessStatusCode) return null;

		using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
		string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? string.Empty;
		string versionText = tag.TrimStart('v', 'V');
		if (!Version.TryParse(versionText, out Version? remote)) return null;
		if (!Version.TryParse(currentVersion, out Version? current) || remote <= current) return null;

		foreach (JsonElement asset in doc.RootElement.GetProperty("assets").EnumerateArray()) {
			if (!string.Equals(asset.GetProperty("name").GetString(), MsiAssetName, StringComparison.OrdinalIgnoreCase)) continue;
			string url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
			if (url.Length == 0) return null;
			long size = asset.TryGetProperty("size", out JsonElement sizeEl) ? sizeEl.GetInt64() : 0;
			string? sha = null;
			if (asset.TryGetProperty("digest", out JsonElement digestEl)) {
				string digest = digestEl.GetString() ?? string.Empty;
				if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = digest[7..].ToLowerInvariant();
			}
			return new AppUpdateInfo(versionText, tag, url, size, sha);
		}
		return null; // rilis lebih baru ada, tapi belum ada aset MHTML-Viewer.msi
	}

	public static async Task<string> DownloadMsiAsync(AppUpdateInfo update, IProgress<double>? progress, CancellationToken ct) {
		string dir = Path.Combine(AppPaths.TempDirectory, "updates");
		Directory.CreateDirectory(dir);
		string finalPath = Path.Combine(dir, $"MHTML-Viewer-{update.Version}.msi");
		string partialPath = finalPath + ".partial";
		if (File.Exists(finalPath) && (update.MsiSize <= 0 || new FileInfo(finalPath).Length == update.MsiSize)) return finalPath;

		int attempt = 0;
		while (true) {
			ct.ThrowIfCancellationRequested();
			try {
				long existing = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
				if (update.MsiSize > 0 && existing > update.MsiSize) { File.Delete(partialPath); existing = 0; }

				using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
				headerCts.CancelAfter(TimeSpan.FromSeconds(60));
				using var request = new HttpRequestMessage(HttpMethod.Get, update.MsiUrl);
				if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
				using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);

				if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) {
					File.Delete(partialPath);
					continue;
				}
				bool append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
				if (!append) existing = 0;
				response.EnsureSuccessStatusCode();
				long total = update.MsiSize > 0
					? update.MsiSize
					: (append ? response.Content.Headers.ContentRange?.Length ?? 0 : response.Content.Headers.ContentLength ?? 0);

				using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
				idleCts.CancelAfter(TimeSpan.FromSeconds(30));
				using Stream remote = await response.Content.ReadAsStreamAsync(idleCts.Token);
				using var file = new FileStream(partialPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1024 * 1024, useAsync: true);
				byte[] buffer = new byte[1024 * 1024];
				long done = existing;
				while (true) {
					int read = await remote.ReadAsync(buffer, idleCts.Token);
					if (read <= 0) break;
					idleCts.CancelAfter(TimeSpan.FromSeconds(30));
					await file.WriteAsync(buffer.AsMemory(0, read), idleCts.Token);
					done += read;
					if (total > 0) progress?.Report(Math.Min(1.0, done * 1.0 / total));
				}
				await file.FlushAsync(ct);

				if (total > 0 && done != total) throw new IOException("Incomplete MSI download.");
				if (update.MsiSha256 != null) {
					string hash = await DocsDownloader.HashFileAsync(partialPath, ct);
					if (hash != update.MsiSha256) {
						File.Delete(partialPath);
						throw new IOException("MSI checksum mismatch; re-downloading.");
					}
				}
				File.Move(partialPath, finalPath, overwrite: true);
				return finalPath;
			} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
				throw;
			} catch {
				attempt++;
				if (await DocsDownloader.IsOnlineAsync(ct)) {
					await Task.Delay(Math.Min(30_000, 1000 * (1 << Math.Min(attempt, 5))), ct);
				} else {
					while (!await DocsDownloader.IsOnlineAsync(ct)) await Task.Delay(5000, ct);
					attempt = 0;
				}
			}
		}
	}

	public static void LaunchInstaller(string msiPath, bool silent) {
		Process.Start(new ProcessStartInfo {
			FileName = "msiexec.exe",
			Arguments = silent ? $"/i \"{msiPath}\" /passive /norestart" : $"/i \"{msiPath}\"",
			UseShellExecute = true
		});
	}
}