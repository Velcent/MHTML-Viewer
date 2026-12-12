using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

/// <summary>
/// Resumable multi-part docs downloader. Parts download in parallel into *.partial files,
/// resume with HTTP Range after any error, and keep retrying while the internet is reachable.
/// SHA-256 is computed while bytes stream in; parts are verified against catalog hashes and
/// renamed to final names only when size+hash check out.
///
/// Aturan maintenance (file MAINTENANCE di release, sebelah data.7z(.001)):
/// 1. File MAINTENANCE ada  -> job langsung ditandai "maintenance", worker berhenti,
///    TANPA cek hash per file di GitHub.
/// 2. File MAINTENANCE hilang -> baru cek hash GitHub vs hash di data.json:
///    - tidak ada hash yang berubah -> tidak redownload, langsung lanjut;
///    - SEMUA hash berubah -> data.json baseline diperbarui dulu, semua file lama
///      (final + partial) dibuang, download dari awal.
/// data.json ditulis dua kali: baseline (complete:false, hash katalog) SEBELUM byte pertama,
/// lalu final (complete:true, hash terukur) setelah semua part terverifikasi.
/// </summary>
internal sealed class DocsDownloader {
	const int MaxParallelParts = 2;
	const int BufferBytes = 1024 * 1024;
	const int IdleTimeoutMs = 30_000;
	const int ReportIntervalMs = 300;
	const int CatalogPollMs = 5_000;
	const int FrozenPollsFallback = 240;

	internal static readonly HttpClient Http = CreateClient();

	readonly DownloadCatalogEntry entry;
	readonly string dataDir;
	readonly IProgress<DownloadProgress> progress;
	readonly bool updateMode;
	readonly DocsManifest? existingManifest;
	readonly object gate = new();
	readonly Stopwatch clock = Stopwatch.StartNew();
	PartState[] parts;
	List<DownloadPart> baselineParts;
	bool hashWatchEnabled;
	long lastReportAt;
	long lastSpeedAt;
	long lastSpeedBytes;
	long speedBps;
	string status = "downloading";
	string message = string.Empty;

	sealed class PartState {
		public string Name = string.Empty;
		public string Url = string.Empty;
		public string FinalPath = string.Empty;
		public string PartialPath = string.Empty;
		public string? ExpectedSha256;
		public string? Sha256;
		public long Size;
		public long Done;
		public string State = "pending";
	}

	enum RemoteChangeState { Unchanged, InProgress, Changed }

	DocsDownloader(DownloadCatalogEntry entry, string dataDir, IProgress<DownloadProgress> progress, bool updateMode) {
		this.entry = entry;
		this.dataDir = dataDir;
		this.progress = progress;
		this.updateMode = updateMode;
		existingManifest = DocsManifestStore.Load(dataDir);
		// Pembanding hash GitHub = hash yang ada di data.json (kalau ada), bukan snapshot katalog.
		baselineParts = existingManifest is { Parts.Count: > 0 }
			? existingManifest.Parts.Select(p => new DownloadPart(
				p.Name, p.Size, string.IsNullOrEmpty(p.Sha256) ? null : p.Sha256)).ToList()
			: entry.Parts;
		hashWatchEnabled = baselineParts.Count > 0 && baselineParts.All(p => !string.IsNullOrWhiteSpace(p.Sha256));
		parts = BuildParts(entry.Parts);
	}

	PartState[] BuildParts(List<DownloadPart> source) => source.Select(part => {
		string name = part.Url.Split('/').Last();
		return new PartState {
			Name = name,
			Url = part.Url,
			FinalPath = Path.Combine(dataDir, name),
			PartialPath = Path.Combine(dataDir, name + ".partial"),
			ExpectedSha256 = string.IsNullOrWhiteSpace(part.Sha256) ? null : part.Sha256.ToLowerInvariant(),
			Size = part.Size
		};
	}).ToArray();

