using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>Info rilis app terbaru (MSI/APK) — semua metadata dari manifest.json release.</summary>
internal sealed record AppUpdateInfo(string Version, string Tag, string MsiUrl, long MsiSize, string MsiSha256);

/// <summary>Progress + fase supaya UI bisa tampil "Verifying..." / "Retry 2/4".</summary>
internal sealed record AppUpdateProgress(double Percent, string Status);

/// <summary>File lengkap tapi isinya tidak cocok manifest.</summary>
internal sealed class ChecksumMismatchException(string message) : IOException(message);

internal static class AppUpdateService {
#if WINDOWS
	const string MsiAssetName = "MHTML-Viewer.msi";
#elif ANDROID
	const string MsiAssetName = "MHTML-Viewer.apk";
#endif
	static readonly Regex AppTagPattern = new(@"^v?\d+(\.\d+)+$", RegexOptions.IgnoreCase);
	const int MaxAttempts = 4;
	const int MaxChecksumFailures = 2;
	const int MaxOfflineWaitMs = 120_000;

	public static string ManualDownloadUrl => "https://github.com/Velcent/MHTML-Viewer/releases/latest";

	public static Version NormalizeVersion(string text) {
		string[] p = text.Trim().TrimStart('v', 'V').Split('.', '-');
		int Get(int i) => i < p.Length && int.TryParse(p[i], out int v) && v >= 0 ? v : 0;
		return new Version(Get(0), Get(1), Get(2), Get(3));
	}
	public static bool IsNewer(string remote, string current) => NormalizeVersion(remote) > NormalizeVersion(current);

	public static Task<AppUpdateInfo?> CheckAsync(string currentVersion, CancellationToken ct)
		=> CheckCoreAsync(currentVersion, requireNewer: true, ct);

	static async Task<AppUpdateInfo?> CheckCoreAsync(string currentVersion, bool requireNewer, CancellationToken ct) {
		string? bestTag = await DownloadCatalog.GetLatestReleaseTagAsync(ct);
		if (bestTag == null || !AppTagPattern.IsMatch(bestTag))
			bestTag = await FindBestAppTagAsync(ct);
		if (bestTag == null) return null;
		string versionText = bestTag.TrimStart('v', 'V');
		if (requireNewer && !IsNewer(versionText, currentVersion)) return null;

		ManifestFetchResult result = await DownloadCatalog.FetchManifestAsync(bestTag, ct);
		if (result.Status != ManifestFetchStatus.Ok || result.Manifest == null) return null;
		DocsManifestPart? part = result.Manifest.Parts.FirstOrDefault(p =>
			string.Equals(p.Name, MsiAssetName, StringComparison.OrdinalIgnoreCase));
		if (part == null) return null;
		return new AppUpdateInfo(versionText, bestTag, DownloadCatalog.AssetUrl(bestTag, part.Name), part.Size, part.Sha256);
	}

	static async Task<string?> FindBestAppTagAsync(CancellationToken ct) {
		List<string> tags = await DownloadCatalog.ListReleaseTagsAsync(ct);
		string? bestTag = null;
		Version? bestVersion = null;
		foreach (string tag in tags) {
			if (!AppTagPattern.IsMatch(tag)) continue;
			Version version = NormalizeVersion(tag);
			if (bestVersion == null || version > bestVersion) { bestVersion = version; bestTag = tag; }
		}
		return bestTag;
	}

	static string PackageFileName(string version) =>
#if WINDOWS
		$"MHTML-Viewer-{version}.msi";
#elif ANDROID
		$"MHTML-Viewer-{version}.apk";
#endif

