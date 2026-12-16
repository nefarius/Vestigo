using System.ComponentModel;

using ModelContextProtocol.Server;

namespace Vestigo.ConfigSnapshots;

/// <summary>MCP tools for named file snapshots inside configured roots.</summary>
[McpServerToolType]
public sealed class ConfigSnapshotTools(ConfigSnapshotManager snapshots)
{
    [McpServerTool(Name = "create_config_snapshot", UseStructuredContent = true)]
    [Description("Copies files inside a root with Read and Write access into a named snapshot, byte for byte, including BOM and line endings. A missing file is stored as absent so a later restore can delete it. The parent path must still resolve inside the root. ttlMinutes overrides the 24-hour default and cannot exceed ConfigSnapshots:MaxTtl. overwrite replaces a snapshot of the same name. Symlinks, junctions, directories, and alternate data streams are refused.")]
    public Task<OperationResult<ConfigSnapshotSummary>> CreateConfigSnapshot(
        [Description("Snapshot name: 1-64 characters, starting with a letter or digit, then letters, digits, '.', '_' or '-'.")] string name,
        [Description("Files to capture, as root:relative\\path or an absolute path inside a root with Read and Write access.")] string[] files,
        [Description("Lifetime in minutes. Omit to use ConfigSnapshots:DefaultTtl.")] int? ttlMinutes = null,
        [Description("Replace an existing snapshot of the same name.")] bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        snapshots.CreateAsync(name, files, ttlMinutes, overwrite, cancellationToken);

    [McpServerTool(Name = "list_config_snapshots", ReadOnly = true, Destructive = false, UseStructuredContent = true)]
    [Description("Lists snapshots that have not expired, newest first. Expired snapshots are removed first.")]
    public OperationResult<IReadOnlyList<ConfigSnapshotSummary>> ListConfigSnapshots() => snapshots.List();

    [McpServerTool(Name = "delete_config_snapshot", Destructive = true, UseStructuredContent = true)]
    [Description("Deletes one named snapshot and the file bytes it stored.")]
    public OperationResult<ConfigSnapshotSummary> DeleteConfigSnapshot(
        [Description("Snapshot name returned by create_config_snapshot or list_config_snapshots.")] string name) =>
        snapshots.Delete(name);

    [McpServerTool(Name = "diff_config_snapshot", ReadOnly = true, Destructive = false, UseStructuredContent = true)]
    [Description("Compares every snapshot entry with the live file. Status is unchanged, modified, created, deleted, or metadata_changed. A short text summary is added for a UTF-8 or UTF-16 file of at most 64 KiB whose bytes changed. File contents and security descriptors are not logged.")]
    public Task<OperationResult<ConfigSnapshotDiffResult>> DiffConfigSnapshot(
        [Description("Snapshot name.")] string name,
        CancellationToken cancellationToken = default) =>
        snapshots.DiffAsync(name, cancellationToken);

    [McpServerTool(Name = "restore_config_snapshot", Destructive = true, UseStructuredContent = true)]
    [Description("Writes snapshot bytes back through the file deployer. An entry that was absent is deleted when the live file exists. expectedCurrentHashes (SHA-256 or absent), keyed by the requested path or the full path, leaves a file untouched when the live hash does not match unless force is true. A selected file omitted from a non-empty map conflicts. An omitted or empty map is a normal rollback. restorePermissions reapplies the captured security descriptor. verify re-reads bytes and permissions.")]
    public Task<OperationResult<ConfigSnapshotRestoreResult>> RestoreConfigSnapshot(
        [Description("Snapshot name.")] string name,
        [Description("Requested or full paths to roll back. Omit to roll back every entry. An empty list is rejected.")] string[]? paths = null,
        [Description("Expected live SHA-256, or absent when the file should be missing, keyed by requested or full path.")] Dictionary<string, string>? expectedCurrentHashes = null,
        [Description("Restore even when the live hash does not match expectedCurrentHashes.")] bool force = false,
        [Description("Reapply the security descriptor captured with the snapshot.")] bool restorePermissions = false,
        [Description("Re-read the live file and report whether bytes and permissions match the snapshot.")] bool verify = true,
        CancellationToken cancellationToken = default) =>
        snapshots.RestoreAsync(name, paths, expectedCurrentHashes, force, restorePermissions, verify, cancellationToken);
}
