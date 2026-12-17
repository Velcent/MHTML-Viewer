using System.Text.Json.Serialization;

/// <summary>
/// One documentation collection shown as a homepage.
/// Internal entries are rediscovered every startup; user entries persist in state.json.
/// </summary>
internal sealed class DocEntry {
	[JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
	[JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
	[JsonPropertyName("root")] public string Root { get; set; } = string.Empty;
	[JsonPropertyName("archiveDir")] public string? ArchiveDir { get; set; }
	[JsonPropertyName("archive")] public bool IsArchive { get; set; }
	[JsonPropertyName("internal")] public bool IsInternal { get; set; }
	/// <summary>internal | local | download</summary>
	[JsonPropertyName("source")] public string Source { get; set; } = "local";
	[JsonPropertyName("catalogId")] public string? CatalogId { get; set; }
	[JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
}