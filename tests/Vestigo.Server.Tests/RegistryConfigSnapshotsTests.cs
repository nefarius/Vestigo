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

        public bool IgnoreWrites { get; set; }

        public void Seed(string canonical, string name, string type, byte[] data, RegistryViewKind view = RegistryViewKind.Registry64) =>
            _values[new Slot(view, canonical, name)] = new Stored(type, data.ToArray());

        public void MarkLink(string canonical) => _links.Add(canonical);

        public Stored Read(string canonical, string name, RegistryViewKind view = RegistryViewKind.Registry64) =>
            _values.TryGetValue(new Slot(view, canonical, name), out Stored? stored)
                ? stored
                : new Stored("REG_NONE", [], false);

        public ConsoleUserLookup LookupConsoleUser() => new("S-1-5-21-9", null, null);

        public RegistryOpen Open(RegistryViewKind view, RegistryHiveKind hive, string subKey, RegistryLinkConfinement confine)
        {
            string canonical = Canonical(hive, subKey);
            if (LinkOn(canonical) is { } link)
            {
                OperationResult<RegistryPathDecision> refused = confine(link, @"HKLM\SAM");
                return new RegistryOpen(null, refused.ErrorCode, refused.Error);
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
