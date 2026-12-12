using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

/// <summary>
/// Resumable multi-part docs downloader. Parts download in parallel into *.partial files,
/// resume with HTTP Range after any error, and keep retrying while the internet is reachable.
/// SHA-256 is computed while bytes stream in; parts are verified against catalog hashes and
/// renamed to final names only when size+hash check out.
/// data.json is saved BEFORE the first byte downloads (baseline = initial catalog hashes,
/// complete:false) and rewritten with measured hashes once everything finishes (complete:true).
/// While downloading, the GitHub release is polled: when any part hash changes (docs update /
/// maintenance in progress), all workers stop and the job waits until EVERY hash has changed
/// (or the release stops changing), then the new data.json baseline is saved and the download
/// resumes automatically with the new files.
/// </summary>
internal sealed class DocsDownloader {
	const int MaxParallelParts = 2;
	const int BufferBytes = 1024 * 1024;
	const int IdleTimeoutMs = 30_000;
	const int ReportIntervalMs = 300;
	const int CatalogPollMs = 30_000;      // interval cek hash release GitHub saat download
	const int StablePollsToAccept = 8;     // ~4 menit: rilis lengkap & diam = update selesai
	const int FrozenPollsFallback = 40;    // ~20 menit: rilis diam total = pakai kondisi terakhir (anti-hang)

	internal static readonly HttpClient Http = CreateClient();

	readonly DownloadCatalogEntry entry;
	readonly string dataDir;
	readonly IProgress<DownloadProgress> progress;
	readonly bool updateMode;
	readonly DocsManifest? existingManifest;
	readonly object gate = new();
	readonly Stopwatch clock = Stopwatch.StartNew();
	PartState[] parts;
	List<DownloadPart> baselineParts;      // hash awal yang tercatat di data.json baseline
	readonly bool hashWatchEnabled;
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
		baselineParts = entry.Parts;
		hashWatchEnabled = entry.Parts.Count > 0 && entry.Parts.All(p => !string.IsNullOrWhiteSpace(p.Sha256));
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
		await downloader.InitializeAsync(ct);
		downloader.SaveBaselineManifest(); // data.json awal: hash pembanding selama download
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
				// Semua part selesai: satu cek terakhir, siapa tahu rilis berubah tepat di akhir.
				DownloadCatalogEntry? remote = downloader.hashWatchEnabled
					? await DownloadCatalog.FetchEntryAsync(entry.Id, ct)
					: null;
				if (remote != null && downloader.CompareWithBaseline(remote.Parts) != RemoteChangeState.Unchanged) {
					await downloader.WaitForMaintenanceEndAsync(ct, remote);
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
		Task watcher = hashWatchEnabled ? WatchReleaseAsync(watchCts.Token, runCts) : Task.CompletedTask;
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

	/// <summary>Poll rilis GitHub selama download; satu hash berubah = cancel worker (maintenance).</summary>
	async Task WatchReleaseAsync(CancellationToken watchCt, CancellationTokenSource runCts) {
		while (!watchCt.IsCancellationRequested) {
			await Task.Delay(CatalogPollMs, watchCt);
			DownloadCatalogEntry? remote = await DownloadCatalog.FetchEntryAsync(entry.Id, watchCt);
			if (remote == null) continue; // offline/API error: jangan ubah state
			if (CompareWithBaseline(remote.Parts) == RemoteChangeState.Unchanged) continue;
			SetStatus("maintenance", "Docs are being updated on GitHub (maintenance). Download pending - it resumes automatically when the update completes.");
			runCts.Cancel();
			return;
		}
	}

	/// <summary>Bandingkan hash rilis GitHub dengan hash awal di baseline data.json.</summary>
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
		if (!allDigests || !allNamesPresent) return RemoteChangeState.InProgress; // upload masih berjalan
		if (matched == remoteParts.Count && remoteParts.Count == baselineParts.Count) return RemoteChangeState.Unchanged;
		if (matched == 0) return RemoteChangeState.Changed; // semua hash sudah berubah
		return RemoteChangeState.InProgress;                // baru sebagian yang berubah
	}

