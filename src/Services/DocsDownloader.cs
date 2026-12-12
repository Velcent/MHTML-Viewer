using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

/// <summary>
/// Resumable multi-part docs downloader. Parts download in parallel into *.partial files,
/// resume with HTTP Range after any error, and keep retrying while the internet is reachable.
/// SHA-256 is computed while bytes stream in; parts are verified against catalog hashes and
/// renamed to final names only when size+hash check out. data.json is written next to the parts.
/// </summary>
internal sealed class DocsDownloader {
	const int MaxParallelParts = 2;
	const int BufferBytes = 1024 * 1024;
	const int IdleTimeoutMs = 30_000;
	const int ReportIntervalMs = 300;

	internal static readonly HttpClient Http = CreateClient();

	readonly DownloadCatalogEntry entry;
	readonly IProgress<DownloadProgress> progress;
	readonly PartState[] parts;
	readonly bool updateMode;
	readonly DocsManifest? existingManifest;
	readonly object gate = new();
	readonly Stopwatch clock = Stopwatch.StartNew();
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

	DocsDownloader(DownloadCatalogEntry entry, string dataDir, IProgress<DownloadProgress> progress, bool updateMode) {
		this.entry = entry;
		this.progress = progress;
		this.updateMode = updateMode;
		existingManifest = DocsManifestStore.Load(dataDir);
		parts = entry.Parts.Select(part => {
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
	}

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
		downloader.Report(force: true);

		try {
			await Parallel.ForEachAsync(
				downloader.parts.Where(p => p.State != "done"),
				new ParallelOptions { MaxDegreeOfParallelism = MaxParallelParts, CancellationToken = ct },
				(part, token) => new ValueTask(downloader.DownloadPartWithRetryAsync(part, token)));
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
		return existingManifest?.Parts.FirstOrDefault(p =>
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