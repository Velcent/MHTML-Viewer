using System.Security.Cryptography;
using System.Text;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;
using System.Diagnostics.CodeAnalysis;
using SharpCompress.Compressors.LZMA;

/// <summary>
/// Streams documents and assets directly from data/data.7z (LZMA/LZMA2) or split
/// data.7z.001... volumes, including AES-256 encrypted archives (password: ArchiveKey).
/// Entries are decompressed on demand; small entries live in a bounded memory LRU and
/// large media entries spill to a temp file so responses stay seekable. All archive IO
/// is serialized because the shared 7z decoder state is not thread-safe.
/// </summary>
internal sealed class SevenZipDataSource : IDisposable {
	const long MaxMemoryEntryBytes = 16 * 1024 * 1024;
	const long MaxLruEntryBytes = 2 * 1024 * 1024;
	const long MaxLruTotalBytes = 64 * 1024 * 1024;

	readonly object gate = new();
	readonly IArchive archive;
	readonly Dictionary<string, IArchiveEntry> entries;
	readonly Dictionary<string, List<string>> filesByDir;
	readonly bool archiveRootIsMhtml;
	readonly string tempMediaDir;
	readonly LinkedList<LruItem> lruOrder = new();
	readonly Dictionary<string, LinkedListNode<LruItem>> lruIndex = new(StringComparer.OrdinalIgnoreCase);
	readonly Dictionary<string, string> tempMedia = new(StringComparer.OrdinalIgnoreCase);
	long lruBytes;

	public string Fingerprint { get; }

	sealed record LruItem(string Key, byte[] Bytes);

	static SevenZipDataSource() {
		// Arsip yang kita pack sendiri adalah trusted input. 7-Zip -mx=9 pakai dictionary
		// LZMA2 64MB, yang lewat 1 byte dari cap keamanan default SharpCompress (64MB).
		// Naikkan cap-nya supaya arsip dictionary besar bisa didecode. Ini cuma batas atas;
		// memori yang dialokasikan tetap sesuai dictionary yang dideklarasikan arsip.
		DictionarySizeLimits.Lzma2 = 1024 * 1024 * 1024; // 1GB
	}
	SevenZipDataSource(IArchive archive, string fingerprint, string tempMediaDir) {
		this.archive = archive;
		Fingerprint = fingerprint;
		this.tempMediaDir = tempMediaDir;

		entries = new Dictionary<string, IArchiveEntry>(StringComparer.OrdinalIgnoreCase);
		foreach (IArchiveEntry entry in archive.Entries) {
			if (entry.IsDirectory) continue;
			string key = NormalizeKey(entry.Key);
			if (key.Length > 0) entries[key] = entry;
		}

		// Archives may mirror the workspace layout (mhtml/...) or contain the mhtml folder
		// contents at the root; in the latter case the archive root is mounted as mhtml/.
		archiveRootIsMhtml = !entries.Keys.Any(key => key.StartsWith("mhtml/", StringComparison.OrdinalIgnoreCase));

		filesByDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
		foreach (string key in entries.Keys) {
			string virtualPath = ToVirtualPath(key);
			int slash = virtualPath.LastIndexOf('/');
			string dir = slash >= 0 ? virtualPath[..slash] : string.Empty;
			if (!filesByDir.TryGetValue(dir, out List<string>? list)) {
				filesByDir[dir] = list = new List<string>();
			}
			list.Add(virtualPath);
		}
	}
	public static SevenZipDataSource? TryOpen(string workspaceRoot, out string? error) {
		return TryOpenAt(Path.Combine(workspaceRoot, "data"), out error);
	}

