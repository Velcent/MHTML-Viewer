using System.Text;

/// <summary>
/// Binary startup cache for archive-backed workspaces: data/data-cache.bin.
/// Stores the sidebar tree and link index keyed by an archive fingerprint, so the
/// expensive solid-archive scan only runs when the archive (or loose files) change.
/// </summary>
internal static class ArchiveIndexCache {
	public const string FileName = "data-cache.bin";

	const string Magic = "MHTMLViewerDataCache";
	const int Version = 1;

	/// <summary>
	/// Reads the cached tree/link index. Stale fingerprints or corrupt files are cache misses.
	/// </summary>
	public static bool TryLoad(string path, string fingerprint, out ViewerCacheData cache) {
		cache = default!;
		if (!File.Exists(path)) return false;

		try {
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
			using var reader = new BinaryReader(fs, Encoding.UTF8);

			if (!reader.ReadString().Equals(Magic, StringComparison.Ordinal)) return false;
			if (reader.ReadInt32() != Version) return false;
			if (!reader.ReadString().Equals(fingerprint, StringComparison.Ordinal)) return false;

			string firstFile = reader.ReadString();
			Dictionary<string, string> locations = ViewerCacheStore.ReadStringDictionary(reader, StringComparer.OrdinalIgnoreCase);
			List<Node> tree = ViewerCacheStore.ReadNodeList(reader);

			cache = new ViewerCacheData(firstFile, tree, locations);
			return true;
		} catch {
			return false;
		}
	}

	public static void Save(string path, string fingerprint, ViewerCacheData cache) {
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			string temp = path + ".tmp";
			using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
			using (var writer = new BinaryWriter(fs, Encoding.UTF8)) {
				writer.Write(Magic);
				writer.Write(Version);
				writer.Write(fingerprint);
				writer.Write(cache.FirstFile);
				ViewerCacheStore.WriteStringDictionary(writer, cache.ContentLocations);
				ViewerCacheStore.WriteNodeList(writer, cache.Tree);
			}
			File.Move(temp, path, overwrite: true);
		} catch {
			// Cache is an optimization only; a failed write just means a rebuild next time.
		}
	}
}