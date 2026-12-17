using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using ModelContextProtocol.Server;

using Vestigo.Configuration;
using Vestigo.ConfigSnapshots;
using Vestigo.Files;
using Vestigo.Modules;
using Vestigo.Security;

namespace Vestigo.Server.Tests;

public sealed class ConfigSnapshotsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vestigo-snapshots-").FullName;
    private readonly string _store = Directory.CreateTempSubdirectory("vestigo-snapshot-store-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("vestigo-snapshot-outside-").FullName;
    private readonly FakeFileAclStore _acl = new();
    private readonly ControllableTimeProvider _clock = new();

    public void Dispose()
    {
        Delete(_root);
        Delete(_store);
        Delete(_outside);
    }

    [Fact]
    public void Module_IsOptInDependsOnFilesAndRegistersTheTools()
    {
        ConfigSnapshotsModule module = Assert.Single(ModuleRegistry.All.OfType<ConfigSnapshotsModule>());
        Assert.Equal("ConfigSnapshots", module.Name);
        Assert.False(module.EnabledByDefault);
        Assert.Equal("Files", Assert.Single(module.Dependencies));
        Assert.Contains(typeof(ConfigSnapshotTools), module.ToolTypes);

        string[] names = typeof(ConfigSnapshotTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(method =>
            {
                string? configured = method.GetCustomAttribute<McpServerToolAttribute>()!.Name;
                return string.IsNullOrEmpty(configured) ? method.Name : configured;
            })
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            ["create_config_snapshot", "delete_config_snapshot", "diff_config_snapshot", "list_config_snapshots", "restore_config_snapshot"],
            names);
    }

    [Fact]
    public async Task CreateAndRestore_PreservesUtf8BomUtf16BomAndCrlf()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] utf8 = WithUtf8Bom("alpha\r\nbeta\r\n");
        byte[] utf16 = WithUtf16LeBom("one\r\ntwo\r\n");
        string utf8Path = Write("utf8.txt", utf8);
        string utf16Path = Write("utf16.txt", utf16);
        ConfigSnapshotManager manager = Manager();

        ConfigSnapshotSummary created = Ok(await manager.CreateAsync(
            "encodings",
            [Alias("utf8.txt"), Alias("utf16.txt")],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken));
        Assert.Equal(Sha(utf8), Entry(created, "utf8.txt").Sha256);
        Assert.Equal(Sha(utf16), Entry(created, "utf16.txt").Sha256);
        Assert.True(Entry(created, "utf8.txt").Existed);

        File.WriteAllBytes(utf8Path, "changed\n"u8.ToArray());
        File.WriteAllBytes(utf16Path, "changed\n"u8.ToArray());

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "encodings",
            [Alias("utf8.txt"), Alias("utf16.txt")],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken));

        AssertVerified(restored, "utf8.txt", "restored");
        AssertVerified(restored, "utf16.txt", "restored");
        Assert.Equal(utf8, File.ReadAllBytes(utf8Path));
        Assert.Equal(utf16, File.ReadAllBytes(utf16Path));
    }

    [Fact]
    public async Task Create_RecordsMissingFile_AndRestoreDeletesIt()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string path = Path.Combine(_root, "missing.txt");
        Assert.False(File.Exists(path));
        ConfigSnapshotManager manager = Manager();

        ConfigSnapshotSummary created = Ok(await manager.CreateAsync(
            "absent",
            [Alias("missing.txt")],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken));
        SnapshotFileEntry entry = Entry(created, "missing.txt");
        Assert.False(entry.Existed);

        File.WriteAllBytes(path, "appeared\r\n"u8.ToArray());
        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "absent",
            [Alias("missing.txt")],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken));

        AssertVerified(restored, "missing.txt", "deleted");
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Diff_ReportsUnchangedModifiedCreatedDeletedAndMetadataChanged()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Write("keep.txt", "same\r\n"u8.ToArray());
        Write("edit.txt", "before\r\n"u8.ToArray());
        Write("gone.txt", "gone\r\n"u8.ToArray());
        Write("meta.txt", "meta\r\n"u8.ToArray());
        _acl.Set("meta.txt", "D:P(A;;FA;;;SY)");
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync(
            "drift",
            [Alias("keep.txt"), Alias("edit.txt"), Alias("gone.txt"), Alias("new.txt"), Alias("meta.txt")],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken));

        File.WriteAllBytes(Path.Combine(_root, "edit.txt"), "after\r\n"u8.ToArray());
        File.Delete(Path.Combine(_root, "gone.txt"));
        Write("new.txt", "now\r\n"u8.ToArray());
        _acl.Set("meta.txt", "D:P(A;;FA;;;BA)");

        ConfigSnapshotDiffResult diff = Ok(await manager.DiffAsync("drift", cancellationToken));
        Assert.Equal("unchanged", FindDiff(diff, "keep.txt").Status);
        Assert.Equal("modified", FindDiff(diff, "edit.txt").Status);
        Assert.Equal("deleted", FindDiff(diff, "gone.txt").Status);
        Assert.Equal("created", FindDiff(diff, "new.txt").Status);
        ConfigSnapshotFileDiff metadata = FindDiff(diff, "meta.txt");
        Assert.Equal("metadata_changed", metadata.Status);
        Assert.True(metadata.PermissionsChanged);
    }

    [Fact]
    public async Task Restore_RefusesHashConflictUnlessForcedOrCurrentHashMatches()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] original = "alpha\r\n"u8.ToArray();
        byte[] edited = "beta\r\n"u8.ToArray();
        string path = Write("guard.txt", original);
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("guard", [Alias("guard.txt")], null, false, cancellationToken));
        File.WriteAllBytes(path, edited);
        string live = Sha(edited);
        string stale = Sha(original);

        OperationResult<ConfigSnapshotRestoreResult> conflict = await manager.RestoreAsync(
            "guard",
            [Alias("guard.txt")],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Alias("guard.txt")] = stale },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken);
        AssertConflict(conflict, "guard.txt");
        Assert.Equal(edited, File.ReadAllBytes(path));

        ConfigSnapshotRestoreResult matched = Ok(await manager.RestoreAsync(
            "guard",
            [Alias("guard.txt")],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Alias("guard.txt")] = live },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken));
        AssertVerified(matched, "guard.txt", "restored");
        Assert.Equal(original, File.ReadAllBytes(path));

        File.WriteAllBytes(path, edited);
        ConfigSnapshotRestoreResult forced = Ok(await manager.RestoreAsync(
            "guard",
            [Alias("guard.txt")],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Alias("guard.txt")] = stale },
            force: true,
            restorePermissions: false,
            verify: true,
            cancellationToken));
        AssertVerified(forced, "guard.txt", "restored");
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Restore_ReappliesCapturedSddl()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        const string originalSddl = "D:P(A;;FA;;;SY)";
        byte[] original = "perms\r\n"u8.ToArray();
        string path = Write("perms.txt", original);
        _acl.Set("perms.txt", originalSddl);
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("perms", [Alias("perms.txt")], null, false, cancellationToken));
        File.WriteAllBytes(path, "edited\r\n"u8.ToArray());
        _acl.Set("perms.txt", "D:P(A;;FA;;;BA)");

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "perms",
            [Alias("perms.txt")],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: true,
            verify: true,
            cancellationToken));

        ConfigSnapshotRestoreItem item = AssertVerified(restored, "perms.txt", "restored");
        Assert.True(item.PermissionsRestored);
        Assert.Contains(originalSddl, _acl.Applied);
        Assert.Equal(originalSddl, _acl.ReadSddl(path));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task PurgeExpired_RemovesSnapshotsPastTheProviderClock()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        _clock.UtcNow = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        Write("ttl.txt", "keep\r\n"u8.ToArray());
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("short", [Alias("ttl.txt")], ttlMinutes: 1, overwrite: false, cancellationToken));
        Assert.Single(Ok(manager.List()));

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, manager.PurgeExpired());
        Assert.Empty(Ok(manager.List()));
    }

    [Fact]
    public async Task Create_RejectsTraversalNamesPathsOutsideRootsAndReadOnlyRoots()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Write("inside.txt", "inside\r\n"u8.ToArray());
        string scratch = Directory.CreateTempSubdirectory("vestigo-snapshot-traversal-").FullName;
        string store = Path.Combine(scratch, "store");
        Directory.CreateDirectory(store);
        try
        {
            ConfigSnapshotManager manager = Manager(store: store);

            OperationResult<ConfigSnapshotSummary> traversal = await manager.CreateAsync(
                "../bad",
                [Alias("inside.txt")],
                null,
                false,
                cancellationToken);
            Assert.False(traversal.Success);
            Assert.False(Directory.Exists(Path.Combine(scratch, "bad")));
        }
        finally
        {
            Delete(scratch);
        }

        ConfigSnapshotManager shared = Manager();

        string outside = Path.Combine(_outside, "secret.txt");
        File.WriteAllBytes(outside, "secret\r\n"u8.ToArray());
        OperationResult<ConfigSnapshotSummary> escaped = await shared.CreateAsync(
            "escaped",
            [outside],
            null,
            false,
            cancellationToken);
        Assert.False(escaped.Success);
        Assert.Equal("outside_root", escaped.ErrorCode);

        VestigoOptions readOnly = Options(RootAccess.Read);
        OperationResult<ConfigSnapshotSummary> denied = await Manager(readOnly).CreateAsync(
            "readonly",
            [Alias("inside.txt")],
            null,
            false,
            cancellationToken);
        Assert.False(denied.Success);
        Assert.Equal("access_denied", denied.ErrorCode);
    }

    [Fact]
    public async Task Create_EnforcesSnapshotByteAndCountCaps()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        options.ConfigSnapshots.MaxSnapshotBytes = 1024;
        options.ConfigSnapshots.MaxSnapshots = 1;
        Write("big.bin", new byte[1025]);
        Write("small.bin", "ok\r\n"u8.ToArray());
        ConfigSnapshotManager manager = Manager(options);

        OperationResult<ConfigSnapshotSummary> tooLarge = await manager.CreateAsync(
            "too-large",
            [Alias("big.bin")],
            null,
            false,
            cancellationToken);
        Assert.False(tooLarge.Success);

        Ok(await manager.CreateAsync("one", [Alias("small.bin")], null, false, cancellationToken));
        OperationResult<ConfigSnapshotSummary> second = await manager.CreateAsync(
            "two",
            [Alias("small.bin")],
            null,
            false,
            cancellationToken);
        Assert.False(second.Success);
        Assert.Single(Ok(manager.List()));
    }

    [Fact]
    public async Task Create_RejectsSymlinkWhenTestable()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string target = Write("real.txt", "real\r\n"u8.ToArray());
        string link = Path.Combine(_root, "link.txt");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic link creation is not available on this machine.");
        }

        ConfigSnapshotManager manager = Manager();
        OperationResult<ConfigSnapshotSummary> result = await manager.CreateAsync(
            "linked",
            [Alias("link.txt")],
            null,
            false,
            cancellationToken);
        Assert.False(result.Success);
        Assert.Empty(Ok(manager.List()));
    }

    [Fact]
    public void Validate_RejectsOutOfRangeSnapshotLimits()
    {
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { MaxSnapshots = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { MaxSnapshots = 513 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { MaxFilesPerSnapshot = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { MaxFilesPerSnapshot = 513 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { MaxSnapshotBytes = 1023 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { MaxSnapshotBytes = (1024L * 1024 * 1024) + 1 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { DefaultTtl = TimeSpan.FromSeconds(59) }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { DefaultTtl = TimeSpan.FromDays(8) }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions
        {
            DefaultTtl = TimeSpan.FromDays(2),
            MaxTtl = TimeSpan.FromDays(1)
        }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ConfigSnapshotsOptions { MaxTtl = TimeSpan.FromDays(31) }.Validate());

        new ConfigSnapshotsOptions
        {
            MaxSnapshots = 1,
            MaxFilesPerSnapshot = 1,
            MaxSnapshotBytes = 1024,
            DefaultTtl = TimeSpan.FromMinutes(1),
            MaxTtl = TimeSpan.FromMinutes(1)
        }.Validate();
        new ConfigSnapshotsOptions().Validate();

        VestigoOptions host = new() { ConfigSnapshots = { MaxSnapshots = 0 } };
        Assert.Throws<InvalidOperationException>(host.Validate);
    }

    [Fact]
    public void PrivilegedWarning_NamesConfigSnapshotsWhenEnabledWithoutTokens()
    {
        Assert.Null(ModuleRegistry.GetPrivilegedModuleWarning(new VestigoOptions()));

        VestigoOptions enabled = new()
        {
            Modules = new Dictionary<string, ModuleSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["ConfigSnapshots"] = new() { Enabled = true }
            }
        };
        string? warning = ModuleRegistry.GetPrivilegedModuleWarning(enabled);
        Assert.NotNull(warning);
        Assert.Contains("ConfigSnapshots (file snapshot and rollback inside Write roots)", warning);
        Assert.DoesNotContain("lab-token", warning);

        enabled.ApiTokens = ["lab-token"];
        Assert.Null(ModuleRegistry.GetPrivilegedModuleWarning(enabled));
    }

    [Fact]
    public async Task Recovery_RestoresInterruptedReplacingBackup()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] original = "previous\r\n"u8.ToArray();
        string path = Write("keep.txt", original);
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("keep", [Alias("keep.txt")], null, false, cancellationToken));

        string snapshot = Path.Combine(_store, "keep");
        string backup = Path.Combine(_store, ".replacing-keep-" + Guid.NewGuid().ToString("N"));
        Directory.Move(snapshot, backup);
        Assert.False(Directory.Exists(snapshot));

        ConfigSnapshotManager recovered = Manager();
        ConfigSnapshotSummary listed = Assert.Single(Ok(recovered.List()));
        Assert.Equal("keep", listed.Name);
        Assert.True(Directory.Exists(snapshot));
        Assert.False(Directory.Exists(backup));

        File.WriteAllBytes(path, "changed\r\n"u8.ToArray());
        ConfigSnapshotRestoreResult restored = Ok(await recovered.RestoreAsync(
            "keep",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken));
        AssertVerified(restored, "keep.txt", "restored");
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Diff_DeniesLiveReadWhenCapturedRootIsRemoved()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Write("secret.txt", "secret\r\n"u8.ToArray());
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("rooted", [Alias("secret.txt")], null, false, cancellationToken));

        ConfigSnapshotManager narrowed = Manager(new VestigoOptions());
        OperationResult<ConfigSnapshotDiffResult> diff = await narrowed.DiffAsync("rooted", cancellationToken);
        Assert.False(diff.Success);
        Assert.Equal("path_not_allowed", diff.ErrorCode);
    }

    [Fact]
    public async Task Restore_AbsentEntry_IsNotVerifiedWhenDirectoryOccupiesThePath()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string path = Path.Combine(_root, "missing.txt");
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("absent-dir", [Alias("missing.txt")], null, false, cancellationToken));
        Directory.CreateDirectory(path);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "absent-dir",
            [Alias("missing.txt")],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "missing.txt");
        Assert.False(item.Verified);
        Assert.Contains("existence", item.Differences);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public async Task UnknownManifestVersion_IsNotExpiredAndLoadFailsClosed()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        _clock.UtcNow = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        Write("future.txt", "future\r\n"u8.ToArray());
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("future", [Alias("future.txt")], ttlMinutes: 1, overwrite: false, cancellationToken));

        string manifestPath = Path.Combine(_store, "future", "manifest.json");
        JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
        ConfigSnapshotManifest manifest = JsonSerializer.Deserialize<ConfigSnapshotManifest>(File.ReadAllText(manifestPath), json)!;
        manifest = manifest with
        {
            SnapshotVersion = 999,
            ExpiresUtc = _clock.UtcNow.AddMinutes(-5)
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, json) + "\n");

        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, manager.PurgeExpired());
        Assert.True(Directory.Exists(Path.Combine(_store, "future")));
        Assert.Empty(Ok(manager.List()));

        OperationResult<ConfigSnapshotDiffResult> diff = await manager.DiffAsync("future", cancellationToken);
        Assert.False(diff.Success);
        Assert.Equal("unsupported_version", diff.ErrorCode);
    }

    [Fact]
    public async Task Restore_RejectsExplicitEmptyPathSelection()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] edited = "changed\r\n"u8.ToArray();
        string path = Write("keep.txt", "original\r\n"u8.ToArray());
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("selection", [Alias("keep.txt")], null, false, cancellationToken));
        File.WriteAllBytes(path, edited);

        OperationResult<ConfigSnapshotRestoreResult> rejected = await manager.RestoreAsync(
            "selection",
            [],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken);
        Assert.False(rejected.Success);
        Assert.Equal("invalid_request", rejected.ErrorCode);
        Assert.Equal(edited, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Delete_RemovesLeftoverReplacingBackupSoListDoesNotResurrect()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Write("keep.txt", "keep\r\n"u8.ToArray());
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("keep", [Alias("keep.txt")], null, false, cancellationToken));
        string published = Path.Combine(_store, "keep");
        string backup = Path.Combine(_store, ".replacing-keep-" + Guid.NewGuid().ToString("N"));
        CopyTree(published, backup);

        ConfigSnapshotSummary deleted = Ok(manager.Delete("keep"));
        Assert.Equal("keep", deleted.Name);
        Assert.False(Directory.Exists(published));
        Assert.False(Directory.Exists(backup));
        Assert.Empty(Ok(manager.List()));
    }

    [Fact]
    public async Task Recovery_PublishesNewestInterruptedGeneration()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        _clock.UtcNow = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        string path = Write("gen.txt", "generation-a\r\n"u8.ToArray());
        ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync("gen", [Alias("gen.txt")], null, false, cancellationToken));
        string published = Path.Combine(_store, "gen");
        string olderCopy = Path.Combine(_store, "older-copy");
        CopyTree(published, olderCopy);

        _clock.Advance(TimeSpan.FromMinutes(5));
        File.WriteAllBytes(path, "generation-b\r\n"u8.ToArray());
        Ok(await manager.CreateAsync("gen", [Alias("gen.txt")], null, true, cancellationToken));
        string newerBackup = Path.Combine(_store, ".replacing-gen-" + Guid.NewGuid().ToString("N"));
        string olderBackup = Path.Combine(_store, ".replacing-gen-" + Guid.NewGuid().ToString("N"));
        Directory.Move(published, newerBackup);
        CopyTree(olderCopy, olderBackup);
        Directory.Delete(olderCopy, recursive: true);

        ConfigSnapshotSummary listed = Assert.Single(Ok(Manager().List()));
        Assert.Equal("gen", listed.Name);
        Assert.True(listed.CreatedUtc > _clock.UtcNow.AddMinutes(-5));
        string blob = Path.Combine(published, Entry(listed, "gen.txt").BlobName!);
        Assert.Equal("generation-b\r\n"u8.ToArray(), File.ReadAllBytes(blob));
        Assert.False(Directory.Exists(olderBackup));
        Assert.False(Directory.Exists(newerBackup));
    }

    [Fact]
    public async Task Create_OverwriteOfExpiredSnapshotRespectsMaxSnapshots()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        _clock.UtcNow = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        options.ConfigSnapshots.MaxSnapshots = 1;
        Write("old.txt", "old\r\n"u8.ToArray());
        Write("live.txt", "live\r\n"u8.ToArray());
        ConfigSnapshotManager manager = Manager(options);
        Ok(await manager.CreateAsync("old", [Alias("old.txt")], ttlMinutes: 1, overwrite: false, cancellationToken));
        _clock.Advance(TimeSpan.FromMinutes(2));
        string expired = Path.Combine(_store, "old");
        try
        {
            HoldSnapshotDirectory(expired);
            Ok(await manager.CreateAsync("live", [Alias("live.txt")], null, false, cancellationToken));
            Ok(await manager.CreateAsync("live", [Alias("live.txt")], null, true, cancellationToken));

            OperationResult<ConfigSnapshotSummary> overwritten = await manager.CreateAsync(
                "old",
                [Alias("old.txt")],
                null,
                true,
                cancellationToken);
            Assert.False(overwritten.Success);
            Assert.Equal("too_many_snapshots", overwritten.ErrorCode);
            Assert.Equal("live", Assert.Single(Ok(manager.List())).Name);
            Assert.True(Directory.Exists(expired));
        }
        finally
        {
            ReleaseSnapshotDirectory(expired);
        }
    }

    [Fact]
    public async Task Restore_RestoresAndVerifiesLastWriteUtc()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] bytes = "timed\r\n"u8.ToArray();
        string path = Write("timed.txt", bytes);
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 3, 1, 8, 30, 0, DateTimeKind.Utc));
        ConfigSnapshotManager manager = Manager();
        ConfigSnapshotSummary created = Ok(await manager.CreateAsync(
            "timed",
            [Alias("timed.txt")],
            null,
            false,
            cancellationToken));
        DateTimeOffset captured = Assert.NotNull(Entry(created, "timed.txt").LastWriteUtc);

        File.SetLastWriteTimeUtc(path, captured.UtcDateTime.AddHours(5));
        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "timed",
            [Alias("timed.txt")],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [Alias("timed.txt")] = Sha(bytes)
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken));
        AssertVerified(restored, "timed.txt", "restored");
        Assert.Equal(bytes, File.ReadAllBytes(path));
        DateTime actual = File.GetLastWriteTimeUtc(path);
        Assert.True(
            (actual - captured.UtcDateTime).Duration() <= TimeSpan.FromSeconds(2),
            $"Expected last-write {captured.UtcDateTime:O} but found {actual:O}.");
    }

    [Fact]
    public async Task Dispose_UnblocksQueuedCallersAndRejectsNewWork()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        ConfigSnapshotManager manager = Manager();
        SemaphoreSlim gate = (SemaphoreSlim)typeof(ConfigSnapshotManager)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        Assert.True(gate.Wait(0, cancellationToken));
        try
        {
            Task queued = Task.Run(() => manager.List(), cancellationToken);
            Task queuedAsync = Task.Run(() => manager.PurgeExpiredAsync(cancellationToken), cancellationToken);
            await Task.Delay(100, cancellationToken);
            manager.Dispose();

            await Task.WhenAny(
                Task.WhenAll(queued, queuedAsync),
                Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
            if (!queued.IsCompleted || !queuedAsync.IsCompleted)
            {
                Assert.Fail("Dispose left a queued snapshot caller blocked.");
            }

            await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => queuedAsync);
            Assert.Throws<ObjectDisposedException>(() => manager.List());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.PurgeExpiredAsync(cancellationToken));
        }
        finally
        {
            try
            {
                gate.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    [Fact]
    public async Task CleanupLoop_LogsSpoolAccessFailureAndKeepsRunning()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string blocked = Directory.CreateTempSubdirectory("vestigo-snapshot-blocked-").FullName;
        WarningLogger logger = new();
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        ConfigSnapshotManager manager = new(
            options,
            new RootPolicy(options),
            new FileDeployer(new FakeRebootScheduler()),
            _acl,
            blocked,
            _clock,
            logger);
        DenyDirectoryListing(blocked);
        try
        {
            Exception? fault = Record.Exception(() => manager.PurgeExpired());
            if (fault is null)
            {
                Assert.Skip("This process cannot force a snapshot cleanup I/O fault.");
            }

            Assert.True(fault is IOException or UnauthorizedAccessException, fault.ToString());

            await manager.StartAsync(cancellationToken);
            Assert.NotNull(manager.ExecuteTask);
            TimeSpan budget = TimeSpan.FromSeconds(5);
            using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(budget);
            while (!logger.Saw("cleanup failed"))
            {
                if (manager.ExecuteTask!.IsCompleted)
                {
                    break;
                }

                try
                {
                    await Task.Delay(25, wait.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }

            Assert.False(manager.ExecuteTask!.IsFaulted, manager.ExecuteTask.Exception?.ToString());
            Assert.True(logger.Saw("cleanup failed"));

            await manager.StopAsync(cancellationToken);
            Assert.True(manager.ExecuteTask.IsCompletedSuccessfully);
        }
        finally
        {
            AllowDirectoryListing(blocked);
            manager.Dispose();
            Delete(blocked);
        }
    }

    [Fact]
    public async Task PurgeExpired_RetainsExpiredSuccessorWhileReplacingBackupCannotBeRemoved()
    {
        string file = Write("app.json", "v1"u8.ToArray());
        bool blockReplacingDelete = true;
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        using ConfigSnapshotManager manager = new(
            options,
            new RootPolicy(options),
            new FileDeployer(new FakeRebootScheduler()),
            _acl,
            _store,
            _clock)
        {
            DeleteTreeOverride = path =>
            {
                if (blockReplacingDelete &&
                    Path.GetFileName(path).StartsWith(".replacing-", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                Directory.Delete(path, recursive: true);
                return !Directory.Exists(path);
            }
        };

        ConfigSnapshotSummary first = Ok(await manager.CreateAsync(
            "cfg",
            [Alias("app.json")],
            ttlMinutes: 120,
            overwrite: false,
            cancellationToken: TestContext.Current.CancellationToken));
        string v1Sha = Entry(first, "app.json").Sha256;

        _clock.Advance(TimeSpan.FromMinutes(10));
        Write("app.json", "v2"u8.ToArray());
        ConfigSnapshotSummary second = Ok(await manager.CreateAsync(
            "cfg",
            [Alias("app.json")],
            ttlMinutes: 5,
            overwrite: true,
            cancellationToken: TestContext.Current.CancellationToken));
        string v2Sha = Entry(second, "app.json").Sha256;
        Assert.NotEqual(v1Sha, v2Sha);

        string[] replacingBackups = Directory.GetDirectories(_store, ".replacing-cfg-*");
        Assert.Single(replacingBackups);

        // Advance past the successor's 5-minute TTL while the predecessor backup still has time remaining.
        _clock.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(0, manager.PurgeExpired());
        Assert.True(Directory.Exists(Path.Combine(_store, "cfg")));
        Assert.Single(Directory.GetDirectories(_store, ".replacing-cfg-*"));

        // Neither List nor Diff may resurrect the retired v1 predecessor.
        IReadOnlyList<ConfigSnapshotSummary> listed = Ok(manager.List());
        Assert.Empty(listed);
        OperationResult<ConfigSnapshotDiffResult> diffed = await manager.DiffAsync(
            "cfg",
            TestContext.Current.CancellationToken);
        Assert.False(diffed.Success);
        Assert.Equal("expired", diffed.ErrorCode);

        // Once backup deletion succeeds, expiry retires both backup and expired successor cleanly.
        blockReplacingDelete = false;
        Assert.Equal(1, manager.PurgeExpired());
        Assert.False(Directory.Exists(Path.Combine(_store, "cfg")));
        Assert.Empty(Directory.GetDirectories(_store, ".replacing-cfg-*"));
        Assert.Empty(Ok(manager.List()));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task PurgeExpired_RetiresBackupsWhoseNamesDifferByATrailingPeriod()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows removes trailing periods from directory names.");
        }

        Write("app.json", "v1"u8.ToArray());
        bool blockDottedBackup = true;
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        using ConfigSnapshotManager manager = new(
            options,
            new RootPolicy(options),
            new FileDeployer(new FakeRebootScheduler()),
            _acl,
            _store,
            _clock)
        {
            DeleteTreeOverride = path =>
            {
                // A successful replace deletes its backup. Hold the cfg. backup so the next
                // cfg replace has to retire it by name.
                if (blockDottedBackup &&
                    Path.GetFileName(path).StartsWith(".replacing-cfg.-", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                Directory.Delete(path, recursive: true);
                return !Directory.Exists(path);
            }
        };

        Ok(await manager.CreateAsync(
            "cfg",
            [Alias("app.json")],
            ttlMinutes: 120,
            overwrite: false,
            cancellationToken: TestContext.Current.CancellationToken));

        _clock.Advance(TimeSpan.FromMinutes(10));
        Write("app.json", "v2"u8.ToArray());
        Ok(await manager.CreateAsync(
            "cfg.",
            [Alias("app.json")],
            ttlMinutes: 120,
            overwrite: true,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(DottedReplacingBackups(_store));

        blockDottedBackup = false;
        _clock.Advance(TimeSpan.FromMinutes(10));
        Write("app.json", "v3"u8.ToArray());
        Ok(await manager.CreateAsync(
            "cfg",
            [Alias("app.json")],
            ttlMinutes: 5,
            overwrite: true,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(DottedReplacingBackups(_store));

        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, manager.PurgeExpired());
        Assert.Empty(Directory.GetDirectories(_store, ".replacing-*"));
        Assert.Empty(Ok(manager.List()));
    }

    private static void SkipIfLinuxRenameIsNotDenied(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string probe = Path.Combine(directory, ".vestigo-rename-probe");
        string moved = probe + ".moved";
        File.WriteAllBytes(probe, "probe"u8.ToArray());
        UnixFileMode mode = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        bool denied;
        try
        {
            try
            {
                File.Move(probe, moved);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            denied = File.Exists(probe) && !File.Exists(moved);
        }
        finally
        {
            File.SetUnixFileMode(directory, mode);
            if (File.Exists(moved))
            {
                File.Delete(moved);
            }

            if (File.Exists(probe))
            {
                File.Delete(probe);
            }
        }

        if (!denied)
        {
            Assert.Skip("This process can rename a file in a directory without write permission.");
        }
    }

    private static string[] DottedReplacingBackups(string store) =>
        Directory.GetDirectories(store, ".replacing-*")
            .Where(path => Path.GetFileName(path).StartsWith(".replacing-cfg.-", StringComparison.OrdinalIgnoreCase))
            .ToArray();

    [Fact]
    public async Task Restore_WithRestorePermissions_AppliesSddlToProtectedStageBeforeCommit()
    {
        string file = Write("secret.txt", "top-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        _acl.Set("secret.txt", capturedSddl);

        using ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync(
            "sec",
            [Alias("secret.txt")],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken: TestContext.Current.CancellationToken));

        File.Delete(file);
        bool targetExistedWhenProbeSddlApplied = true;
        bool capturedAppliedToPopulatedStage = false;
        _acl.OnTryApplySddl = (path, _) =>
        {
            string name = Path.GetFileName(path);
            if (name.StartsWith(".vestigo-acl-probe-", StringComparison.OrdinalIgnoreCase))
            {
                targetExistedWhenProbeSddlApplied = File.Exists(file);
            }

            if (name.StartsWith(".vestigo-upload-", StringComparison.OrdinalIgnoreCase))
            {
                capturedAppliedToPopulatedStage = true;
            }
        };

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: true,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = AssertVerified(restored, "secret.txt", "restored");
        Assert.True(item.PermissionsRestored);
        Assert.False(targetExistedWhenProbeSddlApplied);
        Assert.False(capturedAppliedToPopulatedStage);
        Assert.Contains(
            _acl.ProtectedStagesCreated,
            path => Path.GetFileName(path).StartsWith(".vestigo-upload-", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            _acl.AppliedPaths,
            path => Path.GetFileName(path).StartsWith(".vestigo-acl-probe-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("top-secret", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_FailsClosedBeforeCommitWhenStagedSddlFails()
    {
        string file = Write("secret.txt", "top-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        _acl.Set("secret.txt", capturedSddl);

        using ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync(
            "sec-fail",
            [Alias("secret.txt")],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken: TestContext.Current.CancellationToken));

        File.Delete(file);
        _acl.FailApplyError = "Simulated DACL failure.";

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-fail",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: true,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("Simulated DACL failure.", item.Error);
        Assert.False(File.Exists(file));
        Assert.Empty(Directory.GetFiles(_root, ".vestigo-upload-*"));
        Assert.Empty(Directory.GetFiles(_root, ".vestigo-acl-probe-*"));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_RestrictsExistingTargetBeforeReplaceWhenAclDiffers()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        _acl.Set("secret.txt", capturedSddl);

        using ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync(
            "sec-replace",
            [Alias("secret.txt")],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken: TestContext.Current.CancellationToken));

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", "O:SYG:SYD:(A;;FA;;;WD)");

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-replace",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: true,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = AssertVerified(restored, "secret.txt", "restored");
        Assert.True(item.PermissionsRestored);
        Assert.Contains(file, _acl.PrivateProtectedPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("original-secret", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Equal(capturedSddl, _acl.ReadSddl(file));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_FailsBeforeReplaceWhenLiveRestrictionFails()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync(
            "sec-restrict-fail",
            [Alias("secret.txt")],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken: TestContext.Current.CancellationToken));

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", widenedSddl);
        _acl.FailLivePrivateProtection = true;

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-restrict-fail",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: true,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("could not be restricted", item.Error);
        Assert.Equal("modified-secret", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Equal(widenedSddl, _acl.ReadSddl(file));
        Assert.Empty(Directory.GetFiles(_root, ".vestigo-upload-*"));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_RestoresObservedAclWhenReplacementFails()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using ConfigSnapshotManager manager = Manager();
        Ok(await manager.CreateAsync(
            "sec-restrict-rollback",
            [Alias("secret.txt")],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken: TestContext.Current.CancellationToken));

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", widenedSddl);

        // Replace throws, and the target cannot be renamed aside, so deployment fails after the
        // live ACL was narrowed. Linux does not honor FileShare.None as a rename lock.
        string directory = Path.GetDirectoryName(file)!;
        SkipIfLinuxRenameIsNotDenied(directory);
        UnixFileMode directoryMode = OperatingSystem.IsWindows()
            ? UnixFileMode.None
            : File.GetUnixFileMode(directory);
        FileStream? hold = null;
        _acl.OnPrivateProtection = path =>
        {
            if (!string.Equals(Path.GetFileName(path), "secret.txt", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                hold ??= new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return;
            }

            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        };

        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            ReplaceFile = (_, _) => throw new IOException("The process cannot access the file.")
        };
        using ConfigSnapshotManager failing = new(
            options,
            new RootPolicy(options),
            deployer,
            _acl,
            _store,
            _clock);

        try
        {
            ConfigSnapshotRestoreResult restored = Ok(await failing.RestoreAsync(
                "sec-restrict-rollback",
                paths: null,
                expectedCurrentHashes: null,
                force: false,
                verify: true,
                restorePermissions: true,
                cancellationToken: TestContext.Current.CancellationToken));

            ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
            Assert.Equal("failed", item.Status);
            Assert.Contains("locked", item.Error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("could not be restored", item.Error);
            Assert.Equal(widenedSddl, _acl.ReadSddl(file));
            Assert.Contains(widenedSddl, _acl.Applied);
        }
        finally
        {
            hold?.Dispose();
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(directory, directoryMode);
            }
        }

        Assert.Equal("modified-secret", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_RollsBackAclReadImmediatelyBeforeRestriction()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string initialSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        const string replacedSddl = "O:SYG:SYD:(A;;FA;;;BA)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-acl-version",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", initialSddl);
        _acl.OnTryApplySddl = (path, _) =>
        {
            if (Path.GetFileName(path).StartsWith(".vestigo-acl-probe-", StringComparison.OrdinalIgnoreCase))
            {
                _acl.Set("secret.txt", replacedSddl);
            }
        };

        string directory = Path.GetDirectoryName(file)!;
        SkipIfLinuxRenameIsNotDenied(directory);
        UnixFileMode directoryMode = OperatingSystem.IsWindows()
            ? UnixFileMode.None
            : File.GetUnixFileMode(directory);
        FileStream? hold = null;
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            ReplaceFile = (_, _) => throw new IOException("The process cannot access the file.")
        };
        using ConfigSnapshotManager manager = new(
            options,
            new RootPolicy(options),
            deployer,
            _acl,
            _store,
            _clock);
        _acl.OnPrivateProtection = path =>
        {
            if (!string.Equals(Path.GetFileName(path), "secret.txt", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                hold ??= new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return;
            }

            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        };

        try
        {
            ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
                "sec-acl-version",
                paths: null,
                expectedCurrentHashes: null,
                force: false,
                verify: false,
                restorePermissions: true,
                cancellationToken: TestContext.Current.CancellationToken));

            ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
            Assert.Equal("failed", item.Status);
            Assert.Equal(replacedSddl, _acl.ReadSddl(file));
            Assert.DoesNotContain(initialSddl, _acl.Applied);
        }
        finally
        {
            hold?.Dispose();
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(directory, directoryMode);
            }
        }
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_DoesNotWidenAclWhenPartialReplacePublishesSnapshot()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-partial-publish",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", widenedSddl);

        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            ReplaceFile = (source, target) =>
            {
                File.Delete(target);
                throw new IOException("Replace removed the target.");
            }
        };
        using ConfigSnapshotManager manager = new(
            options,
            new RootPolicy(options),
            deployer,
            _acl,
            _store,
            _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-partial-publish",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("snapshot bytes are in place", item.Error);
        Assert.Contains("previous widened permissions were not restored", item.Error);
        Assert.DoesNotContain("could not be restored", item.Error);
        Assert.Equal("original-secret", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Equal(capturedSddl, _acl.ReadSddl(file));
        Assert.DoesNotContain(widenedSddl, _acl.Applied);
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_AppliesCapturedAclWhenMatchingLiveFileIsReplacedByPrivateStage()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-matching-publish",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", capturedSddl);

        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            ReplaceFile = (_, target) =>
            {
                File.Delete(target);
                throw new IOException("Replace removed the target.");
            }
        };
        using ConfigSnapshotManager manager = new(
            options,
            new RootPolicy(options),
            deployer,
            _acl,
            _store,
            _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-matching-publish",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("snapshot bytes are in place", item.Error);
        Assert.Contains("captured permissions", item.Error);
        Assert.Equal("original-secret", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Equal(capturedSddl, _acl.ReadSddl(file));
        Assert.Contains(
            _acl.AppliedPaths.Zip(_acl.Applied),
            pair => pair.First.EndsWith("secret.txt", StringComparison.OrdinalIgnoreCase)
                && string.Equals(pair.Second, capturedSddl, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_KeepsObservedAclWhenSameFileChangesInPlace()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-inplace",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", widenedSddl);

        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            ReplaceFile = (_, target) =>
            {
                File.WriteAllBytes(target, "inplace-secret"u8.ToArray());
                File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(2));
                throw new IOException("Replace edited the file in place.");
            }
        };
        using ConfigSnapshotManager manager = new(
            options,
            new RootPolicy(options),
            deployer,
            _acl,
            _store,
            _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-inplace",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.DoesNotContain("no longer the one at that path", item.Error);
        Assert.DoesNotContain("could not be restored", item.Error);
        Assert.Equal(widenedSddl, _acl.ReadSddl(file));
        Assert.Equal("inplace-secret", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_DoesNotApplyObservedAclToADifferentFile()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-other-file",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", widenedSddl);

        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            ReplaceFile = (_, target) =>
            {
                // Create the replacement while the original still exists so it gets its own inode.
                // Deleting first can reuse the original inode on Linux.
                string other = target + ".other";
                File.WriteAllBytes(other, "someone-elses-file"u8.ToArray());
                File.Delete(target);
                File.Move(other, target);
                throw new IOException("Another writer replaced the file.");
            }
        };
        using ConfigSnapshotManager manager = new(
            options,
            new RootPolicy(options),
            deployer,
            _acl,
            _store,
            _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-other-file",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("no longer the one at that path", item.Error);
        Assert.DoesNotContain(widenedSddl, _acl.Applied);
        Assert.NotEqual(widenedSddl, _acl.ReadSddl(file));
        Assert.Equal("someone-elses-file", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void FileInstanceIdentity_SameFileSurvivesRewrite_NewFileDoesNot()
    {
        string file = Write("identity.txt", "one"u8.ToArray());
        Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity first));
        using (FileStream held = new(file, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            Assert.True(FileInstanceIdentity.TryRead(held.SafeFileHandle, out FileInstanceIdentity fromHandle));
            Assert.Equal(first, fromHandle);
        }

        File.WriteAllBytes(file, "one-rewritten-longer"u8.ToArray());
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(1));
        Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity second));
        Assert.Equal(first, second);
        string other = Write("identity-other.txt", "two"u8.ToArray());
        Assert.True(FileInstanceIdentity.TryRead(other, out FileInstanceIdentity third));
        Assert.NotEqual(first, third);
        File.Delete(file);
        File.Move(other, file);
        Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity moved));
        Assert.Equal(third, moved);
        Assert.NotEqual(first, moved);
        Assert.True(FileInstanceIdentity.TryGetLinkCount(file, out int links));
        Assert.Equal(1, links);
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_DoesNotRestrictAHardLink()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This hard-link check uses the Linux link call.");
        }

        string file = Write("secret.txt", "original-secret"u8.ToArray());
        string link = Path.Combine(_root, "secret-link.txt");
        if (LinuxHardLink.Link(file, link) != 0)
        {
            Assert.Skip("This process cannot create a hard link.");
        }

        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-link",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        Write("secret.txt", "modified-secret"u8.ToArray());
        _acl.Set("secret.txt", widenedSddl);

        ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
            "sec-link",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("another name", item.Error);
        Assert.Equal(widenedSddl, _acl.ReadSddl(file));
        Assert.DoesNotContain("D:P(A;;FA;;;SY)(A;;FA;;;BA)", _acl.Applied);
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_DoesNotChangeAclOfHardLinkWhenBytesMatch()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This hard-link check uses the Linux link call.");
        }

        string file = Write("secret.txt", "original-secret"u8.ToArray());
        string link = Path.Combine(_root, "secret-link.txt");
        if (LinuxHardLink.Link(file, link) != 0)
        {
            Assert.Skip("This process cannot create a hard link.");
        }

        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-link-meta",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        _acl.Set("secret.txt", widenedSddl);

        ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
            "sec-link-meta",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("another name", item.Error);
        Assert.Equal("original-secret", File.ReadAllText(file));
        Assert.Equal(widenedSddl, _acl.ReadSddl(file));
    }

    [Fact]
    public async Task Restore_WhenCapturedAclCannotBeApplied_LeavesMatchingBytesUnchanged()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-meta-fail",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        _acl.Set("secret.txt", widenedSddl);
        _acl.FailApplyError = "Simulated DACL failure.";

        ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
            "sec-meta-fail",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("restored", item.Status);
        Assert.False(item.PermissionsRestored);
        Assert.Contains("Simulated DACL failure", item.Error);
        Assert.Equal(widenedSddl, _acl.ReadSddl(file));
        Assert.DoesNotContain("D:P(A;;FA;;;SY)(A;;FA;;;BA)", _acl.Applied);
    }

    [Fact]
    public async Task Restore_WithExpectedAbsent_LeavesAFileCreatedDuringTheProbe()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        _acl.Set("secret.txt", "O:SYG:SYD:P(A;;FA;;;SY)");

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-absent",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        File.Delete(file);
        const string intruderSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.OnTryApplySddl = (path, _) =>
        {
            if (Path.GetFileName(path).StartsWith(".vestigo-acl-probe-", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllBytes(file, "intruder"u8.ToArray());
                _acl.Set("secret.txt", intruderSddl);
            }
        };

        ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
            "sec-absent",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [Alias("secret.txt")] = ConfigSnapshotManager.AbsentToken
            },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("conflict", item.Status);
        Assert.Equal("intruder", File.ReadAllText(file));
        Assert.Equal(intruderSddl, _acl.ReadSddl(file));
        Assert.DoesNotContain("D:P(A;;FA;;;SY)(A;;FA;;;BA)", _acl.Applied);
    }

    [Fact]
    public async Task Restore_WithPaddedAbsentToken_LeavesAFileCreatedDuringTheProbe()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        _acl.Set("secret.txt", "O:SYG:SYD:P(A;;FA;;;SY)");

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-absent-padded",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        File.Delete(file);
        _acl.OnTryApplySddl = (path, _) =>
        {
            if (Path.GetFileName(path).StartsWith(".vestigo-acl-probe-", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllBytes(file, "intruder"u8.ToArray());
            }
        };

        ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
            "sec-absent-padded",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [Alias("secret.txt")] = " " + ConfigSnapshotManager.AbsentToken + " "
            },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("conflict", item.Status);
        Assert.Equal("intruder", File.ReadAllText(file));
    }

    [Fact]
    public async Task Restore_RefusesBytesChangedDuringPermissionPreparation()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-recheck",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        byte[] modified = "modified-secret"u8.ToArray();
        File.WriteAllBytes(file, modified);
        _acl.Set("secret.txt", widenedSddl);
        _acl.OnTryApplySddl = (path, _) =>
        {
            if (Path.GetFileName(path).StartsWith(".vestigo-acl-probe-", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllBytes(file, "changed-again"u8.ToArray());
            }
        };

        ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
            "sec-recheck",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string> { [Alias("secret.txt")] = Sha(modified) },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("conflict", item.Status);
        Assert.Equal("changed-again", File.ReadAllText(file));
        Assert.Equal(widenedSddl, _acl.ReadSddl(file));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_RestoresAclWhenConfirmationIsCanceled()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-cancel",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        byte[] modified = "modified-secret"u8.ToArray();
        File.WriteAllBytes(file, modified);
        _acl.Set("secret.txt", widenedSddl);
        using CancellationTokenSource canceled = new();
        _acl.OnPrivateProtection = path =>
        {
            if (string.Equals(Path.GetFileName(path), "secret.txt", StringComparison.OrdinalIgnoreCase))
            {
                canceled.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Manager().RestoreAsync(
            "sec-cancel",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string> { [Alias("secret.txt")] = Sha(modified) },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: canceled.Token));

        Assert.Equal("modified-secret", File.ReadAllText(file));
        Assert.Equal(widenedSddl, _acl.ReadSddl(file));
        Assert.Contains(file, _acl.PrivateProtectedPaths);
    }

    [Fact]
    public async Task Restore_UnconfirmedPublication_DoesNotRestoreReadOnlyOnTheSuccessor()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-unconfirmed",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        File.WriteAllBytes(file, "modified-secret"u8.ToArray());
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        string successor = Write("successor.txt", "successor-bytes"u8.ToArray());

        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            ReplaceFile = (source, destination) =>
            {
                File.Replace(source, destination, null, ignoreMetadataErrors: true);
                File.Delete(destination);
                File.Move(successor, destination);
            }
        };
        using ConfigSnapshotManager manager = new(options, new RootPolicy(options), deployer, _acl, _store, _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-unconfirmed",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: false,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("not the staged file", item.Error);
        Assert.Equal("successor-bytes", File.ReadAllText(file));
        Assert.False(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_LeavesASameContentSuccessorUnchanged()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        const string successorSddl = "O:SYG:SYD:(A;;FA;;;AU)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-successor",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        byte[] modified = "modified-secret"u8.ToArray();
        File.WriteAllBytes(file, modified);
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        string successor = Write("successor.txt", modified);
        _acl.Set("secret.txt", widenedSddl);

        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            BeforeReplaceAttempt = () =>
            {
                File.Delete(file);
                File.Move(successor, file);
                _acl.Set("secret.txt", successorSddl);
            }
        };
        using ConfigSnapshotManager manager = new(options, new RootPolicy(options), deployer, _acl, _store, _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-successor",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string> { [Alias("secret.txt")] = Sha(modified) },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("conflict", item.Status);
        Assert.Contains("changed after its permissions were prepared", item.Error);
        Assert.Equal("modified-secret", File.ReadAllText(file));
        Assert.Equal(successorSddl, _acl.ReadSddl(file));
        Assert.False(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_LeavesAFileThatAppearsAfterPreparation()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string intruderSddl = "O:SYG:SYD:(A;;FA;;;AU)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-late",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        File.Delete(file);
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            BeforeCommit = () =>
            {
                File.WriteAllBytes(file, "intruder"u8.ToArray());
                _acl.Set("secret.txt", intruderSddl);
            }
        };
        using ConfigSnapshotManager manager = new(options, new RootPolicy(options), deployer, _acl, _store, _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-late",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("conflict", item.Status);
        Assert.Contains("appeared after its permissions were prepared", item.Error);
        Assert.Equal("intruder", File.ReadAllText(file));
        Assert.Equal(intruderSddl, _acl.ReadSddl(file));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_RestoresAclWhenStagingFailsAfterRestriction()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-before-replace",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        Write("secret.txt", "modified-secret"u8.ToArray());
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        _acl.Set("secret.txt", widenedSddl);
        try
        {
            VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
            FileDeployer deployer = new(new FakeRebootScheduler())
            {
                BeforeReplaceAttempt = () => throw new IOException("Disk full while preparing the replacement.")
            };
            using ConfigSnapshotManager manager = new(
                options,
                new RootPolicy(options),
                deployer,
                _acl,
                _store,
                _clock);

            ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
                "sec-before-replace",
                paths: null,
                expectedCurrentHashes: null,
                force: false,
                verify: false,
                restorePermissions: true,
                cancellationToken: TestContext.Current.CancellationToken));

            ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
            Assert.Equal("failed", item.Status);
            Assert.Contains("Disk full", item.Error);
            Assert.DoesNotContain("no longer the one at that path", item.Error);
            Assert.DoesNotContain("snapshot bytes are in place", item.Error);
            Assert.Equal(widenedSddl, _acl.ReadSddl(file));
            Assert.Equal("modified-secret", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
            Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            if (File.Exists(file))
            {
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
        }
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_LeavesAFileWhosePermissionsChangedAfterPreparation()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        const string widenedAgainSddl = "O:SYG:SYD:(A;;FA;;;AU)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-acl-race",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        byte[] modified = "modified-secret"u8.ToArray();
        File.WriteAllBytes(file, modified);
        _acl.Set("secret.txt", widenedSddl);

        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            BeforeReplaceAttempt = () => _acl.Set("secret.txt", widenedAgainSddl)
        };
        using ConfigSnapshotManager manager = new(options, new RootPolicy(options), deployer, _acl, _store, _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-acl-race",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string> { [Alias("secret.txt")] = Sha(modified) },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("conflict", item.Status);
        Assert.Contains("permissions changed after they were prepared", item.Error);
        Assert.Contains("no longer the temporary restriction", item.Error);
        Assert.Equal("modified-secret", File.ReadAllText(file));
        Assert.Equal(widenedAgainSddl, _acl.ReadSddl(file));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_RestoresAclWhenRestrictedDescriptorCannotBeRead()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-acl-blank",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        byte[] modified = "modified-secret"u8.ToArray();
        File.WriteAllBytes(file, modified);
        _acl.Set("secret.txt", widenedSddl);
        _acl.ReturnBlankPrivateDescriptor = true;

        ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
            "sec-acl-blank",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string> { [Alias("secret.txt")] = Sha(modified) },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("could not be read after they were restricted", item.Error);
        Assert.Contains("no longer the temporary restriction", item.Error);
        Assert.Equal("modified-secret", File.ReadAllText(file));
        Assert.Equal("D:P(A;;FA;;;SY)(A;;FA;;;BA)", _acl.ReadSddl(file));
        Assert.Contains(file, _acl.PrivateProtectedPaths);
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_LeavesAnAclChangedBeforeRestriction()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        const string tightenedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-before-restrict",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        byte[] modified = "modified-secret"u8.ToArray();
        File.WriteAllBytes(file, modified);
        _acl.Set("secret.txt", widenedSddl);
        _acl.BeforeRestrictCheck = path =>
        {
            if (string.Equals(Path.GetFileName(path), "secret.txt", StringComparison.OrdinalIgnoreCase))
            {
                _acl.Set("secret.txt", tightenedSddl);
            }
        };

        ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
            "sec-before-restrict",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string> { [Alias("secret.txt")] = Sha(modified) },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("could not be restricted", item.Error);
        Assert.Equal("modified-secret", File.ReadAllText(file));
        Assert.Equal(tightenedSddl, _acl.ReadSddl(file));
        Assert.DoesNotContain(_acl.PrivateProtectedPaths, path =>
            string.Equals(Path.GetFileName(path), "secret.txt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_LeavesAnAclTightenedBeforeRollback()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        const string tightenedSddl = "O:SYG:SYD:P(A;;FA;;;BA)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-before-rollback",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        byte[] modified = "modified-secret"u8.ToArray();
        File.WriteAllBytes(file, modified);
        _acl.Set("secret.txt", widenedSddl);
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            BeforeReplaceAttempt = () => throw new IOException("Disk full.")
        };
        _acl.BeforeRollbackWrite = path =>
        {
            if (string.Equals(Path.GetFileName(path), "secret.txt", StringComparison.OrdinalIgnoreCase))
            {
                _acl.Set("secret.txt", tightenedSddl);
            }
        };
        using ConfigSnapshotManager manager = new(options, new RootPolicy(options), deployer, _acl, _store, _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-before-rollback",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string> { [Alias("secret.txt")] = Sha(modified) },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("failed", item.Status);
        Assert.Contains("no longer the temporary restriction", item.Error);
        Assert.Equal("modified-secret", File.ReadAllText(file));
        Assert.Equal(tightenedSddl, _acl.ReadSddl(file));
    }

    [Fact]
    public async Task Restore_WithRestorePermissions_DoesNotPublishWhenThePreparedFileIsRenamedAway()
    {
        string file = Write("secret.txt", "original-secret"u8.ToArray());
        const string capturedSddl = "O:SYG:SYD:P(A;;FA;;;SY)";
        const string widenedSddl = "O:SYG:SYD:(A;;FA;;;WD)";
        _acl.Set("secret.txt", capturedSddl);

        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "sec-renamed-away",
                [Alias("secret.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        byte[] modified = "modified-secret"u8.ToArray();
        File.WriteAllBytes(file, modified);
        _acl.Set("secret.txt", widenedSddl);
        string moved = file + ".moved";
        VestigoOptions options = Options(RootAccess.Read | RootAccess.Write);
        FileDeployer deployer = new(new FakeRebootScheduler())
        {
            BeforeCommit = () => File.Move(file, moved)
        };
        using ConfigSnapshotManager manager = new(options, new RootPolicy(options), deployer, _acl, _store, _clock);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "sec-renamed-away",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string> { [Alias("secret.txt")] = Sha(modified) },
            force: false,
            verify: false,
            restorePermissions: true,
            cancellationToken: TestContext.Current.CancellationToken));

        ConfigSnapshotRestoreItem item = Item(restored, "secret.txt");
        Assert.Equal("conflict", item.Status);
        Assert.Contains("changed after its permissions were prepared", item.Error);
        Assert.False(File.Exists(file));
        Assert.Equal("modified-secret", File.ReadAllText(moved));
    }

    [Fact]
    public void AclComparison_IgnoresAutoInheritFlagsButNotProtectionOrAces()
    {
        WindowsFileAclStore store = new();
        Assert.True(store.SameDiscretionaryAcl("D:PAI(A;;FA;;;SY)", "D:P(A;;FA;;;SY)"));
        Assert.True(store.SameDiscretionaryAcl("D:PARAI(A;;FA;;;SY)(A;;FA;;;BA)", "D:P(A;;FA;;;SY)(A;;FA;;;BA)"));
        Assert.False(store.SameDiscretionaryAcl("D:AI(A;;FA;;;SY)", "D:P(A;;FA;;;SY)"));
        Assert.False(store.SameDiscretionaryAcl("D:PAI(A;;FA;;;WD)", "D:P(A;;FA;;;SY)"));
    }

    [Fact]
    public async Task Restore_DeleteFailure_RestoresReadOnlyOnTheSameFile()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This check removes write permission from the directory.");
        }

        string path = Path.Combine(_root, "missing.txt");
        using (ConfigSnapshotManager created = Manager())
        {
            Ok(await created.CreateAsync(
                "absent-ro",
                [Alias("missing.txt")],
                ttlMinutes: null,
                overwrite: false,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        File.WriteAllBytes(path, "appeared"u8.ToArray());
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        string probe = Path.Combine(_root, "probe-delete.txt");
        File.WriteAllBytes(probe, "probe"u8.ToArray());
        UnixFileMode mode = File.GetUnixFileMode(_root);
        File.SetUnixFileMode(_root, mode & ~UnixFileMode.UserWrite);
        try
        {
            try
            {
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            if (!File.Exists(probe))
            {
                Assert.Skip("This process can delete a file in a directory without write permission.");
            }

            ConfigSnapshotRestoreResult restored = Ok(await Manager().RestoreAsync(
                "absent-ro",
                paths: null,
                expectedCurrentHashes: null,
                force: false,
                verify: false,
                restorePermissions: false,
                cancellationToken: TestContext.Current.CancellationToken));

            ConfigSnapshotRestoreItem item = Item(restored, "missing.txt");
            Assert.Equal("failed", item.Status);
            Assert.True(File.Exists(path));
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            File.SetUnixFileMode(_root, mode);
            if (File.Exists(path))
            {
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            }

            if (File.Exists(probe))
            {
                File.Delete(probe);
            }
        }
    }

    [Fact]
    public void FileInstanceIdentity_Windows_ReadsIdWithoutReadDataSharing()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows file ids require Windows.");
        }

        string file = Write("locked-id.txt", "data"u8.ToArray());
        Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity first));
        using FileStream hold = new(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Write);
        Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity second));
        Assert.Equal(first, second);
    }

    [Fact]
    public void FileInstanceIdentity_Windows_ReadsIdWhenReadDataIsDenied()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows file ids require Windows.");
        }

        string file = Write("denied-id.txt", "data"u8.ToArray());
        Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity first));
        FileInfo info = new(file);
        FileSecurity security = info.GetAccessControl();
        FileSystemAccessRule deny = new(
            WindowsIdentity.GetCurrent().User!,
            FileSystemRights.ReadData,
            AccessControlType.Deny);
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        try
        {
            Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity second));
            Assert.Equal(first, second);
        }
        finally
        {
            security.RemoveAccessRule(deny);
            info.SetAccessControl(security);
        }
    }

    [Fact]
    public void WindowsAclStore_WritesDaclProtectionBit()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACLs only.");
        }

        string file = Write("acl-protection.txt", "data"u8.ToArray());
        WindowsFileAclStore store = new();
        Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity id));
        string sid = WindowsIdentity.GetCurrent().User!.Value;
        Assert.True(
            store.TryApplySddlToInstance(file, $"D:P(A;;FA;;;BA)(A;;FR;;;{sid})", id, out string? protectedError),
            protectedError);
        Assert.True(new FileInfo(file).GetAccessControl().AreAccessRulesProtected);
        Assert.True(store.TryApplySddlToInstance(file, "D:(A;;FA;;;BA)", id, out string? openError), openError);
        Assert.False(new FileInfo(file).GetAccessControl().AreAccessRulesProtected);
    }

    [Fact]
    public void WindowsAclStore_BaselineIsTheDescriptorSuppliedToTheWrite()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows ACLs only.");
        }

        string file = Write("acl-baseline.txt", "data"u8.ToArray());
        WindowsFileAclStore store = new()
        {
            AfterPrivateDaclWrite = _ =>
            {
                FileSecurity widened = new();
                widened.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                widened.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
                new FileInfo(file).SetAccessControl(widened);
            }
        };
        Assert.True(FileInstanceIdentity.TryRead(file, out FileInstanceIdentity id));
        Assert.True(store.TryApplyPrivateProtectionToInstance(file, id, out string? applied));
        Assert.False(string.IsNullOrWhiteSpace(applied));
        string live = new FileInfo(file).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        Assert.False(store.SameDiscretionaryAcl(applied, live));
    }

    private ConfigSnapshotManager Manager(VestigoOptions? options = null, string? store = null)
    {
        VestigoOptions resolved = options ?? Options(RootAccess.Read | RootAccess.Write);
        return new ConfigSnapshotManager(
            resolved,
            new RootPolicy(resolved),
            new FileDeployer(new FakeRebootScheduler()),
            _acl,
            store ?? _store,
            _clock);
    }

    private VestigoOptions Options(RootAccess access) => new()
    {
        Roots =
        [
            new RootDefinition
            {
                Name = "cfg",
                Path = _root,
                Access = access
            }
        ]
    };

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_root, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string Alias(string name) => "cfg:" + name.Replace('\\', '/');

    private static T Ok<T>(OperationResult<T> result)
    {
        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.Value);
        return result.Value;
    }

    private static SnapshotFileEntry Entry(ConfigSnapshotSummary summary, string fileName) =>
        Assert.Single(summary.Files, item => Names(item.RequestedPath, item.FullPath, fileName));

    private static ConfigSnapshotFileDiff FindDiff(ConfigSnapshotDiffResult diff, string fileName) =>
        Assert.Single(diff.Files, item => Names(item.RequestedPath, item.FullPath, fileName));

    private static ConfigSnapshotRestoreItem Item(ConfigSnapshotRestoreResult result, string fileName) =>
        Assert.Single(result.Items, item => Names(item.RequestedPath, item.FullPath, fileName));

    private static ConfigSnapshotRestoreItem AssertVerified(ConfigSnapshotRestoreResult result, string fileName, string status)
    {
        ConfigSnapshotRestoreItem item = Item(result, fileName);
        Assert.Equal(status, item.Status);
        Assert.True(item.Verified);
        return item;
    }

    private static void AssertConflict(OperationResult<ConfigSnapshotRestoreResult> result, string fileName)
    {
        if (!result.Success)
        {
            Assert.Equal("conflict", result.ErrorCode);
            return;
        }

        Assert.Equal("conflict", Item(result.Value!, fileName).Status);
    }

    private static bool Names(string? requested, string? full, string fileName) =>
        string.Equals(requested, Alias(fileName), StringComparison.OrdinalIgnoreCase) ||
        (requested?.EndsWith(fileName, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (full?.EndsWith(fileName, StringComparison.OrdinalIgnoreCase) ?? false);

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] WithUtf8Bom(string text)
    {
        byte[] body = Encoding.UTF8.GetBytes(text);
        byte[] bytes = new byte[body.Length + 3];
        bytes[0] = 0xEF;
        bytes[1] = 0xBB;
        bytes[2] = 0xBF;
        body.CopyTo(bytes, 3);
        return bytes;
    }

    private static byte[] WithUtf16LeBom(string text)
    {
        byte[] body = Encoding.Unicode.GetBytes(text);
        byte[] bytes = new byte[body.Length + 2];
        bytes[0] = 0xFF;
        bytes[1] = 0xFE;
        body.CopyTo(bytes, 2);
        return bytes;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.EnumerateDirectories(source))
        {
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        foreach (string file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
    }

    private static void DenyDirectoryListing(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            DirectoryInfo info = new(directory);
            DirectorySecurity security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.ListDirectory,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Deny));
            info.SetAccessControl(security);
            return;
        }

        File.SetUnixFileMode(directory, UnixFileMode.None);
    }

    private static void AllowDirectoryListing(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            DirectoryInfo info = new(directory);
            DirectorySecurity security = info.GetAccessControl();
            security.RemoveAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.ListDirectory,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Deny));
            info.SetAccessControl(security);
            return;
        }

        File.SetUnixFileMode(
            directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void HoldSnapshotDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            }

            return;
        }

        File.SetUnixFileMode(
            directory,
            UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
    }

    private static void ReleaseSnapshotDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }

            return;
        }

        File.SetUnixFileMode(
            directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
    }

    private static void Delete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class WarningLogger : ILogger<ConfigSnapshotManager>
    {
        private readonly Lock _gate = new();
        private readonly List<string> _messages = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public bool Saw(string text)
        {
            lock (_gate)
            {
                return _messages.Exists(message => message.Contains(text, StringComparison.Ordinal));
            }
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                lock (_gate)
                {
                    _messages.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class FakeFileAclStore : IFileAclStore
    {
        private readonly Dictionary<string, string?> _sddl = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Applied { get; } = [];

        public List<string> AppliedPaths { get; } = [];

        public List<string> ProtectedStagesCreated { get; } = [];

        public List<string> PrivateProtectedPaths { get; } = [];

        public string? FailApplyError { get; set; }

        public bool FailLivePrivateProtection { get; set; }

        public Action<string, string>? OnTryApplySddl { get; set; }

        public Action<string>? OnPrivateProtection { get; set; }

        public Action<string>? BeforeRestrictCheck { get; set; }

        public Action<string>? BeforeRollbackWrite { get; set; }

        public bool ReturnBlankPrivateDescriptor { get; set; }

        public void Set(string fileName, string? sddl) => _sddl[fileName] = sddl;

        public string? ReadSddl(string fullPath)
        {
            string name = Path.GetFileName(fullPath);
            return _sddl.TryGetValue(name, out string? sddl) ? sddl : null;
        }

        public bool TryApplySddl(string fullPath, string sddl, out string? error)
        {
            OnTryApplySddl?.Invoke(fullPath, sddl);
            if (FailApplyError is not null)
            {
                error = FailApplyError;
                return false;
            }

            Applied.Add(sddl);
            AppliedPaths.Add(fullPath);
            _sddl[Path.GetFileName(fullPath)] = sddl;
            error = null;
            return true;
        }

        public FileStream CreateProtectedStageFile(string fullPath)
        {
            ProtectedStagesCreated.Add(fullPath);
            return new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        }

        public bool TryApplyPrivateProtection(string fullPath)
        {
            PrivateProtectedPaths.Add(fullPath);
            OnPrivateProtection?.Invoke(fullPath);
            if (FailLivePrivateProtection &&
                !Path.GetFileName(fullPath).StartsWith(".vestigo-upload-", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!Path.GetFileName(fullPath).StartsWith(".vestigo-upload-", StringComparison.OrdinalIgnoreCase))
            {
                _sddl[Path.GetFileName(fullPath)] = "D:P(A;;FA;;;SY)(A;;FA;;;BA)";
            }

            return true;
        }

        public bool TryApplyPrivateProtectionToInstance(string fullPath, FileInstanceIdentity expected, out string? appliedSddl)
        {
            appliedSddl = null;
            if (!((IFileAclStore)this).TryApplyPrivateProtectionToInstance(fullPath, expected))
            {
                return false;
            }

            if (ReturnBlankPrivateDescriptor &&
                !Path.GetFileName(fullPath).StartsWith(".vestigo-upload-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            appliedSddl = _sddl.TryGetValue(Path.GetFileName(fullPath), out string? sddl) ? sddl : null;
            return true;
        }

        public bool TryApplyPrivateProtectionToInstance(
            string fullPath,
            FileInstanceIdentity expected,
            string expectedSddl,
            out string? appliedSddl)
        {
            appliedSddl = null;
            BeforeRestrictCheck?.Invoke(fullPath);
            string? live = ReadSddl(fullPath);
            if (!string.Equals(expectedSddl?.Trim(), live?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return TryApplyPrivateProtectionToInstance(fullPath, expected, out appliedSddl);
        }

        public bool TryApplySddlToInstance(
            string fullPath,
            string sddl,
            FileInstanceIdentity expected,
            string? onlyIfCurrentSddl,
            out string? error)
        {
            BeforeRollbackWrite?.Invoke(fullPath);
            string? live = ReadSddl(fullPath);
            if (onlyIfCurrentSddl is not null
                && !string.Equals(onlyIfCurrentSddl.Trim(), live?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                error = "The file's permissions are no longer the temporary restriction.";
                return false;
            }

            return ((IFileAclStore)this).TryApplySddlToInstance(fullPath, sddl, expected, out error);
        }
    }

    private static class LinuxHardLink
    {
        [DllImport("libc", EntryPoint = "link", CharSet = CharSet.Ansi, SetLastError = true)]
        internal static extern int Link(string oldPath, string newPath);
    }
}