	public static async Task<DocEntry> RunAsync(
		DownloadCatalogEntry entry,
		string collectionRoot,
		IProgress<DownloadProgress> progress,
		CancellationToken ct,
		bool updateMode = false
	) {
		string dataDir = collectionRoot; // volumes live directly in download/<name>/
		Directory.CreateDirectory(dataDir);
		var downloader = new DocsDownloader(entry, dataDir, progress, updateMode);

		if (entry.Maintenance) {
			await downloader.WaitForMaintenanceEndAsync(ct);
		} else {
			downloader.ApplyStartRules();
		}
		if (downloader.parts.Length == 0)
			throw new IOException("Release " + entry.Id + " has no data parts to download.");

		await downloader.InitializeAsync(ct);
		downloader.SaveBaselineManifest();
		downloader.Report(force: true);

		try {
			while (true) {
				ct.ThrowIfCancellationRequested();
				bool maintenanceHit = await downloader.DownloadAllPartsAsync(ct);
				ct.ThrowIfCancellationRequested(); // pause/cancel user selalu menang
				if (maintenanceHit) {
					downloader.FreezePartsForMaintenance();
					await downloader.WaitForMaintenanceEndAsync(ct);
					continue;
				}
				// Semua part selesai: cek terakhir, siapa tahu MAINTENANCE muncul tepat di akhir.
				bool? maint = await DownloadCatalog.IsMaintenancePresentAsync(entry.Id, ct);
				if (maint == true) {
					await downloader.WaitForMaintenanceEndAsync(ct);
					continue;
				}
				break;
			}
		} catch (OperationCanceledException) {
			downloader.SetStatus("canceled", "Download canceled. Partial files are kept for resume.");
			throw;
		}

		foreach (PartState part in downloader.parts) {
			if (!File.Exists(part.FinalPath)) throw new IOException("Missing downloaded part: " + part.Name);
		}
		await downloader.EnsureHashesAsync(ct);

		DocsManifestStore.Save(dataDir, new DocsManifest {
			CatalogId = entry.Id,
			Name = entry.Name,
			UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
			Complete = true,
			Parts = downloader.parts.Select(p => new DocsManifestPart {
				Name = p.Name,
				Size = new FileInfo(p.FinalPath).Length,
				Sha256 = p.Sha256!
			}).ToList()
		});

		downloader.SetStatus("done", "Download complete.");
		return new DocEntry {
			Name = entry.Name,
			Root = collectionRoot,
			ArchiveDir = dataDir,
			IsArchive = true,
			Source = "download",
			CatalogId = entry.Id
		};
	}

	/// <summary>
	/// Cek awal (tanpa maintenance): hash GitHub vs hash data.json.
	/// Semua hash berubah -> buang semua file lama, download dari awal dengan baseline baru.
	/// Tidak ada yang berubah (atau belum semua) -> lanjut tanpa redownload.
	/// </summary>
	void ApplyStartRules() {
		if (existingManifest is not { Parts.Count: > 0 }) return; // download baru: tidak ada pembanding
		bool anyComparable = false;
		bool allDifferent = true;
		foreach (DownloadPart part in entry.Parts) {
			if (string.IsNullOrWhiteSpace(part.Sha256)) continue;
			DocsManifestPart? local = existingManifest.Parts.FirstOrDefault(p =>
				p.Name.Equals(PartName(part), StringComparison.OrdinalIgnoreCase));
			anyComparable = true;
			if (local != null && !string.IsNullOrEmpty(local.Sha256) &&
				local.Sha256.Equals(part.Sha256, StringComparison.OrdinalIgnoreCase)) {
				allDifferent = false; // satu hash saja masih sama = bukan update
				break;
			}
		}
		if (anyComparable && allDifferent) {
			ResetAllParts();
			baselineParts = entry.Parts; // data.json baseline baru ditulis sebelum byte pertama
		}
	}

	void ResetAllParts() {
		foreach (PartState part in parts) {
			try { if (File.Exists(part.FinalPath)) File.Delete(part.FinalPath); } catch { }
			try { if (File.Exists(part.PartialPath)) File.Delete(part.PartialPath); } catch { }
			part.Done = 0;
			part.Sha256 = null;
			part.State = "pending";
		}
	}