	/// <summary>
	/// Tunggu update GitHub selesai: semua hash part harus berubah dari baseline.
	/// Kalau rilis berhenti berubah cukup lama (upload parsial/stall), terima kondisi terakhir
	/// supaya download tidak menggantung selamanya. Setelah itu baseline data.json baru disimpan
	/// dan part yang hash-nya berubah otomatis diunduh ulang oleh loop utama.
	/// </summary>
	async Task WaitForMaintenanceEndAsync(CancellationToken ct, DownloadCatalogEntry? firstRemote = null) {
		SetStatus("maintenance", "Docs are being updated on GitHub (maintenance). Download pending - waiting for the update to complete...");
		string? lastSignature = null;
		int stablePolls = 0;
		DownloadCatalogEntry? remote = firstRemote;
		while (true) {
			ct.ThrowIfCancellationRequested();
			remote ??= await DownloadCatalog.FetchEntryAsync(entry.Id, ct);
			if (remote == null) {
				SetStatus("maintenance", "Maintenance: cannot reach GitHub - waiting for the connection...");
			} else {
				string signature = string.Join("|", remote.Parts.Select(p => PartName(p) + ":" + (p.Sha256 ?? p.Size.ToString())));
				stablePolls = signature == lastSignature ? stablePolls + 1 : 0;
				lastSignature = signature;

				RemoteChangeState verdict = CompareWithBaseline(remote.Parts);
				if (verdict == RemoteChangeState.Unchanged) {
					// False alarm (digest baru muncul / rilis dikembalikan): lanjut dengan file lama.
					SetStatus("downloading", "GitHub files unchanged - resuming...");
					return;
				}
				bool releaseComplete = remote.Parts.Count > 0
					&& remote.Parts.All(p => !string.IsNullOrWhiteSpace(p.Sha256))
					&& baselineParts.All(b => remote.Parts.Any(r => PartName(r).Equals(PartName(b), StringComparison.OrdinalIgnoreCase)));
				if (verdict == RemoteChangeState.Changed
					|| (releaseComplete && stablePolls >= StablePollsToAccept)
					|| stablePolls >= FrozenPollsFallback) {
					await AdoptRemoteAsync(remote, ct);
					return;
				}
				int changed = remote.Parts.Count(r => {
					DownloadPart? local = baselineParts.FirstOrDefault(b =>
						PartName(b).Equals(PartName(r), StringComparison.OrdinalIgnoreCase));
					return local == null || !string.Equals(local.Sha256, r.Sha256, StringComparison.OrdinalIgnoreCase);
				});
				SetStatus("maintenance", $"Maintenance on GitHub: {changed}/{remote.Parts.Count} parts updated - waiting for the rest...");
			}
			await Task.Delay(CatalogPollMs, ct);
			remote = null;
		}
	}

	/// <summary>Update selesai: pakai hash baru, buang file versi lama, simpan baseline data.json baru.</summary>
	async Task AdoptRemoteAsync(DownloadCatalogEntry remote, CancellationToken ct) {
		SetStatus("verifying", "GitHub update complete - applying new hashes...");
		var adopted = new List<PartState>();
		foreach (DownloadPart part in remote.Parts.OrderBy(p => PartName(p), StringComparer.Ordinal)) {
			string name = PartName(part);
			string finalPath = Path.Combine(dataDir, name);
			string partialPath = Path.Combine(dataDir, name + ".partial");
			string? expected = string.IsNullOrWhiteSpace(part.Sha256) ? null : part.Sha256.ToLowerInvariant();
			PartState? old = parts.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

			if (old != null && old.State == "done" && File.Exists(finalPath)) {
				long length = new FileInfo(finalPath).Length;
				bool sizeOk = part.Size <= 0 || length == part.Size;
				string hash = old.Sha256 ?? await HashFileAsync(finalPath, ct);
				if (sizeOk && expected != null && hash == expected) {
					// File lama identik dengan versi baru: tetap dipakai, tidak perlu diunduh ulang.
					old.Sha256 = hash;
					old.ExpectedSha256 = expected;
					old.Url = part.Url;
					old.Size = part.Size > 0 ? part.Size : length;
					adopted.Add(old);
					continue;
				}
			}

			bool sameHash = old != null && expected != null && old.ExpectedSha256 == expected;
			if (File.Exists(finalPath)) File.Delete(finalPath);
			if (!sameHash && File.Exists(partialPath)) File.Delete(partialPath); // partial versi lama tidak valid
			long done = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
			if (part.Size > 0 && done > part.Size) { File.Delete(partialPath); done = 0; }
			adopted.Add(new PartState {
				Name = name,
				Url = part.Url,
				FinalPath = finalPath,
				PartialPath = partialPath,
				ExpectedSha256 = expected,
				Size = part.Size,
				Done = done,
				State = "pending"
			});
		}

		// Volume yang hilang dari rilis baru (jumlah part berubah) tidak boleh tersisa.
		foreach (PartState old in parts) {
			if (adopted.Any(p => p.Name.Equals(old.Name, StringComparison.OrdinalIgnoreCase))) continue;
			try { if (File.Exists(old.FinalPath)) File.Delete(old.FinalPath); } catch { }
			try { if (File.Exists(old.PartialPath)) File.Delete(old.PartialPath); } catch { }
		}

		parts = adopted.ToArray();
		baselineParts = remote.Parts;
		SaveBaselineManifest();
		DownloadCatalog.AdoptEntry(remote);
		SetStatus("downloading", "GitHub update applied - resuming download with the new files...");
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