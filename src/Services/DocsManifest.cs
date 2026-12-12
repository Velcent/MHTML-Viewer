using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Per-part checksum entry inside data.json.</summary>
internal sealed class DocsManifestPart {
	[JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
	[JsonPropertyName("size")] public long Size { get; set; }
	[JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
}

/// <summary>
/// data.json written next to the downloaded data.7z(.001) parts.
/// Written twice: a baseline (complete:false, expected catalog hashes) BEFORE the first byte
/// downloads, and the final version (complete:true, measured hashes) after every part verifies.
/// Update detection compares each catalog part hash with these: an update exists only when
/// ALL of them differ. A baseline is never trusted as a source of verified file hashes.
/// </summary>
internal sealed class DocsManifest {
	[JsonPropertyName("catalogId")] public string CatalogId { get; set; } = string.Empty;
	[JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
	[JsonPropertyName("updatedAtUtc")] public string UpdatedAtUtc { get; set; } = string.Empty;
	/// <summary>false = baseline/in-progress; true = all parts downloaded and verified.
	/// Default true so data.json written by older versions stays valid.</summary>
	[JsonPropertyName("complete")] public bool Complete { get; set; } = true;
	[JsonPropertyName("parts")] public List<DocsManifestPart> Parts { get; set; } = new();
}

internal static class DocsManifestStore {
	public const string FileName = "data.json";

	public static DocsManifest? Load(string dir) {
		string path = Path.Combine(dir, FileName);
		if (!File.Exists(path)) return null;
		try {
			return JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.DocsManifest);
		} catch {
			return null;
		}
	}

	public static void Save(string dir, DocsManifest manifest) {
		Directory.CreateDirectory(dir);
		File.WriteAllText(Path.Combine(dir, FileName), JsonSerializer.Serialize(manifest, AppJsonContext.Default.DocsManifest));
	}
}