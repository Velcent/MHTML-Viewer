using System.Text.Json.Serialization;

/// <summary>Homepage card DTO consumed by HomePage.html.</summary>
internal sealed record HomeCard(
	[property: JsonPropertyName("id")] string Id,
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("kind")] string Kind,      // add | folder | archive
	[property: JsonPropertyName("internal")] bool Internal,
	[property: JsonPropertyName("source")] string Source,  // internal | local | download
	[property: JsonPropertyName("missing")] bool Missing,
	[property: JsonPropertyName("catalogId")] string? CatalogId,
	[property: JsonPropertyName("update")] bool Update
);

/// <summary>One downloadable archive volume. Sha256 null = tidak diverifikasi per-part.</summary>
internal sealed record DownloadPart(
	[property: JsonPropertyName("url")] string Url,
	[property: JsonPropertyName("size")] long Size,
	[property: JsonPropertyName("sha256")] string? Sha256
);

/// <summary>One named collection in the built-in download list.
/// Maintenance = ada file MAINTENANCE di release yang sama dengan data.7z(.001).</summary>
internal sealed record DownloadCatalogEntry(
	[property: JsonPropertyName("id")] string Id,
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("parts")] List<DownloadPart> Parts,
	[property: JsonPropertyName("maintenance")] bool Maintenance = false
);

internal sealed record DownloadPartProgress(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("size")] long Size,
	[property: JsonPropertyName("done")] long Done,
	[property: JsonPropertyName("state")] string State     // pending | downloading | done | error
);

/// <summary>Live download job snapshot pushed to the homepage.</summary>
internal sealed record DownloadProgress(
	[property: JsonPropertyName("catalogId")] string CatalogId,
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("total")] long Total,
	[property: JsonPropertyName("done")] long Done,
	[property: JsonPropertyName("speed")] long Speed,
	[property: JsonPropertyName("status")] string Status,  // downloading | retrying | waiting | verifying | maintenance | done | canceled
	[property: JsonPropertyName("message")] string Message,
	[property: JsonPropertyName("parts")] List<DownloadPartProgress> Parts
);

/// <summary>Snapshot satu job download (aktif/antre/paused) untuk homepage.</summary>
internal sealed record DownloadJobInfo(
	[property: JsonPropertyName("id")] string Id,            // catalog id
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("state")] string State,      // downloading | queued | paused
	[property: JsonPropertyName("queuePos")] int QueuePos,   // 1-based; 0 = tidak mengantre
	[property: JsonPropertyName("message")] string Message,
	[property: JsonPropertyName("progress")] DownloadProgress? Progress
);

/// <summary>A downloaded collection whose catalog sha256 differs from its data.json.</summary>
internal sealed record DocUpdateInfo(
	[property: JsonPropertyName("docId")] string DocId,
	[property: JsonPropertyName("catalogId")] string CatalogId,
	[property: JsonPropertyName("name")] string Name
);

/// <summary>App/update/settings state pushed to the homepage header + settings panel.</summary>
internal sealed record HomeMeta(
	[property: JsonPropertyName("version")] string Version,
	[property: JsonPropertyName("updateVersion")] string? UpdateVersion,
	[property: JsonPropertyName("updateProgress")] double UpdateProgress, // <0 = tidak download
	[property: JsonPropertyName("autoInstall")] bool AutoInstall,
	[property: JsonPropertyName("checking")] bool Checking,
	[property: JsonPropertyName("docUpdates")] List<DocUpdateInfo> DocUpdates,
	[property: JsonPropertyName("updateStatus")] string UpdateStatus,
	[property: JsonPropertyName("updateBlocked")] bool UpdateBlocked,
	[property: JsonPropertyName("installDir")] string InstallDir
);