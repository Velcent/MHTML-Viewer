using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

/// <summary>Info rilis terbaru (aset MHTML-Viewer.msi) + identitas aset untuk deteksi re-upload.</summary>
internal sealed record AppUpdateInfo(
	string Version, string Tag, string MsiUrl, long MsiSize, string? MsiSha256,
	long AssetId, string AssetUpdatedAt);

/// <summary>Progress + fase, supaya UI bisa显示 "Verifying..." / "Retry 2/4", bukan cuma persen.</summary>
internal sealed record AppUpdateProgress(double Percent, string Status);

/// <summary>File lengkap tapi isinya tidak cocok metadata.</summary>
internal sealed class ChecksumMismatchException(string message) : IOException(message);

internal static class AppUpdateService {
	const string LatestReleaseApi = "https://api.github.com/repos/Velcent/MHTML-Viewer/releases/latest";
#if WINDOWS
	const string MsiAssetName = "MHTML-Viewer.msi";
#elif ANDROID
	const string MsiAssetName = "MHTML-Viewer.apk";
#endif
	const int MaxAttempts = 4;             // batas percobaan jaringan
	const int MaxChecksumFailures = 2;     // batas gagal checksum (setelah metadata di-refresh)
	const int MaxOfflineWaitMs = 120_000;  // batas nunggu internet

	public static string ManualDownloadUrl => "https://github.com/Velcent/MHTML-Viewer/releases/latest";

	// KUNCI: selalu 4 komponen. "2.26.12121" vs "2.26.12121.0" dulu dianggap beda.
	public static Version NormalizeVersion(string text) {
		string[] p = text.Trim().TrimStart('v', 'V').Split('.', '-');
		int Get(int i) => i < p.Length && int.TryParse(p[i], out int v) && v >= 0 ? v : 0;
		return new Version(Get(0), Get(1), Get(2), Get(3));
	}
	public static bool IsNewer(string remote, string current) => NormalizeVersion(remote) > NormalizeVersion(current);

	public static Task<AppUpdateInfo?> CheckAsync(string currentVersion, CancellationToken ct)
		=> CheckCoreAsync(currentVersion, requireNewer: true, ct);

	static async Task<AppUpdateInfo?> CheckCoreAsync(string currentVersion, bool requireNewer, CancellationToken ct) {
		using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
		request.Headers.Accept.ParseAdd("application/vnd.github+json");
		request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
		using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, ct);
		if (!response.IsSuccessStatusCode) return null;

		using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
		string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
		string versionText = tag.TrimStart('v', 'V');
		if (requireNewer && !IsNewer(versionText, currentVersion)) return null;

