using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Vestigo.Configuration;
using Vestigo.Files;
using Vestigo.RegistryProbe;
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

    /// <summary>Filesystem timestamp resolution (FAT is about two seconds). NTFS values still compare inside this window.</summary>
    private static readonly TimeSpan LastWriteTolerance = TimeSpan.FromSeconds(2);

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
    private readonly IRegistryStore? _registryStore;
    private readonly IRegistryWriter? _registryWriter;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private volatile bool _shuttingDown;

    public ConfigSnapshotManager(
        VestigoOptions options,
        RootPolicy roots,
        FileDeployer deployer,
        IFileAclStore aclStore,
        ILogger<ConfigSnapshotManager>? logger = null,
        IRegistryStore? registryStore = null,
        IRegistryWriter? registryWriter = null)
        : this(
            options,
            roots,
            deployer,
            aclStore,
            StateDirectories.EnsureSubdirectory(Path.Combine(VestigoPaths.SpoolDirectory, "snapshots")),
            timeProvider: null,
            logger,
            registryStore,
            registryWriter)
    {
    }

    internal ConfigSnapshotManager(
        VestigoOptions options,
        RootPolicy roots,
        FileDeployer deployer,
        IFileAclStore aclStore,
        string directory,
        TimeProvider? timeProvider = null,
        ILogger<ConfigSnapshotManager>? logger = null,
        IRegistryStore? registryStore = null,
        IRegistryWriter? registryWriter = null)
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
        _registryStore = registryStore;
        _registryWriter = registryWriter;
        Directory.CreateDirectory(_directory);
    }

    public async Task<OperationResult<ConfigSnapshotSummary>> CreateAsync(
        string name,
        IReadOnlyList<string>? files,
        int? ttlMinutes,
        bool overwrite,
        CancellationToken cancellationToken,
        IReadOnlyList<RegistrySnapshotTarget>? registryValues = null)
    {
        if (!TryValidateName(name, out string? nameError))
        {
            return Fail<ConfigSnapshotSummary>("invalid_name", nameError!);
        }

        ConfigSnapshotsOptions limits = _options.ConfigSnapshots;
        IReadOnlyList<string> fileList = files ?? [];
        IReadOnlyList<RegistrySnapshotTarget> registryList = registryValues ?? [];
        if (fileList.Count == 0 && registryList.Count == 0)
        {
            return Fail<ConfigSnapshotSummary>("targets_required", "At least one file or registry value is required.");
        }

        if (fileList.Count + registryList.Count > limits.MaxFilesPerSnapshot)
        {
            return Fail<ConfigSnapshotSummary>(
                "too_many_files",
                $"A snapshot can hold at most {limits.MaxFilesPerSnapshot} files and registry values.");
        }

        if (registryList.Count > 0 && _registryStore is null)
        {
            return Fail<ConfigSnapshotSummary>("registry_module_disabled", "The Registry module is not enabled.");
        }

        if (!TryResolveTtl(limits, ttlMinutes, out TimeSpan ttl, out string? ttlError))
        {
            return Fail<ConfigSnapshotSummary>("invalid_ttl", ttlError!);
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PurgeExpiredCore(cancellationToken);
            OperationResult<List<SnapshotFileEntry>> planned = Plan(fileList, cancellationToken);
            if (!planned.Success)
            {
                return planned.FailAs<ConfigSnapshotSummary>();
            }

            long fileBytes = planned.Value!.Where(entry => entry.Existed).Sum(entry => entry.Length);
            OperationResult<List<CapturedRegistry>> plannedRegistry = await PlanRegistryAsync(
                registryList,
                fileBytes,
                limits.MaxSnapshotBytes,
                cancellationToken).ConfigureAwait(false);
            if (!plannedRegistry.Success)
            {
                return plannedRegistry.FailAs<ConfigSnapshotSummary>();
            }

            string finalDirectory = SnapshotDirectory(name);
            bool replacing = Directory.Exists(finalDirectory);
            if (replacing && !overwrite)
            {
                return Fail<ConfigSnapshotSummary>("already_exists", $"Snapshot '{name}' already exists.");
            }

            // An expired directory is not in the active count. Overwriting it adds an active snapshot.
            bool replacingActive = replacing && TryReadActiveManifest(finalDirectory, _time.GetUtcNow(), out _);
            if (!replacingActive && CountSnapshots() >= limits.MaxSnapshots)
            {
                return Fail<ConfigSnapshotSummary>(
                    "too_many_snapshots",
                    $"At most {limits.MaxSnapshots} snapshots can be kept. Delete one or wait for expiry.");
            }

            DateTimeOffset created = _time.GetUtcNow();
            long registryBytes = plannedRegistry.Value!.Where(entry => entry.Entry.Existed).Sum(entry => (long)entry.Entry.ByteLength);
            long total = fileBytes + registryBytes;
            int version = plannedRegistry.Value!.Count > 0
                ? ConfigSnapshotManifest.RegistrySchemaVersion
                : ConfigSnapshotManifest.SupportedVersion;
            ConfigSnapshotManifest manifest = new(
                version,
                name,
                created,
                created + ttl,
                total,
                planned.Value!,
                plannedRegistry.Value!.Select(entry => entry.Entry).ToArray());
            string staging = Path.Combine(_directory, ".staging-" + Guid.NewGuid().ToString("N"));
            string? backup = null;
            bool committed = false;
            try
            {
                Directory.CreateDirectory(staging);
                OperationResult<List<SnapshotFileEntry>> copied = await CopyEntriesAsync(
                    staging,
                    planned.Value!,
                    limits.MaxSnapshotBytes,
                    cancellationToken).ConfigureAwait(false);
                if (!copied.Success)
                {
                    return copied.FailAs<ConfigSnapshotSummary>();
                }

                long copiedFileBytes = copied.Value!.Where(entry => entry.Existed).Sum(entry => entry.Length);
                OperationResult<List<SnapshotRegistryEntry>> copiedRegistry = await CopyRegistryAsync(
                    staging,
                    plannedRegistry.Value!,
                    limits.MaxSnapshotBytes - copiedFileBytes,
                    cancellationToken).ConfigureAwait(false);
                if (!copiedRegistry.Success)
                {
                    return copiedRegistry.FailAs<ConfigSnapshotSummary>();
                }

                manifest = manifest with
                {
                    Files = copied.Value!,
                    RegistryValues = copiedRegistry.Value!,
                    TotalBytes = copiedFileBytes + copiedRegistry.Value!.Where(entry => entry.Existed).Sum(entry => (long)entry.ByteLength)
                };
                WriteManifest(Path.Combine(staging, ManifestName), manifest);
                if (replacing)
                {
                    if (!TryRetireReplacingBackups(name))
                    {
                        return Fail<ConfigSnapshotSummary>(
                            "io_error",
                            $"Snapshot '{name}' was not replaced because an older backup could not be removed.");
                    }

                    backup = ReplacingBackupDirectory(name);
                    Directory.Move(finalDirectory, backup);
                }

                Directory.Move(staging, finalDirectory);
                committed = true;
                _logger?.LogInformation(
                    "Created configuration snapshot {Name} with {FileCount} files and {RegistryCount} registry values ({Bytes} bytes)",
                    name,
                    manifest.Files.Count,
                    manifest.RegistryEntries.Count,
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
            Exit();
        }
    }

    public OperationResult<IReadOnlyList<ConfigSnapshotSummary>> List()
    {
        Enter();
        try
        {
            PurgeExpiredCore(CancellationToken.None);
            DateTimeOffset now = _time.GetUtcNow();
            List<ConfigSnapshotSummary> summaries = [];
            foreach (string directory in SnapshotDirectories())
            {
                if (TryReadActiveManifest(directory, now, out ConfigSnapshotManifest? manifest))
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
            Exit();
        }
    }

    public OperationResult<ConfigSnapshotSummary> Delete(string name)
    {
        if (!TryValidateName(name, out string? nameError))
        {
            return Fail<ConfigSnapshotSummary>("invalid_name", nameError!);
        }

        Enter();
        try
        {
            if (!TryRetireReplacingBackups(name))
            {
                return Fail<ConfigSnapshotSummary>(
                    "io_error",
                    $"Snapshot '{name}' could not be deleted because an older backup could not be removed.");
            }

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
            Exit();
        }
    }

    public async Task<OperationResult<ConfigSnapshotDiffResult>> DiffAsync(string name, CancellationToken cancellationToken)
    {
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await DiffCoreAsync(name, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Exit();
        }
    }

    private async Task<OperationResult<ConfigSnapshotDiffResult>> DiffCoreAsync(string name, CancellationToken cancellationToken)
    {
        OperationResult<ConfigSnapshotManifest> loaded = LoadForUseCore(name, cancellationToken);
        if (!loaded.Success)
        {
            return loaded.FailAs<ConfigSnapshotDiffResult>();
        }

        string snapshotDirectory = SnapshotDirectory(loaded.Value!.Name);
        List<ConfigSnapshotFileDiff> files = [];
        foreach (SnapshotFileEntry entry in loaded.Value!.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OperationResult<string> allowed = AuthorizeLiveRead(entry);
            if (!allowed.Success)
            {
                return allowed.FailAs<ConfigSnapshotDiffResult>();
            }

            OperationResult<LiveFile> live = await ReadLiveAsync(allowed.Value!, cancellationToken).ConfigureAwait(false);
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

        OperationResult<List<ConfigSnapshotRegistryDiff>> registry = await DiffRegistryAsync(loaded.Value!, cancellationToken)
            .ConfigureAwait(false);
        if (!registry.Success)
        {
            return registry.FailAs<ConfigSnapshotDiffResult>();
        }

        int changed = files.Count(file => file.Status != "unchanged")
            + registry.Value!.Count(item => item.Status != "unchanged");
        _logger?.LogInformation(
            "Configuration snapshot {Name} drift check finished with {Changed} changed entries",
            name,
            changed);
        return OperationResult<ConfigSnapshotDiffResult>.Ok(new ConfigSnapshotDiffResult(name, changed > 0, files, registry.Value));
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
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RestoreCoreAsync(
                name,
                paths,
                expectedCurrentHashes,
                force,
                restorePermissions,
                verify,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Exit();
        }
    }

    private async Task<OperationResult<ConfigSnapshotRestoreResult>> RestoreCoreAsync(
        string name,
        IReadOnlyList<string>? paths,
        IReadOnlyDictionary<string, string>? expectedCurrentHashes,
        bool force,
        bool restorePermissions,
        bool verify,
        CancellationToken cancellationToken)
    {
        OperationResult<ConfigSnapshotManifest> loaded = LoadForUseCore(name, cancellationToken);
        if (!loaded.Success)
        {
            return loaded.FailAs<ConfigSnapshotRestoreResult>();
        }

        OperationResult<SnapshotSelection> selected = Select(loaded.Value!, paths);
        if (!selected.Success)
        {
            return selected.FailAs<ConfigSnapshotRestoreResult>();
        }

        foreach (SnapshotFileEntry entry in selected.Value!.Files)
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

        if (selected.Value.Registry.Count > 0)
        {
            OperationResult<ConfigSnapshotRestoreResult> registryGate = ValidateRegistryRestore(selected.Value.Registry);
            if (!registryGate.Success)
            {
                return registryGate;
            }
        }

        string directory = SnapshotDirectory(name);
        bool guard = expectedCurrentHashes is { Count: > 0 };
        List<ConfigSnapshotRestoreItem> items = [];
        foreach (SnapshotFileEntry entry in selected.Value.Files)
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

        Dictionary<SnapshotRegistryEntry, ResolvedExpectedHash>? resolvedRegistryHashes =
            guard && selected.Value.Registry.Count > 0
                ? ResolveExpectedRegistryHashes(expectedCurrentHashes!, loaded.Value!.RegistryEntries)
                : null;

        foreach (SnapshotRegistryEntry entry in selected.Value.Registry)
        {
            cancellationToken.ThrowIfCancellationRequested();
            items.Add(await RestoreRegistryOneAsync(
                directory,
                entry,
                resolvedRegistryHashes,
                force,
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
        Enter();
        try
        {
            return PurgeExpiredCore(CancellationToken.None);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Removes expired snapshots. Waiting for the gate and the walk both honor cancellation.</summary>
    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken)
    {
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return PurgeExpiredCore(cancellationToken);
        }
        finally
        {
            Exit();
        }
    }

    public override void Dispose()
    {
        if (_shuttingDown)
        {
            base.Dispose();
            return;
        }

        _shuttingDown = true;
        // Wake waiters that already passed the shutdown check and are blocked in Wait/WaitAsync.
        // Do not take the last permit and do not dispose _gate: a caller can still enter Wait
        // after this method starts, and disposing the semaphore leaves that waiter blocked.
        _disposeCts.Cancel();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await TryPurgeAsync(stoppingToken).ConfigureAwait(false);
            using PeriodicTimer timer = new(TimeSpan.FromMinutes(5));
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await TryPurgeAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Host is stopping.
        }
        catch (ObjectDisposedException)
        {
            // Host is stopping.
        }
    }

    /// <summary>
    /// One cleanup pass. <see cref="IOException"/>, <see cref="UnauthorizedAccessException"/>, and any other
    /// non-cancellation failure are logged and retried on the next tick so a spool fault cannot stop the host.
    /// </summary>
    private async Task TryPurgeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
        {
            _logger?.LogWarning(ex, "Configuration snapshot cleanup failed and will be retried");
        }
    }

    private OperationResult<List<SnapshotFileEntry>> Plan(
        IReadOnlyList<string> files,
        CancellationToken cancellationToken)
    {
        List<SnapshotFileEntry> planned = [];
        HashSet<string> requested = new(PathComparer);
        HashSet<string> fullPaths = new(PathComparer);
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
            planned.Add(resolved.Exists
                ? new SnapshotFileEntry(file, resolved.FullPath, true, null, 0, null, null, null, BlobFileName(index))
                : new SnapshotFileEntry(file, resolved.FullPath, false, null, 0, null, null, null, null));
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
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.Existed)
            {
                copied.Add(entry);
                continue;
            }

            OperationResult<SnapshotFileEntry> captured = await CaptureEntryAsync(
                staging,
                entry,
                maxBytes - total,
                cancellationToken).ConfigureAwait(false);
            if (!captured.Success)
            {
                return captured.FailAs<List<SnapshotFileEntry>>();
            }

            total += captured.Value!.Length;
            copied.Add(captured.Value);
        }

        return OperationResult<List<SnapshotFileEntry>>.Ok(copied);
    }

    private async Task<OperationResult<SnapshotFileEntry>> CaptureEntryAsync(
        string staging,
        SnapshotFileEntry entry,
        long room,
        CancellationToken cancellationToken)
    {
        string blob = Path.Combine(staging, entry.BlobName!);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryDeleteFile(blob);
            if (!TryReadCaptureStamp(entry.FullPath, out CaptureStamp before, out string? error))
            {
                return Fail<SnapshotFileEntry>("io_error", error!);
            }

            if (before.Length > room)
            {
                return Fail<SnapshotFileEntry>(
                    "snapshot_too_large",
                    "Snapshot bytes would exceed the configured limit.");
            }

            string? sddl = _acl.ReadSddl(entry.FullPath);
            OperationResult<HashedFile> copied = await CopyExactAsync(entry.FullPath, blob, room, cancellationToken)
                .ConfigureAwait(false);
            if (!copied.Success)
            {
                TryDeleteFile(blob);
                return copied.FailAs<SnapshotFileEntry>();
            }

            if (!TryReadCaptureStamp(entry.FullPath, out CaptureStamp after, out error))
            {
                TryDeleteFile(blob);
                return Fail<SnapshotFileEntry>("io_error", error!);
            }

            HashedFile hashed = copied.Value!;
            bool stable = before.Length == after.Length &&
                          before.LastWriteUtc == after.LastWriteUtc &&
                          hashed.Length == before.Length;
            if (stable)
            {
                return OperationResult<SnapshotFileEntry>.Ok(entry with
                {
                    Sha256 = hashed.Sha256,
                    Length = hashed.Length,
                    Attributes = before.Attributes,
                    LastWriteUtc = before.LastWriteUtc,
                    Sddl = sddl
                });
            }

            TryDeleteFile(blob);
        }

        return Fail<SnapshotFileEntry>(
            "file_changed_during_capture",
            $"'{entry.FullPath}' changed while it was being copied.");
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
        else if (!entry.Existed && (live.Exists || live.IsDirectory))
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
        if (IsReparse(entry.FullPath) || (live.IsDirectory && entry.Existed))
        {
            return Item(entry, "failed", false, false, null, $"Refusing to replace '{entry.FullPath}'.", []);
        }

        if (!entry.Existed && live.IsDirectory)
        {
            return await FinishAsync(entry, "failed", false, null, verify, cancellationToken).ConfigureAwait(false);
        }

        bool guard = expectedCurrentHashes is not null && !force;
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

        bool clearedReadOnly = false;
        FileInstanceIdentity? clearedReadOnlyInstance = null;
        bool committed = false;
        bool ClearTrackedReadOnly(string path)
        {
            if (!ClearReadOnly(path))
            {
                return false;
            }

            clearedReadOnly = true;
            if (FileInstanceIdentity.TryRead(path, out FileInstanceIdentity cleared))
            {
                clearedReadOnlyInstance = cleared;
            }

            return true;
        }

        try
        {
            if (!entry.Existed)
            {
                if (!live.Exists)
                {
                    return await FinishAsync(entry, "unchanged", false, null, verify, cancellationToken).ConfigureAwait(false);
                }

                if (guard)
                {
                    ConfigSnapshotRestoreItem? conflict = await ConfirmLiveTokenAsync(
                        entry,
                        expectedCurrentHashes!,
                        cancellationToken).ConfigureAwait(false);
                    if (conflict is not null)
                    {
                        return conflict;
                    }
                }

                ClearTrackedReadOnly(entry.FullPath);
                File.Delete(entry.FullPath);
                committed = true;
                return await FinishAsync(entry, "deleted", false, null, verify, cancellationToken).ConfigureAwait(false);
            }

            bool contentMatches = live.Exists && string.Equals(entry.Sha256, live.Sha256, StringComparison.OrdinalIgnoreCase);
            bool attributesMatch = contentMatches && AttributesEqual(entry.Attributes, live.Attributes);
            bool permissionsMatch = !restorePermissions || entry.Sddl is null || SddlEqual(entry.Sddl, live.Sddl);
            bool timestampMatch = contentMatches && LastWriteMatches(entry.LastWriteUtc, live.LastWriteUtc);
            if (contentMatches && attributesMatch && permissionsMatch && timestampMatch)
            {
                return await FinishAsync(entry, "unchanged", false, live.Sha256, verify, cancellationToken).ConfigureAwait(false);
            }

            bool stagedPermissionsApplied = false;
            bool replacedExisting = false;
            FileInstanceIdentity? publishedInstance = null;
            if (contentMatches
                && restorePermissions
                && !string.IsNullOrEmpty(entry.Sddl)
                && !SddlEqual(entry.Sddl, live.Sddl)
                && !SoleName(entry.FullPath))
            {
                return Item(
                    entry,
                    "failed",
                    false,
                    false,
                    live.Sha256,
                    "The existing file has another name, so its permissions were not changed.",
                    []);
            }

            if (!contentMatches)
            {
                OperationResult<string> blob = await ValidateBlobAsync(snapshotDirectory, entry, cancellationToken)
                    .ConfigureAwait(false);
                if (!blob.Success)
                {
                    return Item(entry, "failed", false, false, null, blob.Error, []);
                }

                if (live.Exists)
                {
                    ClearTrackedReadOnly(entry.FullPath);
                }

                bool protectStage = restorePermissions && !string.IsNullOrEmpty(entry.Sddl);
                bool targetRestricted = false;
                string? restrictedSddl = null;
                FileInstanceIdentity? restrictedIdentity = null;
                FileInstanceIdentity? preparedIdentity = null;
                string? preparedSddl = null;
                bool preparedAbsent = false;
                DeployCommitReport? commitFailure = null;
                await using FileStream stream = OpenRead(blob.Value!);
                string? expectedToken = guard ? LookupExpected(expectedCurrentHashes!, entry)?.Trim() : null;
                bool rejectIfPresent = string.Equals(expectedToken, AbsentToken, StringComparison.OrdinalIgnoreCase);
                OperationResult<DeployResult> deployed;
                try
                {
                    deployed = await _deployer.DeployAsync(
                    stream,
                    new DeployRequest(
                        entry.FullPath,
                        Overwrite: true,
                        ExpectedSha256: entry.Sha256,
                        RejectIfPresent: rejectIfPresent),
                    cancellationToken,
                    guard
                        ? async token =>
                        {
                            OperationResult<string> current = await ReadCommitTokenAsync(entry.FullPath, token)
                                .ConfigureAwait(false);
                            if (!current.Success)
                            {
                                throw new IOException(current.Error);
                            }

                            string? expected = LookupExpected(expectedCurrentHashes!, entry);
                            if (expected is null)
                            {
                                return "Not listed in expectedCurrentHashes.";
                            }

                            return TokenEquals(expected, current.Value!)
                                ? null
                                : "Current content does not match expectedCurrentHashes.";
                        }
                        : null,
                    createStagedFile: protectStage ? _acl.CreateProtectedStageFile : null,
                    prepareStagedBeforeCommit: protectStage
                        ? (stagedPath, _) =>
                        {
                            TryApplyLastWriteUtc(stagedPath, entry.LastWriteUtc);
                            // Prove the captured SDDL on an empty file. The populated stage keeps the
                            // private DACL, so captured readers cannot open the snapshot bytes early.
                            string? proved = ProveCapturedSddl(stagedPath, entry.Sddl!);
                            if (proved is not null)
                            {
                                return Task.FromResult<string?>(proved);
                            }

                            if (rejectIfPresent)
                            {
                                // This restore has no authority to replace a file that was absent at
                                // confirmation, so it does not change that file's permissions either.
                                stagedPermissionsApplied = true;
                                return Task.FromResult<string?>(null);
                            }

                            if (File.Exists(entry.FullPath))
                            {
                                OperationResult<TargetFile> authorized = ResolveTarget(entry.RequestedPath);
                                if (!authorized.Success
                                    || !SamePath(authorized.Value!.FullPath, entry.FullPath)
                                    || IsReparse(entry.FullPath))
                                {
                                    return Task.FromResult<string?>(
                                        "The existing file is no longer the captured path, so its permissions were not changed.");
                                }

                                // Read the ACL and the file identity together, immediately before the
                                // restriction. The ACL from the start of the restore may already have changed.
                                _acl.TryReadSddlAndIdentity(
                                    entry.FullPath,
                                    out string? currentSddl,
                                    out FileInstanceIdentity? currentIdentity);
                                if (string.IsNullOrWhiteSpace(currentSddl))
                                {
                                    return Task.FromResult<string?>(
                                        "The existing file's permissions could not be read before replacement.");
                                }

                                if (currentIdentity is not { } observedIdentity)
                                {
                                    return Task.FromResult<string?>(
                                        "The existing file could not be identified before replacement.");
                                }

                                preparedIdentity = observedIdentity;
                                preparedSddl = currentSddl;
                                if (!SddlEqual(entry.Sddl, currentSddl))
                                {
                                    if (!FileInstanceIdentity.TryGetLinkCount(entry.FullPath, out int links) || links != 1)
                                    {
                                        return Task.FromResult<string?>(
                                            "The existing file has another name, so its permissions were not changed.");
                                    }

                                    if (!_acl.TryApplyPrivateProtectionToInstance(
                                            entry.FullPath,
                                            observedIdentity,
                                            currentSddl,
                                            out string? appliedSddl))
                                    {
                                        return Task.FromResult<string?>(
                                            "The existing file could not be restricted before replacement.");
                                    }

                                    // The write succeeded. Record rollback before using the returned descriptor.
                                    // A blank descriptor cannot prove the temporary ACL, so it is not written back.
                                    restrictedSddl = currentSddl;
                                    restrictedIdentity = observedIdentity;
                                    targetRestricted = true;
                                    preparedSddl = appliedSddl;
                                    if (string.IsNullOrWhiteSpace(preparedSddl))
                                    {
                                        return Task.FromResult<string?>(
                                            "The existing file's permissions could not be read after they were restricted.");
                                    }
                                }
                            }
                            else
                            {
                                preparedAbsent = true;
                            }

                            stagedPermissionsApplied = true;
                            return Task.FromResult<string?>(null);
                        }
                        : null,
                    beforeCleanupStagedFile: protectStage
                        ? (path, id) =>
                        {
                            if (id is { } expected)
                            {
                                _acl.TryApplyPrivateProtectionToInstance(path, expected);
                            }
                        }
                        : null,
                    reportCommitFailure: report => commitFailure = report,
                    confirmPreparedTarget: protectStage
                        ? () =>
                        {
                            if (preparedIdentity is { } expected)
                            {
                                if (!File.Exists(entry.FullPath)
                                    || !FileInstanceIdentity.TryRead(entry.FullPath, out FileInstanceIdentity now)
                                    || now != expected)
                                {
                                    return "The existing file changed after its permissions were prepared, so it was left unchanged.";
                                }

                                return SddlEqual(preparedSddl, _acl.ReadSddl(entry.FullPath))
                                    ? null
                                    : "The existing file's permissions changed after they were prepared, so it was left unchanged.";
                            }

                            return preparedAbsent && File.Exists(entry.FullPath)
                                ? "The target appeared after its permissions were prepared and was left unchanged."
                                : null;
                        }
                        : null).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (targetRestricted
                        && TemporaryRestrictionStillCurrent(entry.FullPath, preparedSddl))
                    {
                        TryRestoreObservedSddl(entry.FullPath, restrictedSddl, restrictedIdentity, preparedSddl);
                    }

                    throw;
                }
                if (!deployed.Success)
                {
                    string? error = deployed.Error;
                    if (targetRestricted)
                    {
                        error = DescribeRestrictedFailure(
                            entry,
                            restrictedSddl,
                            restrictedIdentity,
                            preparedSddl,
                            error,
                            commitFailure);
                    }
                    else if (protectStage && commitFailure?.Disposition == DeployCommitDisposition.SnapshotPublished)
                    {
                        // The live ACL already matched, so the file was not narrowed, but the staged
                        // bytes were published with the private ACL. Put the captured ACL on that file.
                        error = DescribePublishedPermissions(entry, error, commitFailure);
                    }

                    string status = deployed.ErrorCode == "conflict" ? "conflict" : "failed";
                    return Item(entry, status, false, false, live.Sha256, error, []);
                }

                replacedExisting = deployed.Value!.ReplacedExisting;
                publishedInstance = deployed.Value.PublishedInstance;
                // The deployer already finished. Leave read-only cleanup off this path until the
                // published instance is confirmed, including when permissions are not being restored.
                committed = true;
                if (publishedInstance is { } expected
                    && (!FileInstanceIdentity.TryRead(entry.FullPath, out FileInstanceIdentity publishedNow)
                        || publishedNow != expected))
                {
                    return Item(
                        entry,
                        "failed",
                        false,
                        false,
                        null,
                        "The deployment finished, but the file at the path is not the staged file. Its permissions were not changed, and the path was not rolled back.",
                        []);
                }
            }
            else
            {
                if (guard)
                {
                    ConfigSnapshotRestoreItem? conflict = await ConfirmLiveTokenAsync(
                        entry,
                        expectedCurrentHashes!,
                        cancellationToken).ConfigureAwait(false);
                    if (conflict is not null)
                    {
                        return conflict;
                    }
                }

                ClearTrackedReadOnly(entry.FullPath);
                committed = true;
            }

            // Last-write time is applied before read-only attributes. Setting it on a read-only file fails.
            bool timestampOk = stagedPermissionsApplied && LastWriteMatches(entry.LastWriteUtc, File.GetLastWriteTimeUtc(entry.FullPath))
                ? true
                : TryApplyLastWriteUtc(entry.FullPath, entry.LastWriteUtc);
            bool attributesOk = TryApplyAttributes(entry.FullPath, entry.Attributes);
            bool permissionsRestored = false;
            string? permissionNote = null;
            if (restorePermissions && !string.IsNullOrEmpty(entry.Sddl))
            {
                if (stagedPermissionsApplied && !SoleName(entry.FullPath))
                {
                    permissionNote = "The published file has another name, so its permissions were not changed.";
                }
                else if (stagedPermissionsApplied && !replacedExisting
                    && publishedInstance is { } created
                    && FileInstanceIdentity.TryRead(entry.FullPath, out FileInstanceIdentity stillCreated)
                    && stillCreated == created
                    && SddlEqual(entry.Sddl, _acl.ReadSddl(entry.FullPath)))
                {
                    permissionsRestored = true;
                }
                else if (stagedPermissionsApplied)
                {
                    permissionNote = ApplyPublishedSddl(entry, publishedInstance, privateFallback: true, out permissionsRestored);
                }
                else if (!FileInstanceIdentity.TryRead(entry.FullPath, out FileInstanceIdentity current))
                {
                    permissionNote = "The published file could not be identified, so its permissions were not changed.";
                }
                else
                {
                    permissionNote = ApplyPublishedSddl(entry, current, privateFallback: false, out permissionsRestored);
                }
            }

            return await FinishAsync(
                entry,
                "restored",
                permissionsRestored,
                entry.Sha256,
                verify,
                cancellationToken,
                attributeNote: !attributesOk,
                timestampNote: !timestampOk,
                permissionNote: permissionNote).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Item(entry, "failed", false, false, null, "The file could not be restored.", []);
        }
        finally
        {
            if (clearedReadOnly && !committed)
            {
                RestoreReadOnlyIfSameInstance(entry.FullPath, clearedReadOnlyInstance);
            }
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
        bool timestampNote = false,
        string? permissionNote = null)
    {
        if (!verify)
        {
            return Item(entry, status, false, permissionsRestored, sha256, RestoreNote(attributeNote, timestampNote, permissionNote), []);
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

                if (entry.LastWriteUtc is not null && !LastWriteMatches(entry.LastWriteUtc, live.LastWriteUtc))
                {
                    differences.Add("lastWriteUtc");
                }

                if (!SddlEqual(entry.Sddl, live.Sddl))
                {
                    differences.Add("sddl");
                }
            }
        }
        else if (live.Exists || live.IsDirectory)
        {
            differences.Add("existence");
        }

        string? note = RestoreNote(attributeNote, timestampNote, permissionNote);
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

    private int PurgeExpiredCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RecoverReplacingBackups(cancellationToken);
        int removed = 0;
        DateTimeOffset now = _time.GetUtcNow();
        foreach (string directory in SnapshotDirectories().ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadManifest(directory, out ConfigSnapshotManifest? manifest, out _))
            {
                continue;
            }

            if (!IsSupportedManifestVersion(manifest!.SnapshotVersion))
            {
                continue;
            }

            if (manifest.ExpiresUtc > now)
            {
                continue;
            }

            string directoryName = Path.GetFileName(directory);
            if (!TryRetireReplacingBackups(manifest.Name) ||
                (!SameSnapshotName(manifest.Name, directoryName) && !TryRetireReplacingBackups(directoryName)))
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
            cancellationToken.ThrowIfCancellationRequested();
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

    private OperationResult<ConfigSnapshotManifest> LoadForUseCore(string name, CancellationToken cancellationToken)
    {
        if (!TryValidateName(name, out string? nameError))
        {
            return Fail<ConfigSnapshotManifest>("invalid_name", nameError!);
        }

        PurgeExpiredCore(cancellationToken);
        string directory = SnapshotDirectory(name);
        if (!TryReadManifest(directory, out ConfigSnapshotManifest? manifest, out string? error))
        {
            return Fail<ConfigSnapshotManifest>(
                Directory.Exists(directory) ? "invalid_manifest" : "not_found",
                error ?? $"Snapshot '{name}' does not exist.");
        }

        if (!IsSupportedManifestVersion(manifest!.SnapshotVersion))
        {
            return Fail<ConfigSnapshotManifest>(
                "unsupported_version",
                $"Snapshot '{name}' uses manifest version {manifest.SnapshotVersion}, which this build cannot read.");
        }

        if (manifest.Files is null)
        {
            return Fail<ConfigSnapshotManifest>("invalid_manifest", $"Snapshot '{name}' has no file list.");
        }

        if (manifest.ExpiresUtc <= _time.GetUtcNow())
        {
            return Fail<ConfigSnapshotManifest>("expired", $"Snapshot '{name}' has expired.");
        }

        return OperationResult<ConfigSnapshotManifest>.Ok(manifest);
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
            DateTimeOffset lastWrite = new(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
            return OperationResult<LiveFile>.Ok(new LiveFile(
                true,
                false,
                hashed.Sha256,
                info.Attributes.ToString(),
                _acl.ReadSddl(fullPath),
                hashed.SmallBytes,
                hashed.Length,
                lastWrite));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail<LiveFile>("io_error", $"Could not read '{fullPath}'.");
        }
    }

    private static async Task<HashedFile> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = OpenRead(path);
        return await HashStreamAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<HashedFile> HashStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        using MemoryStream preview = new();
        long length = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer.AsSpan(0, read));
            if (length < MaxTextDiffBytes)
            {
                long room = MaxTextDiffBytes - length;
                int keep = (int)Math.Min((long)read, room);
                preview.Write(buffer, 0, keep);
            }

            length += read;
        }

        byte[]? small = length <= MaxTextDiffBytes ? preview.ToArray() : null;
        return new HashedFile(Convert.ToHexString(hasher.GetHashAndReset()), length, small);
    }

    private int CountSnapshots()
    {
        DateTimeOffset now = _time.GetUtcNow();
        int count = 0;
        foreach (string directory in SnapshotDirectories())
        {
            if (TryReadActiveManifest(directory, now, out _))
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

    /// <summary>Optional test hook overriding directory deletion to simulate locked backup retirement failures.</summary>
    internal Func<string, bool>? DeleteTreeOverride { get; init; }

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

            if (DeleteTreeOverride is not null)
            {
                return DeleteTreeOverride(full);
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

    private static OperationResult<SnapshotSelection> Select(ConfigSnapshotManifest manifest, IReadOnlyList<string>? paths)
    {
        IReadOnlyList<SnapshotRegistryEntry> registry = manifest.RegistryEntries;
        if (paths is null)
        {
            return OperationResult<SnapshotSelection>.Ok(new SnapshotSelection([.. manifest.Files], [.. registry]));
        }

        if (paths.Count == 0)
        {
            return Fail<SnapshotSelection>(
                "invalid_request",
                "paths must be omitted for a full rollback, or list at least one path.");
        }

        List<SnapshotFileEntry> files = [];
        List<SnapshotRegistryEntry> values = [];
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Fail<SnapshotSelection>("invalid_path", "Path is required.");
            }

            bool matched = false;
            foreach (SnapshotFileEntry candidate in manifest.Files)
            {
                if (!string.Equals(candidate.RequestedPath, path, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(candidate.FullPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                matched = true;
                if (!files.Contains(candidate))
                {
                    files.Add(candidate);
                }
            }

            if (path.Length > MaxSelectorLength)
            {
                return Fail<SnapshotSelection>("invalid_request", $"Selector exceeds {MaxSelectorLength} characters.");
            }

            if (TryParseStructuredRegistrySelector(path, out string structuredKey, out string structuredValue, out string? structuredView))
            {
                foreach (SnapshotRegistryEntry candidate in registry)
                {
                    if (!RegistrySelectorMatches(candidate, structuredKey.AsSpan(), structuredValue.AsSpan(), structuredView))
                    {
                        continue;
                    }

                    matched = true;
                    if (!values.Contains(candidate))
                    {
                        values.Add(candidate);
                    }
                }
            }
            else
            {
                bool explicitAmbiguous = false;
                bool hasExplicit = TryParseExplicitRegistrySelector(path, out ParsedExplicitSelector explicitSelector);
                List<SnapshotRegistryEntry> explicitMatches = hasExplicit
                    ? MatchExplicitRegistrySelector(explicitSelector, registry, out explicitAmbiguous)
                    : [];

                List<SnapshotRegistryEntry> legacyMatches = [];
                foreach (SnapshotRegistryEntry candidate in registry)
                {
                    if (RegistryPathMatches(candidate, path))
                    {
                        legacyMatches.Add(candidate);
                    }
                }

                if (explicitMatches.Count > 0 && legacyMatches.Count > 0)
                {
                    if (explicitAmbiguous
                        || LegacySelectorIsAmbiguous(path, legacyMatches)
                        || HasMultipleRegistryIdentities(explicitMatches, legacyMatches))
                    {
                        return Fail<SnapshotSelection>(
                            "ambiguous_selector",
                            $"Registry selector '{path}' matches more than one value. Use a JSON selector such as {{\"path\":\"...\",\"valueName\":\"...\",\"view\":\"64\"}}.");
                    }

                    foreach (SnapshotRegistryEntry candidate in explicitMatches)
                    {
                        matched = true;
                        if (!values.Contains(candidate))
                        {
                            values.Add(candidate);
                        }
                    }
                }
                else if (explicitMatches.Count > 0)
                {
                    if (explicitAmbiguous)
                    {
                        return Fail<SnapshotSelection>(
                            "ambiguous_selector",
                            $"Registry selector '{path}' matches more than one value because a key or value name contains '::'. Use a JSON selector such as {{\"path\":\"...\",\"valueName\":\"...\",\"view\":\"64\"}}.");
                    }

                    foreach (SnapshotRegistryEntry candidate in explicitMatches)
                    {
                        matched = true;
                        if (!values.Contains(candidate))
                        {
                            values.Add(candidate);
                        }
                    }
                }
                else if (legacyMatches.Count > 0)
                {
                    if (LegacySelectorIsAmbiguous(path, legacyMatches))
                    {
                        return Fail<SnapshotSelection>(
                            "ambiguous_selector",
                            $"Registry selector '{path}' matches more than one value. Use keyPath::valueName, and ::32 or ::64 when both views match.");
                    }

                    foreach (SnapshotRegistryEntry candidate in legacyMatches)
                    {
                        matched = true;
                        if (!values.Contains(candidate))
                        {
                            values.Add(candidate);
                        }
                    }
                }
            }

            if (!matched)
            {
                return Fail<SnapshotSelection>("not_in_snapshot", $"Snapshot '{manifest.Name}' has no entry for '{path}'.");
            }
        }

        return OperationResult<SnapshotSelection>.Ok(new SnapshotSelection(files, values));
    }

    private static bool RegistryPathMatches(SnapshotRegistryEntry entry, string path) =>
        string.Equals(entry.RequestedPath, path, StringComparison.OrdinalIgnoreCase)
        || string.Equals(entry.CanonicalPath, path, StringComparison.OrdinalIgnoreCase)
        || string.Equals(entry.RequestedPath + "\\" + entry.ValueName, path, StringComparison.OrdinalIgnoreCase)
        || string.Equals(entry.CanonicalPath + "\\" + entry.ValueName, path, StringComparison.OrdinalIgnoreCase);

    private const int MaxSelectorLength = 32 * 1024;

    private static bool RegistrySelectorMatches(
        SnapshotRegistryEntry entry,
        ReadOnlySpan<char> keyPath,
        ReadOnlySpan<char> valueName,
        string? view) =>
        MemoryExtensions.Equals(entry.ValueName.AsSpan(), valueName, StringComparison.OrdinalIgnoreCase)
        && (view is null || string.Equals(entry.View, view, StringComparison.OrdinalIgnoreCase))
        && (MemoryExtensions.Equals(entry.RequestedPath.AsSpan(), keyPath, StringComparison.OrdinalIgnoreCase)
            || MemoryExtensions.Equals(entry.CanonicalPath.AsSpan(), keyPath, StringComparison.OrdinalIgnoreCase));

    private readonly record struct ParsedExplicitSelector(string Text, int StartOffset, int Length, string? View, List<int> Splits);

    /// <summary>
    ///     Parses an unambiguous JSON registry selector:
    ///     <c>{"path":"HKLM\\SOFTWARE\\...","valueName":"...","view":"64"}</c> (<c>valueName</c> and <c>view</c> are optional).
    ///     Surrounding whitespace is trimmed; whitespace inside field values is preserved.
    ///     Duplicate field names (case-insensitive) and malformed Unicode escapes are rejected.
    /// </summary>
    private static bool TryParseStructuredRegistrySelector(string path, out string keyPath, out string valueName, out string? view)
    {
        keyPath = string.Empty;
        valueName = string.Empty;
        view = null;
        if (path.Length > MaxSelectorLength)
        {
            return false;
        }

        string trimmed = path.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}')
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool seenPath = false;
            bool seenValueName = false;
            bool seenView = false;
            string? parsedPath = null;
            string parsedValueName = string.Empty;
            string? parsedView = null;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "path", StringComparison.OrdinalIgnoreCase))
                {
                    if (seenPath || property.Value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    seenPath = true;
                    parsedPath = property.Value.GetString();
                }
                else if (string.Equals(property.Name, "valueName", StringComparison.OrdinalIgnoreCase))
                {
                    if (seenValueName)
                    {
                        return false;
                    }

                    seenValueName = true;
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        parsedValueName = string.Empty;
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        parsedValueName = property.Value.GetString() ?? string.Empty;
                    }
                    else
                    {
                        return false;
                    }
                }
                else if (string.Equals(property.Name, "view", StringComparison.OrdinalIgnoreCase))
                {
                    if (seenView)
                    {
                        return false;
                    }

                    seenView = true;
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        parsedView = null;
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        string? rawView = property.Value.GetString()?.Trim();
                        if (string.IsNullOrEmpty(rawView))
                        {
                            parsedView = null;
                        }
                        else if (string.Equals(rawView, "32", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(rawView, "registry32", StringComparison.OrdinalIgnoreCase))
                        {
                            parsedView = "32";
                        }
                        else if (string.Equals(rawView, "64", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(rawView, "registry64", StringComparison.OrdinalIgnoreCase))
                        {
                            parsedView = "64";
                        }
                        else
                        {
                            return false;
                        }
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }

            if (string.IsNullOrEmpty(parsedPath))
            {
                return false;
            }

            keyPath = parsedPath;
            valueName = parsedValueName;
            view = parsedView;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Accepts <c>keyPath::valueName</c>, <c>keyPath::valueName::32</c>, <c>keyPath::valueName::64</c>,
    ///     or <c>32:keyPath::valueName</c> / <c>64:keyPath::valueName</c>. An empty value name is the default value,
    ///     so <c>keyPath::::32</c> selects that default in view 32. A value literally named <c>::32</c> is
    ///     <c>keyPath::::32::32</c> or <c>32:keyPath::::32</c>.
    ///     Stores only split offsets inside <paramref name="path"/> so long inputs with many colons avoid
    ///     quadratic string allocations while still detecting overlapping <c>::</c> collisions.
    /// </summary>
    private static bool TryParseExplicitRegistrySelector(string path, out ParsedExplicitSelector parsed)
    {
        parsed = default;
        if (path.Length > MaxSelectorLength)
        {
            return false;
        }

        int start = 0;
        int length = path.Length;
        string? view = null;
        ReadOnlySpan<char> span = path.AsSpan();
        if (span.Contains("::".AsSpan(), StringComparison.Ordinal)
            && length > 3
            && span[2] == ':'
            && (span.StartsWith("32:".AsSpan(), StringComparison.OrdinalIgnoreCase)
                || span.StartsWith("64:".AsSpan(), StringComparison.OrdinalIgnoreCase)))
        {
            view = span[0] == '3' ? "32" : "64";
            start = 3;
            length -= 3;
            span = path.AsSpan(start, length);
        }

        if (view is null && length >= 4)
        {
            if (span.EndsWith("::32".AsSpan(), StringComparison.OrdinalIgnoreCase)
                && span[..^4].Contains("::".AsSpan(), StringComparison.Ordinal))
            {
                view = "32";
                length -= 4;
                span = path.AsSpan(start, length);
            }
            else if (span.EndsWith("::64".AsSpan(), StringComparison.OrdinalIgnoreCase)
                && span[..^4].Contains("::".AsSpan(), StringComparison.Ordinal))
            {
                view = "64";
                length -= 4;
                span = path.AsSpan(start, length);
            }
        }

        List<int> splits = [];
        int searchFrom = 1;
        while (searchFrom < length)
        {
            int relative = span[searchFrom..].IndexOf("::".AsSpan(), StringComparison.Ordinal);
            if (relative < 0)
            {
                break;
            }

            int split = searchFrom + relative;
            splits.Add(split);
            searchFrom = split + 1;
        }

        if (splits.Count == 0)
        {
            return false;
        }

        parsed = new ParsedExplicitSelector(path, start, length, view, splits);
        return true;
    }

    private static List<SnapshotRegistryEntry> MatchExplicitRegistrySelector(
        ParsedExplicitSelector parsed,
        IReadOnlyList<SnapshotRegistryEntry> registry,
        out bool ambiguous)
    {
        List<SnapshotRegistryEntry> matches = [];
        HashSet<string> identities = new(StringComparer.OrdinalIgnoreCase);
        ReadOnlySpan<char> body = parsed.Text.AsSpan(parsed.StartOffset, parsed.Length);
        foreach (int split in parsed.Splits)
        {
            ReadOnlySpan<char> keyPath = body[..split];
            ReadOnlySpan<char> valueName = body[(split + 2)..];
            foreach (SnapshotRegistryEntry entry in registry)
            {
                if (!RegistrySelectorMatches(entry, keyPath, valueName, parsed.View))
                {
                    continue;
                }

                identities.Add(entry.CanonicalPath + "\0" + entry.ValueName);
                if (!matches.Contains(entry))
                {
                    matches.Add(entry);
                }
            }
        }

        ambiguous = identities.Count > 1;
        return matches;
    }

    private static bool HasMultipleRegistryIdentities(
        IReadOnlyList<SnapshotRegistryEntry> first,
        IReadOnlyList<SnapshotRegistryEntry> second)
    {
        HashSet<string> identities = new(StringComparer.OrdinalIgnoreCase);
        foreach (SnapshotRegistryEntry entry in first)
        {
            identities.Add(entry.CanonicalPath + "\0" + entry.ValueName);
        }

        foreach (SnapshotRegistryEntry entry in second)
        {
            identities.Add(entry.CanonicalPath + "\0" + entry.ValueName);
        }

        return identities.Count > 1;
    }

    private static bool LegacySelectorIsAmbiguous(string path, IReadOnlyList<SnapshotRegistryEntry> matches)
    {
        if (matches.Count <= 1)
        {
            return false;
        }

        HashSet<string> pairs = new(StringComparer.OrdinalIgnoreCase);
        bool joinedOnly = false;
        foreach (SnapshotRegistryEntry entry in matches)
        {
            pairs.Add(entry.CanonicalPath + "\0" + entry.ValueName + "\0" + entry.View);
            bool key = string.Equals(entry.RequestedPath, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.CanonicalPath, path, StringComparison.OrdinalIgnoreCase);
            bool joined = string.Equals(entry.RequestedPath + "\\" + entry.ValueName, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.CanonicalPath + "\\" + entry.ValueName, path, StringComparison.OrdinalIgnoreCase);
            if (joined && !key)
            {
                joinedOnly = true;
            }
        }

        return pairs.Count > 1 && joinedOnly;
    }

    private sealed record SnapshotSelection(
        List<SnapshotFileEntry> Files,
        List<SnapshotRegistryEntry> Registry);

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

    private string? DescribeRestrictedFailure(
        SnapshotFileEntry entry,
        string? restrictedSddl,
        FileInstanceIdentity? restrictedIdentity,
        string? preparedSddl,
        string? error,
        DeployCommitReport? report)
    {
        // Identity, not the path or a change in length or timestamp, decides which ACL is safe to write.
        // A locked original cannot be opened again; that case still rolls back when the deployer did not
        // observe a different file.
        DeployCommitDisposition? disposition = report?.Disposition;
        FileInstanceIdentity? reported = report?.Instance;
        if (disposition is null || disposition == DeployCommitDisposition.OriginalRemains)
        {
            string rollbackPath = report?.Location is { Length: > 0 } retained ? retained : entry.FullPath;
            if (!OriginalInstanceRemains(rollbackPath, restrictedIdentity, reported))
            {
                return AppendNote(
                    error,
                    string.Equals(rollbackPath, entry.FullPath, StringComparison.OrdinalIgnoreCase)
                        ? "The previous permissions were not restored because the original file is no longer the one at that path."
                        : $"The previous permissions were not restored. The original file was not confirmed at '{rollbackPath}'.");
            }

            string? noted = string.Equals(rollbackPath, entry.FullPath, StringComparison.OrdinalIgnoreCase)
                ? error
                : AppendNote(error, $"The original file remains at '{rollbackPath}'.");
            // An owner can tighten the ACL after the temporary restriction. Writing the saved ACL back
            // would undo that decision, so the write itself requires the temporary restriction to still
            // be current on the handle that writes.
            if (!TemporaryRestrictionStillCurrent(rollbackPath, preparedSddl))
            {
                return AppendNote(
                    noted,
                    "The previous permissions were not restored because the file's permissions are no longer the temporary restriction.");
            }

            return TryRestoreObservedSddl(rollbackPath, restrictedSddl, restrictedIdentity, preparedSddl)
                ? noted
                : AppendNote(
                    noted,
                    "The previous permissions were not restored because the file's permissions are no longer the temporary restriction.");
        }

        if (disposition == DeployCommitDisposition.SnapshotPublished)
        {
            if (reported is not { } published || !PublishedInstanceRemains(entry.FullPath, restrictedIdentity, published))
            {
                return AppendNote(
                    error,
                    "The published file could not be confirmed, so its permissions were not changed.");
            }

            bool captured = TryRestoreObservedSddl(entry.FullPath, entry.Sddl, published);
            return AppendNote(
                error,
                captured
                    ? "The snapshot bytes are in place. The previous widened permissions were not restored."
                    : "The snapshot bytes are in place with restricted permissions; the captured permissions could not be applied.");
        }

        return AppendNote(
            error,
            "The previous permissions were not restored because the original file is no longer the one at that path.");
    }

    private string DescribePublishedPermissions(
        SnapshotFileEntry entry,
        string? error,
        DeployCommitReport? report)
    {
        if (report?.Instance is not { } published || !PublishedInstanceRemains(entry.FullPath, previous: null, published))
        {
            return AppendNote(error, "The published file could not be confirmed, so its permissions were not changed.");
        }

        bool captured = TryRestoreObservedSddl(entry.FullPath, entry.Sddl, published);
        return AppendNote(
            error,
            captured
                ? "The snapshot bytes are in place with the captured permissions."
                : "The snapshot bytes are in place with restricted permissions; the captured permissions could not be applied.");
    }

    private static bool OriginalInstanceRemains(
        string path,
        FileInstanceIdentity? expected,
        FileInstanceIdentity? reported)
    {
        if (expected is not { } pinned)
        {
            return false;
        }

        if (FileInstanceIdentity.TryRead(path, out FileInstanceIdentity now))
        {
            return now == pinned && (reported is null || reported == pinned);
        }

        return reported is null || reported == pinned;
    }

    private static bool PublishedInstanceRemains(
        string path,
        FileInstanceIdentity? previous,
        FileInstanceIdentity? published)
    {
        if (published is not { } staged || (previous is { } prior && prior == staged))
        {
            return false;
        }

        return FileInstanceIdentity.TryRead(path, out FileInstanceIdentity now) && now == staged;
    }

    private static string AppendNote(string? error, string note) =>
        string.IsNullOrWhiteSpace(error) ? note : error + " " + note;

    private static bool SoleName(string path) =>
        FileInstanceIdentity.TryGetLinkCount(path, out int links) && links == 1;

    private string? ApplyPublishedSddl(
        SnapshotFileEntry entry,
        FileInstanceIdentity? published,
        bool privateFallback,
        out bool restored)
    {
        restored = false;
        if (published is not { } expected)
        {
            return "The published file could not be identified, so its permissions were not changed.";
        }

        try
        {
            restored = _acl.TryApplySddlToInstance(entry.FullPath, entry.Sddl!, expected, out string? aclError);
            if (restored)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(aclError)
                && aclError.Contains("another name", StringComparison.Ordinal))
            {
                return aclError;
            }

            if (!privateFallback)
            {
                return string.IsNullOrWhiteSpace(aclError)
                    ? "Captured permissions could not be restored."
                    : aclError;
            }

            return _acl.TryApplyPrivateProtectionToInstance(entry.FullPath, expected)
                ? "Captured permissions could not be restored. The private permissions remain."
                : "Captured permissions could not be restored, and the private permissions could not be applied.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            restored = false;
            return "Captured permissions could not be restored.";
        }
    }

    private string? ProveCapturedSddl(string stagedPath, string sddl)
    {
        string? directory = Path.GetDirectoryName(stagedPath);
        if (directory is null)
        {
            return "Captured permissions could not be restored.";
        }

        return _acl.TryProveCapturedSddl(directory, sddl, out string? error)
            ? null
            : string.IsNullOrWhiteSpace(error)
                ? "Captured permissions could not be restored."
                : error;
    }

    private bool TryRestoreObservedSddl(
        string fullPath,
        string? sddl,
        FileInstanceIdentity? expected,
        string? onlyIfCurrentSddl = null)
    {
        if (string.IsNullOrWhiteSpace(sddl) || expected is not { } pinned)
        {
            return false;
        }

        try
        {
            return onlyIfCurrentSddl is null
                ? _acl.TryApplySddlToInstance(fullPath, sddl, pinned, out _)
                : _acl.TryApplySddlToInstance(fullPath, sddl, pinned, onlyIfCurrentSddl, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool TemporaryRestrictionStillCurrent(string path, string? preparedSddl) =>
        !string.IsNullOrWhiteSpace(preparedSddl) && SddlEqual(preparedSddl, _acl.ReadSddl(path));

    private bool SddlEqual(string? left, string? right) => _acl.SameDiscretionaryAcl(left, right);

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

    private static bool ClearReadOnly(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) == 0)
            {
                return false;
            }

            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The deployer reports a locked or read-only target itself.
            return false;
        }
    }

    private static void RestoreReadOnlyIfSameInstance(string path, FileInstanceIdentity? expected)
    {
        if (expected is not { } pinned
            || !File.Exists(path)
            || !FileInstanceIdentity.TryRead(path, out FileInstanceIdentity now)
            || now != pinned)
        {
            return;
        }

        RestoreReadOnly(path);
    }

    private static void RestoreReadOnly(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) == 0)
            {
                File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The original file is still protected by the restore error returned to the caller.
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

    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_shuttingDown, this);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        try
        {
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shuttingDown || _disposeCts.IsCancellationRequested)
        {
            throw new ObjectDisposedException(GetType().Name);
        }

        if (_shuttingDown)
        {
            _gate.Release();
            throw new ObjectDisposedException(GetType().Name);
        }
    }

    private void Enter()
    {
        ObjectDisposedException.ThrowIf(_shuttingDown, this);
        try
        {
            _gate.Wait(_disposeCts.Token);
        }
        catch (OperationCanceledException) when (_shuttingDown || _disposeCts.IsCancellationRequested)
        {
            throw new ObjectDisposedException(GetType().Name);
        }

        if (_shuttingDown)
        {
            _gate.Release();
            throw new ObjectDisposedException(GetType().Name);
        }
    }

    private void Exit() => _gate.Release();

    private static bool IsSupportedManifestVersion(int version) =>
        version is ConfigSnapshotManifest.SupportedVersion or ConfigSnapshotManifest.RegistrySchemaVersion;

    private bool TryReadActiveManifest(string directory, DateTimeOffset now, out ConfigSnapshotManifest? manifest)
    {
        if (!TryReadManifest(directory, out manifest, out _) ||
            !IsSupportedManifestVersion(manifest!.SnapshotVersion) ||
            manifest.ExpiresUtc <= now)
        {
            manifest = null;
            return false;
        }

        return true;
    }

    private OperationResult<string> AuthorizeLiveRead(SnapshotFileEntry entry)
    {
        if (!LivePathStillAllowed(entry.FullPath, entry.FullPath))
        {
            return Fail<string>(
                "path_not_allowed",
                $"'{entry.FullPath}' is outside the roots that currently allow Read access.");
        }

        if (!string.IsNullOrWhiteSpace(entry.RequestedPath) &&
            !SamePath(entry.RequestedPath, entry.FullPath) &&
            !LivePathStillAllowed(entry.RequestedPath, entry.FullPath))
        {
            return Fail<string>(
                "path_not_allowed",
                $"'{entry.RequestedPath}' is outside the roots that currently allow Read access.");
        }

        return OperationResult<string>.Ok(entry.FullPath);
    }

    private bool LivePathStillAllowed(string requested, string capturedFullPath)
    {
        PathCheck check = _roots.Resolve(requested, RootAccess.Read);
        if (!check.Success || string.IsNullOrEmpty(check.FullPath) || !SamePath(check.FullPath, capturedFullPath))
        {
            return false;
        }

        check = FileAccessGuard.Validate(check);
        return check.Success && !string.IsNullOrEmpty(check.FullPath) && SamePath(check.FullPath, capturedFullPath);
    }

    private void RecoverReplacingBackups(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        Dictionary<string, List<string>> groups = new(PathComparer);
        foreach (string backup in Directory.EnumerateDirectories(_directory, ".replacing-*").ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryParseReplacingBackup(Path.GetFileName(backup), out string? parsed))
            {
                continue;
            }

            string key = SnapshotNameKey(parsed!);
            if (!groups.TryGetValue(key, out List<string>? list))
            {
                list = [];
                groups[key] = list;
            }

            list.Add(backup);
        }

        foreach ((string name, List<string> backups) in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = SnapshotDirectory(name);
            if (Directory.Exists(target) && TryReadManifest(target, out _, out _))
            {
                foreach (string backup in backups)
                {
                    TryDeleteTree(backup);
                }

                continue;
            }

            if (!TrySelectNewestBackup(backups, out string? newest))
            {
                continue;
            }

            bool published = false;
            try
            {
                if (Directory.Exists(target))
                {
                    string junk = Path.Combine(_directory, ".staging-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(target, junk);
                    TryDeleteTree(junk);
                }

                if (!Directory.Exists(target))
                {
                    Directory.Move(newest!, target);
                    published = true;
                    _logger?.LogInformation(
                        "Restored configuration snapshot {Name} from an interrupted replace",
                        name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning("Could not restore configuration snapshot {Name} from an interrupted replace", name);
            }

            if (!published)
            {
                continue;
            }

            foreach (string backup in backups)
            {
                if (Directory.Exists(backup))
                {
                    TryDeleteTree(backup);
                }
            }
        }
    }

    private bool TryRetireReplacingBackups(string name)
    {
        if (!Directory.Exists(_directory))
        {
            return true;
        }

        foreach (string backup in Directory.EnumerateDirectories(_directory, ".replacing-*").ToArray())
        {
            if (!TryParseReplacingBackup(Path.GetFileName(backup), out string? parsed) ||
                !SameSnapshotName(parsed!, name))
            {
                continue;
            }

            if (!TryDeleteTree(backup))
            {
                return false;
            }
        }

        return true;
    }

    private bool TrySelectNewestBackup(List<string> backups, out string? newest)
    {
        newest = null;
        ConfigSnapshotManifest? newestManifest = null;
        DateTime newestDirectoryCreated = DateTime.MinValue;
        foreach (string backup in backups)
        {
            if (!TryReadManifest(backup, out ConfigSnapshotManifest? manifest, out _))
            {
                continue;
            }

            DateTime directoryCreated = Directory.GetCreationTimeUtc(backup);
            if (newest is null ||
                manifest!.CreatedUtc > newestManifest!.CreatedUtc ||
                (manifest.CreatedUtc == newestManifest.CreatedUtc && directoryCreated > newestDirectoryCreated))
            {
                newest = backup;
                newestManifest = manifest;
                newestDirectoryCreated = directoryCreated;
            }
        }

        return newest is not null;
    }

    private static string SnapshotNameKey(string name) =>
        OperatingSystem.IsWindows() ? name.TrimEnd('.') : name;

    private static bool SameSnapshotName(string left, string right) =>
        string.Equals(
            SnapshotNameKey(left),
            SnapshotNameKey(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private string ReplacingBackupDirectory(string name) =>
        Path.Combine(_directory, ".replacing-" + name + "-" + Guid.NewGuid().ToString("N"));

    private static bool TryParseReplacingBackup(string fileName, out string? name)
    {
        name = null;
        Match match = ReplacingBackupPattern().Match(fileName);
        if (!match.Success || !TryValidateName(match.Groups["name"].Value, out _))
        {
            return false;
        }

        name = match.Groups["name"].Value;
        return true;
    }

    private static bool TryReadCaptureStamp(string path, out CaptureStamp stamp, out string? error)
    {
        stamp = default;
        error = null;
        try
        {
            FileInfo info = new(path);
            info.Refresh();
            stamp = new CaptureStamp(
                info.Length,
                new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc)),
                info.Attributes.ToString());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not read '{path}'.";
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task<OperationResult<string>> ValidateBlobAsync(
        string snapshotDirectory,
        SnapshotFileEntry entry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(entry.BlobName) || string.IsNullOrEmpty(entry.Sha256) || !IsSafeBlobName(entry.BlobName))
        {
            return Fail<string>("invalid_manifest", "Snapshot entry is missing its stored bytes.");
        }

        string blob = Path.Combine(snapshotDirectory, entry.BlobName);
        if (!IsContained(blob) || !File.Exists(blob))
        {
            return Fail<string>("invalid_manifest", "Snapshot blob is missing.");
        }

        try
        {
            HashedFile hashed = await HashFileAsync(blob, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(hashed.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Fail<string>("invalid_manifest", "Snapshot blob does not match its manifest.");
            }

            return OperationResult<string>.Ok(blob);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail<string>("io_error", "Snapshot blob could not be read.");
        }
    }

    private async Task<ConfigSnapshotRestoreItem?> ConfirmLiveTokenAsync(
        SnapshotFileEntry entry,
        IReadOnlyDictionary<string, string> expectedCurrentHashes,
        CancellationToken cancellationToken)
    {
        OperationResult<string> token = await ReadCommitTokenAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
        if (!token.Success)
        {
            return Item(entry, "failed", false, false, null, token.Error, []);
        }

        string? expected = LookupExpected(expectedCurrentHashes, entry);
        if (expected is null)
        {
            return Item(entry, "conflict", false, false, null, "Not listed in expectedCurrentHashes.", []);
        }

        if (!TokenEquals(expected, token.Value!))
        {
            string? sha = token.Value!.Equals(AbsentToken, StringComparison.OrdinalIgnoreCase) ? null : token.Value;
            return Item(entry, "conflict", false, false, sha, "Current content does not match expectedCurrentHashes.", []);
        }

        return null;
    }

    private async Task<OperationResult<string>> ReadCommitTokenAsync(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            if (IsReparse(fullPath))
            {
                return Fail<string>("reparse_point", $"Refusing reparse point '{fullPath}'.");
            }

            if (Directory.Exists(fullPath))
            {
                return Fail<string>("is_directory", $"Target is a directory: '{fullPath}'.");
            }

            if (!File.Exists(fullPath))
            {
                return OperationResult<string>.Ok(AbsentToken);
            }

            await using FileStream stream = new(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            HashedFile hashed = await HashStreamAsync(stream, cancellationToken).ConfigureAwait(false);
            return OperationResult<string>.Ok(hashed.Sha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail<string>("io_error", $"Could not read '{fullPath}'.");
        }
    }

    private static string? RestoreNote(bool attributeNote, bool timestampNote, string? permissionNote)
    {
        string? timestamp = timestampNote ? "Captured last-write time could not be restored." : null;
        string? attributes = attributeNote ? "Captured attributes could not be restored." : null;
        string combined = string.Join(
            ' ',
            new[] { timestamp, attributes, permissionNote }.Where(static part => !string.IsNullOrEmpty(part)));
        return combined.Length == 0 ? null : combined;
    }

    private static bool LastWriteMatches(DateTimeOffset? expected, DateTimeOffset? actual)
    {
        if (expected is null)
        {
            return true;
        }

        if (actual is null)
        {
            return false;
        }

        return (expected.Value.UtcDateTime - actual.Value.UtcDateTime).Duration() <= LastWriteTolerance;
    }

    private static bool TryApplyLastWriteUtc(string path, DateTimeOffset? lastWriteUtc)
    {
        if (lastWriteUtc is null || !File.Exists(path))
        {
            return lastWriteUtc is null;
        }

        try
        {
            File.SetLastWriteTimeUtc(path, lastWriteUtc.Value.UtcDateTime);
            DateTimeOffset applied = new(DateTime.SpecifyKind(File.GetLastWriteTimeUtc(path), DateTimeKind.Utc));
            return LastWriteMatches(lastWriteUtc, applied);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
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

    [GeneratedRegex(@"^\.replacing-(?<name>[A-Za-z0-9][A-Za-z0-9._-]{0,63})-(?<id>[0-9a-fA-F]{32})$", RegexOptions.CultureInvariant)]
    private static partial Regex ReplacingBackupPattern();

    private sealed record TargetFile(string FullPath, bool Exists, bool IsDirectory);

    private sealed record HashedFile(string Sha256, long Length, byte[]? SmallBytes);

    private sealed record LiveFile(
        bool Exists,
        bool IsDirectory,
        string? Sha256,
        string? Attributes,
        string? Sddl,
        byte[]? SmallBytes,
        long Length = 0,
        DateTimeOffset? LastWriteUtc = null);

    private readonly record struct CaptureStamp(long Length, DateTimeOffset LastWriteUtc, string Attributes);
}
