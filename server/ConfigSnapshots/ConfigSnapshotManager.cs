using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Vestigo.Configuration;
using Vestigo.Files;
using Vestigo.Security;

namespace Vestigo.ConfigSnapshots;

/// <summary>
///     Stores named, byte-for-byte copies of files that sit in a root with Read and Write access.
///     Snapshot bytes live under the protected spool and are removed after their lifetime.
///     File contents and security descriptors are never written to the log.
/// </summary>
public sealed partial class ConfigSnapshotManager : BackgroundService
{
    public const string AbsentToken = "absent";

    private const int MaxTextDiffBytes = 64 * 1024;
    private const string ManifestName = "manifest.json";
    private const string ItemKind = "file";

    private const FileAttributes RestoredAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive;

    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly VestigoOptions _options;
    private readonly RootPolicy _roots;
    private readonly FileDeployer _deployer;
    private readonly IFileAclStore _acl;
    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly ILogger<ConfigSnapshotManager>? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ConfigSnapshotManager(
        VestigoOptions options,
        RootPolicy roots,
        FileDeployer deployer,
        IFileAclStore aclStore,
        ILogger<ConfigSnapshotManager>? logger = null)
        : this(
            options,
            roots,
            deployer,
            aclStore,
            StateDirectories.EnsureSubdirectory(Path.Combine(VestigoPaths.SpoolDirectory, "snapshots")),
            timeProvider: null,
            logger)
    {
    }

