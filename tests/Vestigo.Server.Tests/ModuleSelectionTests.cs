using Microsoft.Extensions.Configuration;

using Vestigo.Installer.Actions.Logic;
using Vestigo.Modules;

namespace Vestigo.Server.Tests;

public class ModuleSelectionTests
{
    private static ResolvedSettings Open() =>
        new(ListenSettings.ListenAny, ListenSettings.AuthNone, 5098, string.Empty, null);

    [Fact]
    public void Definitions_MatchServerModulesAndDefaults()
    {
        VestigoModuleNames();

        foreach (ModuleDefinition definition in ModuleSelection.All.Where(m => !ModuleSelection.IsOptionToggle(m.Name)))
        {
            VestigoModule module = Assert.Single(ModuleRegistry.All, m => m.Name == definition.Name);
            Assert.Equal(module.EnabledByDefault, definition.DefaultOn);
            foreach (string dependency in module.Dependencies)
            {
                Assert.True(IsAncestor(dependency, definition.Name), $"{definition.Name} must be nested below {dependency}.");
            }
        }

        Assert.False(ModuleSelection.Defaults()[ModuleSelection.SoftwareUninstall]);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.ScheduledTaskChanges]);
        Assert.Equal("ScheduledTasks", ModuleSelection.Find(ModuleSelection.ScheduledTaskChanges)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.AudioSetDefault]);
        Assert.Equal("Audio", ModuleSelection.Find(ModuleSelection.AudioSetDefault)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.BootConfigurationChanges]);
        Assert.Equal("System", ModuleSelection.Find(ModuleSelection.BootConfigurationChanges)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.UacChanges]);
        Assert.Equal("System", ModuleSelection.Find(ModuleSelection.UacChanges)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.SystemReboot]);
        Assert.Equal("System", ModuleSelection.Find(ModuleSelection.SystemReboot)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DesktopScreenshots]);
        Assert.Equal("Desktop", ModuleSelection.Find(ModuleSelection.DesktopScreenshots)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DesktopWindowPlacement]);
        Assert.Equal("Desktop", ModuleSelection.Find(ModuleSelection.DesktopWindowPlacement)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DesktopDisplayLayout]);
        Assert.Equal("Desktop", ModuleSelection.Find(ModuleSelection.DesktopDisplayLayout)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DiagnosticsCaptureProbes]);
        Assert.Equal("Diagnostics", ModuleSelection.Find(ModuleSelection.DiagnosticsCaptureProbes)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DiagnosticsNetworkProbes]);
        Assert.Equal("Diagnostics", ModuleSelection.Find(ModuleSelection.DiagnosticsNetworkProbes)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DiagnosticsAudioPlayback]);
        Assert.Equal("Diagnostics", ModuleSelection.Find(ModuleSelection.DiagnosticsAudioPlayback)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DiagnosticsProcessDumps]);
        Assert.Equal("Diagnostics", ModuleSelection.Find(ModuleSelection.DiagnosticsProcessDumps)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DiagnosticsKernelDumpStaging]);
        Assert.Equal("Diagnostics", ModuleSelection.Find(ModuleSelection.DiagnosticsKernelDumpStaging)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.DiagnosticsEvidenceBundles]);
        Assert.Equal("Diagnostics", ModuleSelection.Find(ModuleSelection.DiagnosticsEvidenceBundles)?.Parent);
        Assert.False(ModuleSelection.Defaults()["Performance"]);
        Assert.Equal("Jobs", ModuleSelection.Find("Performance")?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.PerformanceKernelTrace]);
        Assert.Equal("Performance", ModuleSelection.Find(ModuleSelection.PerformanceKernelTrace)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.PerformanceRawEtlCapture]);
        Assert.Equal("Performance", ModuleSelection.Find(ModuleSelection.PerformanceRawEtlCapture)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.PerformanceStorageProbes]);
        Assert.Equal("Performance", ModuleSelection.Find(ModuleSelection.PerformanceStorageProbes)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.PerformancePacketDropCapture]);
        Assert.Equal("Performance", ModuleSelection.Find(ModuleSelection.PerformancePacketDropCapture)?.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.SelfUpdate]);
        Assert.Equal("Updates", ModuleSelection.Find(ModuleSelection.SelfUpdate)?.Parent);
        Assert.True(ModuleSelection.Defaults()["Updates"]);
    }

    private static void VestigoModuleNames()
    {
        Assert.Equal(
            ModuleRegistry.All.Select(m => m.Name).OrderBy(n => n),
            ModuleSelection.All.Where(m => !ModuleSelection.IsOptionToggle(m.Name)).Select(m => m.Name).OrderBy(n => n));
    }

    private static bool IsAncestor(string ancestor, string name)
    {
        for (string? parent = ModuleSelection.Find(name)?.Parent; parent is not null; parent = ModuleSelection.Find(parent)?.Parent)
        {
            if (parent == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public void Merge_WritesModulesAndAllowUninstall_KeepingOtherKeys()
    {
        const string existing = """
            { "Vestigo": { "SymbolServer": "https://sym", "Modules": { "Logs": { "Enabled": false, "Extra": 1 } } }, "Serilog": {} }
            """;
        Dictionary<string, bool> states = new()
        {
            ["Processes"] = true,
            ["Logs"] = true,
            ["SoftwareUninstall"] = true,
            ["Audio"] = true,
            ["AudioSetDefault"] = true,
            ["BootConfigurationChanges"] = true,
            ["UacChanges"] = true,
            ["SystemReboot"] = true,
            ["Desktop"] = true,
            ["DesktopScreenshots"] = true,
            ["Updates"] = true,
            ["SelfUpdate"] = true
        };

        string merged = ListenSettings.Merge(existing, Open(), states);
        IDictionary<string, bool> read = ModuleSelection.ReadExisting(merged);

        Assert.True(read["Processes"]);
        Assert.True(read["Logs"]);
        Assert.True(read["SoftwareUninstall"]);
        Assert.True(read["Audio"]);
        Assert.True(read["AudioSetDefault"]);
        Assert.True(read["BootConfigurationChanges"]);
        Assert.True(read["UacChanges"]);
        Assert.True(read["SystemReboot"]);
        Assert.True(read["Desktop"]);
        Assert.True(read["DesktopScreenshots"]);
        Assert.True(read["Updates"]);
        Assert.True(read["SelfUpdate"]);
        Assert.Contains("\"SymbolServer\"", merged);
        Assert.Contains("\"Extra\": 1", merged);
        Assert.Contains("\"Serilog\"", merged);
        Assert.Contains("\"ApiTokens\": []", merged);
        Assert.Contains("\"AllowSetDefault\": true", merged);
        Assert.Contains("\"AllowBootConfigurationChanges\": true", merged);
        Assert.Contains("\"AllowUacChanges\": true", merged);
        Assert.Contains("\"AllowReboot\": true", merged);
        Assert.Contains("\"AllowScreenshots\": true", merged);
        Assert.Contains("\"AllowSelfUpdate\": true", merged);
    }

    [Fact]
    public void Merge_MatchesKeysCaseInsensitively_WithoutDuplicates()
    {
        const string existing = """
            { "Vestigo": { "modules": { "processes": { "enabled": false } }, "software": { "allowuninstall": false }, "system": { "allowbootconfigurationchanges": false, "allowreboot": false }, "desktop": { "allowscreenshots": false } } }
            """;

        string merged = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool>
            {
                ["Processes"] = true,
                ["SoftwareUninstall"] = true,
                ["BootConfigurationChanges"] = true,
                ["SystemReboot"] = true,
                ["DesktopScreenshots"] = true
            });

        Assert.Contains("\"enabled\": true", merged);
        Assert.Contains("\"allowuninstall\": true", merged);
        Assert.Contains("\"allowbootconfigurationchanges\": true", merged);
        Assert.Contains("\"allowreboot\": true", merged);
        Assert.Contains("\"allowscreenshots\": true", merged);
        Assert.DoesNotContain("\"Enabled\"", merged);
        Assert.DoesNotContain("\"Modules\"", merged);
        Assert.DoesNotContain("\"AllowUninstall\"", merged);
        Assert.DoesNotContain("\"AllowBootConfigurationChanges\"", merged);
        Assert.DoesNotContain("\"AllowScreenshots\"", merged);
        Assert.True(ModuleSelection.ReadExisting(merged)["Processes"]);
        Assert.True(ModuleSelection.ReadExisting(merged)["DesktopScreenshots"]);
    }

    [Fact]
    public void Merge_WithoutModules_LeavesModulesAlone()
    {
        string merged = ListenSettings.Merge("""{ "Vestigo": { "Modules": { "Devices": { "Enabled": true } } } }""", Open());

        Assert.True(ModuleSelection.ReadExisting(merged)["Devices"]);
    }

    [Fact]
    public void ReadExisting_OnlyReturnsMentionedModules()
    {
        Assert.Empty(ModuleSelection.ReadExisting(null));
        Assert.Empty(ModuleSelection.ReadExisting("not json"));
        Assert.Empty(ModuleSelection.ReadExisting("""{ "Vestigo": { "ListenPort": 1 } }"""));

        IDictionary<string, bool> read = ModuleSelection.ReadExisting(
            """{ "Vestigo": { "Modules": { "devices": { "Enabled": true }, "Bogus": { "Enabled": true } }, "Software": { "AllowUninstall": false }, "Audio": { "AllowSetDefault": true }, "System": { "AllowBootConfigurationChanges": true, "AllowUacChanges": true, "AllowReboot": true }, "Desktop": { "AllowScreenshots": true } } }""");

        Assert.Equal(7, read.Count);
        Assert.True(read["Devices"]);
        Assert.False(read["SoftwareUninstall"]);
        Assert.True(read["AudioSetDefault"]);
        Assert.True(read["BootConfigurationChanges"]);
        Assert.True(read["UacChanges"]);
        Assert.True(read["SystemReboot"]);
        Assert.True(read["DesktopScreenshots"]);
    }

    [Fact]
    public void ShouldWriteFeatureState_OmitsUnselectedNewDesktopScreenshots()
    {
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.DesktopScreenshots));
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.DesktopWindowPlacement));
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.DesktopDisplayLayout));
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.DesktopSessions));
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.SystemReboot));
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.SystemAutoLogon));
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.SystemInteractiveLogon));
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.PerformancePacketDropCapture));
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.DiagnosticsEvidenceBundles));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DiagnosticsEvidenceBundles, requestIsExplicit: false, currentlyInstalled: false));
        Assert.True(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DiagnosticsEvidenceBundles, requestIsExplicit: true, currentlyInstalled: false));
        Assert.False(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.AudioSetDefault));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DesktopWindowPlacement, requestIsExplicit: false, currentlyInstalled: false));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DesktopDisplayLayout, requestIsExplicit: false, currentlyInstalled: false));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DesktopScreenshots, requestIsExplicit: false, currentlyInstalled: false));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.SystemReboot, requestIsExplicit: false, currentlyInstalled: false));
        Assert.True(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.SystemReboot, requestIsExplicit: true, currentlyInstalled: false));
        Assert.True(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DesktopScreenshots, requestIsExplicit: true, currentlyInstalled: false));
        Assert.True(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DesktopScreenshots, requestIsExplicit: false, currentlyInstalled: true));
        Assert.True(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.AudioSetDefault, requestIsExplicit: false, currentlyInstalled: false));
        Assert.True(ModuleSelection.ShouldWriteFeatureState("Desktop", requestIsExplicit: false, currentlyInstalled: false));
        Assert.False(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true));
        Assert.True(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: true, requestIsAbsent: true));
        Assert.True(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: false));
    }

    [Fact]
    public void ExplicitModulePropertyZero_IsWritten_OmittedPropertyIsPreserved()
    {
        Assert.True(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: "0"));
        Assert.False(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: null));
        Assert.False(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: ""));
        Assert.False(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: "1"));

        bool explicitZero = ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: "0");
        bool omitted = ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: null);
        Assert.True(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DiagnosticsEvidenceBundles, explicitZero, currentlyInstalled: false));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(ModuleSelection.DiagnosticsEvidenceBundles, omitted, currentlyInstalled: false));

        const string existing = """
            { "Vestigo": { "Diagnostics": { "AllowEvidenceBundles": true } } }
            """;
        string cleared = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool> { [ModuleSelection.DiagnosticsEvidenceBundles] = false });
        Assert.False(ModuleSelection.ReadExisting(cleared)[ModuleSelection.DiagnosticsEvidenceBundles]);

        string kept = ListenSettings.Merge(existing, Open(), new Dictionary<string, bool>());
        Assert.True(ModuleSelection.ReadExisting(kept)[ModuleSelection.DiagnosticsEvidenceBundles]);
    }

    [Fact]
    public void ExplicitZero_DisablesPreservedToggle_OmittedPropertyKeepsIt()
    {
        Assert.True(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: "0"));
        Assert.True(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: " 0 "));
        Assert.False(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: null));
        Assert.False(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: ""));
        Assert.False(ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: "1"));

        Assert.True(ModuleSelection.ShouldWriteFeatureState(
            ModuleSelection.DiagnosticsEvidenceBundles,
            requestIsExplicit: ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: "0"),
            currentlyInstalled: false));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(
            ModuleSelection.DiagnosticsEvidenceBundles,
            requestIsExplicit: ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: null),
            currentlyInstalled: false));
        Assert.True(ModuleSelection.ShouldWriteFeatureState(
            ModuleSelection.SystemReboot,
            requestIsExplicit: ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: "0"),
            currentlyInstalled: false));
        Assert.False(ModuleSelection.ShouldWriteFeatureState(
            ModuleSelection.DesktopScreenshots,
            requestIsExplicit: ModuleSelection.IsExplicitFeatureRequest(currentlyInstalled: false, requestIsAbsent: true, propertyValue: null),
            currentlyInstalled: false));

        const string existing = """
            { "Vestigo": { "Diagnostics": { "AllowEvidenceBundles": true }, "System": { "AllowReboot": true }, "Modules": { "Diagnostics": { "Enabled": true }, "System": { "Enabled": true } } } }
            """;

        string kept = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool> { ["Diagnostics"] = true, ["System"] = true });
        Assert.True(ModuleSelection.ReadExisting(kept)["DiagnosticsEvidenceBundles"]);
        Assert.True(ModuleSelection.ReadExisting(kept)["SystemReboot"]);

        string disabled = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool>
            {
                ["Diagnostics"] = true,
                ["System"] = true,
                [ModuleSelection.DiagnosticsEvidenceBundles] = false,
                [ModuleSelection.SystemReboot] = false
            });
        Assert.False(ModuleSelection.ReadExisting(disabled)["DiagnosticsEvidenceBundles"]);
        Assert.False(ModuleSelection.ReadExisting(disabled)["SystemReboot"]);
    }

    [Fact]
    public void Merge_WithoutSystemReboot_KeepsExistingAllowReboot()
    {
        const string existing = """
            { "Vestigo": { "System": { "AllowReboot": true }, "Modules": { "System": { "Enabled": true } } } }
            """;

        string merged = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool> { ["System"] = true });

        Assert.True(ModuleSelection.ReadExisting(merged)["SystemReboot"]);
        Assert.DoesNotContain("SystemReboot=", ModuleSelection.Serialize(new Dictionary<string, bool> { ["System"] = true }));
    }

    [Fact]
    public void Merge_WithoutSystemAutoLogon_KeepsExistingAllowAutoLogonChanges()
    {
        const string existing = """
            { "Vestigo": { "System": { "AllowAutoLogonChanges": true, "AllowInteractiveLogon": true }, "Modules": { "System": { "Enabled": true } } } }
            """;

        string merged = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool> { ["System"] = true });

        Assert.True(ModuleSelection.ReadExisting(merged)["SystemAutoLogon"]);
        Assert.True(ModuleSelection.ReadExisting(merged)["SystemInteractiveLogon"]);
        Assert.DoesNotContain("SystemAutoLogon=", ModuleSelection.Serialize(new Dictionary<string, bool> { ["System"] = true }));
        Assert.DoesNotContain("SystemInteractiveLogon=", ModuleSelection.Serialize(new Dictionary<string, bool> { ["System"] = true }));
    }

    [Fact]
    public void Merge_WithoutDesktopScreenshots_KeepsExistingAllowScreenshots()
    {
        const string existing = """
            { "Vestigo": { "Desktop": { "AllowScreenshots": true }, "Modules": { "Desktop": { "Enabled": true } } } }
            """;

        string merged = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool> { ["Desktop"] = true });

        Assert.True(ModuleSelection.ReadExisting(merged)["DesktopScreenshots"]);
        Assert.DoesNotContain("DesktopScreenshots=", ModuleSelection.Serialize(new Dictionary<string, bool> { ["Desktop"] = true }));
    }

    [Fact]
    public void Merge_WithoutEvidenceBundles_KeepsExistingAllowEvidenceBundles()
    {
        const string existing = """
            { "Vestigo": { "Diagnostics": { "AllowEvidenceBundles": true }, "Modules": { "Diagnostics": { "Enabled": true } } } }
            """;

        string merged = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool> { ["Diagnostics"] = true });

        Assert.True(ModuleSelection.ReadExisting(merged)["DiagnosticsEvidenceBundles"]);
        Assert.DoesNotContain("DiagnosticsEvidenceBundles=", ModuleSelection.Serialize(new Dictionary<string, bool> { ["Diagnostics"] = true }));
    }

    [Fact]
    public void Merge_WithoutPacketDrop_KeepsExistingAllowPacketDropCapture()
    {
        const string existing = """
            { "Vestigo": { "Performance": { "AllowPacketDropCapture": true }, "Modules": { "Jobs": { "Enabled": true }, "Performance": { "Enabled": true } } } }
            """;

        string merged = ListenSettings.Merge(
            existing,
            Open(),
            new Dictionary<string, bool> { ["Jobs"] = true, ["Performance"] = true });

        Assert.True(ModuleSelection.ReadExisting(merged)["PerformancePacketDropCapture"]);
        Assert.DoesNotContain("PerformancePacketDropCapture=", ModuleSelection.Serialize(new Dictionary<string, bool> { ["Performance"] = true }));
    }

    [Fact]
    public void CustomActionData_RoundTrips()
    {
        IDictionary<string, bool> states = ModuleSelection.Defaults();
        states["Processes"] = true;

        IDictionary<string, bool> parsed = ModuleSelection.Parse(ModuleSelection.Serialize(states));

        Assert.Equal(states.Count, parsed.Count);
        foreach (KeyValuePair<string, bool> pair in states)
        {
            Assert.Equal(pair.Value, parsed[pair.Key]);
        }

        Assert.Empty(ModuleSelection.Parse("Bogus=1;Trace=2;=1;Trace"));
    }

    [Fact]
    public void OpenServerWithPowerfulModules_ProducesValidConfigWithWarningOnly()
    {
        Dictionary<string, bool> states = new() { ["Processes"] = true, ["SoftwareUninstall"] = true };
        string merged = ListenSettings.Merge(null, Open(), states);

        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(merged)))
            .Build();
        Vestigo.Configuration.VestigoOptions options = new();
        configuration.GetSection("Vestigo").Bind(options);

        options.Validate();
        ModuleRegistry.ValidateConfiguration(options);
        Assert.True(options.IsBoundBeyondLoopback);
        Assert.NotNull(ModuleRegistry.GetPrivilegedModuleWarning(options));
        Assert.Contains(ModuleRegistry.Enabled(options), m => m.Name == "Processes");
    }
}
