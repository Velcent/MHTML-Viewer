/// <summary>
/// Centralizes filesystem paths shared across startup, state, and WebView initialization.
/// Android: state/cache privat aplikasi; workspace default di external files dir.
/// </summary>
internal static class AppPaths {
	public const string AppFolderName = "MHTMLViewer";

#if WINDOWS
	public static string TempDirectory => Path.Combine(Path.GetTempPath(), AppFolderName);
#elif ANDROID
	/// <summary>State, katalog download, dan APK update (persisten, privat aplikasi).</summary>
	public static string TempDirectory => Path.Combine(Android.App.Application.Context.FilesDir!.AbsolutePath, AppFolderName);

	/// <summary>Media arsip yang di-spill ke disk (boleh dibersihkan sistem).</summary>
	public static string MediaCacheDirectory => Path.Combine(Android.App.Application.Context.CacheDir!.AbsolutePath, AppFolderName);

	/// <summary>Workspace default: /sdcard/Android/data/&lt;app&gt;/files/MHTMLViewer (tanpa izin storage).</summary>
	public static string DefaultHomeRoot => Path.Combine(Android.App.Application.Context.GetExternalFilesDir(null)!.AbsolutePath, AppFolderName);
#endif

	public static string StateFile => Path.Combine(TempDirectory, "state.json");
}