	static HttpClient CreateClient() {
		var handler = new SocketsHttpHandler {
			AllowAutoRedirect = true,
			AutomaticDecompression = DecompressionMethods.None,
			ConnectTimeout = TimeSpan.FromSeconds(20),
			PooledConnectionLifetime = TimeSpan.FromMinutes(10),
			MaxConnectionsPerServer = MaxParallelParts + 2
		};
		var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
		client.DefaultRequestHeaders.UserAgent.ParseAdd("MHTMLViewer");
		return client;
	}

	string? FindManifestHash(string name, long size) {
		// Baseline complete:false berisi hash harapan, bukan hash file yang sudah terverifikasi.
		if (existingManifest is not { Complete: true }) return null;
		return existingManifest.Parts.FirstOrDefault(p =>
			p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Size == size)?.Sha256;
	}

	async Task InitializeAsync(CancellationToken ct) {
		foreach (PartState part in parts) {
			if (part.Size <= 0) part.Size = await TryGetRemoteSizeAsync(part.Url, ct);

			if (File.Exists(part.FinalPath)) {
				long length = new FileInfo(part.FinalPath).Length;
				bool sizeOk = part.Size <= 0 || length == part.Size;
				string? knownHash = FindManifestHash(part.Name, length);
				bool keep;
				if (updateMode) {
					if (part.ExpectedSha256 != null) {
						SetStatus("verifying", $"Checking {part.Name}...");
						string hash = knownHash ?? await HashFileAsync(part.FinalPath, ct);
						keep = sizeOk && hash == part.ExpectedSha256;
						if (keep) part.Sha256 = hash;
					} else {
						keep = false; // hash per-part tidak diketahui: unduh ulang saat update
					}
				} else {
					keep = sizeOk;
					if (keep && part.ExpectedSha256 != null) {
						SetStatus("verifying", $"Checking {part.Name}...");
						string hash = knownHash ?? await HashFileAsync(part.FinalPath, ct);
						keep = hash == part.ExpectedSha256;
						if (keep) part.Sha256 = hash;
					} else if (keep) {
						part.Sha256 = knownHash;
					}
				}
				if (keep) {
					part.Done = length;
					part.State = "done";
					continue;
				}
				File.Delete(part.FinalPath);
				if (File.Exists(part.PartialPath)) File.Delete(part.PartialPath);
			}

			if (updateMode && File.Exists(part.PartialPath)) {
				File.Delete(part.PartialPath); // partial versi lama tidak boleh di-resume
			}
			if (File.Exists(part.PartialPath)) {
				long length = new FileInfo(part.PartialPath).Length;
				if (part.Size > 0 && length > part.Size) {
					File.Delete(part.PartialPath);
					length = 0;
				}
				part.Done = length;
			}
		}
		SetStatus("downloading", string.Empty);
	}

	async Task EnsureHashesAsync(CancellationToken ct) {
		PartState[] missing = parts.Where(p => string.IsNullOrEmpty(p.Sha256)).ToArray();
		if (missing.Length == 0) return;
		SetStatus("verifying", "Computing checksums...");
		foreach (PartState part in missing) {
			SetStatus("verifying", $"Hashing {part.Name}...");
			part.Sha256 = await HashFileAsync(part.FinalPath, ct);
		}
	}

