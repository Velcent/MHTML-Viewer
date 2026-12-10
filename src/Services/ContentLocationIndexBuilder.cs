using System.Collections.Concurrent;
using System.Text;

/// <summary>
/// Builds the reverse lookup used when links inside an archived page point back to captured URLs.
/// </summary>
internal static class ContentLocationIndexBuilder {
	const string SnapshotLocationHeader = "Snapshot-Content-Location:";

	/// <summary>
	/// Builds a lookup from the original captured URL to its local MHTML file.
	/// </summary>
	public static Dictionary<string, string> Build(string root, string workspaceRoot) {
		IEnumerable<string> files = Directory.Exists(root)
			? Directory.EnumerateFiles(root, "*.mhtml", SearchOption.AllDirectories)
			: Enumerable.Empty<string>();
		return BuildFromFiles(files, workspaceRoot, ReadFilePrefix);
	}

	/// <summary>
	/// Builds the lookup from an explicit file list. readPrefix supplies the first bytes of each
	/// file so archive-backed documents can reuse a precomputed single-pass archive scan.
	/// </summary>
	public static Dictionary<string, string> BuildFromFiles(
		IEnumerable<string> files,
		string workspaceRoot,
		Func<string, string?> readPrefix
	) {
		var map = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		// Each MHTML file stores the original captured URL near the top, so a small prefix read is enough.
		Parallel.ForEach(files.Where(IsMhtmlFile), file => TryAddFile(map, file, workspaceRoot, readPrefix));
		return map.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Reads the small file prefix that contains the Snapshot-Content-Location header.
	/// </summary>
	public static string? ReadFilePrefix(string file) {
		try {
			using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 512, FileOptions.SequentialScan);
			byte[] buffer = new byte[512];
			int read = fs.Read(buffer, 0, buffer.Length);
			return read <= 0 ? null : Encoding.ASCII.GetString(buffer, 0, read);
		} catch {
			return null;
		}
	}

	static bool IsMhtmlFile(string file) {
		string ext = Path.GetExtension(file);
		return ext.Equals(".mhtml", StringComparison.OrdinalIgnoreCase)
			|| ext.Equals(".mht", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Normalizes captured URLs so equivalent links with query strings or fragments resolve to the same file.
	/// </summary>
	public static string NormalizeUrl(string url) {
		if (string.IsNullOrWhiteSpace(url)) return string.Empty;

		url = url.Trim();
		int cut = url.IndexOfAny(new[] { '?', '#' });
		if (cut >= 0) url = url[..cut];
		if (url.EndsWith("/", StringComparison.Ordinal)) url = url[..^1];

		return url;
	}

	static void TryAddFile(ConcurrentDictionary<string, string> map, string file, string workspaceRoot, Func<string, string?> readPrefix) {
		// The snapshot header is emitted before the MIME body; reading the first 512 bytes avoids full-file IO.
		string? text = readPrefix(file);
		if (string.IsNullOrEmpty(text)) return;

		int headerIndex = text.IndexOf(SnapshotLocationHeader, StringComparison.OrdinalIgnoreCase);
		if (headerIndex < 0) return;

		int start = headerIndex + SnapshotLocationHeader.Length;
		int end = text.IndexOf('\n', start);
		if (end < 0) end = text.Length;

		string location = NormalizeUrl(text[start..end]);
		map.TryAdd(location, ToWorkspacePath(workspaceRoot, file));
	}

	static string ToWorkspacePath(string workspaceRoot, string path) {
		string relative = Path.GetRelativePath(workspaceRoot, path);
		return relative
			.Replace(Path.DirectorySeparatorChar, '/')
			.Replace(Path.AltDirectorySeparatorChar, '/');
	}
}
