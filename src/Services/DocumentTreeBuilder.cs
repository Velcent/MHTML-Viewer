using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

/// <summary>
/// Creates the nested sidebar structure from the local documentation folder.
/// </summary>
internal static class DocumentTreeBuilder {
	/// <summary>
	/// Builds the sidebar tree from local MHTML/HTML files and folds platform/API variants into one entry.
	/// </summary>
	public static List<Node> Build(string root, string workspaceRoot) {
		IEnumerable<string> files = Directory.Exists(root)
			? Directory.EnumerateFiles(root, "*.mhtml", SearchOption.AllDirectories)
				.Concat(Directory.EnumerateFiles(root, "*.html", SearchOption.AllDirectories))
			: Enumerable.Empty<string>();
		return BuildFromFiles(files, root, workspaceRoot);
	}

	/// <summary>
	/// Builds the tree from an explicit file list so archive-backed (virtual) workspaces need no disk IO.
	/// </summary>
	public static List<Node> BuildFromFiles(IEnumerable<string> files, string root, string workspaceRoot) {
		// Variant files use explicit "[--Option--]" suffixes and represent one logical topic in the sidebar.
		List<string> allFiles = files
			.GroupBy(GetSwitchVariantGroupKey, StringComparer.OrdinalIgnoreCase)
			.Select(group => group
				.OrderBy(GetSwitchVariantDefaultRank)
				.ThenBy(file => file, StringComparer.OrdinalIgnoreCase)
				.First())
			.ToList();

		Dictionary<string, List<string>> filesByDir = allFiles
			.GroupBy(file => Path.GetDirectoryName(file)!)
			.ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

		// Derive the directory skeleton from file paths; archive-only folders do not exist on disk.
		var dirsByParent = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
		string fullRoot = Path.GetFullPath(root);
		foreach (string file in allFiles) {
			string? dir = Path.GetDirectoryName(file);
			while (!string.IsNullOrEmpty(dir) && !dir.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)) {
				string parent = Path.GetDirectoryName(dir) ?? string.Empty;
				if (parent.Length == 0) break;
				if (!dirsByParent.TryGetValue(parent, out HashSet<string>? children)) {
					dirsByParent[parent] = children = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				}
				if (!children.Add(dir)) break;
				dir = parent;
			}
		}

