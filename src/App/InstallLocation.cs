#if WINDOWS
using Microsoft.Win32;
#endif

/// <summary>Deteksi lokasi instalasi nyata: exe yang sedang jalan → registry MSI → legacy per-machine.</summary>
internal static class InstallLocation {
#if WINDOWS
	const string AppKey = @"Software\Velcent\MHTMLViewer";
	const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
#endif
	public static string CurrentDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

	public static bool IsWritable(string dir) {
		try {
			Directory.CreateDirectory(dir);
			string probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N"));
			File.WriteAllText(probe, "x");
			File.Delete(probe);
			return true;
		} catch { return false; }
	}

#if WINDOWS
	public static string ResolveInstallDir() {
		string exeDir = CurrentDir;
		if (File.Exists(Path.Combine(exeDir, "MHTMLViewer.exe")) && IsWritable(exeDir)) return exeDir;
		if (TryGetInstalledProduct(out _, out string? dir, out _) && !string.IsNullOrWhiteSpace(dir)
			&& Directory.Exists(dir) && IsWritable(dir)) return dir.TrimEnd('\\');
		string? reg = ReadString(RegistryHive.CurrentUser, RegistryView.Registry64, AppKey, "installDir");
		if (!string.IsNullOrWhiteSpace(reg) && Directory.Exists(reg) && IsWritable(reg)) return reg.TrimEnd('\\');
		return exeDir;
	}

	/// <summary>Cari produk terpasang di Add/Remove Programs (per-user & per-machine, 32/64-bit).</summary>
	public static bool TryGetInstalledProduct(out string version, out string? dir, out string? productCode) {
		version = ""; dir = null; productCode = null;
		(RegistryHive Hive, RegistryView View)[] roots = [
			(RegistryHive.CurrentUser, RegistryView.Registry64),
			(RegistryHive.LocalMachine, RegistryView.Registry64),
			(RegistryHive.LocalMachine, RegistryView.Registry32)];
		foreach (var (hive, view) in roots) {
			try {
				using RegistryKey? baseKey = RegistryKey.OpenBaseKey(hive, view);
				using RegistryKey? un = baseKey.OpenSubKey(UninstallKey);
				if (un == null) continue;
				foreach (string name in un.GetSubKeyNames()) {
					using RegistryKey? k = un.OpenSubKey(name);
					if (k == null) continue;
					if (!string.Equals(k.GetValue("DisplayName") as string, "MHTML Viewer", StringComparison.OrdinalIgnoreCase)) continue;
					version = k.GetValue("DisplayVersion") as string ?? "";
					dir = k.GetValue("InstallLocation") as string;
					if (string.IsNullOrWhiteSpace(dir)) dir = ReadString(hive, view, AppKey, "installDir");
					productCode = name;
					if (!string.IsNullOrWhiteSpace(version)) return true;
				}
			} catch { /* akses ditolak / key tidak ada */ }
		}
		return false;
	}

	/// <summary>Dipanggil saat startup: MSI yang di-double-click nanti ikut lokasi ini, bukan folder default.</summary>
	public static void RememberCurrentLocation() {
		try {
			using RegistryKey? k = Registry.CurrentUser.CreateSubKey(AppKey);
			k?.SetValue("installDir", CurrentDir + "\\", RegistryValueKind.String);
		} catch { }
	}

	static string? ReadString(RegistryHive hive, RegistryView view, string key, string value) {
		try {
			using RegistryKey? baseKey = RegistryKey.OpenBaseKey(hive, view);
			using RegistryKey? k = baseKey.OpenSubKey(key);
			return k?.GetValue(value) as string;
		} catch { return null; }
	}
#else
	public static string ResolveInstallDir() => CurrentDir;
	public static bool TryGetInstalledProduct(out string version, out string? dir, out string? productCode) {
		version = ""; dir = null; productCode = null; return false;
	}
	public static void RememberCurrentLocation() { }
#endif
}