using Android.App;
using Android.Content;
using Android.Provider;

internal static class FolderPicker {
	public const int RequestCode = 0x5A17;
	static TaskCompletionSource<string?>? pending;

	public static Task<string?> PickAsync(Activity activity, string title) {
		pending?.TrySetResult(null);
		pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
		var intent = new Intent(Intent.ActionOpenDocumentTree);
		intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
		activity.StartActivityForResult(Intent.CreateChooser(intent, title), RequestCode);
		return pending.Task;
	}

	public static void OnResult(Result resultCode, Intent? data) {
		var tcs = pending;
		pending = null;
		if (resultCode != Result.Ok || data?.Data == null) { tcs?.TrySetResult(null); return; }
		try { Native.Activity.ContentResolver!.TakePersistableUriPermission(data.Data, ActivityFlags.GrantReadUriPermission); } catch { }

		string? path = ResolveTreePath(data.Data);
		if (path == null) {
			Native.ShowToast("Can't open that folder as a local path.");
			tcs?.TrySetResult(null);
			return;
		}
		if (!CanRead(path)) {
			Native.ShowToast("Folder found but can't be read. Grant \"All files access\" in Settings, then try again.");
			tcs?.TrySetResult(null);
			return;
		}
		tcs?.TrySetResult(path);
	}

	static string? ResolveTreePath(Android.Net.Uri treeUri) {
		try {
			string docId = DocumentsContract.GetTreeDocumentId(treeUri) ?? "";
			if (docId.StartsWith("raw:", StringComparison.OrdinalIgnoreCase)) docId = docId[4..];
			if (docId.StartsWith("/", StringComparison.Ordinal)) return Probe(docId);

			int colon = docId.IndexOf(':');
			string volume = colon > 0 ? docId[..colon] : docId;
			string rest = colon > 0 ? docId[(colon + 1)..] : "";
			string rel = rest.Replace('/', Path.DirectorySeparatorChar);

			foreach (string root in CandidateRoots(volume, rel.Length > 0)) {
				string full = rel.Length == 0 ? root : Path.Combine(root, rel);
				if (Probe(full) is string ok) return ok;
			}
			return null;
		} catch { return null; }
	}

	static IEnumerable<string> CandidateRoots(string volume, bool hasRel) {
		if (volume.Equals("primary", StringComparison.OrdinalIgnoreCase)) {
			yield return Android.OS.Environment.ExternalStorageDirectory!.AbsolutePath;
			yield break;
		}

		foreach (string dir in StorageVolumeDirs(volume)) yield return dir;

		yield return "/storage/" + volume;

		var mounts = StorageMounts().Distinct().ToList();

		foreach (string m in mounts)
			if (NameMatches(m, volume)) yield return m;

		if (hasRel)
			foreach (string m in mounts) yield return m;
	}

	static IEnumerable<string> StorageVolumeDirs(string volume) {
		if (!OperatingSystem.IsAndroidVersionAtLeast(30)) yield break;
		var sm = (Android.OS.Storage.StorageManager?)Android.App.Application.Context.GetSystemService(Context.StorageService);
		if (sm == null) yield break;
		foreach (var v in sm.StorageVolumes) {
			string? dir = null;
			try { dir = v.Directory?.AbsolutePath; } catch { }
			if (string.IsNullOrEmpty(dir)) continue;
			bool uuidMatch = false;
			try { uuidMatch = string.Equals(v.Uuid, volume, StringComparison.OrdinalIgnoreCase); } catch { }
			bool nameMatch = string.Equals(Path.GetFileName(dir), volume, StringComparison.OrdinalIgnoreCase);
			if (uuidMatch || nameMatch) yield return dir;
		}
	}

	/// <summary>Mount point storage dari /proc/self/mounts — generik untuk emulator apa pun.</summary>
	static IEnumerable<string> StorageMounts() {
		string[] lines;
		try { lines = File.ReadAllLines("/proc/self/mounts"); } catch { yield break; }
		foreach (string line in lines) {
			string[] f = line.Split(' ');
			if (f.Length < 3) continue;
			string mount = UnescapeMount(f[1]);
			if (mount.StartsWith("/mnt/", StringComparison.Ordinal) ||
				mount.StartsWith("/storage/", StringComparison.Ordinal) ||
				mount.Equals("/sdcard", StringComparison.Ordinal))
				yield return mount;
		}
	}

	static bool NameMatches(string mount, string volume) =>
		string.Equals(Path.GetFileName(mount.TrimEnd('/')), volume, StringComparison.OrdinalIgnoreCase);

	static string UnescapeMount(string s) =>
		s.Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");

	static string? Probe(string path) {
		try { return Directory.Exists(path) ? path : null; } catch { return null; }
	}

	static bool CanRead(string path) {
		try { foreach (string _ in Directory.EnumerateFileSystemEntries(path)) break; return true; }
		catch { return false; }
	}
}