		return BuildNode(fullRoot, filesByDir, dirsByParent, workspaceRoot);
	}

	/// <summary>
	/// Finds the first navigable file in tree order so startup has a deterministic default document.
	/// </summary>
	public static string FindFirstTreePath(List<Node> nodes) {
		foreach (Node node in nodes) {
			if (!string.IsNullOrWhiteSpace(node.Path)) return node.Path;
			if (node.Children != null) {
				string childPath = FindFirstTreePath(node.Children);
				if (!string.IsNullOrWhiteSpace(childPath)) return childPath;
			}
		}

		return string.Empty;
	}

	/// <summary>
	/// Fallback first-file lookup used when the tree cache is not available.
	/// </summary>
	public static string FindFirstFile(string root, string workspaceRoot) {
		if (!Directory.Exists(root)) return string.Empty;
		IOrderedEnumerable<string> files = Directory.GetFiles(root, "*.mhtml", SearchOption.AllDirectories)
			.GroupBy(GetSwitchVariantGroupKey, StringComparer.OrdinalIgnoreCase)
			.Select(group => group
				.OrderBy(GetSwitchVariantDefaultRank)
				.ThenBy(file => file, StringComparer.OrdinalIgnoreCase)
				.First())
			.OrderBy(file => ExtractNumber(Path.GetFileName(file)))
			.ThenBy(file => file);

		string first = files.FirstOrDefault() ?? string.Empty;
		return string.IsNullOrEmpty(first) ? string.Empty : ToWorkspacePath(workspaceRoot, first);
	}

	static List<Node> BuildNode(string currentDir, Dictionary<string, List<string>> filesByDir, Dictionary<string, HashSet<string>> dirsByParent, string workspaceRoot) {
		var items = new ConcurrentBag<Node>();

		// Files and folders are collected in parallel, then sorted once at the end for deterministic output.
		if (filesByDir.TryGetValue(currentDir, out List<string>? files)) {
			Parallel.ForEach(files, file => {
				items.Add(new Node {
					Name = DecodeTreeName(GetSwitchVariantBaseName(Path.GetFileNameWithoutExtension(file))),
					Path = ToWorkspacePath(workspaceRoot, file),
					KeepNumbering = IsInsideApiReferencePath(file)
				});
			});
		}

		IEnumerable<string> subDirs = dirsByParent.TryGetValue(currentDir, out HashSet<string>? childDirs)
			? childDirs
			: Enumerable.Empty<string>();
		Parallel.ForEach(subDirs, dir => {
			if (!HasContent(dir, filesByDir)) return;

			List<Node> children = BuildNode(dir, filesByDir, dirsByParent, workspaceRoot);
			// If a folder has a same-named document, clicking the folder opens that overview page.
			string? twinFile = filesByDir.TryGetValue(currentDir, out List<string>? currentFiles)
				? currentFiles.FirstOrDefault(file =>
					GetSwitchVariantBaseName(Path.GetFileNameWithoutExtension(file))
						.Equals(Path.GetFileName(dir), StringComparison.OrdinalIgnoreCase))
				: null;

			items.Add(new Node {
				Name = DecodeTreeName(Path.GetFileName(dir)),
				Path = ToWorkspacePath(workspaceRoot, twinFile ?? FindFirstFromCache(dir, filesByDir)),
				KeepNumbering = IsInsideApiReferencePath(dir),
				Children = children
			});
		});

		return SortTreeItems(currentDir, items);
	}

	static bool HasContent(string dir, Dictionary<string, List<string>> filesByDir) {
		// Avoid creating empty directory nodes when no document exists under that branch.
		return filesByDir.ContainsKey(dir) ||
			filesByDir.Keys.Any(key =>
				key.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
	}

	static bool IsApiReferencePath(string path) {
		return GetApiReferenceDepth(path) >= 0;
	}

	static bool IsInsideApiReferencePath(string path) {
		return GetApiReferenceDepth(path) > 0;
	}

	static int GetApiReferenceDepth(string path) {
		string fullPath = Path.GetFullPath(path);
		string[] parts = fullPath.Split(
			new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
			StringSplitOptions.RemoveEmptyEntries
		);

		for (int i = 0; i < parts.Length; i++) {
			string name = NormalizeNumberedFolderName(parts[i]);
			if (name 
				is "Unreal Engine Blueprint API Reference"
				or "Unreal Engine C++ API Reference"
				or "Unreal Engine Python API Documentation"
				or "Unreal Engine Learning"
				or "MetaHuman Learning"
				or "Fortnite Learning"
			) {
				return parts.Length - i - 1;
			}
		}

		return -1;
	}

	static string NormalizeNumberedFolderName(string name) {
		return Regex.Replace(name, @"^\d+\.\s*", "");
	}

	static IOrderedEnumerable<string> SortFilesForTree(string dir, IEnumerable<string> files) {
		// API reference pages are naturally named by symbol, while tutorial pages often start with numbers.
		return IsApiReferencePath(dir)
			? files.OrderBy(file => Path.GetFileNameWithoutExtension(file), new NaturalComparer())
			: files
				.OrderBy(file => ExtractNumber(Path.GetFileName(file)))
				.ThenBy(file => file, StringComparer.OrdinalIgnoreCase);
	}

	static List<Node> SortTreeItems(string currentDir, IEnumerable<Node> items) {
		// Directory nodes win over duplicate file nodes so expandable groups remain visible.
		IEnumerable<Node> deduped = items
			.GroupBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
			.Select(group => group.FirstOrDefault(node => node.Children != null) ?? group.First());

		return (IsApiReferencePath(currentDir)
				? deduped.OrderBy(node => node.Name, new NaturalComparer())
				: deduped.OrderBy(node => ExtractNumber(node.Name)).ThenBy(node => node.Name, new NaturalComparer()))
			.ToList();
	}

	static string FindFirstFromCache(string dir, Dictionary<string, List<string>> filesByDir) {
		IEnumerable<string> directFiles = filesByDir.TryGetValue(dir, out List<string>? files)
			? files
			: Enumerable.Empty<string>();
		string? directFirst = SortFilesForTree(dir, directFiles).FirstOrDefault();
		if (!string.IsNullOrEmpty(directFirst)) return directFirst;

		IEnumerable<string> nestedFiles = filesByDir
			.Where(kv => kv.Key.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
			.SelectMany(kv => kv.Value);
		return SortFilesForTree(dir, nestedFiles).FirstOrDefault() ?? string.Empty;
	}

	static string ToWorkspacePath(string workspaceRoot, string path) {
		if (string.IsNullOrWhiteSpace(path)) return string.Empty;
		string relative = Path.GetRelativePath(workspaceRoot, path);
		return relative
			.Replace(Path.DirectorySeparatorChar, '/')
			.Replace(Path.AltDirectorySeparatorChar, '/');
	}

	static string DecodeTreeName(string name) {
		// Some generated filenames contain entity-like tokens ending in underscores instead of semicolons.
		string normalized = Regex.Replace(
			name,
			@"&(#\d+|#x[0-9a-fA-F]+|[A-Za-z][A-Za-z0-9]+)_",
			"&$1;"
		);
		return WebUtility.HtmlDecode(normalized);
	}

	static string GetSwitchVariantGroupKey(string file) {
		string dir = Path.GetDirectoryName(file) ?? "";
		string ext = Path.GetExtension(file);
		string baseName = GetSwitchVariantBaseName(Path.GetFileNameWithoutExtension(file));
		return $"{dir}|{ext}|{baseName}";
	}

	static string GetSwitchVariantBaseName(string name) {
		return SwitchVariantNaming.GetBaseName(name);
	}

	static int GetSwitchVariantDefaultRank(string file) {
		return SwitchVariantNaming.GetDefaultRankForName(Path.GetFileNameWithoutExtension(file));
	}

	static int ExtractNumber(string name) {
		string[] parts = name.Split('.');
		return int.TryParse(parts[0], out int number) ? number : int.MaxValue;
	}
}