	public static async Task<string> DownloadMsiAsync(AppUpdateInfo update, IProgress<AppUpdateProgress>? progress, CancellationToken ct) {
		string dir = Path.Combine(AppPaths.TempDirectory, "updates");
		Directory.CreateDirectory(dir);

		AppUpdateInfo info = update;
		string finalPath = Path.Combine(dir, PackageFileName(info.Version));
		string partialPath = finalPath + ".partial";

		// Cache lama diverifikasi HASH dari manifest.json, bukan cuma ukuran.
		if (File.Exists(finalPath)) {
			progress?.Report(new(1, "Verifying cached package..."));
			if (await DocsDownloader.HashFileAsync(finalPath, ct) == info.MsiSha256) return finalPath;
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
				if (existing > info.MsiSize) { File.Delete(partialPath); existing = 0; }

				// Ukuran sudah penuh: JANGAN kirim Range (dulu memicu 416 → hapus → ulang dari 0).
				if (existing == info.MsiSize) {
					progress?.Report(new(1, "Verifying..."));
					string h = await DocsDownloader.HashFileAsync(partialPath, ct);
					if (h == info.MsiSha256) {
						File.Move(partialPath, finalPath, overwrite: true);
						progress?.Report(new(1, "Done"));
						return finalPath;
					}
					throw new ChecksumMismatchException("Package checksum mismatch.");
				}

				using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
				headerCts.CancelAfter(TimeSpan.FromSeconds(60));
				using var request = new HttpRequestMessage(HttpMethod.Get, info.MsiUrl);
				request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
				if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
				using HttpResponseMessage response = await DocsDownloader.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);

				if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) {
					File.Delete(partialPath);
					continue;
				}
				response.EnsureSuccessStatusCode();

				// Proxy / captive portal / kuota habis → yang datang HTML, bukan paket.
				string media = response.Content.Headers.ContentType?.MediaType ?? "";
				if (media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || media.Contains("html", StringComparison.OrdinalIgnoreCase))
					throw new IOException("Server mengirim halaman HTML, bukan paket (proxy/captive portal/kuota habis).");

				bool append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
				if (!append) existing = 0;

				if (append && response.Content.Headers.ContentRange is { From: long from } && from != existing) {
					File.Delete(partialPath);
					throw new IOException("Range tidak sesuai; mengulang dari awal.");
				}
				if (!append && response.Content.Headers.ContentLength is long served && served != info.MsiSize)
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
						progress?.Report(new(Math.Min(1.0, done * 1.0 / info.MsiSize), "Downloading..."));
					}
					await file.FlushAsync(ct);
					if (done != info.MsiSize) throw new IOException($"Incomplete package download ({done}/{info.MsiSize}).");
				}

				progress?.Report(new(1, "Verifying..."));
				string hash = await DocsDownloader.HashFileAsync(partialPath, ct);
				if (hash != info.MsiSha256) throw new ChecksumMismatchException("Package checksum mismatch.");

				File.Move(partialPath, finalPath, overwrite: true);
				progress?.Report(new(1, "Done"));
				return finalPath;
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
			catch (ChecksumMismatchException ex) {
				checksumFailures++;
				lastError = ex.Message;
				// Manifest bisa basi (dev re-upload aset). Ambil ulang SEBELUM mutuskan retry.
				progress?.Report(new(0, "Re-checking manifest.json..."));
				AppUpdateInfo? fresh = null;
				try { fresh = await CheckCoreAsync(info.Version, requireNewer: false, ct); } catch { /* offline */ }
				if (fresh != null && (fresh.MsiUrl != info.MsiUrl || fresh.MsiSize != info.MsiSize || fresh.MsiSha256 != info.MsiSha256)) {
					info = fresh;
					finalPath = Path.Combine(dir, PackageFileName(info.Version));
					partialPath = finalPath + ".partial";
					if (File.Exists(partialPath)) File.Delete(partialPath);
					attempt = 0; checksumFailures = 0;
					continue;
				}
				if (File.Exists(partialPath)) File.Delete(partialPath);
				if (checksumFailures >= MaxChecksumFailures)
					throw new IOException($"Checksum paket gagal terus padahal manifest.json sudah terbaru — kemungkinan antivirus/proxy/ISP mengubah file. Unduh manual: {ManualDownloadUrl}");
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
		Native.InstallApk(msiPath);
#endif
	}
}