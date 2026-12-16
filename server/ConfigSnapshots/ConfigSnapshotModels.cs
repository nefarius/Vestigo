using System.Text.Json.Serialization;

namespace Vestigo.ConfigSnapshots;

/// <summary>Versioned on-disk description of one named snapshot. File bytes live beside this manifest.</summary>
public sealed record ConfigSnapshotManifest(
    int SnapshotVersion,
    string Name,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ExpiresUtc,
    long TotalBytes,
    IReadOnlyList<SnapshotFileEntry> Files,
    IReadOnlyList<SnapshotRegistryEntry>? RegistryValues = null)
{
    /// <summary>File manifest schema. Newer readers must fail closed on any other value.</summary>
    public const int SupportedVersion = 1;

    /// <summary>Manifest schema that records registry values beside the files. Older readers must reject it.</summary>
    public const int RegistrySchemaVersion = 2;

    /// <summary>Registry entries, or an empty list when this snapshot has none.</summary>
    public IReadOnlyList<SnapshotRegistryEntry> RegistryEntries => RegistryValues ?? [];

    public ConfigSnapshotSummary ToSummary() =>
        new(Name, CreatedUtc, ExpiresUtc, Files.Count, TotalBytes, Files, RegistryEntries);
}

/// <summary>One snapshot as returned by create, list, and delete. <see cref="Files" /> carries the captured entries.</summary>
public sealed record ConfigSnapshotSummary(
    string Name,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ExpiresUtc,
    int FileCount,
    long TotalBytes,
    IReadOnlyList<SnapshotFileEntry> Files,
    IReadOnlyList<SnapshotRegistryEntry>? RegistryValues = null);

/// <summary>One path captured into a snapshot. Bytes are stored only when <see cref="Existed" /> is true.</summary>
public sealed record SnapshotFileEntry(
    string RequestedPath,
    string FullPath,
    bool Existed,
    string? Sha256,
    long Length,
    string? Attributes,
    DateTimeOffset? LastWriteUtc,
    string? Sddl,
    string? BlobName);

/// <summary>One registry value to capture. <see cref="View" /> is <c>64</c> or <c>32</c>. An empty <see cref="ValueName" /> is the default value.</summary>
public sealed record RegistrySnapshotTarget(string Path, string ValueName, string View = "64");

/// <summary>One registry value captured into a snapshot. Bytes are stored only when <see cref="Existed" /> is true.</summary>
public sealed record SnapshotRegistryEntry(
    string RequestedPath,
    string CanonicalPath,
    string ValueName,
    string View,
    bool Existed,
    string? ValueType,
    string? Sha256,
    int ByteLength,
    string? BlobName);

/// <summary>Live comparison of every entry in a snapshot.</summary>
public sealed record ConfigSnapshotDiffResult(
    string Name,
    bool Drifted,
    IReadOnlyList<ConfigSnapshotFileDiff> Files,
    IReadOnlyList<ConfigSnapshotRegistryDiff>? RegistryValues = null);

/// <summary>
///     One file compared with the snapshot.
///     <see cref="Status" /> is <c>unchanged</c>, <c>modified</c>, <c>created</c>, <c>deleted</c>, or <c>metadata_changed</c>.
/// </summary>
public sealed record ConfigSnapshotFileDiff(
    string RequestedPath,
    string FullPath,
    string Status,
    bool SnapshotExisted,
    bool CurrentExisted,
    string? SnapshotSha256,
    string? CurrentSha256,
    bool AttributesChanged,
    bool PermissionsChanged,
    string? TextDiffSummary);

/// <summary>
///     One registry value compared with the snapshot.
///     <see cref="Status" /> is <c>unchanged</c>, <c>modified</c>, <c>created</c>, <c>deleted</c>, or <c>type_changed</c>.
/// </summary>
public sealed record ConfigSnapshotRegistryDiff(
    string RequestedPath,
    string CanonicalPath,
    string ValueName,
    string View,
    string Status,
    bool SnapshotExisted,
    bool CurrentExisted,
    string? SnapshotValueType,
    string? CurrentValueType,
    string? SnapshotSha256,
    string? CurrentSha256);

/// <summary>Outcome of rolling one snapshot back.</summary>
public sealed record ConfigSnapshotRestoreResult(
    string Name,
    IReadOnlyList<ConfigSnapshotRestoreItem> Items);

/// <summary>
///     One restored path.
///     <see cref="Status" /> is <c>restored</c>, <c>deleted</c>, <c>unchanged</c>, <c>skipped</c>, <c>conflict</c>, or <c>failed</c>.
///     <see cref="Kind" /> is <c>file</c> or <c>registry</c>.
///     <see cref="View" /> is <c>32</c> or <c>64</c> for a registry value and is omitted for a file.
/// </summary>
public sealed record ConfigSnapshotRestoreItem(
    string Kind,
    string RequestedPath,
    string FullPath,
    string Status,
    bool Verified,
    bool PermissionsRestored,
    string? Sha256,
    string? Error,
    IReadOnlyList<string> Differences,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ValueName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? View = null);
