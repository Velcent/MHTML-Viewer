/// <summary>
/// Discovers internal doc collections next to the exe (non-recursive) and merges
/// them with user-added entries persisted in state.json.
/// Internal list: loose "Data" folder, "Data" archive, and archive-bearing sibling folders.
/// </summary>
internal static class DocsRegistry {
	/// <summary>Folder that contains the exe / classic data layout; set once at startup.</summary>
	public static string HomeRoot { get; set; } = string.Empty;

	public static string DownloadRoot => Path.Combine(HomeRoot, "download");

	public static bool HasArchive(string dir) =>
		File.Exists(Path.Combine(dir, "data.7z")) ||
		File.Exists(Path.Combine(dir, "data.7z.001"));

	public static List<DocEntry> ScanInternal() {
		var list = new List<DocEntry>();
		string root = HomeRoot;
		if (root.Length == 0) return list;

		// 1) Classic loose workspace: mhtml/ (+ optional assets/) directly beside the exe.
		if (Directory.Exists(Path.Combine(root, "mhtml"))) {
			list.Add(new DocEntry {
				Id = "internal:folder", Name = "Data", Root = root,
				IsArchive = false, IsInternal = true, Source = "internal"
			});
		}

		// 2) Classic data archive: data/data.7z or data/data.7z.001 beside the exe.
		string dataDir = Path.Combine(root, "data");
		if (HasArchive(dataDir)) {
			list.Add(new DocEntry {
				Id = "internal:archive", Name = "Data", Root = root, ArchiveDir = dataDir,
				IsArchive = true, IsInternal = true, Source = "internal"
			});
		}

		// 3) Sibling folders: non-recursive probe of each dir next to the exe.
		//    a) Loose workspace — mhtml/ (and optionally assets/) inside the sibling.
		//    b) Archive collection — data.7z / data.7z.001 DIRECTLY inside the sibling.
		try {
			foreach (string dir in Directory.EnumerateDirectories(root)
				.OrderBy(d => Path.GetFileName(d), new NaturalComparer())) {
				string name = Path.GetFileName(dir);
				if (name.Equals("data", StringComparison.OrdinalIgnoreCase) ||
					name.Equals("download", StringComparison.OrdinalIgnoreCase)) continue;

				if (Directory.Exists(Path.Combine(dir, "mhtml"))) {
					list.Add(new DocEntry {
						Id = "internal:dir:" + name, Name = name, Root = dir,
						IsArchive = false, IsInternal = true, Source = "internal"
					});
				} else if (HasArchive(dir)) {
					list.Add(new DocEntry {
						Id = "internal:dir:" + name, Name = name, Root = dir, ArchiveDir = dir,
						IsArchive = true, IsInternal = true, Source = "internal"
					});
				}
			}
		} catch {
			// Enumeration is best-effort (permissions, reparse points, etc.).
		}

		return list;
	}

	public static List<DocEntry> GetAll() {
		List<DocEntry> all = ScanInternal();
		foreach (DocEntry user in State.Current.Docs) {
			if (all.Any(e => e.Root.Equals(user.Root, StringComparison.OrdinalIgnoreCase) && e.IsArchive == user.IsArchive)) continue;
			all.Add(user);
		}
		return all;
	}

	public static DocEntry? Find(string id) =>
		GetAll().FirstOrDefault(e => e.Id.Equals(id, StringComparison.Ordinal));

	public static bool IsDuplicate(string root, bool archive) =>
		GetAll().Any(e => e.Root.Equals(root, StringComparison.OrdinalIgnoreCase) && e.IsArchive == archive);

	public static void AddUser(DocEntry entry) {
		entry.IsInternal = false;
		State.Current.Docs.Add(entry);
		State.Save(State.Current);
	}

	public static bool RemoveUser(string id) {
		int removed = State.Current.Docs.RemoveAll(e => e.Id.Equals(id, StringComparison.Ordinal));
		if (removed > 0) State.Save(State.Current);
		return removed > 0;
	}

	/// <summary>
	/// Detects whether a picked folder is an archive collection (data.7z / data.7z.001
	/// directly inside) or a loose workspace (mhtml/ with optional assets/).
	/// </summary>
	public static bool TryDescribeFolder(string folder, out bool archive, out string? archiveDir) {
		archive = false;
		archiveDir = null;
		if (HasArchive(folder)) { archive = true; archiveDir = folder; return true; }
		if (Directory.Exists(Path.Combine(folder, "mhtml"))) return true;
		return false;
	}
}