	/// <summary>
	/// Opens data.7z or the data.7z.001... volume set from an explicit archive folder,
	/// so collections beside the exe (or under download/) can be opened too.
	/// </summary>
	public static SevenZipDataSource? TryOpenAt(string dataDir, out string? error) {
		error = null;
		List<FileInfo> volumes = FindVolumes(dataDir);
		if (volumes.Count == 0) return null;

		IArchive? archive = null;
		try {
			var options = new ReaderOptions {
				Password = string.IsNullOrEmpty(ArchiveKey.Password) ? null : ArchiveKey.Password,
				LookForHeader = true,
			};
			archive = SevenZipArchive.OpenArchive(volumes, options);

			var fingerprint = new StringBuilder();
			fingerprint.Append(Path.GetFullPath(dataDir)).Append(';');
			foreach (FileInfo volume in volumes) {
				fingerprint.Append(volume.Name).Append('|')
					.Append(volume.Length).Append('|')
					.Append(volume.LastWriteTimeUtc.Ticks).Append(';');
			}

#if WINDOWS
			string tempMediaDir = Path.Combine(AppPaths.TempDirectory, "ArchiveMedia");
#elif ANDROID
			string tempMediaDir = Path.Combine(AppPaths.MediaCacheDirectory, "ArchiveMedia");
#endif
			CleanupPartialFiles(tempMediaDir);
			return new SevenZipDataSource(archive, fingerprint.ToString(), tempMediaDir);
		} catch (Exception ex) {
			archive?.Dispose();
			error = ex.Message;
			return null;
		}
	}

	static List<FileInfo> FindVolumes(string dataDir) {
		var volumes = new List<FileInfo>();
		if (!Directory.Exists(dataDir)) return volumes;

		string single = Path.Combine(dataDir, "data.7z");
		if (File.Exists(single)) {
			volumes.Add(new FileInfo(single));
			return volumes;
		}

		for (int i = 1; i <= 9999; i++) {
			string part = Path.Combine(dataDir, "data.7z." + i.ToString("D3"));
			if (!File.Exists(part)) break;
			volumes.Add(new FileInfo(part));
		}
		return volumes;
	}

	static void CleanupPartialFiles(string tempMediaDir) {
		try {
			if (!Directory.Exists(tempMediaDir)) return;
			foreach (string file in Directory.EnumerateFiles(tempMediaDir, "*.partial")) {
				File.Delete(file);
			}
		} catch {
			// Temp cleanup is best-effort.
		}
	}

	public bool Contains(string workspaceRelativePath) {
		return TryResolveEntry(workspaceRelativePath, out _, out _);
	}

	/// <summary>All archive files as workspace-relative paths (forward slashes).</summary>
	public IEnumerable<string> EnumerateFiles() {
		foreach (string key in entries.Keys) yield return ToVirtualPath(key);
	}

	public bool HasDirectory(string virtualDirectory) {
		return filesByDir.ContainsKey(NormalizeKey(virtualDirectory));
	}

	public IEnumerable<string> EnumerateFilesInDirectory(string virtualDirectory) {
		return filesByDir.TryGetValue(NormalizeKey(virtualDirectory), out List<string>? list)
			? list
			: Enumerable.Empty<string>();
	}

	/// <summary>
	/// Fully reads an entry (documents, manifests). Small results are LRU-cached so shared
	/// assets referenced by many pages are not decompressed again and again.
	/// </summary>
	public byte[] ReadAllBytes(string workspaceRelativePath) {
		lock (gate) {
			if (!TryResolveEntry(workspaceRelativePath, out string key, out IArchiveEntry? entry)) {
				throw new FileNotFoundException("Archive entry not found: " + workspaceRelativePath);
			}
			return GetBytesLocked(key, entry);
		}
	}

	/// <summary>
	/// Opens a seekable stream for an entry: memory for small entries, a temp file for large
	/// media so byte-range responses work without holding the archive lock during playback.
	/// </summary>
	public Stream OpenRead(string workspaceRelativePath) {
		lock (gate) {
			if (!TryResolveEntry(workspaceRelativePath, out string key, out IArchiveEntry? entry)) {
				throw new FileNotFoundException("Archive entry not found: " + workspaceRelativePath);
			}

			if (entry.Size > MaxMemoryEntryBytes) {
				string path = GetTempFileLocked(key, entry);
				return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
			}

			return new MemoryStream(GetBytesLocked(key, entry), writable: false);
		}
	}

