using Android.App;
using Android.Content;
using Android.Provider;

/// <summary>Padanan FolderPicker COM Win32: SAF tree picker → path filesystem nyata.</summary>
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
		if (path == null)
			Native.ShowToast("Can't open that folder as a local path. Pick a folder on internal storage / SD card, and grant \"All files access\" if prompted.");
		tcs?.TrySetResult(path);
	}

	static string? ResolveTreePath(Android.Net.Uri treeUri) {
		try {
			string docId = DocumentsContract.GetTreeDocumentId(treeUri) ?? "";
			int colon = docId.IndexOf(':');
			string volume = colon > 0 ? docId[..colon] : docId;
			string rest = colon > 0 ? docId[(colon + 1)..] : "";
			string root = volume.Equals("primary", StringComparison.OrdinalIgnoreCase)
				? Android.OS.Environment.ExternalStorageDirectory!.AbsolutePath
				: "/storage/" + volume;
			string full = rest.Length == 0 ? root : Path.Combine(root, rest.Replace('/', Path.DirectorySeparatorChar));
			return Directory.Exists(full) ? full : null;
		} catch { return null; }
	}
}