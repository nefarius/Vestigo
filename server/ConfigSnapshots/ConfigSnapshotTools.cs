using System.ComponentModel;

using ModelContextProtocol.Server;

namespace Vestigo.ConfigSnapshots;

/// <summary>MCP tools for named file snapshots inside configured roots.</summary>
[McpServerToolType]
public sealed class ConfigSnapshotTools(ConfigSnapshotManager snapshots)
{
    [McpServerTool(Name = "create_config_snapshot", UseStructuredContent = true)]
    [Description("Copies files inside a root with Read and Write access, and optionally registry values, into a named snapshot. File bytes are copied exactly, including BOM and line endings. A missing file or registry value is stored as absent so a later restore can delete it. Registry capture requires the Registry module, Vestigo:Registry:AllowSnapshotRestore, and a WriteAllowedPrefixes entry; denied prefixes and registry symbolic links are refused. ttlMinutes overrides the 24-hour default and cannot exceed ConfigSnapshots:MaxTtl. overwrite replaces a snapshot of the same name. File symlinks, junctions, directories, and alternate data streams are refused. At least one file or registry value is required.")]
    public Task<OperationResult<ConfigSnapshotSummary>> CreateConfigSnapshot(
        [Description("Snapshot name: 1-64 characters, starting with a letter or digit, then letters, digits, '.', '_' or '-'.")] string name,
        [Description("Files to capture, as root:relative\\path or an absolute path inside a root with Read and Write access. Omit for a registry-only snapshot; supply both files and registryValues for a mixed snapshot.")] string[]? files = null,
        [Description("Lifetime in minutes. Omit to use ConfigSnapshots:DefaultTtl.")] int? ttlMinutes = null,
        [Description("Replace an existing snapshot of the same name.")] bool overwrite = false,
        [Description("Registry values to capture. View is 64 or 32. ValueName is empty for the key default. Each path must pass AllowSnapshotRestore and WriteAllowedPrefixes.")] RegistrySnapshotTarget[]? registryValues = null,
        CancellationToken cancellationToken = default) =>
        snapshots.CreateAsync(name, files, ttlMinutes, overwrite, cancellationToken, registryValues);

    [McpServerTool(Name = "list_config_snapshots", ReadOnly = true, Destructive = false, UseStructuredContent = true)]
    [Description("Lists snapshots that have not expired, newest first. Expired snapshots are removed first.")]
    public OperationResult<IReadOnlyList<ConfigSnapshotSummary>> ListConfigSnapshots() => snapshots.List();

    [McpServerTool(Name = "delete_config_snapshot", Destructive = true, UseStructuredContent = true)]
    [Description("Deletes one named snapshot and the file bytes it stored.")]
    public OperationResult<ConfigSnapshotSummary> DeleteConfigSnapshot(
        [Description("Snapshot name returned by create_config_snapshot or list_config_snapshots.")] string name) =>
        snapshots.Delete(name);

    [McpServerTool(Name = "diff_config_snapshot", ReadOnly = true, Destructive = false, UseStructuredContent = true)]
    [Description("Compares every snapshot entry with the live file or registry value. File status is unchanged, modified, created, deleted, or metadata_changed. Registry status is unchanged, modified, created, deleted, or type_changed. A short text summary is added for a UTF-8 or UTF-16 file of at most 64 KiB whose bytes changed. File contents, registry values, and security descriptors are not logged.")]
    public Task<OperationResult<ConfigSnapshotDiffResult>> DiffConfigSnapshot(
        [Description("Snapshot name.")] string name,
        CancellationToken cancellationToken = default) =>
        snapshots.DiffAsync(name, cancellationToken);

    [McpServerTool(Name = "restore_config_snapshot", Destructive = true, UseStructuredContent = true)]
    [Description("Writes snapshot bytes back through the file deployer and registry values back through the registry writer. An entry that was absent is deleted when the live file or value exists. A non-empty expectedCurrentHashes map (SHA-256 or absent), keyed by the requested or full file path or by registry keyPath::valueName (optional ::32 or ::64), leaves an entry untouched when the live hash does not match unless force is true. A view-qualified registry hash wins over an unqualified one. A legacy keyPath\\valueName key is used only when it matches one value in one view. A legacy key ending in \\32 or \\64 does not also match a different value whose name ends in \\32 or \\64. A selected entry omitted from that map conflicts. An omitted or empty map is a normal rollback. The registry hash check is a pre-write read: RegSetValueExW and RegDeleteValueW have no compare-and-swap. Registry writes re-check AllowSnapshotRestore, WriteAllowedPrefixes, and the deny list, and refuse symbolic links. restorePermissions reapplies a captured file security descriptor. verify re-reads file bytes and permissions, or registry existence, type, and SHA-256. Inspect each item status: an earlier entry may already be restored when a later one conflicts or fails.")]
    public Task<OperationResult<ConfigSnapshotRestoreResult>> RestoreConfigSnapshot(
        [Description("Snapshot name.")] string name,
        [Description("Requested or full paths to roll back. A registry value is keyPath::valueName, with optional ::32 or ::64. An empty value name (keyPath:: or keyPath::::32) is the default value. A legacy keyPath\\valueName selector is accepted only when it matches one value in one view. Omit to roll back every entry. An empty list is rejected.")] string[]? paths = null,
        [Description("Expected live SHA-256, or absent when the target should be missing, keyed by requested or full file path or by registry keyPath::valueName. An empty value name (keyPath:: or keyPath::::32) is the default value. A legacy key matches one value in one view.")] Dictionary<string, string>? expectedCurrentHashes = null,
        [Description("Restore even when the live hash does not match expectedCurrentHashes.")] bool force = false,
        [Description("Reapply the security descriptor captured with the snapshot.")] bool restorePermissions = false,
        [Description("Re-read the live file and report whether bytes and permissions match the snapshot.")] bool verify = true,
        CancellationToken cancellationToken = default) =>
        snapshots.RestoreAsync(name, paths, expectedCurrentHashes, force, restorePermissions, verify, cancellationToken);
}
