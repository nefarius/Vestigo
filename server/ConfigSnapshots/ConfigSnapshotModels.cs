namespace Vestigo.ConfigSnapshots;

/// <summary>Versioned on-disk description of one named snapshot. File bytes live beside this manifest.</summary>
public sealed record ConfigSnapshotManifest(
    int SnapshotVersion,
    string Name,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ExpiresUtc,
    long TotalBytes,
    IReadOnlyList<SnapshotFileEntry> Files)
{
    /// <summary>Manifest schema written by this build. Newer readers must fail closed on any other value.</summary>
    public const int SupportedVersion = 1;

    public ConfigSnapshotSummary ToSummary() =>
        new(Name, CreatedUtc, ExpiresUtc, Files.Count, TotalBytes, Files);
}

/// <summary>One snapshot as returned by create, list, and delete. <see cref="Files" /> carries the captured entries.</summary>
public sealed record ConfigSnapshotSummary(
    string Name,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ExpiresUtc,
    int FileCount,
    long TotalBytes,
    IReadOnlyList<SnapshotFileEntry> Files);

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

/// <summary>Live comparison of every entry in a snapshot.</summary>
public sealed record ConfigSnapshotDiffResult(
    string Name,
    bool Drifted,
    IReadOnlyList<ConfigSnapshotFileDiff> Files);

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

/// <summary>Outcome of rolling one snapshot back.</summary>
public sealed record ConfigSnapshotRestoreResult(
    string Name,
    IReadOnlyList<ConfigSnapshotRestoreItem> Items);

/// <summary>
///     One restored path.
///     <see cref="Status" /> is <c>restored</c>, <c>deleted</c>, <c>unchanged</c>, <c>skipped</c>, <c>conflict</c>, or <c>failed</c>.
///     <see cref="Kind" /> is <c>file</c>.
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
    IReadOnlyList<string> Differences);