    internal ConfigSnapshotManager(
        VestigoOptions options,
        RootPolicy roots,
        FileDeployer deployer,
        IFileAclStore aclStore,
        string directory,
        TimeProvider? timeProvider = null,
        ILogger<ConfigSnapshotManager>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(deployer);
        ArgumentNullException.ThrowIfNull(aclStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _options = options;
        _roots = roots;
        _deployer = deployer;
        _acl = aclStore;
        _directory = directory;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger;
        Directory.CreateDirectory(_directory);
    }

    public async Task<OperationResult<ConfigSnapshotSummary>> CreateAsync(
        string name,
        IReadOnlyList<string> files,
        int? ttlMinutes,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        if (!TryValidateName(name, out string? nameError))
        {
            return Fail<ConfigSnapshotSummary>("invalid_name", nameError!);
        }

        ConfigSnapshotsOptions limits = _options.ConfigSnapshots;
        if (files is null || files.Count == 0)
        {
            return Fail<ConfigSnapshotSummary>("files_required", "At least one file is required.");
        }

        if (files.Count > limits.MaxFilesPerSnapshot)
        {
            return Fail<ConfigSnapshotSummary>(
                "too_many_files",
                $"A snapshot can hold at most {limits.MaxFilesPerSnapshot} files.");
        }

        if (!TryResolveTtl(limits, ttlMinutes, out TimeSpan ttl, out string? ttlError))
        {
            return Fail<ConfigSnapshotSummary>("invalid_ttl", ttlError!);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PurgeExpiredCore();
            OperationResult<List<SnapshotFileEntry>> planned = await PlanAsync(files, limits.MaxSnapshotBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!planned.Success)
            {
                return planned.FailAs<ConfigSnapshotSummary>();
            }

            string finalDirectory = SnapshotDirectory(name);
            bool replacing = Directory.Exists(finalDirectory);
            if (replacing && !overwrite)
            {
                return Fail<ConfigSnapshotSummary>("already_exists", $"Snapshot '{name}' already exists.");
            }

            if (!replacing && CountSnapshots() >= limits.MaxSnapshots)
            {
                return Fail<ConfigSnapshotSummary>(
                    "too_many_snapshots",
                    $"At most {limits.MaxSnapshots} snapshots can be kept. Delete one or wait for expiry.");
            }

            DateTimeOffset created = _time.GetUtcNow();
            long total = planned.Value!.Where(entry => entry.Existed).Sum(entry => entry.Length);
            ConfigSnapshotManifest manifest = new(
                ConfigSnapshotManifest.SupportedVersion,
                name,
                created,
                created + ttl,
                total,
                planned.Value!);
            string staging = Path.Combine(_directory, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            string? backup = null;
            bool committed = false;
            try
            {
                OperationResult<List<SnapshotFileEntry>> copied = await CopyEntriesAsync(
                    staging,
                    planned.Value!,
                    limits.MaxSnapshotBytes,
                    cancellationToken).ConfigureAwait(false);
                if (!copied.Success)
                {
                    return copied.FailAs<ConfigSnapshotSummary>();
                }

                manifest = manifest with
                {
                    Files = copied.Value!,
                    TotalBytes = copied.Value!.Where(entry => entry.Existed).Sum(entry => entry.Length)
                };
                WriteManifest(Path.Combine(staging, ManifestName), manifest);
                if (replacing)
                {
                    backup = Path.Combine(_directory, ".replacing-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(finalDirectory, backup);
                }

                Directory.Move(staging, finalDirectory);
                committed = true;
                _logger?.LogInformation(
                    "Created configuration snapshot {Name} with {Count} files ({Bytes} bytes)",
                    name,
                    manifest.Files.Count,
                    manifest.TotalBytes);
                return OperationResult<ConfigSnapshotSummary>.Ok(manifest.ToSummary());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Configuration snapshot {Name} could not be stored", name);
                return Fail<ConfigSnapshotSummary>("io_error", "The snapshot could not be stored.");
            }
            finally
            {
                if (!committed && Directory.Exists(staging))
                {
                    TryDeleteTree(staging);
                }

                if (committed && backup is not null)
                {
                    TryDeleteTree(backup);
                }
                else if (!committed && backup is not null && !Directory.Exists(finalDirectory))
                {
                    try
                    {
                        Directory.Move(backup, finalDirectory);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger?.LogWarning("Could not restore the previous snapshot {Name} after a failed replace", name);
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public OperationResult<IReadOnlyList<ConfigSnapshotSummary>> List()
    {
        _gate.Wait();
        try
        {
            PurgeExpiredCore();
            List<ConfigSnapshotSummary> summaries = [];
            foreach (string directory in SnapshotDirectories())
            {
                if (TryReadManifest(directory, out ConfigSnapshotManifest? manifest, out _))
                {
                    summaries.Add(manifest!.ToSummary());
                }
            }

            summaries.Sort(static (left, right) =>
            {
                int byTime = right.CreatedUtc.CompareTo(left.CreatedUtc);
                return byTime != 0 ? byTime : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
            });
            return OperationResult<IReadOnlyList<ConfigSnapshotSummary>>.Ok(summaries);
        }
        finally
        {
            _gate.Release();
        }
    }

    public OperationResult<ConfigSnapshotSummary> Delete(string name)
    {
        if (!TryValidateName(name, out string? nameError))
        {
            return Fail<ConfigSnapshotSummary>("invalid_name", nameError!);
        }

        _gate.Wait();
        try
        {
            string directory = SnapshotDirectory(name);
            if (!Directory.Exists(directory))
            {
                return Fail<ConfigSnapshotSummary>("not_found", $"Snapshot '{name}' does not exist.");
            }

            if (!IsContained(directory))
            {
                return Fail<ConfigSnapshotSummary>("invalid_name", "Snapshot name escapes the snapshot directory.");
            }

            TryReadManifest(directory, out ConfigSnapshotManifest? manifest, out _);
            if (!TryDeleteTree(directory))
            {
                return Fail<ConfigSnapshotSummary>("io_error", $"Snapshot '{name}' could not be deleted.");
            }

            _logger?.LogInformation("Deleted configuration snapshot {Name}", name);
            ConfigSnapshotSummary summary = manifest?.ToSummary()
                ?? new ConfigSnapshotSummary(name, default, default, 0, 0, []);
            return OperationResult<ConfigSnapshotSummary>.Ok(summary);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationResult<ConfigSnapshotDiffResult>> DiffAsync(string name, CancellationToken cancellationToken)
    {
        OperationResult<ConfigSnapshotManifest> loaded = LoadForUse(name);
        if (!loaded.Success)
        {
            return loaded.FailAs<ConfigSnapshotDiffResult>();
        }

        string snapshotDirectory = SnapshotDirectory(loaded.Value!.Name);
        List<ConfigSnapshotFileDiff> files = [];
        foreach (SnapshotFileEntry entry in loaded.Value!.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OperationResult<LiveFile> live = await ReadLiveAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
            if (!live.Success)
            {
                return live.FailAs<ConfigSnapshotDiffResult>();
            }

            if (live.Value!.IsDirectory)
            {
                return Fail<ConfigSnapshotDiffResult>("is_directory", $"Target is a directory: '{entry.FullPath}'.");
            }

            files.Add(await DescribeDiffAsync(snapshotDirectory, entry, live.Value!, cancellationToken).ConfigureAwait(false));
        }

        int changed = files.Count(file => file.Status != "unchanged");
        _logger?.LogInformation(
            "Configuration snapshot {Name} drift check finished with {Changed} changed files",
            name,
            changed);
        return OperationResult<ConfigSnapshotDiffResult>.Ok(new ConfigSnapshotDiffResult(name, changed > 0, files));
    }

    public async Task<OperationResult<ConfigSnapshotRestoreResult>> RestoreAsync(
        string name,
        IReadOnlyList<string>? paths,
        IReadOnlyDictionary<string, string>? expectedCurrentHashes,
        bool force,
        bool restorePermissions,
        bool verify,
        CancellationToken cancellationToken)
    {
        OperationResult<ConfigSnapshotManifest> loaded = LoadForUse(name);
        if (!loaded.Success)
        {
            return loaded.FailAs<ConfigSnapshotRestoreResult>();
        }

        OperationResult<List<SnapshotFileEntry>> selected = Select(loaded.Value!, paths);
        if (!selected.Success)
        {
            return selected.FailAs<ConfigSnapshotRestoreResult>();
        }

        foreach (SnapshotFileEntry entry in selected.Value!)
        {
            OperationResult<TargetFile> target = ResolveTarget(entry.RequestedPath);
            if (!target.Success)
            {
                return target.FailAs<ConfigSnapshotRestoreResult>();
            }

            if (!SamePath(target.Value!.FullPath, entry.FullPath))
            {
                return Fail<ConfigSnapshotRestoreResult>(
                    "invalid_path",
                    $"'{entry.RequestedPath}' no longer resolves to the captured file.");
            }
        }

        string directory = SnapshotDirectory(name);
        bool guard = expectedCurrentHashes is { Count: > 0 };
        List<ConfigSnapshotRestoreItem> items = [];
        foreach (SnapshotFileEntry entry in selected.Value!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            items.Add(await RestoreOneAsync(
                directory,
                entry,
                guard ? expectedCurrentHashes : null,
                force,
                restorePermissions,
                verify,
                cancellationToken).ConfigureAwait(false));
        }

        _logger?.LogInformation(
            "Restored configuration snapshot {Name}: {Restored} restored, {Conflicts} conflicts, {Failed} failed",
            name,
            items.Count(item => item.Status is "restored" or "deleted"),
            items.Count(item => item.Status == "conflict"),
            items.Count(item => item.Status == "failed"));
        return OperationResult<ConfigSnapshotRestoreResult>.Ok(new ConfigSnapshotRestoreResult(name, items));
    }

    /// <summary>Removes snapshots whose lifetime has elapsed. Returns how many were removed.</summary>
    public int PurgeExpired()
    {
        _gate.Wait();
        try
        {
            return PurgeExpiredCore();
        }
        finally
        {
            _gate.Release();
        }
    }

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            PurgeExpired();
            using PeriodicTimer timer = new(TimeSpan.FromMinutes(5));
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                PurgeExpired();
            }
        }
        catch (OperationCanceledException)
        {
            // Host is stopping.
        }
    }

    private async Task<OperationResult<List<SnapshotFileEntry>>> PlanAsync(
        IReadOnlyList<string> files,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        List<SnapshotFileEntry> planned = [];
        HashSet<string> requested = new(PathComparer);
        HashSet<string> fullPaths = new(PathComparer);
        long total = 0;
        int index = 0;
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(file))
            {
                return Fail<List<SnapshotFileEntry>>("invalid_path", "Path is required.");
            }

            if (!requested.Add(file))
            {
                return Fail<List<SnapshotFileEntry>>("duplicate_path", $"Duplicate path '{file}'.");
            }

            OperationResult<TargetFile> target = ResolveTarget(file);
            if (!target.Success)
            {
                return target.FailAs<List<SnapshotFileEntry>>();
            }

            TargetFile resolved = target.Value!;
            if (!fullPaths.Add(resolved.FullPath))
            {
                return Fail<List<SnapshotFileEntry>>("duplicate_path", $"Duplicate path '{resolved.FullPath}'.");
            }

            if (resolved.IsDirectory)
            {
                return Fail<List<SnapshotFileEntry>>("is_directory", $"Target is a directory: '{resolved.FullPath}'.");
            }

            index++;
            if (!resolved.Exists)
            {
                planned.Add(new SnapshotFileEntry(file, resolved.FullPath, false, null, 0, null, null, null, null));
                continue;
            }

            long length;
            try
            {
                length = new FileInfo(resolved.FullPath).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail<List<SnapshotFileEntry>>("io_error", $"Could not read '{resolved.FullPath}'.");
            }

            if (total > maxBytes - length)
            {
                return Fail<List<SnapshotFileEntry>>(
                    "snapshot_too_large",
                    $"Snapshot bytes would exceed the {maxBytes} byte limit.");
            }

            total += length;
            string? attributes = null;
            DateTimeOffset? written = null;
            try
            {
                FileInfo info = new(resolved.FullPath);
                attributes = info.Attributes.ToString();
                written = new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail<List<SnapshotFileEntry>>("io_error", $"Could not read '{resolved.FullPath}'.");
            }

            planned.Add(new SnapshotFileEntry(
                file,
                resolved.FullPath,
                true,
                null,
                length,
                attributes,
                written,
                _acl.ReadSddl(resolved.FullPath),
                BlobFileName(index)));
        }

        return OperationResult<List<SnapshotFileEntry>>.Ok(planned);
    }

    private async Task<OperationResult<List<SnapshotFileEntry>>> CopyEntriesAsync(
        string staging,
        List<SnapshotFileEntry> planned,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        List<SnapshotFileEntry> copied = [];
        long total = 0;
        foreach (SnapshotFileEntry entry in planned)
        {
            if (!entry.Existed)
            {
                copied.Add(entry);
                continue;
            }

            string blob = Path.Combine(staging, entry.BlobName!);
            OperationResult<HashedFile> hashed = await CopyExactAsync(entry.FullPath, blob, maxBytes - total, cancellationToken)
                .ConfigureAwait(false);
            if (!hashed.Success)
            {
                return hashed.FailAs<List<SnapshotFileEntry>>();
            }

            total += hashed.Value!.Length;
            copied.Add(entry with { Sha256 = hashed.Value.Sha256, Length = hashed.Value.Length });
        }

        return OperationResult<List<SnapshotFileEntry>>.Ok(copied);
    }

    private static async Task<OperationResult<HashedFile>> CopyExactAsync(
        string source,
        string destination,
        long room,
        CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream input = OpenRead(source);
            await using FileStream output = new(
                destination,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous);
            using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long length = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (length > room - read)
                {
                    return Fail<HashedFile>("snapshot_too_large", "Snapshot bytes would exceed the configured limit.");
                }

                hasher.AppendData(buffer.AsSpan(0, read));
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                length += read;
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return OperationResult<HashedFile>.Ok(new HashedFile(Convert.ToHexString(hasher.GetHashAndReset()), length, null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail<HashedFile>("io_error", $"Could not copy '{source}'.");
        }
    }

    private async Task<ConfigSnapshotFileDiff> DescribeDiffAsync(
        string snapshotDirectory,
        SnapshotFileEntry entry,
        LiveFile live,
        CancellationToken cancellationToken)
    {
        bool attributesChanged = live.Exists && entry.Existed && !AttributesEqual(entry.Attributes, live.Attributes);
        bool permissionsChanged = live.Exists && entry.Existed && !SddlEqual(entry.Sddl, live.Sddl);
        string status;
        if (entry.Existed && !live.Exists)
        {
            status = "deleted";
        }
        else if (!entry.Existed && live.Exists)
        {
            status = "created";
        }
        else if (!entry.Existed)
        {
            status = "unchanged";
        }
        else if (!string.Equals(entry.Sha256, live.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            status = "modified";
        }
        else if (attributesChanged || permissionsChanged)
        {
            status = "metadata_changed";
        }
        else
        {
            status = "unchanged";
        }

        string? text = null;
        if (status == "modified" && live.SmallBytes is not null)
        {
            text = await TextSummaryForAsync(snapshotDirectory, entry, live.SmallBytes, cancellationToken).ConfigureAwait(false);
        }

        return new ConfigSnapshotFileDiff(
            entry.RequestedPath,
            entry.FullPath,
            status,
            entry.Existed,
            live.Exists,
            entry.Sha256,
            live.Sha256,
            attributesChanged,
            permissionsChanged,
            text);
    }

    private async Task<ConfigSnapshotRestoreItem> RestoreOneAsync(
        string snapshotDirectory,
        SnapshotFileEntry entry,
        IReadOnlyDictionary<string, string>? expectedCurrentHashes,
        bool force,
        bool restorePermissions,
        bool verify,
        CancellationToken cancellationToken)
    {
        OperationResult<LiveFile> liveResult = await ReadLiveAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
        if (!liveResult.Success)
        {
            return Item(entry, "failed", false, false, null, liveResult.Error, []);
        }

        LiveFile live = liveResult.Value!;
        if (live.IsDirectory || IsReparse(entry.FullPath))
        {
            return Item(entry, "failed", false, false, null, $"Refusing to replace '{entry.FullPath}'.", []);
        }

        if (expectedCurrentHashes is not null)
        {
            string? expected = LookupExpected(expectedCurrentHashes, entry);
            if (expected is null && !force)
            {
                return Item(entry, "conflict", false, false, live.Sha256, "Not listed in expectedCurrentHashes.", []);
            }

            if (expected is not null && !force && !TokenEquals(expected, LiveToken(live)))
            {
                return Item(entry, "conflict", false, false, live.Sha256, "Current content does not match expectedCurrentHashes.", []);
            }
        }

        try
        {
            if (!entry.Existed)
            {
                if (!live.Exists)
                {
                    return await FinishAsync(entry, "unchanged", false, null, verify, cancellationToken).ConfigureAwait(false);
                }

                ClearReadOnly(entry.FullPath);
                File.Delete(entry.FullPath);
                return await FinishAsync(entry, "deleted", false, null, verify, cancellationToken).ConfigureAwait(false);
            }

            bool contentMatches = live.Exists && string.Equals(entry.Sha256, live.Sha256, StringComparison.OrdinalIgnoreCase);
            bool attributesMatch = contentMatches && AttributesEqual(entry.Attributes, live.Attributes);
            bool permissionsMatch = !restorePermissions || entry.Sddl is null || SddlEqual(entry.Sddl, live.Sddl);
            if (contentMatches && attributesMatch && permissionsMatch)
            {
                return await FinishAsync(entry, "unchanged", false, live.Sha256, verify, cancellationToken).ConfigureAwait(false);
            }

            bool permissionsRestored = false;
            if (!contentMatches)
            {
                if (string.IsNullOrEmpty(entry.BlobName) || string.IsNullOrEmpty(entry.Sha256) || !IsSafeBlobName(entry.BlobName))
                {
                    return Item(entry, "failed", false, false, null, "Snapshot entry is missing its stored bytes.", []);
                }

                string blob = Path.Combine(snapshotDirectory, entry.BlobName);
                if (!IsContained(blob))
                {
                    return Item(entry, "failed", false, false, null, "Snapshot blob escapes the snapshot directory.", []);
                }

                if (live.Exists)
                {
                    ClearReadOnly(entry.FullPath);
                }

                await using FileStream stream = OpenRead(blob);
                OperationResult<DeployResult> deployed = await _deployer.DeployAsync(
                    stream,
                    new DeployRequest(entry.FullPath, Overwrite: true, ExpectedSha256: entry.Sha256),
                    cancellationToken).ConfigureAwait(false);
                if (!deployed.Success)
                {
                    return Item(entry, "failed", false, false, null, deployed.Error, []);
                }
            }

            if (!TryApplyAttributes(entry.FullPath, entry.Attributes))
            {
                return await FinishAsync(
                    entry,
                    "restored",
                    false,
                    entry.Sha256,
                    verify,
                    cancellationToken,
                    attributeNote: true).ConfigureAwait(false);
            }

            if (restorePermissions && !string.IsNullOrEmpty(entry.Sddl))
            {
                permissionsRestored = _acl.TryApplySddl(entry.FullPath, entry.Sddl, out string? aclError);
                if (!permissionsRestored)
                {
                    return await FinishAsync(
                        entry,
                        "restored",
                        false,
                        entry.Sha256,
                        verify,
                        cancellationToken,
                        permissionNote: aclError).ConfigureAwait(false);
                }
            }

            return await FinishAsync(entry, "restored", permissionsRestored, entry.Sha256, verify, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Item(entry, "failed", false, false, null, "The file could not be restored.", []);
        }
    }

    private async Task<ConfigSnapshotRestoreItem> FinishAsync(
        SnapshotFileEntry entry,
        string status,
        bool permissionsRestored,
        string? sha256,
        bool verify,
        CancellationToken cancellationToken,
        bool attributeNote = false,
        string? permissionNote = null)
    {
        if (!verify)
        {
            string? error = permissionNote ?? (attributeNote ? "Captured attributes could not be restored." : null);
            return Item(entry, status, false, permissionsRestored, sha256, error, []);
        }

        OperationResult<LiveFile> liveResult = await ReadLiveAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
        if (!liveResult.Success)
        {
            return Item(entry, status, false, permissionsRestored, sha256, liveResult.Error, ["io"]);
        }

        List<string> differences = [];
        LiveFile live = liveResult.Value!;
        if (entry.Existed)
        {
            if (!live.Exists)
            {
                differences.Add("existence");
            }
            else
            {
                if (!string.Equals(entry.Sha256, live.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    differences.Add("sha256");
                }

                if (!AttributesEqual(entry.Attributes, live.Attributes))
                {
                    differences.Add("attributes");
                }

                if (!SddlEqual(entry.Sddl, live.Sddl))
                {
                    differences.Add("sddl");
                }
            }
        }
        else if (live.Exists)
        {
            differences.Add("existence");
        }

        string? note = permissionNote ?? (attributeNote ? "Captured attributes could not be restored." : null);
        return Item(entry, status, differences.Count == 0, permissionsRestored, live.Sha256 ?? sha256, note, differences);
    }

    private async Task<string?> TextSummaryForAsync(
        string snapshotDirectory,
        SnapshotFileEntry entry,
        byte[] current,
        CancellationToken cancellationToken)
    {
        if (entry.BlobName is null || current.Length > MaxTextDiffBytes || entry.Length > MaxTextDiffBytes)
        {
            return null;
        }

        string blob = Path.Combine(snapshotDirectory, entry.BlobName);
        if (!File.Exists(blob))
        {
            return null;
        }

        try
        {
            byte[] previous = await File.ReadAllBytesAsync(blob, cancellationToken).ConfigureAwait(false);
            if (previous.Length > MaxTextDiffBytes)
            {
                return null;
            }

            return SummarizeText(previous, current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private int PurgeExpiredCore()
    {
        int removed = 0;
        DateTimeOffset now = _time.GetUtcNow();
        foreach (string directory in SnapshotDirectories().ToArray())
        {
            if (!TryReadManifest(directory, out ConfigSnapshotManifest? manifest, out _) || manifest!.ExpiresUtc > now)
            {
                continue;
            }

            if (TryDeleteTree(directory))
            {
                removed++;
                _logger?.LogInformation("Removed expired configuration snapshot {Name}", manifest.Name);
            }
        }

        foreach (string staging in Directory.Exists(_directory)
                     ? Directory.EnumerateDirectories(_directory, ".staging-*").ToArray()
                     : [])
        {
            try
            {
                if (now - Directory.GetCreationTimeUtc(staging) > TimeSpan.FromHours(1))
                {
                    TryDeleteTree(staging);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A crashed create can leave a staging directory. The next pass retries.
            }
        }

        return removed;
    }

    private OperationResult<ConfigSnapshotManifest> LoadForUse(string name)
    {
        if (!TryValidateName(name, out string? nameError))
        {
            return Fail<ConfigSnapshotManifest>("invalid_name", nameError!);
        }

        _gate.Wait();
        try
        {
            PurgeExpiredCore();
            string directory = SnapshotDirectory(name);
            if (!TryReadManifest(directory, out ConfigSnapshotManifest? manifest, out string? error))
            {
                return Fail<ConfigSnapshotManifest>(
                    Directory.Exists(directory) ? "invalid_manifest" : "not_found",
                    error ?? $"Snapshot '{name}' does not exist.");
            }

            if (manifest!.SnapshotVersion != ConfigSnapshotManifest.SupportedVersion)
            {
                return Fail<ConfigSnapshotManifest>(
                    "unsupported_version",
                    $"Snapshot '{name}' uses manifest version {manifest.SnapshotVersion}, which this build cannot read.");
            }

            if (manifest.Files is null)
            {
                return Fail<ConfigSnapshotManifest>("invalid_manifest", $"Snapshot '{name}' has no file list.");
            }

            return OperationResult<ConfigSnapshotManifest>.Ok(manifest);
        }
        finally
        {
            _gate.Release();
        }
    }

    private OperationResult<TargetFile> ResolveTarget(string requested)
    {
        PathCheck check = _roots.Resolve(requested, RootAccess.Read | RootAccess.Write);
        if (!check.Success)
        {
            return Fail<TargetFile>(check.ErrorCode!, check.Error!);
        }

        check = FileAccessGuard.Validate(check);
        if (!check.Success)
        {
            return Fail<TargetFile>(check.ErrorCode!, check.Error!);
        }

        string resolved = check.FullPath!;
        string literal = LiteralPath(requested) ?? resolved;
        if (ReparseInsideRoot(literal) is { } literalLink)
        {
            return Fail<TargetFile>("reparse_point", $"Refusing reparse point '{literalLink}'.");
        }

        if (IsReparse(literal) || IsReparse(resolved))
        {
            return Fail<TargetFile>("reparse_point", "Refusing to follow a reparse point.");
        }

        if (string.IsNullOrEmpty(Path.GetFileName(resolved)))
        {
            return Fail<TargetFile>("invalid_path", "Target needs a file name.");
        }

        if (Directory.Exists(literal) || Directory.Exists(resolved))
        {
            return OperationResult<TargetFile>.Ok(new TargetFile(resolved, false, true));
        }

        return OperationResult<TargetFile>.Ok(new TargetFile(resolved, File.Exists(resolved), false));
    }

    private string? ReparseInsideRoot(string fullPath)
    {
        string full = Path.GetFullPath(fullPath);
        string? root = OwningRoot(full);
        if (root is null)
        {
            return IsReparse(full) ? full : null;
        }

        if (IsReparse(root))
        {
            return root;
        }

        string relative = Path.GetRelativePath(root, full);
        if (relative is "." or "")
        {
            return null;
        }

        string current = root;
        foreach (string part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (IsReparse(current))
            {
                return current;
            }
        }

        return null;
    }

    private string? OwningRoot(string fullPath)
    {
        string full = Path.TrimEndingDirectorySeparator(fullPath);
        foreach (RootDefinition root in _roots.Roots)
        {
            if (string.IsNullOrWhiteSpace(root.Path))
            {
                continue;
            }

            string rootPath;
            try
            {
                rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (full.Equals(rootPath, PathComparison) ||
                full.StartsWith(rootPath + Path.DirectorySeparatorChar, PathComparison))
            {
                return rootPath;
            }
        }

        return null;
    }

    private string? LiteralPath(string requested)
    {
        Match named = NamedRootPattern().Match(requested);
        if (named.Success)
        {
            string rootName = named.Groups["name"].Value;
            RootDefinition? root = _roots.Roots.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, rootName, StringComparison.OrdinalIgnoreCase));
            if (root is null || string.IsNullOrWhiteSpace(root.Path))
            {
                return null;
            }

            string relative = named.Groups["rest"].Value.TrimStart('\\', '/');
            try
            {
                return Path.GetFullPath(Path.Combine(root.Path, relative));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        try
        {
            return Path.GetFullPath(requested);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private async Task<OperationResult<LiveFile>> ReadLiveAsync(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            if (IsReparse(fullPath))
            {
                return Fail<LiveFile>("reparse_point", $"Refusing reparse point '{fullPath}'.");
            }

            if (Directory.Exists(fullPath))
            {
                return OperationResult<LiveFile>.Ok(new LiveFile(false, true, null, null, null, null));
            }

            if (!File.Exists(fullPath))
            {
                return OperationResult<LiveFile>.Ok(new LiveFile(false, false, null, null, null, null));
            }

            HashedFile hashed = await HashFileAsync(fullPath, cancellationToken).ConfigureAwait(false);
            FileInfo info = new(fullPath);
            return OperationResult<LiveFile>.Ok(new LiveFile(
                true,
                false,
                hashed.Sha256,
                info.Attributes.ToString(),
                _acl.ReadSddl(fullPath),
                hashed.SmallBytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail<LiveFile>("io_error", $"Could not read '{fullPath}'.");
        }
    }

    private static async Task<HashedFile> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = OpenRead(path);
        if (stream.Length <= MaxTextDiffBytes)
        {
            byte[] bytes = new byte[stream.Length];
            if (bytes.Length > 0)
            {
                await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            return new HashedFile(Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, bytes);
        }

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        long length = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer.AsSpan(0, read));
            length += read;
        }

        return new HashedFile(Convert.ToHexString(hasher.GetHashAndReset()), length, null);
    }

    private int CountSnapshots()
    {
        int count = 0;
        foreach (string directory in SnapshotDirectories())
        {
            if (TryReadManifest(directory, out _, out _))
            {
                count++;
            }
        }

        return count;
    }

    private IEnumerable<string> SnapshotDirectories()
    {
        if (!Directory.Exists(_directory))
        {
            yield break;
        }

        foreach (string directory in Directory.EnumerateDirectories(_directory))
        {
            if (SnapshotNamePattern().IsMatch(Path.GetFileName(directory)))
            {
                yield return directory;
            }
        }
    }

    private bool TryReadManifest(string directory, out ConfigSnapshotManifest? manifest, out string? error)
    {
        manifest = null;
        error = null;
        string path = Path.Combine(directory, ManifestName);
        if (!File.Exists(path))
        {
            error = "Snapshot manifest is missing.";
            return false;
        }

        try
        {
            string json = File.ReadAllText(path, Utf8);
            manifest = JsonSerializer.Deserialize<ConfigSnapshotManifest>(json, ManifestJson);
            if (manifest is null || manifest.Files is null)
            {
                error = "Snapshot manifest could not be read.";
                manifest = null;
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = "Snapshot manifest could not be read.";
            manifest = null;
            return false;
        }
    }

    private static void WriteManifest(string path, ConfigSnapshotManifest manifest)
    {
        string json = JsonSerializer.Serialize(manifest, ManifestJson) + "\n";
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, json, Utf8);
        try
        {
            if (File.Exists(path))
            {
                File.Replace(temporary, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporary, path);
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private string SnapshotDirectory(string name) => Path.Combine(_directory, name);

    private bool IsContained(string candidate)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_directory));
        string full = Path.GetFullPath(candidate);
        return full.Equals(root, PathComparison) ||
               full.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
    }

    private bool TryDeleteTree(string directory)
    {
        try
        {
            string full = Path.GetFullPath(directory);
            if (!IsContained(full) || IsReparse(full) || ReparseInsideRoot(full) is not null)
            {
                _logger?.LogWarning("Refusing to delete snapshot directory that is not a real child of the store");
                return false;
            }

            Directory.Delete(full, recursive: true);
            return !Directory.Exists(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning("Could not delete a configuration snapshot directory");
            return false;
        }
    }

    private static OperationResult<List<SnapshotFileEntry>> Select(ConfigSnapshotManifest manifest, IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return OperationResult<List<SnapshotFileEntry>>.Ok([.. manifest.Files]);
        }

        List<SnapshotFileEntry> selected = [];
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Fail<List<SnapshotFileEntry>>("invalid_path", "Path is required.");
            }

            SnapshotFileEntry? entry = manifest.Files.FirstOrDefault(candidate =>
                string.Equals(candidate.RequestedPath, path, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.FullPath, path, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return Fail<List<SnapshotFileEntry>>("not_in_snapshot", $"Snapshot '{manifest.Name}' has no entry for '{path}'.");
            }

            if (!selected.Contains(entry))
            {
                selected.Add(entry);
            }
        }

        return OperationResult<List<SnapshotFileEntry>>.Ok(selected);
    }

    private static string? LookupExpected(IReadOnlyDictionary<string, string> expected, SnapshotFileEntry entry)
    {
        string? byFullPath = null;
        foreach ((string key, string value) in expected)
        {
            if (string.Equals(key, entry.RequestedPath, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }

            if (byFullPath is null && string.Equals(key, entry.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                byFullPath = value;
            }
        }

        return byFullPath;
    }

    private static bool TokenEquals(string expected, string live)
    {
        string wanted = expected.Trim();
        if (wanted.Equals(AbsentToken, StringComparison.OrdinalIgnoreCase))
        {
            return live.Equals(AbsentToken, StringComparison.OrdinalIgnoreCase);
        }

        return wanted.Equals(live, StringComparison.OrdinalIgnoreCase);
    }

    private static string LiveToken(LiveFile live) => live.Exists && live.Sha256 is not null ? live.Sha256 : AbsentToken;

    private static bool TryResolveTtl(ConfigSnapshotsOptions limits, int? ttlMinutes, out TimeSpan ttl, out string? error)
    {
        ttl = ttlMinutes is null ? limits.DefaultTtl : TimeSpan.FromMinutes(ttlMinutes.Value);
        if (ttl < TimeSpan.FromMinutes(1) || ttl > limits.MaxTtl)
        {
            error = $"Snapshot lifetime must be between 1 minute and {limits.MaxTtl}.";
            ttl = default;
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryValidateName(string name, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name) || !SnapshotNamePattern().IsMatch(name))
        {
            error = "Snapshot name must be 1 to 64 characters, start with a letter or digit, and contain only letters, digits, '.', '_' or '-'.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsSafeBlobName(string name) =>
        SnapshotNamePattern().IsMatch(name) && Path.GetFileName(name) == name;

    private static string BlobFileName(int index) => $"b{index:0000}.blob";

    private static bool IsReparse(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool AttributesEqual(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return Enum.TryParse(left, out FileAttributes leftFlags) &&
               Enum.TryParse(right, out FileAttributes rightFlags) &&
               (leftFlags & RestoredAttributes) == (rightFlags & RestoredAttributes);
    }

    private static bool SddlEqual(string? left, string? right) =>
        string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool TryApplyAttributes(string path, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored) || !Enum.TryParse(stored, out FileAttributes parsed))
        {
            return string.IsNullOrWhiteSpace(stored);
        }

        try
        {
            FileAttributes current = File.GetAttributes(path);
            FileAttributes next = (current & ~RestoredAttributes) | (parsed & RestoredAttributes);
            File.SetAttributes(path, next);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The deployer reports a locked or read-only target itself.
        }
    }

    private static string? SummarizeText(byte[] previous, byte[] current)
    {
        if (!TryDecodeText(previous, out string left) || !TryDecodeText(current, out string right))
        {
            return null;
        }

        string[] leftLines = SplitLines(left);
        string[] rightLines = SplitLines(right);
        int common = Math.Min(leftLines.Length, rightLines.Length);
        int first = 0;
        int changed = Math.Abs(leftLines.Length - rightLines.Length);
        for (int index = 0; index < common; index++)
        {
            if (!string.Equals(leftLines[index], rightLines[index], StringComparison.Ordinal))
            {
                if (first == 0)
                {
                    first = index + 1;
                }

                changed++;
            }
        }

        if (first == 0 && changed > 0)
        {
            first = common + 1;
        }

        if (first == 0)
        {
            return $"line text matches; newline or encoding differs (snapshot {leftLines.Length} lines, current {rightLines.Length} lines)";
        }

        return $"first difference at line {first}; {changed} lines differ (snapshot {leftLines.Length}, current {rightLines.Length})";
    }

    private static bool TryDecodeText(byte[] bytes, out string text)
    {
        text = "";
        if (bytes.Length == 0)
        {
            return true;
        }

        Encoding encoding;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encoding = Encoding.UTF8;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encoding = Encoding.Unicode;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            encoding = Encoding.BigEndianUnicode;
        }
        else if (bytes.AsSpan().Contains((byte)0))
        {
            if (bytes.Length % 2 != 0)
            {
                return false;
            }

            int oddNul = 0;
            int evenNul = 0;
            for (int index = 0; index < bytes.Length; index++)
            {
                if (bytes[index] != 0)
                {
                    continue;
                }

                if ((index & 1) == 0)
                {
                    evenNul++;
                }
                else
                {
                    oddNul++;
                }
            }

            int pairs = bytes.Length / 2;
            if (oddNul * 2 >= pairs)
            {
                encoding = Encoding.Unicode;
            }
            else if (evenNul * 2 >= pairs)
            {
                encoding = Encoding.BigEndianUnicode;
            }
            else
            {
                return false;
            }
        }
        else
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        }

        try
        {
            text = encoding.GetString(bytes);
            if (encoding is UTF8Encoding && text.Contains('\0'))
            {
                return false;
            }

            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static string[] SplitLines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
            string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
            return string.Equals(a, b, PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static ConfigSnapshotRestoreItem Item(
        SnapshotFileEntry entry,
        string status,
        bool verified,
        bool permissionsRestored,
        string? sha256,
        string? error,
        IReadOnlyList<string> differences) =>
        new(ItemKind, entry.RequestedPath, entry.FullPath, status, verified, permissionsRestored, sha256, error, differences);

    private static OperationResult<T> Fail<T>(string code, string error) => OperationResult<T>.Fail(code, error);

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotNamePattern();

    [GeneratedRegex(@"^(?<name>[A-Za-z][A-Za-z0-9_-]+):(?<rest>.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex NamedRootPattern();

    private sealed record TargetFile(string FullPath, bool Exists, bool IsDirectory);

    private sealed record HashedFile(string Sha256, long Length, byte[]? SmallBytes);

    private sealed record LiveFile(
        bool Exists,
        bool IsDirectory,
        string? Sha256,
        string? Attributes,
        string? Sddl,
        byte[]? SmallBytes);
}
