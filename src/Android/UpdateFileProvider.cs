using Android.Content;
using Android.Database;
using Android.OS;
using Android.Runtime;

/// <summary>ContentProvider minimal (tanpa AndroidX) untuk menyerahkan APK update ke installer sistem.</summary>
[Register("com.velcent.MHTMLViewer.UpdateFileProvider")]
internal sealed class UpdateFileProvider : ContentProvider {
	public const string Authority = "com.velcent.MHTMLViewer.files";

	public static Android.Net.Uri GetUriForFile(Java.IO.File file) =>
		Android.Net.Uri.Parse("content://" + Authority + "/" + Android.Net.Uri.Encode(file.Name))!;

	public override bool OnCreate() => true;

	public override ParcelFileDescriptor? OpenFile(Android.Net.Uri uri, string mode) {
		string name = uri.LastPathSegment ?? "";
		string dir = Path.Combine(AppPaths.TempDirectory, "updates");
		string full = Path.GetFullPath(Path.Combine(dir, name));
		if (!full.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(full))
			throw new Java.IO.FileNotFoundException(full);
		return ParcelFileDescriptor.Open(new Java.IO.File(full), ParcelFileMode.ReadOnly);
	}

	public override string? GetType(Android.Net.Uri uri) => "application/vnd.android.package-archive";
	public override ICursor? Query(Android.Net.Uri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder) => null;
	public override Android.Net.Uri? Insert(Android.Net.Uri uri, ContentValues? values) => null;
	public override int Delete(Android.Net.Uri uri, string? selection, string[]? selectionArgs) => 0;
	public override int Update(Android.Net.Uri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;
}