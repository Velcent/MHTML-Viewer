/// <summary>
/// Centralizes filesystem paths shared across startup, state, and WebView initialization.
/// Android: state/cache privat aplikasi; workspace default di external files dir.
/// </summary>
internal static class AppPaths {
	public const string AppFolderName = "MHTMLViewer";

#if WINDOWS
	public static string TempDirectory => Path.Combine(Path.GetTempPath(), AppFolderName);
#elif ANDROID
	/// <summary>State, katalog download, dan APK update (temporary, privat app /data/data).</summary>
	public static string TempDirectory => Path.Combine(Android.App.Application.Context.CacheDir!.AbsolutePath, AppFolderName);

	/// <summary>Shared storage bawaan: /storage/emulated/0 (Settings: "Internal storage", alias /sdcard).</summary>
	public static string SharedStorageRoot => Android.OS.Environment.ExternalStorageDirectory!.AbsolutePath;

	/// <summary>Root fallback di shared storage bawaan: /storage/emulated/0/MHTMLViewer.</summary>
	public static string SharedHomeRoot => Path.Combine(SharedStorageRoot, AppFolderName);

	/// <summary>Last resort bila All-files access ditolak: app-specific external dir (tetap shared storage, bukan /data/files).</summary>
	public static string AppExternalHomeRoot => Path.Combine(Android.App.Application.Context.GetExternalFilesDir(null)!.AbsolutePath, AppFolderName);

	/// <summary>Root volume SD card removable yang mounted (mis. /storage/1A2B-3C4D), selain shared storage utama.</summary>
	public static IEnumerable<string> RemovableStorageRoots() {
		string primary = SharedStorageRoot;
		Java.IO.File[]? dirs = null;
		try { dirs = Android.App.Application.Context.GetExternalFilesDirs(null); } catch { }
		if (dirs == null) yield break;
		foreach (var d in dirs) {
			if (d == null) continue;
			string path = d.AbsolutePath; // /storage/<vol>/Android/data/<pkg>/files
			int idx = path.IndexOf("/Android/data/", StringComparison.OrdinalIgnoreCase);
			if (idx <= 0) continue;
			string volRoot = path[..idx];
			if (volRoot.Equals(primary, StringComparison.OrdinalIgnoreCase)) continue; // bukan removable
			string? state = Android.OS.Environment.GetExternalStorageState(new Java.IO.File(volRoot));
			if (!string.Equals(state, Android.OS.Environment.MediaMounted, StringComparison.Ordinal)) continue;
			yield return volRoot;
		}
	}
#endif

	public static string StateFile => Path.Combine(TempDirectory, "state.json");
}