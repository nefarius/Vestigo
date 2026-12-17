using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.Extensions.DependencyInjection;

using Vestigo.Configuration;
using Vestigo.ConfigSnapshots;
using Vestigo.Files;
using Vestigo.Installer.Actions.Logic;
using Vestigo.Modules;
using Vestigo.RegistryProbe;
using Vestigo.Security;

namespace Vestigo.Server.Tests;

public sealed class RegistryConfigSnapshotsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vestigo-regsnap-root-").FullName;
    private readonly string _store = Directory.CreateTempSubdirectory("vestigo-regsnap-store-").FullName;

    public void Dispose()
    {
        TryDelete(_root);
        TryDelete(_store);
    }

    [Fact]
    public void CheckWrite_RefusesWhenRestoreIsDisabledOrPrefixesAreEmpty()
    {
        RegistryOptions disabled = new()
        {
            AllowSnapshotRestore = false,
            WriteAllowedPrefixes = [@"HKLM\SOFTWARE\Contoso"]
        };
        Assert.Equal(
            "registry_snapshot_restore_disabled",
            RegistryPathPolicy.CheckWrite(@"HKLM\SOFTWARE\Contoso", disabled).ErrorCode);

        RegistryOptions empty = new() { AllowSnapshotRestore = true };
        Assert.Equal(
            "registry_write_prefix_required",
            RegistryPathPolicy.CheckWrite(@"HKLM\SOFTWARE\Contoso", empty).ErrorCode);

        RegistryOptions both = new();
        Assert.Equal(
            "registry_snapshot_restore_disabled",
            RegistryPathPolicy.CheckWrite(@"HKLM\SOFTWARE\Contoso", both).ErrorCode);
    }

    [Theory]
    [InlineData(@"HKLM\SAM")]
    [InlineData(@"HKLM\SAM\SAM")]
    [InlineData(@"HKLM\SECURITY")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Lsa")]
    [InlineData(@"HKLM\SYSTEM\ControlSet001\Control\Lsa")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon")]
    public void CheckWrite_DeniedPrefixesBeatWriteAllowList(string path)
    {
        RegistryOptions options = Writable(@"HKLM\SAM", @"HKLM\SECURITY", @"HKLM\SYSTEM", @"HKLM\SOFTWARE");
        options.DeniedPrefixes.Clear();

        Assert.Equal("denied_path", RegistryPathPolicy.CheckWrite(path, options).ErrorCode);
    }

    [Fact]
    public void CheckWrite_RequiresAPrefixBoundaryAndResolvesHkcu()
    {
        RegistryOptions options = Writable(@"HKLM\SOFTWARE\Contoso", @"HKCU\Software\Contoso");

        Assert.Equal("not_allowed", RegistryPathPolicy.CheckWrite(@"HKLM\SOFTWARE\ContosoEvil", options).ErrorCode);
        RegistryPathDecision allowed = Ok(RegistryPathPolicy.CheckWrite(@"HKLM\SOFTWARE\Contoso\Product", options)).Value!;
        Assert.Equal(@"HKLM\SOFTWARE\Contoso\Product", allowed.Canonical);

        RegistryPathDecision user = Ok(RegistryPathPolicy.CheckWrite(
            @"HKCU\Software\Contoso",
            options,
            () => new ConsoleUserLookup("S-1-5-21-9", null, null))).Value!;
        Assert.Equal(@"HKU\S-1-5-21-9\Software\Contoso", user.Canonical);
        Assert.Equal(
            "no_interactive_session",
            RegistryPathPolicy.CheckWrite(@"HKCU\Software\Contoso", options, () => new ConsoleUserLookup(null, "no_interactive_session", "No user is logged on at the console.")).ErrorCode);
    }

    [Fact]
    public void CheckWrite_AppliesHkcuDenyToTheConsoleUsersExplicitHkuPath()
    {
        RegistryOptions options = Writable("HKU");
        options.DeniedPrefixes.Add(@"HKCU\Software\Private");
        Func<ConsoleUserLookup> console = () => new ConsoleUserLookup("S-1-5-21-9", null, null);

        Assert.Equal(
            "denied_path",
            RegistryPathPolicy.CheckWrite(@"HKU\S-1-5-21-9\Software\Private", options, console).ErrorCode);
        Assert.True(RegistryPathPolicy.CheckWrite(@"HKU\S-1-5-21-8\Software\Private", options, console).Success);
        Assert.Equal(
            "no_interactive_session",
            RegistryPathPolicy.CheckWrite(
                @"HKU\S-1-5-21-9\Software\Private",
                options,
                () => new ConsoleUserLookup(null, "no_interactive_session", "No user is logged on at the console.")).ErrorCode);
        Assert.Equal(
            "access_denied",
            RegistryPathPolicy.CheckWrite(
                @"HKU\S-1-5-21-9\Software\Private",
                options,
                () => new ConsoleUserLookup(null, "access_denied", "Querying the console user requires the service account.")).ErrorCode);

        RegistryOptions open = Writable("HKU");
        Assert.True(RegistryPathPolicy.CheckWrite(@"HKU\S-1-5-21-9\Software\Private", open).Success);
    }

    [Fact]
    public void Validate_RejectsAMalformedWritePrefix()
    {
        Assert.Throws<InvalidOperationException>(() => new RegistryOptions
        {
            WriteAllowedPrefixes = ["not-a-hive"]
        }.Validate());
        new RegistryOptions { AllowSnapshotRestore = true, WriteAllowedPrefixes = [@"HKLM\SOFTWARE\Contoso"] }.Validate();
    }

    [Fact]
    public async Task Create_FailsClosedBeforeAnySnapshotIsStored()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MemoryRegistry registry = new();
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", [1, 0, 0, 0]);

        VestigoOptions disabled = Options(allow: false, @"HKLM\SOFTWARE\Contoso");
        OperationResult<ConfigSnapshotSummary> gate = await Manager(registry, disabled).CreateAsync(
            "gate",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag")]);
        Assert.Equal("registry_snapshot_restore_disabled", gate.ErrorCode);

        VestigoOptions empty = Options(allow: true);
        OperationResult<ConfigSnapshotSummary> prefixes = await Manager(registry, empty).CreateAsync(
            "empty",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag")]);
        Assert.Equal("registry_write_prefix_required", prefixes.ErrorCode);

        OperationResult<ConfigSnapshotSummary> module = await Manager(registry: null, Options(allow: true, @"HKLM\SOFTWARE\Contoso")).CreateAsync(
            "module",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag")]);
        Assert.Equal("registry_module_disabled", module.ErrorCode);

        VestigoOptions denied = Options(allow: true, @"HKLM\SAM", @"HKLM\SOFTWARE\Contoso");
        denied.Registry.DeniedPrefixes.Clear();
        OperationResult<ConfigSnapshotSummary> secret = await Manager(registry, denied).CreateAsync(
            "secret",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [new RegistrySnapshotTarget(@"HKLM\SAM", "Flag", "64"), Target("Flag")]);
        Assert.Equal("denied_path", secret.ErrorCode);
        Assert.Empty(Ok(Manager(registry, denied).List()).Value!);

        registry.MarkLink(@"HKLM\SOFTWARE\Contoso");
        OperationResult<ConfigSnapshotSummary> link = await Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso")).CreateAsync(
            "link",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag")]);
        Assert.Equal("symlink_refused", link.ErrorCode);
        Assert.DoesNotContain("Flag", link.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SnapshotDiffAndRestore_PreservesBytesTypeAndView()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] text = Encoding.Unicode.GetBytes("lab\0");
        byte[] dword = [4, 3, 2, 1];
        byte[] binary = [0x00, 0xFF, 0x10, 0x00];
        byte[] multi = Encoding.Unicode.GetBytes("a\0b\0\0");
        byte[] view32 = [9, 0, 0, 0];
        MemoryRegistry registry = new();
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Text", "REG_SZ", text);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Number", "REG_DWORD", dword);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Blob", "REG_BINARY", binary);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "List", "REG_MULTI_SZ", multi);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Number", "REG_DWORD", view32, RegistryViewKind.Registry32);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));

        ConfigSnapshotSummary created = Ok(await manager.CreateAsync(
            "lab",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                Target("Text"),
                Target("Number"),
                Target("Blob"),
                Target("List"),
                Target("Number", "32"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso", "Missing", "64")
            ])).Value!;

        Assert.Equal(ConfigSnapshotManifest.RegistrySchemaVersion, ReadManifestVersion());
        Assert.Equal(6, created.RegistryValues!.Count);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(text)), Entry(created, "Text").Sha256);
        Assert.Equal("REG_MULTI_SZ", Entry(created, "List").ValueType);
        Assert.False(Entry(created, "Missing").Existed);
        Assert.Equal("32", Entry(created, "Number", "32").View);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(view32)), Entry(created, "Number", "32").Sha256);

        ConfigSnapshotDiffResult same = Ok(await manager.DiffAsync("lab", cancellationToken)).Value!;
        Assert.False(same.Drifted);
        Assert.All(same.RegistryValues!, item => Assert.Equal("unchanged", item.Status));

        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Blob", "REG_BINARY", [1]);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Number", "REG_SZ", text, RegistryViewKind.Registry32);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Missing", "REG_DWORD", dword);
        ConfigSnapshotDiffResult drifted = Ok(await manager.DiffAsync("lab", cancellationToken)).Value!;
        Assert.True(drifted.Drifted);
        Assert.Equal("modified", Diff(drifted, "Blob").Status);
        Assert.Equal("type_changed", Diff(drifted, "Number", "32").Status);
        Assert.Equal("unchanged", Diff(drifted, "Number").Status);
        Assert.Equal("created", Diff(drifted, "Missing").Status);

        int writes = registry.SetCalls;
        string wrong = new('A', 64);
        ConfigSnapshotRestoreResult conflict = Ok(await manager.RestoreAsync(
            "lab",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Blob"] = wrong,
                [@"HKLM\SOFTWARE\Contoso\Text"] = Entry(created, "Text").Sha256!,
                [@"HKLM\SOFTWARE\Contoso\Number"] = Entry(created, "Number").Sha256!,
                [@"HKLM\SOFTWARE\Contoso\List"] = Entry(created, "List").Sha256!,
                [@"HKLM\SOFTWARE\Contoso\Missing"] = "absent"
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal("conflict", Item(conflict, "Blob").Status);
        Assert.Equal(writes, registry.SetCalls);
        Assert.Equal([1], registry.Read(@"HKLM\SOFTWARE\Contoso", "Blob").Data);

        ConfigSnapshotRestoreResult forced = Ok(await manager.RestoreAsync(
            "lab",
            paths: [@"HKLM\SOFTWARE\Contoso\Blob"],
            expectedCurrentHashes: new Dictionary<string, string> { [@"HKLM\SOFTWARE\Contoso\Blob"] = wrong },
            force: true,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem blob = Item(forced, "Blob");
        Assert.Equal("restored", blob.Status);
        Assert.Equal("64", blob.View);
        Assert.True(blob.Verified);
        Assert.Empty(blob.Differences);
        Assert.Equal(binary, registry.Read(@"HKLM\SOFTWARE\Contoso", "Blob").Data);
        Assert.Equal("REG_BINARY", registry.Read(@"HKLM\SOFTWARE\Contoso", "Blob").Type);

        ConfigSnapshotRestoreResult rolled = Ok(await manager.RestoreAsync(
            "lab",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal("deleted", Item(rolled, "Missing").Status);
        Assert.True(Item(rolled, "Missing").Verified);
        Assert.False(registry.Read(@"HKLM\SOFTWARE\Contoso", "Missing").Found);
        Assert.Equal(text, registry.Read(@"HKLM\SOFTWARE\Contoso", "Text").Data);
        Assert.Equal("REG_SZ", registry.Read(@"HKLM\SOFTWARE\Contoso", "Text").Type);
        Assert.Equal(dword, registry.Read(@"HKLM\SOFTWARE\Contoso", "Number").Data);
        Assert.Equal(multi, registry.Read(@"HKLM\SOFTWARE\Contoso", "List").Data);
        Assert.Equal(view32, registry.Read(@"HKLM\SOFTWARE\Contoso", "Number", RegistryViewKind.Registry32).Data);
        Assert.Equal("REG_DWORD", registry.Read(@"HKLM\SOFTWARE\Contoso", "Number", RegistryViewKind.Registry32).Type);
        Assert.Equal("32", rolled.Items.Single(item => item.ValueName == "Number" && item.View == "32").View);
        Assert.All(rolled.Items, item => Assert.True(item.Verified));
    }

    [Fact]
    public async Task Restore_RevalidatesWritePolicyAndVerification()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MemoryRegistry registry = new();
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", [7, 0, 0, 0]);
        VestigoOptions options = Options(allow: true, @"HKLM\SOFTWARE\Contoso");
        ConfigSnapshotManager manager = Manager(registry, options);
        Ok(await manager.CreateAsync(
            "flag",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag")]));
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", [8, 0, 0, 0]);

        options.Registry.WriteAllowedPrefixes.Clear();
        OperationResult<ConfigSnapshotRestoreResult> blocked = await manager.RestoreAsync(
            "flag", null, null, false, false, true, cancellationToken);
        Assert.Equal("registry_write_prefix_required", blocked.ErrorCode);
        Assert.Equal([8, 0, 0, 0], registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag").Data);

        options.Registry.WriteAllowedPrefixes.Add(@"HKLM\SOFTWARE\Contoso");
        registry.IgnoreWrites = true;
        ConfigSnapshotRestoreResult unverified = Ok(await manager.RestoreAsync(
            "flag", null, null, true, false, true, cancellationToken)).Value!;
        Assert.Equal("restored", Assert.Single(unverified.Items).Status);
        Assert.False(Assert.Single(unverified.Items).Verified);
        Assert.Contains("sha256", Assert.Single(unverified.Items).Differences);
        Assert.Equal([8, 0, 0, 0], registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag").Data);

        registry.IgnoreWrites = false;
        registry.MarkLink(@"HKLM\SOFTWARE\Contoso");
        ConfigSnapshotRestoreResult linked = Ok(await manager.RestoreAsync(
            "flag", null, null, true, false, true, cancellationToken)).Value!;
        Assert.Equal("failed", Assert.Single(linked.Items).Status);
        Assert.Contains("symbolic link", Assert.Single(linked.Items).Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([8, 0, 0, 0], registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag").Data);
    }

    [Fact]
    public async Task Restore_RejectsHkcuWhenTheConsoleUserChanged()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MemoryRegistry registry = new();
        registry.Seed(@"HKU\S-1-5-21-9\Software\Contoso", "Flag", "REG_DWORD", [1, 0, 0, 0]);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, "HKU"));
        Ok(await manager.CreateAsync(
            "user",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [new RegistrySnapshotTarget(@"HKCU\Software\Contoso", "Flag", "64")]));
        registry.Seed(@"HKU\S-1-5-21-9\Software\Contoso", "Flag", "REG_DWORD", [2, 0, 0, 0]);
        registry.Seed(@"HKU\S-1-5-21-8\Software\Contoso", "Flag", "REG_DWORD", [3, 0, 0, 0]);
        int lookups = 0;
        registry.ConsoleSidProvider = () =>
        {
            lookups++;
            return lookups == 1 ? "S-1-5-21-9" : "S-1-5-21-8";
        };
        registry.ResetReads();
        int writes = registry.SetCalls;
        int deletes = registry.DeleteCalls;

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "user",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;

        ConfigSnapshotRestoreItem item = Assert.Single(restored.Items);
        Assert.Equal("failed", item.Status);
        Assert.Contains("hkcu_identity_changed", item.Error, StringComparison.Ordinal);
        Assert.Equal("64", item.View);
        Assert.Equal(0, registry.ReadCalls);
        Assert.Equal(writes, registry.SetCalls);
        Assert.Equal(deletes, registry.DeleteCalls);
        Assert.Equal([2, 0, 0, 0], registry.Read(@"HKU\S-1-5-21-9\Software\Contoso", "Flag").Data);
        Assert.Equal([3, 0, 0, 0], registry.Read(@"HKU\S-1-5-21-8\Software\Contoso", "Flag").Data);
    }

    [Fact]
    public async Task Restore_RollsBackAnOversizedValueWhenNoHashGuardApplies()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MemoryRegistry registry = new();
        byte[] captured = [1, 2, 3, 4];
        byte[] grown = [1, 2, 3, 4, 5];
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Blob", "REG_BINARY", captured);
        VestigoOptions options = Options(allow: true, @"HKLM\SOFTWARE\Contoso");
        options.Registry.MaxBinaryBytes = 4;
        ConfigSnapshotManager manager = Manager(registry, options);
        ConfigSnapshotSummary created = Ok(await manager.CreateAsync(
            "cap",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                Target("Blob"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso", "Missing", "64")
            ])).Value!;

        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Blob", "REG_BINARY", grown);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Missing", "REG_BINARY", grown);
        ConfigSnapshotRestoreResult rolled = Ok(await manager.RestoreAsync(
            "cap",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal("restored", Item(rolled, "Blob").Status);
        Assert.Equal("deleted", Item(rolled, "Missing").Status);
        Assert.Equal(captured, registry.Read(@"HKLM\SOFTWARE\Contoso", "Blob").Data);
        Assert.False(registry.Read(@"HKLM\SOFTWARE\Contoso", "Missing").Found);

        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Blob", "REG_BINARY", grown);
        int writes = registry.SetCalls;
        ConfigSnapshotRestoreResult guarded = Ok(await manager.RestoreAsync(
            "cap",
            paths: [@"HKLM\SOFTWARE\Contoso\Blob"],
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Blob"] = Entry(created, "Blob").Sha256!
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal("conflict", Item(guarded, "Blob").Status);
        Assert.Equal(writes, registry.SetCalls);
        Assert.Equal(grown, registry.Read(@"HKLM\SOFTWARE\Contoso", "Blob").Data);
    }

    [Fact]
    public async Task Restore_RechecksTheRegistryHashImmediatelyBeforeWriting()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MemoryRegistry registry = new();
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", [1, 0, 0, 0]);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));
        Ok(await manager.CreateAsync(
            "race",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag")]));
        byte[] current = [2, 0, 0, 0];
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", current);
        registry.ResetReads();
        registry.SwapName = "Flag";
        registry.SwapData = [3, 0, 0, 0];
        registry.SwapOnRead = 2;
        int writes = registry.SetCalls;

        ConfigSnapshotRestoreResult result = Ok(await manager.RestoreAsync(
            "race",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Flag"] = Convert.ToHexString(SHA256.HashData(current))
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;

        Assert.Equal("conflict", Assert.Single(result.Items).Status);
        Assert.Equal(writes, registry.SetCalls);
        Assert.Equal([3, 0, 0, 0], registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag").Data);
    }

    [Fact]
    public async Task Restore_PrefersViewQualifiedHashesRegardlessOfMapOrder()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MemoryRegistry registry = new();
        byte[] live = [4, 0, 0, 0];
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", live);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));
        ConfigSnapshotSummary created = Ok(await manager.CreateAsync(
            "views",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag")])).Value!;
        string liveHash = Entry(created, "Flag").Sha256!;
        string wrong = new('B', 64);
        const string plain = @"HKLM\SOFTWARE\Contoso\Flag";
        const string qualified = plain + @"\64";
        Dictionary<string, string>[] maps =
        [
            new() { [plain] = liveHash, [qualified] = wrong },
            new() { [qualified] = wrong, [plain] = liveHash }
        ];

        foreach (Dictionary<string, string> map in maps)
        {
            int writes = registry.SetCalls;
            ConfigSnapshotRestoreResult result = Ok(await manager.RestoreAsync(
                "views",
                paths: null,
                expectedCurrentHashes: map,
                force: false,
                restorePermissions: false,
                verify: true,
                cancellationToken)).Value!;
            Assert.Equal("conflict", Assert.Single(result.Items).Status);
            Assert.Equal("64", Assert.Single(result.Items).View);
            Assert.Equal(writes, registry.SetCalls);
            Assert.Equal(live, registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag").Data);
        }
    }

    [Fact]
    public async Task Restore_RejectsAnAmbiguousRegistrySelectorAndAcceptsKeyValueForm()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MemoryRegistry registry = new();
        byte[] parent = [1, 0, 0, 0];
        byte[] child = [2, 0, 0, 0];
        registry.Seed(@"HKLM\SOFTWARE\Parent", @"Child\Test", "REG_DWORD", parent);
        registry.Seed(@"HKLM\SOFTWARE\Parent\Child", "Test", "REG_DWORD", child);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Parent"));
        string file = Path.Combine(_root, "note.txt");
        await File.WriteAllBytesAsync(file, "note"u8.ToArray(), cancellationToken);
        Ok(await manager.CreateAsync(
            "slash",
            files: ["cfg:note.txt"],
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Parent", @"Child\Test", "64"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Parent\Child", "Test", "64")
            ]));

        byte[] parentNow = [3, 0, 0, 0];
        byte[] childNow = [4, 0, 0, 0];
        registry.Seed(@"HKLM\SOFTWARE\Parent", @"Child\Test", "REG_DWORD", parentNow);
        registry.Seed(@"HKLM\SOFTWARE\Parent\Child", "Test", "REG_DWORD", childNow);
        await File.WriteAllBytesAsync(file, "changed"u8.ToArray(), cancellationToken);

        OperationResult<ConfigSnapshotRestoreResult> ambiguous = await manager.RestoreAsync(
            "slash",
            [@"HKLM\SOFTWARE\Parent\Child\Test"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken);
        Assert.Equal("ambiguous_selector", ambiguous.ErrorCode);
        Assert.Equal(parentNow, registry.Read(@"HKLM\SOFTWARE\Parent", @"Child\Test").Data);
        Assert.Equal(childNow, registry.Read(@"HKLM\SOFTWARE\Parent\Child", "Test").Data);

        ConfigSnapshotRestoreResult first = Ok(await manager.RestoreAsync(
            "slash",
            [@"HKLM\SOFTWARE\Parent::Child\Test", "cfg:note.txt"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem parentItem = Assert.Single(first.Items, item => item.ValueName == @"Child\Test");
        Assert.Equal("restored", parentItem.Status);
        Assert.Equal("64", parentItem.View);
        ConfigSnapshotRestoreItem fileItem = Assert.Single(first.Items, item => item.Kind == "file");
        Assert.Null(fileItem.View);
        Assert.Null(fileItem.ValueName);
        Assert.Equal(parent, registry.Read(@"HKLM\SOFTWARE\Parent", @"Child\Test").Data);
        Assert.Equal(childNow, registry.Read(@"HKLM\SOFTWARE\Parent\Child", "Test").Data);

        ConfigSnapshotRestoreResult second = Ok(await manager.RestoreAsync(
            "slash",
            [@"HKLM\SOFTWARE\Parent\Child::Test"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: false,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem childItem = Assert.Single(second.Items);
        Assert.Equal("restored", childItem.Status);
        Assert.Equal("64", childItem.View);
        Assert.Equal("Test", childItem.ValueName);
        Assert.Equal(child, registry.Read(@"HKLM\SOFTWARE\Parent\Child", "Test").Data);
    }

    [Fact]
    public async Task Restore_SelectsTheDefaultValueInView32()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] original = Encoding.Unicode.GetBytes("def\0");
        byte[] literal = Encoding.Unicode.GetBytes("lit\0");
        byte[] changed = Encoding.Unicode.GetBytes("new\0");
        MemoryRegistry registry = new();
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "", "REG_SZ", original, RegistryViewKind.Registry32);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "::32", "REG_SZ", literal);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));
        Ok(await manager.CreateAsync(
            "default",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso", "", "32"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso", "::32", "64")
            ]));
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "", "REG_SZ", changed, RegistryViewKind.Registry32);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "::32", "REG_SZ", changed);

        ConfigSnapshotRestoreResult selected = Ok(await manager.RestoreAsync(
            "default",
            [@"HKLM\SOFTWARE\Contoso::::32"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem item = Assert.Single(selected.Items);
        Assert.Equal("", item.ValueName);
        Assert.Equal("32", item.View);
        Assert.Equal("restored", item.Status);
        Assert.Equal(original, registry.Read(@"HKLM\SOFTWARE\Contoso", "", RegistryViewKind.Registry32).Data);
        Assert.Equal(changed, registry.Read(@"HKLM\SOFTWARE\Contoso", "::32").Data);

        registry.Seed(@"HKLM\SOFTWARE\Contoso", "", "REG_SZ", changed, RegistryViewKind.Registry32);
        ConfigSnapshotRestoreResult guarded = Ok(await manager.RestoreAsync(
            "default",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso::::32"] = Convert.ToHexString(SHA256.HashData(changed))
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal("restored", Item(guarded, "").Status);
        Assert.Equal("32", Item(guarded, "").View);
        Assert.Equal("conflict", Item(guarded, "::32").Status);
        Assert.Equal(original, registry.Read(@"HKLM\SOFTWARE\Contoso", "", RegistryViewKind.Registry32).Data);
        Assert.Equal(changed, registry.Read(@"HKLM\SOFTWARE\Contoso", "::32").Data);
    }

    [Fact]
    public async Task Restore_RejectsALegacySelectorThatMatchesBothViews()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] view64 = [1, 0, 0, 0];
        byte[] view32 = [2, 0, 0, 0];
        MemoryRegistry registry = new();
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", view64);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", view32, RegistryViewKind.Registry32);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));
        Ok(await manager.CreateAsync(
            "views",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag"), Target("Flag", "32")]));
        byte[] view64Now = [3, 0, 0, 0];
        byte[] view32Now = [4, 0, 0, 0];
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", view64Now);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", view32Now, RegistryViewKind.Registry32);

        OperationResult<ConfigSnapshotRestoreResult> ambiguous = await manager.RestoreAsync(
            "views",
            [@"HKLM\SOFTWARE\Contoso\Flag"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken);
        Assert.Equal("ambiguous_selector", ambiguous.ErrorCode);
        Assert.Equal(view64Now, registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag").Data);
        Assert.Equal(view32Now, registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag", RegistryViewKind.Registry32).Data);

        ConfigSnapshotRestoreResult selected = Ok(await manager.RestoreAsync(
            "views",
            [@"HKLM\SOFTWARE\Contoso::Flag::32"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem item = Assert.Single(selected.Items);
        Assert.Equal("restored", item.Status);
        Assert.Equal("32", item.View);
        Assert.Equal(view32, registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag", RegistryViewKind.Registry32).Data);
        Assert.Equal(view64Now, registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag").Data);
    }

    [Fact]
    public async Task Restore_RejectsCollidingDoubleColonKeyAndValueNamesAndSupportsStructuredJsonSelector()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] firstOriginal = [1, 0, 0, 0];
        byte[] secondOriginal = [2, 0, 0, 0];
        byte[] firstNow = [3, 0, 0, 0];
        byte[] secondNow = [4, 0, 0, 0];
        MemoryRegistry registry = new();
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part", "Tail::Flag", "REG_DWORD", firstOriginal);
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondOriginal);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));
        Ok(await manager.CreateAsync(
            "double-colon",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso\Part", "Tail::Flag", "64"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "64")
            ]));

        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part", "Tail::Flag", "REG_DWORD", firstNow);
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondNow);

        // Colliding :: selector must fail closed before any writes.
        OperationResult<ConfigSnapshotRestoreResult> ambiguous = await manager.RestoreAsync(
            "double-colon",
            [@"HKLM\SOFTWARE\Contoso\Part::Tail::Flag::64"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken);
        Assert.Equal("ambiguous_selector", ambiguous.ErrorCode);
        Assert.Equal(firstNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part", "Tail::Flag").Data);
        Assert.Equal(secondNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag").Data);

        // Colliding :: key in expectedCurrentHashes must not match either entry.
        ConfigSnapshotRestoreResult ambiguousHash = Ok(await manager.RestoreAsync(
            "double-colon",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Part::Tail::Flag::64"] = Convert.ToHexString(SHA256.HashData(firstNow))
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal(2, ambiguousHash.Items.Count);
        Assert.Contains(ambiguousHash.Items, entry => entry.ValueName == "Tail::Flag");
        Assert.Contains(ambiguousHash.Items, entry => entry.ValueName == "Flag");
        Assert.All(ambiguousHash.Items, entry => Assert.Equal("conflict", entry.Status));
        Assert.Equal(firstNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part", "Tail::Flag").Data);
        Assert.Equal(secondNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag").Data);

        // Structured JSON selector disambiguates both paths and expectedCurrentHashes cleanly (including outer whitespace).
        const string secondSelector = "  {\"path\":\"HKLM\\\\SOFTWARE\\\\Contoso\\\\Part::Tail\",\"valueName\":\"Flag\",\"view\":\"64\"}\n";
        ConfigSnapshotRestoreResult structured = Ok(await manager.RestoreAsync(
            "double-colon",
            [secondSelector],
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [secondSelector] = Convert.ToHexString(SHA256.HashData(secondNow))
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem restored = Assert.Single(structured.Items);
        Assert.Equal("restored", restored.Status);
        Assert.Equal("Flag", restored.ValueName);
        Assert.Equal(firstNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part", "Tail::Flag").Data);
        Assert.Equal(secondOriginal, registry.Read(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag").Data);

        // Malformed structured JSON (duplicate case-insensitive keys or unpaired surrogate) must not throw or match.
        OperationResult<ConfigSnapshotRestoreResult> duplicateField = await manager.RestoreAsync(
            "double-colon",
            ["""{"path":"HKLM\\SOFTWARE\\Contoso\\Part::Tail","valueName":"Flag","view":"32","View":"64"}"""],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: false,
            cancellationToken);
        Assert.Equal("not_in_snapshot", duplicateField.ErrorCode);

        OperationResult<ConfigSnapshotRestoreResult> badSurrogate = await manager.RestoreAsync(
            "double-colon",
            ["""{"path":"HKLM\\SOFTWARE\\Contoso\\Part","valueName":"\ud800"}"""],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: false,
            cancellationToken);
        Assert.Equal("not_in_snapshot", badSurrogate.ErrorCode);

        // When only the key with '::' is captured, both :: and legacy backslash selectors resolve uniquely.
        Ok(await manager.CreateAsync(
            "double-colon-single",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "64")
            ]));
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondNow);
        ConfigSnapshotRestoreResult unique = Ok(await manager.RestoreAsync(
            "double-colon-single",
            [@"HKLM\SOFTWARE\Contoso\Part::Tail::Flag::64"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal("restored", Assert.Single(unique.Items).Status);
        Assert.Equal(secondOriginal, registry.Read(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag").Data);

        // Conflicting expected hashes at the same rank must fail deterministically regardless of dictionary order.
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondNow);
        string liveHash = Convert.ToHexString(SHA256.HashData(secondNow));
        string wrongHash = Convert.ToHexString(SHA256.HashData(secondOriginal));
        const string colonKey = @"HKLM\SOFTWARE\Contoso\Part::Tail::Flag::64";
        const string jsonKey = """{"path":"HKLM\\SOFTWARE\\Contoso\\Part::Tail","valueName":"Flag","view":"64"}""";
        foreach (Dictionary<string, string> hashes in new[]
        {
            new Dictionary<string, string> { [colonKey] = liveHash, [jsonKey] = wrongHash },
            new Dictionary<string, string> { [jsonKey] = wrongHash, [colonKey] = liveHash }
        })
        {
            ConfigSnapshotRestoreResult conflict = Ok(await manager.RestoreAsync(
                "double-colon-single",
                paths: null,
                expectedCurrentHashes: hashes,
                force: false,
                restorePermissions: false,
                verify: false,
                cancellationToken)).Value!;
            ConfigSnapshotRestoreItem item = Assert.Single(conflict.Items);
            Assert.Equal("conflict", item.Status);
            Assert.Equal(secondNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag").Data);
        }

        // Equivalent hashes with whitespace padding at the same rank must pass in either dictionary order.
        foreach (Dictionary<string, string> paddedHashes in new[]
        {
            new Dictionary<string, string> { [colonKey] = liveHash, [jsonKey] = liveHash + " " },
            new Dictionary<string, string> { [jsonKey] = " " + liveHash, [colonKey] = liveHash }
        })
        {
            registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondNow);
            ConfigSnapshotRestoreResult agreed = Ok(await manager.RestoreAsync(
                "double-colon-single",
                paths: null,
                expectedCurrentHashes: paddedHashes,
                force: false,
                restorePermissions: false,
                verify: false,
                cancellationToken)).Value!;
            Assert.Equal("restored", Assert.Single(agreed.Items).Status);
        }

        // Explicit :: vs legacy backslash collision (including when legacy matches both 32 and 64 views) must fail closed.
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag", "REG_DWORD", firstOriginal);
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondOriginal);
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondOriginal, RegistryViewKind.Registry32);
        Ok(await manager.CreateAsync(
            "explicit-vs-legacy",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag", "64"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "64"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "32")
            ]));
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag", "REG_DWORD", firstNow);
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondNow);
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondNow, RegistryViewKind.Registry32);

        OperationResult<ConfigSnapshotRestoreResult> crossCollision = await manager.RestoreAsync(
            "explicit-vs-legacy",
            [@"HKLM\SOFTWARE\Contoso\Part::Tail\Flag"],
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: false,
            cancellationToken);
        Assert.Equal("ambiguous_selector", crossCollision.ErrorCode);
        Assert.Equal(firstNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag").Data);
        Assert.Equal(secondNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag").Data);

        ConfigSnapshotRestoreResult crossCollisionHash = Ok(await manager.RestoreAsync(
            "explicit-vs-legacy",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Part::Tail\Flag"] = Convert.ToHexString(SHA256.HashData(firstNow))
            },
            force: false,
            restorePermissions: false,
            verify: false,
            cancellationToken)).Value!;
        Assert.Equal(3, crossCollisionHash.Items.Count);
        Assert.All(crossCollisionHash.Items, entry => Assert.Equal("conflict", entry.Status));
        Assert.Equal(firstNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag").Data);
        Assert.Equal(secondNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag").Data);

        // Explicit :: vs view-qualified legacy spelling (Part + Tail\Flag\32 [64] vs Part::Tail + Flag [32]) must fail closed.
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag\32", "REG_DWORD", firstOriginal, RegistryViewKind.Registry64);
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondOriginal, RegistryViewKind.Registry32);
        Ok(await manager.CreateAsync(
            "explicit-vs-view-legacy",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag\32", "64"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "32")
            ]));
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag\32", "REG_DWORD", firstNow, RegistryViewKind.Registry64);
        registry.Seed(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", "REG_DWORD", secondNow, RegistryViewKind.Registry32);

        ConfigSnapshotRestoreResult viewQualifiedCollisionHash = Ok(await manager.RestoreAsync(
            "explicit-vs-view-legacy",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Part::Tail\Flag\32"] = Convert.ToHexString(SHA256.HashData(firstNow))
            },
            force: false,
            restorePermissions: false,
            verify: false,
            cancellationToken)).Value!;
        Assert.Equal(2, viewQualifiedCollisionHash.Items.Count);
        Assert.All(viewQualifiedCollisionHash.Items, entry => Assert.Equal("conflict", entry.Status));
        Assert.Equal(firstNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part", @"Tail\Flag\32", RegistryViewKind.Registry64).Data);
        Assert.Equal(secondNow, registry.Read(@"HKLM\SOFTWARE\Contoso\Part::Tail", "Flag", RegistryViewKind.Registry32).Data);
    }

    [Fact]
    public async Task Restore_TreatsAMissingKeyAsUnchangedWhenTheValueWasAbsent()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        MemoryRegistry registry = new();
        registry.MissingKeys.Add(@"HKLM\SOFTWARE\Contoso");
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));
        ConfigSnapshotSummary created = Ok(await manager.CreateAsync(
            "gone",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [Target("Flag")])).Value!;
        Assert.False(Entry(created, "Flag").Existed);

        ConfigSnapshotRestoreResult restored = Ok(await manager.RestoreAsync(
            "gone",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem item = Assert.Single(restored.Items);
        Assert.Equal("unchanged", item.Status);
        Assert.True(item.Verified);
        Assert.Null(item.Error);
        Assert.Equal(0, registry.DeleteCalls);
        Assert.Equal(0, registry.SetCalls);

        ConfigSnapshotRestoreResult guarded = Ok(await manager.RestoreAsync(
            "gone",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Flag"] = "absent"
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem absent = Assert.Single(guarded.Items);
        Assert.Equal("unchanged", absent.Status);
        Assert.True(absent.Verified);
        Assert.Null(absent.Error);
        Assert.Equal(0, registry.DeleteCalls);

        registry.MissingKeys.Clear();
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", [9, 0, 0, 0]);
        registry.DeleteFailureCode = "access_denied";
        ConfigSnapshotRestoreResult denied = Ok(await manager.RestoreAsync(
            "gone",
            paths: null,
            expectedCurrentHashes: null,
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem failed = Assert.Single(denied.Items);
        Assert.Equal("failed", failed.Status);
        Assert.Contains("access_denied", failed.Error, StringComparison.Ordinal);
        Assert.Equal([9, 0, 0, 0], registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag").Data);
    }

    [Fact]
    public async Task Restore_DoesNotApplyAViewQualifiedHashToAValueNamedFlag32()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        byte[] captured = [1, 0, 0, 0];
        byte[] live = [2, 0, 0, 0];
        MemoryRegistry registry = new();
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", captured, RegistryViewKind.Registry32);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", @"Flag\32", "REG_DWORD", captured);
        ConfigSnapshotManager manager = Manager(registry, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));
        Ok(await manager.CreateAsync(
            "slash",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues:
            [
                Target("Flag", "32"),
                new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso", @"Flag\32", "64")
            ]));
        registry.Seed(@"HKLM\SOFTWARE\Contoso", "Flag", "REG_DWORD", live, RegistryViewKind.Registry32);
        registry.Seed(@"HKLM\SOFTWARE\Contoso", @"Flag\32", "REG_DWORD", live);
        string liveHash = Convert.ToHexString(SHA256.HashData(live));

        ConfigSnapshotRestoreResult both = Ok(await manager.RestoreAsync(
            "slash",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Flag\32"] = liveHash
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal("restored", Item(both, "Flag").Status);
        Assert.Equal("32", Item(both, "Flag").View);
        Assert.Equal("conflict", Item(both, @"Flag\32").Status);
        Assert.Equal(captured, registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag", RegistryViewKind.Registry32).Data);
        Assert.Equal(live, registry.Read(@"HKLM\SOFTWARE\Contoso", @"Flag\32").Data);

        ConfigSnapshotRestoreResult explicitLiteral = Ok(await manager.RestoreAsync(
            "slash",
            paths: [@"HKLM\SOFTWARE\Contoso::Flag\32::64"],
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso::Flag\32::64"] = liveHash
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        ConfigSnapshotRestoreItem literalItem = Assert.Single(explicitLiteral.Items);
        Assert.Equal("restored", literalItem.Status);
        Assert.Equal(@"Flag\32", literalItem.ValueName);
        Assert.Equal("64", literalItem.View);
        Assert.Equal(captured, registry.Read(@"HKLM\SOFTWARE\Contoso", @"Flag\32").Data);
        Assert.Equal(captured, registry.Read(@"HKLM\SOFTWARE\Contoso", "Flag", RegistryViewKind.Registry32).Data);

        MemoryRegistry alone = new();
        alone.Seed(@"HKLM\SOFTWARE\Contoso", @"Flag\32", "REG_DWORD", captured);
        ConfigSnapshotManager aloneManager = Manager(alone, Options(allow: true, @"HKLM\SOFTWARE\Contoso"));
        Ok(await aloneManager.CreateAsync(
            "only",
            files: null,
            ttlMinutes: null,
            overwrite: false,
            cancellationToken,
            registryValues: [new RegistrySnapshotTarget(@"HKLM\SOFTWARE\Contoso", @"Flag\32", "64")]));
        alone.Seed(@"HKLM\SOFTWARE\Contoso", @"Flag\32", "REG_DWORD", live);
        ConfigSnapshotRestoreResult single = Ok(await aloneManager.RestoreAsync(
            "only",
            paths: null,
            expectedCurrentHashes: new Dictionary<string, string>
            {
                [@"HKLM\SOFTWARE\Contoso\Flag\32"] = liveHash
            },
            force: false,
            restorePermissions: false,
            verify: true,
            cancellationToken)).Value!;
        Assert.Equal("restored", Assert.Single(single.Items).Status);
        Assert.Equal(captured, alone.Read(@"HKLM\SOFTWARE\Contoso", @"Flag\32").Data);
    }

    [Fact]
    public void MsiAndWarning_ExposeTheRestoreGate()
    {
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.RegistrySnapshotRestore]);
        Assert.Equal("Registry", ModuleSelection.Find(ModuleSelection.RegistrySnapshotRestore)!.Parent);
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.RegistrySnapshotRestore));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.RegistrySnapshotRestore, requestIsExplicit: false, currentlyInstalled: false));
        Assert.Contains(
            ModuleSelection.OptionToggles,
            toggle => toggle.Name == ModuleSelection.RegistrySnapshotRestore
                && toggle.Section == "Registry"
                && toggle.Key == "AllowSnapshotRestore");

        JsonArray prefixes = [];
        prefixes.Add(@"HKLM\SOFTWARE\Contoso");
        JsonObject registry = new()
        {
            ["WriteAllowedPrefixes"] = prefixes,
            ["AllowSnapshotRestore"] = false
        };
        JsonObject vestigo = new() { ["Registry"] = registry };
        ModuleSelection.Apply(vestigo, new Dictionary<string, bool>
        {
            ["Registry"] = true,
            [ModuleSelection.RegistrySnapshotRestore] = true
        });
        Assert.True(registry["AllowSnapshotRestore"]!.GetValue<bool>());
        Assert.Equal(@"HKLM\SOFTWARE\Contoso", prefixes[0]!.GetValue<string>());

        JsonObject root = new() { ["Vestigo"] = vestigo };
        IDictionary<string, bool> read = ModuleSelection.ReadExisting(root.ToJsonString());
        Assert.True(read["Registry"]);
        Assert.True(read[ModuleSelection.RegistrySnapshotRestore]);

        ModuleSelection.Apply(vestigo, new Dictionary<string, bool> { ["Registry"] = true });
        Assert.True(registry["AllowSnapshotRestore"]!.GetValue<bool>());

        ServiceCollection services = new();
        new RegistryModule().ConfigureServices(services, new VestigoOptions());
        Assert.Contains(services, descriptor =>
            descriptor.ServiceType == typeof(IRegistryWriter)
            && descriptor.ImplementationType == typeof(WindowsRegistryWriter));

        VestigoOptions open = new()
        {
            Modules = new Dictionary<string, ModuleSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["Registry"] = new() { Enabled = true }
            },
            Registry = { AllowSnapshotRestore = true }
        };
        string warning = ModuleRegistry.GetPrivilegedModuleWarning(open)!;
        Assert.Contains("Registry snapshot restore (writes allow-listed registry values)", warning);
        open.ApiTokens = ["lab-token"];
        Assert.Null(ModuleRegistry.GetPrivilegedModuleWarning(open));

        VestigoOptions reads = new()
        {
            Modules = new Dictionary<string, ModuleSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["Registry"] = new() { Enabled = true }
            }
        };
        string readWarning = ModuleRegistry.GetPrivilegedModuleWarning(reads)!;
        Assert.DoesNotContain("Registry snapshot restore", readWarning, StringComparison.Ordinal);
    }

    private ConfigSnapshotManager Manager(MemoryRegistry? registry, VestigoOptions options) =>
        new(
            options,
            new RootPolicy(options),
            new FileDeployer(new FakeRebootScheduler()),
            new WindowsFileAclStore(),
            directory: _store,
            registryStore: registry,
            registryWriter: registry);

    private VestigoOptions Options(bool allow, params string[] prefixes) => new()
    {
        Roots =
        [
            new RootDefinition
            {
                Name = "cfg",
                Path = _root,
                Access = RootAccess.Read | RootAccess.Write
            }
        ],
        Registry = new RegistryOptions
        {
            AllowSnapshotRestore = allow,
            WriteAllowedPrefixes = [.. prefixes]
        }
    };

    private static RegistryOptions Writable(params string[] prefixes) => new()
    {
        AllowSnapshotRestore = true,
        WriteAllowedPrefixes = [.. prefixes]
    };

    private static RegistrySnapshotTarget Target(string name, string view = "64") =>
        new(@"HKLM\SOFTWARE\Contoso", name, view);

    private int ReadManifestVersion()
    {
        string json = File.ReadAllText(Path.Combine(_store, "lab", "manifest.json"));
        return JsonNode.Parse(json)!["snapshotVersion"]!.GetValue<int>();
    }

    private static SnapshotRegistryEntry Entry(ConfigSnapshotSummary summary, string name, string view = "64") =>
        Assert.Single(summary.RegistryValues!, item => item.ValueName == name && item.View == view);

    private static ConfigSnapshotRegistryDiff Diff(ConfigSnapshotDiffResult diff, string name, string view = "64") =>
        Assert.Single(diff.RegistryValues!, item => item.ValueName == name && item.View == view);

    private static ConfigSnapshotRestoreItem Item(ConfigSnapshotRestoreResult result, string name) =>
        Assert.Single(result.Items, item => item.ValueName == name);

    private static OperationResult<T> Ok<T>(OperationResult<T> result)
    {
        Assert.True(result.Success, result.Error);
        return result;
    }

    private static void TryDelete(string path)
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

    private sealed class MemoryRegistry : IRegistryStore, IRegistryWriter
    {
        private readonly Dictionary<Slot, Stored> _values = new();
        private readonly HashSet<string> _links = new(StringComparer.OrdinalIgnoreCase);

        public int SetCalls { get; private set; }

        public int DeleteCalls { get; private set; }

        public int ReadCalls { get; private set; }

        public bool IgnoreWrites { get; set; }

        public Func<string?>? ConsoleSidProvider { get; set; }

        public int SwapOnRead { get; set; } = int.MaxValue;

        public byte[]? SwapData { get; set; }

        public string? SwapName { get; set; }

        public HashSet<string> MissingKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? DeleteFailureCode { get; set; }

        public void Seed(string canonical, string name, string type, byte[] data, RegistryViewKind view = RegistryViewKind.Registry64) =>
            _values[new Slot(view, canonical, name)] = new Stored(type, data.ToArray());

        public void MarkLink(string canonical) => _links.Add(canonical);

        public Stored Read(string canonical, string name, RegistryViewKind view = RegistryViewKind.Registry64) =>
            _values.TryGetValue(new Slot(view, canonical, name), out Stored? stored)
                ? stored
                : new Stored("REG_NONE", [], false);

        public ConsoleUserLookup LookupConsoleUser()
        {
            string? sid = ConsoleSidProvider is null ? "S-1-5-21-9" : ConsoleSidProvider();
            return string.IsNullOrWhiteSpace(sid)
                ? new ConsoleUserLookup(null, "no_interactive_session", "No user is logged on at the console.")
                : new ConsoleUserLookup(sid, null, null);
        }

        public void ResetReads() => ReadCalls = 0;

        public RegistryOpen Open(RegistryViewKind view, RegistryHiveKind hive, string subKey, RegistryLinkConfinement confine)
        {
            string canonical = Canonical(hive, subKey);
            if (LinkOn(canonical) is { } link)
            {
                OperationResult<RegistryPathDecision> refused = confine(link, @"HKLM\SAM");
                return new RegistryOpen(null, refused.ErrorCode, refused.Error);
            }

            if (MissingKeys.Contains(canonical))
            {
                return new RegistryOpen(null, "key_not_found", "Registry key was not found.");
            }

            return new RegistryOpen(new MemoryKey(this, view, canonical), null, null, new RegistryPathDecision(canonical, hive, subKey));
        }

        public OperationResult<bool> SetValue(
            RegistryViewKind view,
            RegistryHiveKind hive,
            string subKey,
            string valueName,
            string valueType,
            byte[] data)
        {
            string canonical = Canonical(hive, subKey);
            if (LinkOn(canonical) is not null)
            {
                return OperationResult<bool>.Fail("symlink_refused", "Registry symbolic links are refused for snapshot restore.");
            }

            SetCalls++;
            if (!IgnoreWrites)
            {
                _values[new Slot(view, canonical, valueName)] = new Stored(valueType, data.ToArray());
            }

            return OperationResult<bool>.Ok(true);
        }

        public OperationResult<bool> DeleteValue(RegistryViewKind view, RegistryHiveKind hive, string subKey, string valueName)
        {
            string canonical = Canonical(hive, subKey);
            if (LinkOn(canonical) is not null)
            {
                return OperationResult<bool>.Fail("symlink_refused", "Registry symbolic links are refused for snapshot restore.");
            }

            if (DeleteFailureCode is not null)
            {
                return OperationResult<bool>.Fail(DeleteFailureCode, "Registry delete failed: " + DeleteFailureCode);
            }

            if (MissingKeys.Contains(canonical))
            {
                return OperationResult<bool>.Fail("key_not_found", "Registry key was not found.");
            }

            DeleteCalls++;
            _values.Remove(new Slot(view, canonical, valueName));
            return OperationResult<bool>.Ok(true);
        }

        private string? LinkOn(string canonical)
        {
            string[] parts = canonical.Split('\\');
            string walked = parts[0];
            for (int index = 1; index < parts.Length; index++)
            {
                walked += "\\" + parts[index];
                if (_links.Contains(walked))
                {
                    return walked;
                }
            }

            return null;
        }

        private static string Canonical(RegistryHiveKind hive, string subKey)
        {
            string root = hive == RegistryHiveKind.Users ? "HKU" : "HKLM";
            return subKey.Length == 0 ? root : root + "\\" + subKey;
        }

        private readonly record struct Slot(RegistryViewKind View, string Path, string Name)
        {
            public bool Equals(Slot other) =>
                View == other.View
                && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

            public override int GetHashCode() =>
                HashCode.Combine(View, StringComparer.OrdinalIgnoreCase.GetHashCode(Path), StringComparer.OrdinalIgnoreCase.GetHashCode(Name));
        }

        public sealed record Stored(string Type, byte[] Data, bool Found = true);

        private sealed class MemoryKey(MemoryRegistry owner, RegistryViewKind view, string path) : IRegistryKey
        {
            public DateTimeOffset? LastWriteUtc => null;

            public int SubKeyCount => 0;

            public int ValueCount => 0;

            public RegistryNamePage SubKeyNames(int limit) => new([], false);

            public RegistryNamePage ValueNames(int limit) => new([], false);

            public int? SubKeyValueCount(string name) => null;

            public RegistryRawValue Read(string? name, int maxBinaryBytes, int maxStringBytes)
            {
                string valueName = name ?? "";
                owner.ReadCalls++;
                if (owner.ReadCalls == owner.SwapOnRead
                    && owner.SwapData is not null
                    && string.Equals(valueName, owner.SwapName ?? valueName, StringComparison.OrdinalIgnoreCase)
                    && owner._values.TryGetValue(new Slot(view, path, valueName), out Stored? current))
                {
                    owner._values[new Slot(view, path, valueName)] = current with { Data = owner.SwapData.ToArray() };
                }

                if (!owner._values.TryGetValue(new Slot(view, path, valueName), out Stored? stored))
                {
                    return new RegistryRawValue(false, "value_not_found", "Registry value was not found.", "REG_NONE", 0, null, false);
                }

                int cap = stored.Type is "REG_SZ" or "REG_EXPAND_SZ" or "REG_MULTI_SZ" ? maxStringBytes : maxBinaryBytes;
                if (stored.Data.Length > cap)
                {
                    return new RegistryRawValue(true, null, null, stored.Type, stored.Data.Length, null, true);
                }

                return new RegistryRawValue(true, null, null, stored.Type, stored.Data.Length, stored.Data.ToArray(), false);
            }

            public void Dispose()
            {
            }
        }
    }
}
