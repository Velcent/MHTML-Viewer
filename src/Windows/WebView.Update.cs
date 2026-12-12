using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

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
	CancellationTokenSource? appUpdateCts;
	List<DocUpdateInfo> docUpdates = new();

	static string CurrentAppVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0";

	internal async Task HandleUpdateMessageAsync(string type, JsonElement msg) {
		switch (type) {
			case "refreshCatalog":
				await RefreshDownloadCatalogAsync(manual: true);
				break;
			case "checkUpdate":
				await CheckForUpdatesAsync(manual: true);
				break;
			case "installUpdate":
				await InstallAppUpdateAsync(auto: false);
				break;
			case "setAutoInstall":
				State.Current.AutoInstallUpdate = msg.GetProperty("value").GetBoolean();
				State.Save(State.Current);
				await PushMetaAsync();
				break;
			case "updateDoc": {
				string id = msg.GetProperty("id").GetString() ?? string.Empty;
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
			DocsManifest? manifest = DocsManifestStore.Load(doc.ArchiveDir ?? doc.Root);
			if (manifest == null || manifest.Parts.Count == 0) continue;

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
			docUpdates
		);
		return JsonSerializer.Serialize(meta, AppJsonContext.Default.HomeMeta);
	}

	async Task PushMetaAsync() {
		if (!isHomeVisible || viewerWeb == null || !homePageReady) return;
		try { await viewerWeb.ExecuteScriptAsync($"updateMeta({BuildMetaJson()});"); } catch { }
	}

	internal async Task CheckForUpdatesAsync(bool manual) {
		if (isCheckingUpdate || isDownloadingUpdate) return;
		isCheckingUpdate = true;
		await PushMetaAsync();
		try {
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			appUpdate = await AppUpdateService.CheckAsync(CurrentAppVersion, cts.Token);
		} catch (Exception ex) {
			if (manual) await HomeError("Update check failed: " + ex.Message);
		} finally {
			isCheckingUpdate = false;
		}
		RefreshDocsUpdates();
		await PushMetaAsync();
		await RefreshCardsAsync();
		if (appUpdate != null && State.Current.AutoInstallUpdate) {
			await InstallAppUpdateAsync(auto: true);
		}
	}

	async Task InstallAppUpdateAsync(bool auto) {
		if (appUpdate == null || isDownloadingUpdate) return;
		isDownloadingUpdate = true;
		appUpdateProgress = 0;
		using var cts = new CancellationTokenSource();
		appUpdateCts = cts;
		await PushMetaAsync();
		try {
			var progress = new Progress<double>(p => {
				appUpdateProgress = p;
				ObserveScriptFault(PushMetaAsync());
			});
			string msiPath = await AppUpdateService.DownloadMsiAsync(appUpdate, progress, cts.Token);
			AppUpdateService.LaunchInstaller(msiPath, silent: auto);
			// Close so the MSI can replace the running exe; WM_CLOSE goes through the normal shutdown path.
			PostWin32Message(handle, WmCloseMessage, IntPtr.Zero, IntPtr.Zero);
		} catch (OperationCanceledException) {
		} catch (Exception ex) {
			await HomeError("Update failed: " + ex.Message);
		} finally {
			isDownloadingUpdate = false;
			appUpdateProgress = -1;
			appUpdateCts = null;
			await PushMetaAsync();
		}
	}
}