	/// <summary>
	/// Single sequential pass over the archive (solid-folder friendly) that captures the first
	/// 512 bytes of every .mhtml/.mht entry for the Snapshot-Content-Location link index.
	/// This is the expensive first-run step that data/data-cache.bin makes unnecessary later.
	/// </summary>
	public Dictionary<string, string> ScanSnapshotHeaders(IProgress<int>? progress) {
		lock (gate) {
			var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			byte[] prefix = new byte[512];
			byte[] scratch = new byte[65536];
			int total = entries.Count;
			int done = 0;
			int lastPercent = -1;

			using IReader reader = archive.ExtractAllEntries();
			while (reader.MoveToNextEntry()) {
				IEntry entry = reader.Entry;
				if (entry.IsDirectory) continue;

				string key = NormalizeKey(entry.Key);
				if (key.Length == 0) continue;

				string ext = Path.GetExtension(key);
				if (ext.Equals(".mhtml", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mht", StringComparison.OrdinalIgnoreCase)) {
					using Stream stream = reader.OpenEntryStream();
					int read = 0;
					while (read < prefix.Length) {
						int n = stream.Read(prefix, read, prefix.Length - read);
						if (n <= 0) break;
						read += n;
					}
					result[ToVirtualPath(key)] = Encoding.ASCII.GetString(prefix, 0, read);
					// Fully drain so the shared solid-folder decoder stays aligned for the next entry.
					while (stream.Read(scratch, 0, scratch.Length) > 0) { }
				}
				// Entries that are not opened are decompress-skipped automatically by MoveToNextEntry.

				done++;
				int percent = total == 0 ? 100 : (int)((long)done * 100 / total);
				if (percent != lastPercent) {
					lastPercent = percent;
					progress?.Report(percent);
				}
			}

			return result;
		}
	}

	bool TryResolveEntry(string workspaceRelativePath, out string key, [NotNullWhen(true)] out IArchiveEntry? entry) {
		key = NormalizeKey(workspaceRelativePath);
		if (entries.TryGetValue(key, out entry)) return true;

		if (archiveRootIsMhtml && key.StartsWith("mhtml/", StringComparison.OrdinalIgnoreCase)) {
			string stripped = key["mhtml/".Length..];
			if (stripped.Length > 0 && entries.TryGetValue(stripped, out entry)) {
				key = stripped;
				return true;
			}
		}

		entry = null;
		return false;
	}

	string ToVirtualPath(string key) {
		return archiveRootIsMhtml ? "mhtml/" + key : key;
	}

	static string NormalizeKey(string? key) {
		return string.IsNullOrWhiteSpace(key) ? string.Empty : key.Replace('\\', '/').TrimStart('/');
	}

	byte[] GetBytesLocked(string key, IArchiveEntry entry) {
		if (lruIndex.TryGetValue(key, out LinkedListNode<LruItem>? node)) {
			lruOrder.Remove(node);
			lruOrder.AddFirst(node);
			return node.Value.Bytes;
		}

		using Stream stream = entry.OpenEntryStream();
		byte[] bytes = ReadFully(stream, entry.Size);

		if (bytes.LongLength <= MaxLruEntryBytes) {
			while (lruOrder.Count > 0 && lruBytes + bytes.LongLength > MaxLruTotalBytes) {
				LinkedListNode<LruItem> last = lruOrder.Last!;
				lruOrder.RemoveLast();
				lruIndex.Remove(last.Value.Key);
				lruBytes -= last.Value.Bytes.LongLength;
			}
			LinkedListNode<LruItem> added = lruOrder.AddFirst(new LruItem(key, bytes));
			lruIndex[key] = added;
			lruBytes += bytes.LongLength;
		}

		return bytes;
	}

	string GetTempFileLocked(string key, IArchiveEntry entry) {
		if (tempMedia.TryGetValue(key, out string? cached) && File.Exists(cached)) return cached;

		Directory.CreateDirectory(tempMediaDir);
		string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Fingerprint + "|" + key)))[..32];
		string target = Path.Combine(tempMediaDir, hash + ".bin");
		if (!File.Exists(target)) {
			string partial = target + ".partial";
			using (Stream stream = entry.OpenEntryStream())
			using (var fs = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 65536)) {
				stream.CopyTo(fs, 1024 * 1024);
			}
			File.Move(partial, target, overwrite: true);
		}

		tempMedia[key] = target;
		return target;
	}

	static byte[] ReadFully(Stream stream, long expectedSize) {
		int capacity = expectedSize > 0 && expectedSize <= int.MaxValue ? (int)expectedSize : 0;
		using var ms = new MemoryStream(capacity);
		stream.CopyTo(ms, 65536);
		return ms.ToArray();
	}

	public void Dispose() {
		lock (gate) {
			archive.Dispose();
			lruOrder.Clear();
			lruIndex.Clear();
			lruBytes = 0;
			tempMedia.Clear();
		}
	}
}