	/// <summary>Unduh semua part tersisa. Return true kalau watcher menghentikannya karena maintenance.</summary>
	async Task<bool> DownloadAllPartsAsync(CancellationToken ct) {
		using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		Task watcher = WatchReleaseAsync(watchCts.Token, runCts);
		try {
			await Parallel.ForEachAsync(
				parts.Where(p => p.State != "done"),
				new ParallelOptions { MaxDegreeOfParallelism = MaxParallelParts, CancellationToken = runCts.Token },
				(part, token) => new ValueTask(DownloadPartWithRetryAsync(part, token)));
			return false;
		} catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
			return true; // watcher menghentikan worker: masuk mode maintenance
		} finally {
			watchCts.Cancel();
			try { await watcher; } catch (OperationCanceledException) { }
			runCts.Cancel();
		}
	}

	/// <summary>Poll file MAINTENANCE via HEAD (bukan API). Hanya file itu yang memicu maintenance.</summary>
	async Task WatchReleaseAsync(CancellationToken watchCt, CancellationTokenSource runCts) {
		while (!watchCt.IsCancellationRequested) {
			await Task.Delay(CatalogPollMs, watchCt);
			bool? present = await DownloadCatalog.IsMaintenancePresentAsync(entry.Id, watchCt);
			if (present != true) continue; // false / null: download jalan terus
			SetStatus("maintenance", "Under maintenance. Download pending - it resumes automatically when maintenance ends.");
			runCts.Cancel();
			return;
		}
	}

	/// <summary>Bandingkan hash rilis GitHub dengan hash yang tercatat di data.json (baseline).</summary>
	RemoteChangeState CompareWithBaseline(List<DownloadPart> remoteParts) {
		if (!hashWatchEnabled || remoteParts.Count == 0) return RemoteChangeState.Unchanged;
		bool allDigests = remoteParts.All(p => !string.IsNullOrWhiteSpace(p.Sha256));
		bool allNamesPresent = baselineParts.All(b => remoteParts.Any(r =>
			PartName(r).Equals(PartName(b), StringComparison.OrdinalIgnoreCase)));
		int matched = remoteParts.Count(r => {
			DownloadPart? local = baselineParts.FirstOrDefault(b =>
				PartName(b).Equals(PartName(r), StringComparison.OrdinalIgnoreCase));
			return local != null && string.Equals(local.Sha256, r.Sha256, StringComparison.OrdinalIgnoreCase);
		});
		if (!allDigests || !allNamesPresent) return RemoteChangeState.InProgress; // publikasi belum lengkap
		if (matched == remoteParts.Count && remoteParts.Count == baselineParts.Count) return RemoteChangeState.Unchanged;
		if (matched == 0) return RemoteChangeState.Changed; // semua hash sudah berubah
		return RemoteChangeState.InProgress;                // baru sebagian yang berubah
	}

	/// <summary>
	/// Fase 1: tunggu file MAINTENANCE hilang (HEAD tiap 5 detik, tanpa cek hash).
	/// Fase 2: setelah hilang, baru cek hash GitHub vs data.json (API + ETag).
	///         Semua hash berubah -> AdoptRemote (data.json baru + download dari awal).
	///         Tidak ada yang berubah -> lanjut tanpa redownload.
	/// Rate limit / offline ditangani dengan backoff dan pesan yang benar, tidak stuck.
	/// </summary>
	async Task WaitForMaintenanceEndAsync(CancellationToken ct) {
		SetStatus("maintenance", "Docs are under maintenance. Waiting for maintenance to end...");
		string? lastSignature = null;
		int frozenPolls = 0;
		int backoffMs = CatalogPollMs;
		bool maintenanceCleared = false;
		bool bustNextFetch = false;

		while (true) {
			ct.ThrowIfCancellationRequested();

			// ---- Fase 1: keberadaan file MAINTENANCE (HEAD, tanpa API) ----
			if (!maintenanceCleared) {
				bool? present = await DownloadCatalog.IsMaintenancePresentAsync(entry.Id, ct);
				if (present == true) {
					SetStatus("maintenance", "Data are under maintenance. Waiting...");
					await Task.Delay(CatalogPollMs, ct);
					continue;
				}
				if (present == null) {
					SetStatus("maintenance", "Cannot reach GitHub - retrying...");
					await Task.Delay(CatalogPollMs, ct);
					continue;
				}
				maintenanceCleared = true;
				bustNextFetch = true;
				SetStatus("maintenance", "Checking GitHub hashes vs data.json...");
			}

			// ---- Fase 2: cek hash (API + ETag). TIDAK boleh mengunci download. ----
			CatalogFetchResult result = await DownloadCatalog.FetchEntryAsync(entry.Id, ct, bustNextFetch);
			bustNextFetch = false;
			DownloadCatalogEntry? remote = result.Entry;
			bool usable = result.Status == CatalogFetchStatus.Ok && remote != null && remote.Parts.Count > 0;

			if (!usable) {
				// API rate-limited / offline / belum ada data: pakai katalog terakhir, lanjut download.
				DownloadCatalogEntry? fallback = DownloadCatalog.Find(entry.Id) ?? entry;
				if (fallback.Parts.Count > 0) {
					SetStatus("downloading", result.Status == CatalogFetchStatus.RateLimited
						? "GitHub API rate limited - continuing with the last known catalog; each part is still hash-verified."
						: "GitHub metadata unavailable - continuing with the last known catalog.");
					ResolveWithCatalog(fallback);
					return;
				}
				// Benar-benar belum punya katalog: backoff singkat (cap 60s), bukan menunggu reset penuh.
				int waitMs = result.Status == CatalogFetchStatus.RateLimited
					? Math.Min(result.RetryAfterSeconds * 1000, 60_000)
					: backoffMs;
				SetStatus("maintenance", $"Waiting for GitHub metadata - retrying in {waitMs / 1000}s...");
				await Task.Delay(waitMs, ct);
				backoffMs = Math.Min(backoffMs * 2, 60_000);
				continue;
			}
			backoffMs = CatalogPollMs;

			if (remote!.Maintenance) {
				// HEAD adalah sumber kebenaran maintenance; API bisa basi ±60 detik.
				bool? confirmed = await DownloadCatalog.IsMaintenancePresentAsync(entry.Id, ct);
				if (confirmed == true) {
					maintenanceCleared = false;
					lastSignature = null;
					frozenPolls = 0;
				} else {
					bustNextFetch = true; // API masih bilang maintenance padahal HEAD 404: paksa fetch segar
				}
				continue;
			}
			if (baselineParts.Count == 0) { AdoptRemote(remote); return; }

			string signature = string.Join("|", remote.Parts.Select(p => PartName(p) + ":" + (p.Sha256 ?? p.Size.ToString())));
			frozenPolls = signature == lastSignature ? frozenPolls + 1 : 0;
			lastSignature = signature;

			bool releaseComplete = remote.Parts.All(p => !string.IsNullOrWhiteSpace(p.Sha256))
				&& baselineParts.All(b => remote.Parts.Any(r => PartName(r).Equals(PartName(b), StringComparison.OrdinalIgnoreCase)));
			if (releaseComplete || frozenPolls >= FrozenPollsFallback) {
				ResolveWithCatalog(remote);
				return;
			}
			SetStatus("maintenance", "Maintenance ended - waiting for GitHub to finish publishing the data files/hashes...");
			await Task.Delay(CatalogPollMs, ct);
		}
	}

	/// <summary>Putuskan pakai katalog ini: semua hash berubah -> download dari awal; selain itu lanjut tanpa redownload.</summary>
	void ResolveWithCatalog(DownloadCatalogEntry remote) {
		if (baselineParts.Count == 0) { AdoptRemote(remote); return; }
		bool releaseComplete = remote.Parts.All(p => !string.IsNullOrWhiteSpace(p.Sha256))
			&& baselineParts.All(b => remote.Parts.Any(r => PartName(r).Equals(PartName(b), StringComparison.OrdinalIgnoreCase)));
		if (releaseComplete && CompareWithBaseline(remote.Parts) == RemoteChangeState.Changed) {
			AdoptRemote(remote);
			return;
		}
		SetStatus("downloading", "Maintenance ended - GitHub hashes unchanged, resuming...");
	}

	/// <summary>
	/// Semua hash berubah: buang SEMUA file versi lama (final + partial), tulis data.json
	/// baseline baru SEBELUM download, lalu unduh dari awal dengan part rilis terbaru.
	/// </summary>
	void AdoptRemote(DownloadCatalogEntry remote) {
		SetStatus("verifying", "Maintenance ended - all hashes changed. Updating data.json and restarting the download...");
		foreach (PartState old in parts) {
			try { if (File.Exists(old.FinalPath)) File.Delete(old.FinalPath); } catch { }
			try { if (File.Exists(old.PartialPath)) File.Delete(old.PartialPath); } catch { }
		}
		parts = BuildParts(remote.Parts.OrderBy(p => PartName(p), StringComparer.Ordinal).ToList());
		baselineParts = remote.Parts;
		hashWatchEnabled = parts.Length > 0 && parts.All(p => p.ExpectedSha256 != null);
		SaveBaselineManifest();
		DownloadCatalog.AdoptEntry(remote);
		SetStatus("downloading", "data.json updated - downloading the new files from scratch...");
	}

	/// <summary>data.json awal: hash katalog yang dipakai job ini, complete:false sampai semua part selesai.</summary>
	void SaveBaselineManifest() {
		DocsManifestStore.Save(dataDir, new DocsManifest {
			CatalogId = entry.Id,
			Name = entry.Name,
			UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
			Complete = false,
			Parts = baselineParts.Select(p => new DocsManifestPart {
				Name = PartName(p),
				Size = p.Size,
				Sha256 = p.Sha256 ?? string.Empty
			}).ToList()
		});
	}

	void FreezePartsForMaintenance() {
		lock (gate) {
			foreach (PartState part in parts)
				if (part.State != "done") part.State = "pending";
		}
		Report(force: true);
	}

	static string PartName(DownloadPart part) => part.Url.Split('/').Last();

	async Task DownloadPartWithRetryAsync(PartState part, CancellationToken ct) {
		int attempt = 0;
		while (true) {
			ct.ThrowIfCancellationRequested();
			try {
				lock (gate) part.State = "downloading";
				await DownloadPartOnceAsync(part, ct);
				lock (gate) part.State = "done";
				Report(force: true);
				return;
			} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
				throw;
			} catch (Exception ex) {
				attempt++;
				lock (gate) part.State = "error";
				if (await IsOnlineAsync(ct)) {
					int delayMs = Math.Min(30_000, 1000 * (1 << Math.Min(attempt, 5)));
					SetStatus("retrying", $"{part.Name}: {ex.Message} - retry in {delayMs / 1000}s");
					await Task.Delay(delayMs, ct);
				} else {
					SetStatus("waiting", "Internet unavailable - waiting to resume...");
					while (!await IsOnlineAsync(ct)) {
						await Task.Delay(5000, ct);
					}
					attempt = 0;
				}
				SetStatus("downloading", string.Empty);
			}
		}
	}

	async Task DownloadPartOnceAsync(PartState part, CancellationToken ct) {
		long existing = File.Exists(part.PartialPath) ? new FileInfo(part.PartialPath).Length : 0;
		if (part.Size > 0 && existing > part.Size) {
			File.Delete(part.PartialPath);
			existing = 0;
		}
		lock (gate) part.Done = existing;
		if (part.Size > 0 && existing == part.Size) {
			// Sudah lengkap: verifikasi lalu finalize TANPA network.
			string preHash = await HashFileAsync(part.PartialPath, ct);
			if (part.ExpectedSha256 == null || preHash == part.ExpectedSha256) {
				part.Sha256 = preHash;
				lock (gate) part.Done = existing;
				FinalizePart(part);
				return;
			}
			File.Delete(part.PartialPath);
			existing = 0;
			lock (gate) part.Done = 0;
		}

		using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		headerCts.CancelAfter(TimeSpan.FromSeconds(60));
		using var request = new HttpRequestMessage(HttpMethod.Get, part.Url);
		if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
		using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);

		if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) {
			File.Delete(part.PartialPath);
			lock (gate) part.Done = 0;
			await DownloadPartOnceAsync(part, ct);
			return;
		}
		if (response.StatusCode == HttpStatusCode.PartialContent && existing == 0) {
			throw new IOException("Unexpected partial response for a fresh download.");
		}

		bool append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
		if (!append) {
			existing = 0;
			lock (gate) part.Done = 0;
		}
		response.EnsureSuccessStatusCode();

		if (append && response.Content.Headers.ContentRange is ContentRangeHeaderValue range &&
			range.From.HasValue && range.From.Value != existing) {
			File.Delete(part.PartialPath);
			throw new IOException("Server returned an unexpected range; restarting part.");
		}
		if (part.Size <= 0) {
			long? total = append ? response.Content.Headers.ContentRange?.Length : response.Content.Headers.ContentLength;
			if (total is > 0) part.Size = total.Value;
		}

		using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		if (append) {
			using var pre = new FileStream(part.PartialPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
			byte[] preBuffer = new byte[BufferBytes];
			int preRead;
			while ((preRead = await pre.ReadAsync(preBuffer, ct)) > 0) {
				sha.AppendData(preBuffer, 0, preRead);
			}
		}

		using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		idleCts.CancelAfter(IdleTimeoutMs);
		using Stream remote = await response.Content.ReadAsStreamAsync(idleCts.Token);
		using (var file = new FileStream(part.PartialPath, append ? FileMode.Append : FileMode.Create,
			FileAccess.Write, FileShare.Read, BufferBytes, useAsync: true)) {
			byte[] buffer = new byte[BufferBytes];
			while (true) {
				int read = await remote.ReadAsync(buffer, idleCts.Token);
				if (read <= 0) break;
				idleCts.CancelAfter(IdleTimeoutMs);
				await file.WriteAsync(buffer.AsMemory(0, read), idleCts.Token);
				sha.AppendData(buffer, 0, read);
				lock (gate) part.Done += read;
				Report(force: false);
			}
			await file.FlushAsync(ct);
		}

		if (part.Size > 0 && part.Done != part.Size) {
			throw new IOException($"Incomplete part ({part.Done}/{part.Size} bytes).");
		}
		string hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
		if (part.ExpectedSha256 != null && hash != part.ExpectedSha256) {
			File.Delete(part.PartialPath);
			lock (gate) part.Done = 0;
			throw new IOException($"Checksum mismatch for {part.Name}; re-downloading.");
		}
		part.Sha256 = hash;
		FinalizePart(part);
	}

	void FinalizePart(PartState part) {
		File.Move(part.PartialPath, part.FinalPath, overwrite: true);
		long length = part.Size > 0 ? part.Size : new FileInfo(part.FinalPath).Length;
		lock (gate) {
			part.Size = length;
			part.Done = length;
			part.State = "done";
		}
	}

	internal static async Task<string> HashFileAsync(string path, CancellationToken ct) {
		using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
		byte[] buffer = new byte[BufferBytes];
		while (true) {
			int read = await file.ReadAsync(buffer, ct);
			if (read <= 0) break;
			sha.AppendData(buffer, 0, read);
		}
		return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
	}

	static async Task<long> TryGetRemoteSizeAsync(string url, CancellationToken ct) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(15));
			using var request = new HttpRequestMessage(HttpMethod.Head, url);
			using HttpResponseMessage response = await Http.SendAsync(request, cts.Token);
			return response.Content.Headers.ContentLength ?? 0;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		} catch {
			return 0;
		}
	}

	internal static async Task<bool> IsOnlineAsync(CancellationToken ct) {
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(8));
			using var request = new HttpRequestMessage(HttpMethod.Head, "https://github.com");
			using HttpResponseMessage response = await Http.SendAsync(request, cts.Token);
			return true;
		} catch (OperationCanceledException) when (ct.IsCancellationRequested) {
			throw;
		} catch {
			return false;
		}
	}

	void SetStatus(string nextStatus, string nextMessage) {
		lock (gate) {
			status = nextStatus;
			message = nextMessage;
		}
		Report(force: true);
	}

	void Report(bool force) {
		lock (gate) {
			long now = clock.ElapsedMilliseconds;
			if (!force && now - lastReportAt < ReportIntervalMs) return;
			lastReportAt = now;

			long done = 0, total = 0;
			var partProgress = new List<DownloadPartProgress>(parts.Length);
			foreach (PartState part in parts) {
				done += part.Done;
				total += part.Size > 0 ? part.Size : part.Done;
				partProgress.Add(new DownloadPartProgress(part.Name, part.Size, part.Done, part.State));
			}

			if (lastSpeedAt == 0) {
				lastSpeedAt = now;
				lastSpeedBytes = done;
			} else if (now - lastSpeedAt >= 900) {
				long instant = (done - lastSpeedBytes) * 1000 / Math.Max(1, now - lastSpeedAt);
				speedBps = speedBps == 0 ? instant : (speedBps * 2 + instant) / 3;
				lastSpeedAt = now;
				lastSpeedBytes = done;
			}

			progress.Report(new DownloadProgress(entry.Id, entry.Name, total, done, speedBps, status, message, partProgress));
		}
	}
}