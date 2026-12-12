using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Diagnostics;

/// <summary>
/// App self-update (GitHub releases/latest → MHTML-Viewer.msi), the settings state,
/// and docs-collection update detection via data.json vs catalog sha256.
/// </summary>
internal sealed partial class WebView {
	const uint WmCloseMessage = 0x0010;

	[DllImport("user32.dll", EntryPoint = "PostMessageW")]
	static extern bool PostWin32Message(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

	AppUpdateInfo? appUpdate;
	bool isCheckingUpdate;
	bool isDownloadingUpdate;
	double appUpdateProgress = -1;
	string appUpdateStatus = "";
	CancellationTokenSource? appUpdateCts;
	List<DocUpdateInfo> docUpdates = new();
	string? pendingUpdateMsi;
	string? pendingUpdateVersion;
	bool UpdateReady => pendingUpdateMsi != null && File.Exists(pendingUpdateMsi);
	const int MaxAutoInstallAttempts = 3;

	static string CurrentAppVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0";

	/// <summary>Dipanggil saat home dibuka: cek apakah update kemarin benar-benar terpasang.</summary>
	internal void VerifyPendingUpdate() {
		UpdateAttempt? p = State.Current.UpdatePending;
		if (p == null) return;
		if (!AppUpdateService.IsNewer(p.TargetVersion, CurrentAppVersion)) {
			State.Current.UpdatePending = null;
			State.Current.UpdateBlockedVersion = null;
			State.Save(State.Current);
			return;
		}
		if (p.Attempts >= MaxAutoInstallAttempts) {
			State.Current.UpdateBlockedVersion = p.TargetVersion;
			State.Current.AutoInstallUpdate = false;
			State.Current.UpdatePending = null;
			State.Save(State.Current);
			pendingHomeToast = $"Update v{p.TargetVersion} gagal dipasang {p.Attempts}x (versi masih {CurrentAppVersion}). Auto-update dimatikan. Unduh manual dari Releases.";
			pendingHomeToastIsError = true;
		}
	}

	internal async Task HandleUpdateMessageAsync(string type, JsonElement msg) {
		switch (type) {
			case "refreshCatalog": {
				bool silent = msg.TryGetProperty("silent", out JsonElement silentEl) && silentEl.GetBoolean();
				await RefreshDownloadCatalogAsync(manual: !silent);
				break;
			}
			case "checkUpdate": await CheckForUpdatesAsync(manual: true); break;
			case "installUpdate":
				await InstallAppUpdateAsync(auto: false);
				break;
			case "restartUpdate":
				RestartAndInstallUpdate();
				break;
			case "cancelUpdate":
				appUpdateCts?.Cancel();
				break;
			case "openReleases":
				Process.Start(new ProcessStartInfo { FileName = AppUpdateService.ManualDownloadUrl, UseShellExecute = true });
				break;
			case "setAutoInstall":
				State.Current.AutoInstallUpdate = msg.GetProperty("value").GetBoolean();
				State.Save(State.Current);
				await PushMetaAsync();
				break;
			case "updateDoc": {
				string id = msg.GetProperty("id").GetString() ?? "";
				DocEntry? doc = State.Current.Docs.FirstOrDefault(d => d.Id.Equals(id, StringComparison.Ordinal));
				if (doc?.CatalogId != null) await StartDownloadAsync(doc.CatalogId, updateMode: true);
				break;
			}
		}
	}

	async Task RefreshDownloadCatalogAsync(bool manual) {
		try {
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			if (await DownloadCatalog.RefreshAsync(cts.Token)) {
				RebindDownloadJobEntries();
				RefreshDocsUpdates();
				ScanIncompleteDownloads();
				await PushJobsAsync();
				await PushCatalogAsync();
				await RefreshCardsAsync();
				await PushMetaAsync();
				if (manual) await HomeToast("Download list refreshed.", false);
			} else if (manual) {
				await HomeError("Failed to refresh the download list (offline or API error).");
			}
		} catch (Exception ex) {
			if (manual) await HomeError("Failed to refresh the download list: " + ex.Message);
		}
	}

	async Task PushCatalogAsync() {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		string json = JsonSerializer.Serialize(DownloadCatalog.Entries, AppJsonContext.Default.ListDownloadCatalogEntry);
		try { await viewerWeb.ExecuteScriptAsync($"updateCatalog({json});"); } catch { }
	}

	/// <summary>
	/// Recomputes which downloaded collections have a newer catalog sha256.
	/// a collection has an update ONLY when EVERY catalog part hash
	/// differs from the downloaded data.json. Any single matching hash = not updated.
	/// </summary>
	void RefreshDocsUpdates() {
		docUpdates = new List<DocUpdateInfo>();
		foreach (DocEntry doc in State.Current.Docs) {
			if (doc.CatalogId == null) continue;
			DownloadCatalogEntry? entry = DownloadCatalog.Find(doc.CatalogId);
			if (entry == null) continue;
			if (entry.Maintenance) continue;
			DocsManifest? manifest = DocsManifestStore.Load(doc.ArchiveDir ?? doc.Root);
			if (manifest == null || manifest.Parts.Count == 0 || !manifest.Complete) continue;

			bool anyComparable = false;
			bool allDifferent = true;
			foreach (DownloadPart part in entry.Parts) {
				if (string.IsNullOrWhiteSpace(part.Sha256)) continue;
				string name = part.Url.Split('/').Last();
				DocsManifestPart? local = manifest.Parts.FirstOrDefault(p =>
					p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
				anyComparable = true;
				if (local != null && !string.IsNullOrEmpty(local.Sha256) &&
					local.Sha256.Equals(part.Sha256, StringComparison.OrdinalIgnoreCase)) {
					allDifferent = false; // satu hash saja masih sama = belum update
					break;
				}
			}

			if (anyComparable && allDifferent) {
				docUpdates.Add(new DocUpdateInfo(doc.Id, entry.Id, doc.Name));
			}
		}
	}

	string BuildMetaJson() {
		var meta = new HomeMeta(
			CurrentAppVersion,
			appUpdate?.Version,
			isDownloadingUpdate ? appUpdateProgress : -1,
			State.Current.AutoInstallUpdate,
			isCheckingUpdate,
			docUpdates,
			appUpdateStatus,
			appUpdate != null && string.Equals(State.Current.UpdateBlockedVersion, appUpdate.Version, StringComparison.OrdinalIgnoreCase),
			InstallLocation.ResolveInstallDir()
		);
		return JsonSerializer.Serialize(meta, AppJsonContext.Default.HomeMeta);
	}

	async Task PushMetaAsync() {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		string readyJson = UpdateReady ? "true" : "false";
		try { await viewerWeb.ExecuteScriptAsync($"updateMeta({BuildMetaJson()}, {readyJson});"); } catch { }
	}

	internal async Task CheckForUpdatesAsync(bool manual) {
		if (isCheckingUpdate || isDownloadingUpdate) return;
		isCheckingUpdate = true;
		await PushMetaAsync();
		try {
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			appUpdate = await AppUpdateService.CheckAsync(CurrentAppVersion, cts.Token);
			if (appUpdate != null && !AppUpdateService.IsNewer(appUpdate.Version, CurrentAppVersion)) appUpdate = null;
		} catch (Exception ex) {
			if (manual) await HomeError("Update check failed: " + ex.Message);
		} finally {
			isCheckingUpdate = false;
		}
		// Paket yang sudah didownload tidak berlaku kalau versi tersedia berubah.
		if (pendingUpdateVersion != null && !string.Equals(pendingUpdateVersion, appUpdate?.Version, StringComparison.Ordinal)) {
			try { if (pendingUpdateMsi != null) File.Delete(pendingUpdateMsi); } catch { }
			pendingUpdateMsi = null;
			pendingUpdateVersion = null;
		}
		RefreshDocsUpdates();
		await PushMetaAsync();
		await RefreshCardsAsync();
		if (appUpdate != null && State.Current.AutoInstallUpdate
			&& !string.Equals(State.Current.UpdateBlockedVersion, appUpdate.Version, StringComparison.OrdinalIgnoreCase)) {
			await InstallAppUpdateAsync(auto: true);
		}
	}

	async Task InstallAppUpdateAsync(bool auto) {
		if (appUpdate == null || isDownloadingUpdate) return;
		if (!auto && UpdateReady) { RestartAndInstallUpdate(); return; }
		if (auto && string.Equals(State.Current.UpdateBlockedVersion, appUpdate.Version, StringComparison.OrdinalIgnoreCase)) return;

		UpdateAttempt? prev = State.Current.UpdatePending;
		int attemptNo = (prev != null && prev.TargetVersion == appUpdate.Version ? prev.Attempts : 0) + 1;
		if (auto && attemptNo > MaxAutoInstallAttempts) {
			State.Current.UpdateBlockedVersion = appUpdate.Version;
			State.Current.AutoInstallUpdate = false;
			State.Save(State.Current);
			await HomeError($"Update v{appUpdate.Version} sudah {MaxAutoInstallAttempts}x gagal dipasang. Auto-update dimatikan; unduh manual dari Releases.");
			await PushMetaAsync();
			return;
		}

		isDownloadingUpdate = true;
		appUpdateProgress = 0;
		appUpdateStatus = "Starting...";
		using var cts = new CancellationTokenSource();
		appUpdateCts = cts;
		await PushMetaAsync();
		try {
			var progress = new Progress<AppUpdateProgress>(p => {
				appUpdateProgress = p.Percent;
				appUpdateStatus = p.Status;
				ObserveScriptFault(PushMetaAsync());
			});
			string msiPath = await AppUpdateService.DownloadMsiAsync(appUpdate, progress, cts.Token);

			string installDir = InstallLocation.ResolveInstallDir();
			bool sameVersion = InstallLocation.TryGetInstalledProduct(out string installedVer, out _, out _)
				&& AppUpdateService.NormalizeVersion(installedVer) == AppUpdateService.NormalizeVersion(appUpdate.Version);

			State.Current.UpdatePending = new UpdateAttempt {
				TargetVersion = appUpdate.Version,
				FromVersion = CurrentAppVersion,
				Attempts = attemptNo,
				AtUtc = DateTime.UtcNow.ToString("O")
			};
			State.Save(State.Current);

			appUpdateStatus = $"Installing to {installDir}...";
			await PushMetaAsync();
			if (auto) {
				AppUpdateService.LaunchInstaller(msiPath, silent: auto, installDir: installDir, sameVersionInstalled: sameVersion);
				PostWin32Message(handle, WmCloseMessage, IntPtr.Zero, IntPtr.Zero);
			} else {
				pendingUpdateMsi = msiPath;
				pendingUpdateVersion = appUpdate.Version;
				await HomeToast("Update v" + appUpdate.Version + " downloaded. Click Restart to install.", false);
			}
		}
		catch (OperationCanceledException) { appUpdateStatus = "Canceled."; }
		catch (Exception ex) { appUpdateStatus = ex.Message; await HomeError("Update failed: " + ex.Message); }
		finally {
			isDownloadingUpdate = false;
			appUpdateProgress = -1;
			appUpdateCts = null;
			await PushMetaAsync();
		}
	}

	/// <summary>Install silent tanpa input user, lalu nyalakan lagi app setelah MSI selesai.</summary>
	void RestartAndInstallUpdate() {
		if (pendingUpdateMsi == null || !File.Exists(pendingUpdateMsi)) {
			pendingUpdateMsi = null;
			pendingUpdateVersion = null;
			ObserveScriptFault(HomeError("Update package is missing. Click Update to download it again."));
			ObserveScriptFault(PushMetaAsync());
			return;
		}
		string exePath = Environment.ProcessPath!;
		var psi = new ProcessStartInfo {
			FileName = "cmd.exe",
			// cmd menunggu msiexec selesai dulu, baru start exe versi baru.
			Arguments = "/c msiexec /i \"" + pendingUpdateMsi + "\" /qn /norestart & start \"\" \"" + exePath + "\"",
			UseShellExecute = false,
			CreateNoWindow = true
		};
		Process.Start(psi);
		PostWin32Message(handle, WmCloseMessage, IntPtr.Zero, IntPtr.Zero);
	}
}