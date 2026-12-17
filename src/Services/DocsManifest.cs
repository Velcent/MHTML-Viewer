using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Entri checksum per-part di dalam data.json maupun manifest.json.</summary>
internal sealed class DocsManifestPart {
	[JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
	[JsonPropertyName("size")] public long Size { get; set; }
	[JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
}

/// <summary>
/// manifest.json yang di-upload manual ke SETIAP release GitHub (app dan data).
/// Satu-satunya sumber size + SHA-256 untuk semua download dan update — diambil lewat
/// URL download.
/// </summary>
internal sealed class ReleaseManifest {
	[JsonPropertyName("parts")] public List<DocsManifestPart> Parts { get; set; } = new();
}

/// <summary>
/// data.json yang ditulis di sebelah part data.7z(.001) hasil download.
/// Ditulis dua kali: baseline (complete:false, hash harapan dari manifest.json) SEBELUM
/// byte pertama, lalu final (complete:true, hash terukur) setelah semua part terverifikasi.
/// Deteksi update membandingkan hash manifest.json rilis dengan ini: update ada hanya
/// kalau SEMUA hash beda. Baseline tidak pernah dipercaya sebagai sumber hash terverifikasi.
/// </summary>
internal sealed class DocsManifest {
	[JsonPropertyName("catalogId")] public string CatalogId { get; set; } = string.Empty;
	[JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
	[JsonPropertyName("updatedAtUtc")] public string UpdatedAtUtc { get; set; } = string.Empty;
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