		foreach (JsonElement asset in doc.RootElement.GetProperty("assets").EnumerateArray()) {
			if (!string.Equals(asset.GetProperty("name").GetString(), MsiAssetName, StringComparison.OrdinalIgnoreCase)) continue;
			string url = asset.GetProperty("browser_download_url").GetString() ?? "";
			if (url.Length == 0) return null;
			long size = asset.TryGetProperty("size", out JsonElement s) ? s.GetInt64() : 0;
			long id = asset.TryGetProperty("id", out JsonElement i) ? i.GetInt64() : 0;
			string updated = asset.TryGetProperty("updated_at", out JsonElement u) ? u.GetString() ?? "" : "";
			string? sha = null;
			if (asset.TryGetProperty("digest", out JsonElement d)) {
				string digest = d.GetString() ?? "";
				if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = digest[7..].ToLowerInvariant();
			}
			return new AppUpdateInfo(versionText, tag, url, size, sha, id, updated);
		}
		return null;
	}

	public static async Task<string> DownloadMsiAsync(AppUpdateInfo update, IProgress<AppUpdateProgress>? progress, CancellationToken ct) {
		string dir = Path.Combine(AppPaths.TempDirectory, "updates");
		Directory.CreateDirectory(dir);

		AppUpdateInfo info = update;
#if WINDOWS
		string finalPath = Path.Combine(dir, $"MHTML-Viewer-{info.Version}.msi");
#elif ANDROID
		string finalPath = Path.Combine(dir, $"MHTML-Viewer-{info.Version}.apk");
#endif
		string partialPath = finalPath + ".partial";

		// Cache lama diverifikasi HASH, bukan cuma ukuran.
		if (File.Exists(finalPath)) {
			progress?.Report(new(1, "Verifying cached MSI..."));
			if (info.MsiSha256 == null || await DocsDownloader.HashFileAsync(finalPath, ct) == info.MsiSha256) return finalPath;
			File.Delete(finalPath);
		}

		int attempt = 0, checksumFailures = 0;
		string lastError = "unknown";

		while (true) {
			ct.ThrowIfCancellationRequested();
			if (attempt >= MaxAttempts)
				throw new IOException($"Gagal setelah {MaxAttempts} percobaan ({lastError}). Unduh manual: {ManualDownloadUrl}");
			attempt++;

			try {
				long existing = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
				if (info.MsiSize > 0 && existing > info.MsiSize) { File.Delete(partialPath); existing = 0; }

				// Ukuran sudah penuh: JANGAN kirim Range (dulu memicu 416 → hapus → ulang dari 0).
				if (info.MsiSize > 0 && existing == info.MsiSize) {
					progress?.Report(new(1, "Verifying..."));
					string h = await DocsDownloader.HashFileAsync(partialPath, ct);
					if (info.MsiSha256 == null || h == info.MsiSha256) {
						File.Move(partialPath, finalPath, overwrite: true);
						progress?.Report(new(1, "Done"));
						return finalPath;
					}
					throw new ChecksumMismatchException("MSI checksum mismatch.");
				}

				using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
				headerCts.CancelAfter(TimeSpan.FromSeconds(60));
				using var request = new HttpRequestMessage(HttpMethod.Get, info.MsiUrl);
				request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
				if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
				using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);

				if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) {
					File.Delete(partialPath);
					continue; // ulang dari nol, tanpa rekursi
				}
				response.EnsureSuccessStatusCode();

				// Proxy / captive portal / kuota habis → yang datang HTML, bukan MSI.
				string media = response.Content.Headers.ContentType?.MediaType ?? "";
				if (media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || media.Contains("html", StringComparison.OrdinalIgnoreCase))
					throw new IOException("Server mengirim halaman HTML, bukan MSI (proxy/captive portal/kuota habis).");

				bool append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
				if (!append) existing = 0;
				long total = info.MsiSize > 0 ? info.MsiSize
					: (append ? response.Content.Headers.ContentRange?.Length ?? 0 : response.Content.Headers.ContentLength ?? 0);

				if (append && response.Content.Headers.ContentRange is { From: long from } && from != existing) {
					File.Delete(partialPath);
					throw new IOException("Range tidak sesuai; mengulang dari awal.");
				}
				if (!append && response.Content.Headers.ContentLength is long served && info.MsiSize > 0 && served != info.MsiSize)
					throw new ChecksumMismatchException($"Ukuran aset berubah ({served} vs {info.MsiSize}).");

				using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
				idleCts.CancelAfter(TimeSpan.FromSeconds(30));
				using Stream remote = await response.Content.ReadAsStreamAsync(idleCts.Token);
				using (var file = new FileStream(partialPath, append ? FileMode.Append : FileMode.Create,
					FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true)) {
					byte[] buffer = new byte[1 << 20];
					long done = existing;
					while (true) {
						int read = await remote.ReadAsync(buffer, idleCts.Token);
						if (read <= 0) break;
						idleCts.CancelAfter(TimeSpan.FromSeconds(30));
						await file.WriteAsync(buffer.AsMemory(0, read), idleCts.Token);
						done += read;
						if (total > 0) progress?.Report(new(Math.Min(1.0, done * 1.0 / total), "Downloading..."));
					}
					await file.FlushAsync(ct);
					if (total > 0 && done != total) throw new IOException($"Incomplete MSI download ({done}/{total}).");
				}
				// baru verifikasi + move
				progress?.Report(new(1, "Verifying..."));
				string hash = await DocsDownloader.HashFileAsync(partialPath, ct);
				if (info.MsiSha256 != null && hash != info.MsiSha256) throw new ChecksumMismatchException("MSI checksum mismatch.");

				File.Move(partialPath, finalPath, overwrite: true);
				progress?.Report(new(1, "Done"));
				return finalPath;
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
			catch (ChecksumMismatchException ex) {
				checksumFailures++;
				lastError = ex.Message;
				// Metadata bisa basi (dev re-upload aset). Ambil ulang SEBELUM mutuskan retry.
				progress?.Report(new(0, "Re-checking release metadata..."));
				AppUpdateInfo? fresh = null;
				try { fresh = await CheckCoreAsync(info.Version, requireNewer: false, ct); } catch { /* offline */ }
				if (fresh != null && (fresh.AssetId != info.AssetId || fresh.MsiSize != info.MsiSize || fresh.MsiSha256 != info.MsiSha256)) {
					info = fresh;
					finalPath = Path.Combine(dir, $"MHTML-Viewer-{info.Version}.msi");
					partialPath = finalPath + ".partial";
					if (File.Exists(partialPath)) File.Delete(partialPath);
					attempt = 0; checksumFailures = 0;
					continue;
				}
				if (File.Exists(partialPath)) File.Delete(partialPath);
				if (checksumFailures >= MaxChecksumFailures)
					throw new IOException($"Checksum MSI gagal terus padahal metadata sudah terbaru — kemungkinan antivirus/proxy/ISP mengubah file. Unduh manual: {ManualDownloadUrl}");
				progress?.Report(new(0, $"Checksum mismatch - retry {checksumFailures}/{MaxChecksumFailures}"));
			}
			catch (Exception ex) {
				lastError = ex.Message;
				progress?.Report(new(0, $"Retry {attempt}/{MaxAttempts}: {ex.Message}"));
				if (await DocsDownloader.IsOnlineAsync(ct)) {
					await Task.Delay(Math.Min(15_000, 1000 * (1 << Math.Min(attempt, 4))), ct);
				} else {
					var sw = Stopwatch.StartNew();
					while (!await DocsDownloader.IsOnlineAsync(ct)) {
						if (sw.ElapsedMilliseconds > MaxOfflineWaitMs) throw new IOException($"Offline terlalu lama. {lastError}");
						await Task.Delay(5000, ct);
					}
				}
			}
		}
	}

	/// <summary>installDir = folder app yang SEDANG jalan. Tanpa trailing backslash supaya tidak jadi \" .</summary>
	public static void LaunchInstaller(string msiPath, bool silent, string? installDir, bool sameVersionInstalled) {
#if WINDOWS
		string log = Path.Combine(Path.GetDirectoryName(msiPath)!, $"install-{DateTime.Now:yyyyMMdd-HHmmss}.log");
		var args = new StringBuilder();
		args.Append($"/i \"{msiPath}\" ");
		if (!string.IsNullOrWhiteSpace(installDir)) args.Append($"INSTALLFOLDER=\"{installDir.TrimEnd('\\')}\" ");
		if (sameVersionInstalled) args.Append("REINSTALL=ALL REINSTALLMODE=vomus ");
		args.Append($"/l*v \"{log}\" ");
		args.Append(silent ? "/passive /norestart" : "/norestart");
		Process.Start(new ProcessStartInfo { FileName = "msiexec.exe", Arguments = args.ToString(), UseShellExecute = true });
#elif ANDROID
		Native.InstallApk(msiPath); // installDir & sameVersionInstalled khusus MSI; diabaikan di Android
#endif
	}
}