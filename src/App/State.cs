using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// Persisted UI preferences. JSON names are kept stable for compatibility with existing state files.
/// </summary>
internal sealed class AppState {
	/// <summary>Last document selected in the sidebar.</summary>
	[JsonPropertyName("lastFile")]
	public string? LastFile { get; set; }

	/// <summary>Sidebar width in device-independent pixels.</summary>
	[JsonPropertyName("sidebarWidth")]
	public int SidebarWidth { get; set; } = 340;

	/// <summary>Whether the navigation sidebar is currently hidden.</summary>
	[JsonPropertyName("collapsed")]
	public bool Collapsed { get; set; }

	/// <summary>Whether the main window was maximized when the user last changed/closed it.</summary>
	[JsonPropertyName("maximized")]
	public bool Maximized { get; set; }

	/// <summary>User-added doc collections (local folders and downloads); internal ones are rescanned.</summary>
	[JsonPropertyName("docs")]
	public List<DocEntry> Docs { get; set; } = new();

	/// <summary>Id of the collection that was open when the app last closed.</summary>
	[JsonPropertyName("lastCollection")]
	public string? LastCollection { get; set; }

	/// <summary>Per-collection last opened document, keyed by lowercased collection root.</summary>
	[JsonPropertyName("lastFiles")]
	public Dictionary<string, string> LastFiles { get; set; } = new();

	/// <summary>When true, a newer app version is downloaded and installed automatically.</summary>
	[JsonPropertyName("autoInstallUpdate")]
	public bool AutoInstallUpdate { get; set; }

	/// <summary>Update yang sudah dijalankan installer-nya, menunggu verifikasi versi setelah restart.</summary>
	[JsonPropertyName("updatePending")] public UpdateAttempt? UpdatePending { get; set; }

	/// <summary>Versi yang gagal dipasang berulang → auto-update diblokir untuk versi ini.</summary>
	[JsonPropertyName("updateBlockedVersion")] public string? UpdateBlockedVersion { get; set; }

	/// <summary>Level zoom konten (1.0 = 100%); berlaku untuk sidebar + viewer termasuk homepage.</summary>
	[JsonPropertyName("zoom")]
	public double Zoom { get; set; } = 1.0;
	/// <summary>Tampilan card homepage: grid | list.</summary>
	[JsonPropertyName("cardView")] public string CardView { get; set; } = "grid";
	/// <summary>Sort card homepage: none | asc | desc.</summary>
	[JsonPropertyName("cardSort")] public string CardSort { get; set; } = "none";
	/// <summary>Sort daftar Download Docs: none | asc | desc.</summary>
	[JsonPropertyName("docsSort")] public string DocsSort { get; set; } = "none";
	/// <summary>Tema homepage: system | light | dark.</summary>
	[JsonPropertyName("theme")] public string Theme { get; set; } = "system";
}

/// <summary>
/// Loads and saves the current UI state from the shared application temp folder.
/// </summary>
internal static class State {
	public static AppState Current { get; set; } = Load();

	/// <summary>
	/// Loads UI state from temp storage. Corrupt state is ignored so the viewer can still start.
	/// </summary>
	public static AppState Load() {
		if (!File.Exists(AppPaths.StateFile)) return new AppState();

		try {
			string json = File.ReadAllText(AppPaths.StateFile);
			return JsonSerializer.Deserialize(json, AppJsonContext.Default.AppState) ?? new AppState();
		} catch {
			return new AppState();
		}
	}

	/// <summary>
	/// Persists state atomically enough for this app's single-process usage.
	/// </summary>
	public static void Save(AppState state) {
		Directory.CreateDirectory(AppPaths.TempDirectory);
		string stateJson = JsonSerializer.Serialize(state, AppJsonContext.Default.AppState);
		File.WriteAllText(AppPaths.StateFile, stateJson);
	}
}

internal sealed class UpdateAttempt {
	[JsonPropertyName("targetVersion")] public string TargetVersion { get; set; } = "";
	[JsonPropertyName("fromVersion")] public string FromVersion { get; set; } = "";
	[JsonPropertyName("attempts")] public int Attempts { get; set; }
	[JsonPropertyName("atUtc")] public string AtUtc { get; set; } = "";
}
