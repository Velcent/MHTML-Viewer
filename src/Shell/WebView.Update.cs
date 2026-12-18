using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

/// <summary>
/// App self-update (manifest.json release GitHub via URL → MSI di Windows / APK di
/// Android), settings, dan deteksi update koleksi via data.json vs hash manifest.json.
/// Logika HEAD, satu sumber.
/// </summary>
internal sealed partial class WebView {
	AppUpdateInfo? appUpdate;
	bool isCheckingUpdate;
	bool isDownloadingUpdate;
	double appUpdateProgress = -1;
	string appUpdateStatus = "";
	CancellationTokenSource? appUpdateCts;
	List<DocUpdateInfo> docUpdates = new();
	string? pendingUpdateMsi;      // nama field dipertahankan dari HEAD (di Android isinya path APK)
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
			case "installUpdate": await InstallAppUpdateAsync(auto: false); break;
			case "restartUpdate": RestartAndInstallUpdate(); break;
			case "cancelUpdate": appUpdateCts?.Cancel(); break;
			case "openReleases":
#if WINDOWS
				Process.Start(new ProcessStartInfo { FileName = AppUpdateService.ManualDownloadUrl, UseShellExecute = true });
#elif ANDROID
				var intent = new Android.Content.Intent(Android.Content.Intent.ActionView,
					Android.Net.Uri.Parse(AppUpdateService.ManualDownloadUrl));
				intent.SetFlags(Android.Content.ActivityFlags.NewTask);
				Native.Activity.StartActivity(intent);
#endif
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
			case "setCardView":
				State.Current.CardView = msg.GetProperty("value").GetString() == "list" ? "list" : "grid";
				State.Save(State.Current);
				await PushMetaAsync();
				break;
			case "setCardSort":
				State.Current.CardSort = NormalizeSortChoice(msg.GetProperty("value").GetString());
				State.Save(State.Current);
				await PushMetaAsync();
				break;
			case "setDocsSort":
				State.Current.DocsSort = NormalizeSortChoice(msg.GetProperty("value").GetString());
				State.Save(State.Current);
				await PushMetaAsync();
				break;
			case "setTheme": {
				string t = msg.GetProperty("value").GetString() ?? "system";
				State.Current.Theme = t is "light" or "dark" ? t : "system";
				State.Save(State.Current);
				await PushMetaAsync();
				await PushTitleThemeAsync();
				await PushSidebarThemeAsync();
				await PushToggleThemeAsync();
				break;
			}
		}
	}

	async Task RefreshDownloadCatalogAsync(bool manual) {
		try {
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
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
				await HomeError("Failed to refresh the download list (offline or GitHub error).");
			}
		} catch (Exception ex) {
			if (manual) await HomeError("Failed to refresh the download list: " + ex.Message);
		}
	}

	async Task PushCatalogAsync() {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		string json = JsonSerializer.Serialize(DownloadCatalog.BuildGroups(), AppJsonContext.Default.ListCatalogGroup);
		try { await viewerWeb.ExecuteScriptAsync($"updateCatalog({json});"); } catch { }
	}

	/// <summary>Update ada HANYA kalau SEMUA hash part katalog beda dari data.json; maintenance dilewati.</summary>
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
					allDifferent = false;
					break;
				}
			}
			if (anyComparable && allDifferent) docUpdates.Add(new DocUpdateInfo(doc.Id, entry.Id, doc.Name));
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
			InstallLocation.ResolveInstallDir(),
			State.Current.CardView,
			State.Current.CardSort,
			State.Current.DocsSort,
			State.Current.Theme
		);
		return JsonSerializer.Serialize(meta, AppJsonContext.Default.HomeMeta);
	}

	static string NormalizeSortChoice(string? value) => value is "asc" or "desc" ? value : "none";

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
#if ANDROID
		DownloadService.Begin(Native.Activity);
#endif
		await PushMetaAsync();
		try {
			var progress = new Progress<AppUpdateProgress>(p => {
				appUpdateProgress = p.Percent;
				appUpdateStatus = p.Status;
#if ANDROID
				DownloadService.PublishUpdate(appUpdate?.Version ?? "", p.Percent, p.Status);
#endif
				ObserveScriptFault(PushMetaAsync());
			});
			string packagePath = await Task.Run(() => AppUpdateService.DownloadMsiAsync(appUpdate, progress, cts.Token));
#if ANDROID
			DownloadService.ShowResult("App update", $"v{appUpdate.Version} downloaded.");
#endif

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

#if WINDOWS
			appUpdateStatus = $"Installing to {installDir}...";
#elif ANDROID
			appUpdateStatus = "Starting system installer...";
#endif
			await PushMetaAsync();
			if (auto) {
				AppUpdateService.LaunchInstaller(packagePath, silent: auto, installDir: installDir, sameVersionInstalled: sameVersion);
#if WINDOWS
				PostWin32Message(handle, WmCloseMessage, IntPtr.Zero, IntPtr.Zero);
#endif
				// Android: installer sistem berjalan di atas app; tidak perlu menutup diri.
			} else {
				pendingUpdateMsi = packagePath;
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
#if ANDROID
			SyncDownloadService();
#endif
		}
	}

	/// <summary>Windows: MSI silent lalu nyalakan lagi exe. Android: cukup jalankan installer sistem.</summary>
	void RestartAndInstallUpdate() {
		if (pendingUpdateMsi == null || !File.Exists(pendingUpdateMsi)) {
			pendingUpdateMsi = null;
			pendingUpdateVersion = null;
			ObserveScriptFault(HomeError("Update package is missing. Click Update to download it again."));
			ObserveScriptFault(PushMetaAsync());
			return;
		}
#if WINDOWS
		string exePath = Environment.ProcessPath!;
		var psi = new ProcessStartInfo {
			FileName = "cmd.exe",
			Arguments = "/c msiexec /i \"" + pendingUpdateMsi + "\" /qn /norestart & start \"\" \"" + exePath + "\"",
			UseShellExecute = false,
			CreateNoWindow = true
		};
		Process.Start(psi);
		PostWin32Message(handle, WmCloseMessage, IntPtr.Zero, IntPtr.Zero);
#elif ANDROID
		Native.InstallApk(pendingUpdateMsi);
#endif
	}
}