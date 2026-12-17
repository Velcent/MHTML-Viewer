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
	[property: JsonPropertyName("update")] bool Update,
	[property: JsonPropertyName("version")] string? Version,
	[property: JsonPropertyName("icon")] string? Icon,      // data URI (svg/png) dari release
	[property: JsonPropertyName("groupId")] string? GroupId);

/// <summary>One downloadable archive volume. Size + Sha256 selalu dari manifest.json.</summary>
internal sealed record DownloadPart(
	[property: JsonPropertyName("url")] string Url,
	[property: JsonPropertyName("size")] long Size,
	[property: JsonPropertyName("sha256")] string? Sha256);

/// <summary>Satu versi rilis. Id = tag (UE-Docs-5.9); GroupId = UE-Docs; Name = nama grup (Unreal Engine).</summary>
internal sealed record DownloadCatalogEntry(
	[property: JsonPropertyName("id")] string Id,
	[property: JsonPropertyName("groupId")] string GroupId,
	[property: JsonPropertyName("version")] string Version,
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("parts")] List<DownloadPart> Parts,
	[property: JsonPropertyName("maintenance")] bool Maintenance = false);

internal sealed record DownloadPartProgress(
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("size")] long Size,
	[property: JsonPropertyName("done")] long Done,
	[property: JsonPropertyName("state")] string State);

internal sealed record DownloadProgress(
	[property: JsonPropertyName("catalogId")] string CatalogId,
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("total")] long Total,
	[property: JsonPropertyName("done")] long Done,
	[property: JsonPropertyName("speed")] long Speed,
	[property: JsonPropertyName("status")] string Status,
	[property: JsonPropertyName("message")] string Message,
	[property: JsonPropertyName("parts")] List<DownloadPartProgress> Parts);

internal sealed record DownloadJobInfo(
	[property: JsonPropertyName("id")] string Id,
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("state")] string State,
	[property: JsonPropertyName("queuePos")] int QueuePos,
	[property: JsonPropertyName("message")] string Message,
	[property: JsonPropertyName("progress")] DownloadProgress? Progress,
	[property: JsonPropertyName("groupId")] string GroupId,
	[property: JsonPropertyName("version")] string Version);

internal sealed record DocUpdateInfo(
	[property: JsonPropertyName("docId")] string DocId,
	[property: JsonPropertyName("catalogId")] string CatalogId,
	[property: JsonPropertyName("name")] string Name);

/// <summary>Satu versi untuk halaman pilih versi.</summary>
internal sealed record CatalogVersion(
	[property: JsonPropertyName("id")] string Id,
	[property: JsonPropertyName("version")] string Version,
	[property: JsonPropertyName("size")] long Size,
	[property: JsonPropertyName("parts")] int Parts,
	[property: JsonPropertyName("maintenance")] bool Maintenance);

/// <summary>Grup nesting untuk halaman Download Docs.</summary>
internal sealed record CatalogGroup(
	[property: JsonPropertyName("id")] string Id,
	[property: JsonPropertyName("name")] string Name,
	[property: JsonPropertyName("parentId")] string? ParentId,
	[property: JsonPropertyName("icon")] string? Icon,
	[property: JsonPropertyName("children")] List<CatalogGroup> Children,
	[property: JsonPropertyName("versions")] List<CatalogVersion> Versions);

internal sealed record HomeMeta(
	[property: JsonPropertyName("version")] string Version,
	[property: JsonPropertyName("updateVersion")] string? UpdateVersion,
	[property: JsonPropertyName("updateProgress")] double UpdateProgress,
	[property: JsonPropertyName("autoInstall")] bool AutoInstall,
	[property: JsonPropertyName("checking")] bool Checking,
	[property: JsonPropertyName("docUpdates")] List<DocUpdateInfo> DocUpdates,
	[property: JsonPropertyName("updateStatus")] string UpdateStatus,
	[property: JsonPropertyName("updateBlocked")] bool UpdateBlocked,
	[property: JsonPropertyName("installDir")] string InstallDir,
	[property: JsonPropertyName("cardView")] string CardView,
	[property: JsonPropertyName("cardSort")] string CardSort,
	[property: JsonPropertyName("docsSort")] string DocsSort,
	[property: JsonPropertyName("theme")] string Theme);