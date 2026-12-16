using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

using Microsoft.Extensions.Configuration;

using ModelContextProtocol.Server;

using Vestigo.Configuration;
using Vestigo.Extensibility;
using Vestigo.Modules;
using Vestigo.Plugins;
using Vestigo.SystemInfo;
using Vestigo.Updates;

namespace Vestigo.Server.Tests;

public class HostCapabilitiesTests
{
    private const string ApiToken = "sentinel-api-" + "placeholder";
    private const string SymbolSecret = "sentinel-symbol-" + "placeholder";
    private const string TlsPassword = "sentinel-tls-" + "placeholder";
    private const string RootPath = @"C:\vestigo-test-root-path\data";
    private const string PluginPath = "/var/lib/vestigo-plugin-dir";
    private const string ClientHost = "vestigo-evil-client.example";
    private const string ClientAddress = "203.0.113.55";
    private const string OtherHost = "vestigo-remote-host.example";
    private const string OtherAddress = "198.51.100.23";
    private const string ListenerAddress = "192.0.2.10";

    [Fact]
    public void GetSystemInfo_UsesInterfaceDefaultsAndRuntimeArchitecture()
    {
        SystemInfoResult value = Info(new BarePlatform { MachineName = "TEST-PC" });

        Assert.Equal("TEST-PC", value.MachineName);
        Assert.Equal("TEST-PC", value.NetBiosName);
        Assert.Null(value.DnsHostName);
        Assert.Null(value.DnsDomain);
        Assert.Null(value.Fqdn);
        Assert.Equal(RuntimeInformation.OSArchitecture.ToString(), value.OsArchitecture);
        Assert.Equal(RuntimeInformation.ProcessArchitecture.ToString(), value.ProcessArchitecture);
        Assert.Equal(Environment.Version.ToString(), value.DotNetVersion);
        Assert.True(ToolAttribute(nameof(SystemTools.GetSystemInfo)).UseStructuredContent);
        Assert.True(ToolAttribute(nameof(SystemTools.GetHostCapabilities)).UseStructuredContent);
    }

    [Fact]
    public void GetSystemInfo_NullsABlankDnsSuffixAndKeepsTheHostFqdn()
    {
        SystemInfoResult value = Info(new IdentityPlatform
        {
            MachineName = "WORKGROUP-PC",
            NetBiosName = "WORKGROUP-PC",
            DnsHostName = "workgroup-pc",
            DnsDomain = " ",
            Fqdn = "workgroup-pc"
        });

        Assert.Equal("WORKGROUP-PC", value.MachineName);
        Assert.Equal("WORKGROUP-PC", value.NetBiosName);
        Assert.Equal("workgroup-pc", value.DnsHostName);
        Assert.Null(value.DnsDomain);
        Assert.Equal("workgroup-pc", value.Fqdn);
    }

    [Fact]
    public void GetSystemInfo_ReportsDomainNames()
    {
        SystemInfoResult value = Info(new IdentityPlatform
        {
            MachineName = "LAB-PC",
            NetBiosName = "LAB-PC",
            DnsHostName = "lab-pc",
            DnsDomain = "corp.example",
            Fqdn = "lab-pc.corp.example",
            BuildVersion = 26100
        });

        Assert.Equal("LAB-PC", value.MachineName);
        Assert.Equal("LAB-PC", value.NetBiosName);
        Assert.Equal("lab-pc", value.DnsHostName);
        Assert.Equal("corp.example", value.DnsDomain);
        Assert.Equal("lab-pc.corp.example", value.Fqdn);
        Assert.Equal(26100, value.Build);
        Assert.Equal(RuntimeInformation.OSArchitecture.ToString(), value.OsArchitecture);
    }

    [Fact]
    public void ComposeFqdn_OmitsAnEmptySuffix_AndJoinsASuffix()
    {
        Assert.Null(WindowsVersionPlatform.NormalizeDnsDomain("  "));
        Assert.Equal("lab-pc", WindowsVersionPlatform.ComposeFqdn(null, " lab-pc ", " "));
        Assert.Equal("lab-pc", WindowsVersionPlatform.ComposeFqdn("", "lab-pc", null));
        Assert.Equal("corp.example", WindowsVersionPlatform.NormalizeDnsDomain(" corp.example "));
        Assert.Equal("lab-pc.corp.example", WindowsVersionPlatform.ComposeFqdn(null, "lab-pc", "corp.example"));
        Assert.Equal("reported.example", WindowsVersionPlatform.ComposeFqdn(" reported.example ", "other", "elsewhere"));
    }

    [Fact]
    public void PhysicalNames_FallBackWithoutThrowing()
    {
        WindowsVersionPlatform platform = new();

        Assert.False(string.IsNullOrWhiteSpace(platform.NetBiosName));
        Assert.False(string.IsNullOrWhiteSpace(platform.DnsHostName));
        Assert.False(string.IsNullOrWhiteSpace(platform.Fqdn));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Environment.MachineName, platform.NetBiosName);
            Assert.Null(platform.DnsDomain);
            Assert.Equal(platform.DnsHostName, platform.Fqdn);
        }
        else if (platform.DnsDomain is { } domain)
        {
            Assert.EndsWith(domain, platform.Fqdn, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.Equal(platform.DnsHostName, platform.Fqdn);
        }
    }

    [Fact]
    public void GetHostCapabilities_OmitsSecretsAndGatesForDisabledModules()
    {
        DateTimeOffset started = new(2026, 4, 1, 12, 0, 0, TimeSpan.Zero);
        (HostCapabilitiesService service, VestigoOptions options) = Capabilities(started, processes: false, desktop: false);
        OperationResult<HostCapabilitiesResult> result = new SystemTools(new SystemService(new IdentityPlatform
        {
            MachineName = "LAB-PC",
            NetBiosName = "LAB-PC",
            DnsHostName = "lab-pc",
            DnsDomain = "corp.example",
            Fqdn = "lab-pc.corp.example",
            BuildVersion = 26100
        }, options), service).GetHostCapabilities();

        Assert.True(result.Success);
        HostCapabilitiesResult value = result.Value!;
        Assert.Equal("LAB-PC", value.Identity.NetBiosName);
        Assert.Equal("lab-pc.corp.example", value.Identity.Fqdn);
        Assert.Equal("corp.example", value.Identity.DnsDomain);
        Assert.Equal(26100, value.Identity.OsBuild);
        Assert.Equal("4.5.6", value.Vestigo.Version);
        Assert.True(value.Vestigo.AuthenticationEnabled);
        Assert.Equal("Certificate", value.Vestigo.TlsMode);
        Assert.Equal(started, value.Vestigo.StartedAtUtc);
        Assert.Equal(Environment.Version.ToString(), value.ExecutionIdentity.DotNetVersion);
        Assert.Equal(RuntimeInformation.ProcessArchitecture.ToString(), value.ExecutionIdentity.ProcessArchitecture);
        Assert.Equal(2u, value.Sessions.ConsoleSessionId);
        Assert.Equal("unlocked", value.Sessions.ConsoleLockState);
        Assert.True(value.Sessions.ConsoleHasToken);
        Assert.Equal(1, value.Sessions.ActiveCount);
        Assert.Equal(1, value.Sessions.DisconnectedCount);
        Assert.Equal(3, value.Sessions.Summaries.Count);
        Assert.Contains(value.Sessions.Summaries, session => session.UserName == @"LAB\console" && session.IsConsole);
        Assert.True(value.ExecutionContexts.Service);
        Assert.True(value.ExecutionContexts.Interactive);
        Assert.True(value.ExecutionContexts.InteractiveElevated);
        Assert.False(value.ExecutionContexts.SessionTargeting.Enabled);
        Assert.Empty(value.ExecutionContexts.SessionTargeting.TargetableSessionIds);
        Assert.False(value.ExecutionContexts.ManagedDesktops);
        Assert.Equal(["System", "Software", "ScheduledTasks", "Playwright"], value.Modules.Enabled);
        Assert.Equal(["Files", "Updates", "Processes", "Desktop"], value.Modules.Disabled);
        PluginModuleSummary plugin = Assert.Single(value.Modules.Plugins);
        Assert.Equal("playwright", plugin.Id);
        Assert.Equal("0.0.85", plugin.Version);
        Assert.Equal(["Playwright"], plugin.Modules);
        Assert.True(value.ActionGates["system.allowReboot"]);
        Assert.False(value.ActionGates["system.allowInteractiveLogon"]);
        Assert.True(value.ActionGates["software.allowUninstall"]);
        Assert.False(value.ActionGates["scheduledTasks.allowChanges"]);
        Assert.DoesNotContain("processes.allowPathLookup", value.ActionGates.Keys);
        Assert.DoesNotContain("processes.allowSessionTargeting", value.ActionGates.Keys);
        Assert.DoesNotContain("desktop.allowScreenshots", value.ActionGates.Keys);
        Assert.DoesNotContain("desktop.allowDesktopSessions", value.ActionGates.Keys);
        Assert.DoesNotContain("updates.allowSelfUpdate", value.ActionGates.Keys);
        Assert.Equal("FixedVolumes", value.Restrictions.VolumeRootMode);
        Assert.Equal("lab", Assert.Single(value.Restrictions.Roots).Name);
        Assert.Contains("Read", value.Restrictions.Roots[0].Access);
        Assert.Equal(3, value.Restrictions.MaxConcurrentJobs);
        Assert.Equal(1024, value.Restrictions.MaxJobOutputBytes);
        Assert.Equal(2048, value.Restrictions.MaxJobReadBytes);
        AssertSecretsAbsent(result);
    }

    [Fact]
    public void GetHostCapabilities_IncludesGatesWhenProcessesDesktopAndUpdatesAreEnabled()
    {
        (HostCapabilitiesService service, _) = Capabilities(DateTimeOffset.UnixEpoch, processes: true, desktop: true, updates: true);
        HostCapabilitiesResult value = service.GetHostCapabilities().Value!;

        Assert.True(value.ActionGates["processes.allowPathLookup"]);
        Assert.True(value.ActionGates["processes.allowSessionTargeting"]);
        Assert.True(value.ActionGates["desktop.allowScreenshots"]);
        Assert.True(value.ActionGates["desktop.allowDesktopSessions"]);
        Assert.True(value.ActionGates["updates.allowSelfUpdate"]);
        Assert.True(value.ExecutionContexts.SessionTargeting.Enabled);
        Assert.Equal([2u, 3u], value.ExecutionContexts.SessionTargeting.TargetableSessionIds);
        Assert.True(value.ExecutionContexts.ManagedDesktops);
        Assert.Contains("Processes", value.Modules.Enabled);
        Assert.Contains("Desktop", value.Modules.Enabled);
        Assert.Contains("Updates", value.Modules.Enabled);
        Assert.DoesNotContain("Files", value.Modules.Enabled);
        AssertSecretsAbsent(service.GetHostCapabilities());
    }

    [Fact]
    public void GetHostCapabilities_DerivesConsoleLockFromTheSingleSessionSnapshot()
    {
        SnapshotSessions locked = new(ConsoleSnapshot("locked"));
        HostCapabilitiesResult value = ReadCapabilities(locked).Value!;

        Assert.Equal(1, locked.Reads);
        Assert.Equal(0, locked.ConsoleLockReads);
        Assert.Equal("locked", value.Sessions.ConsoleLockState);
        Assert.Equal("locked", Assert.Single(value.Sessions.Summaries, session => session.IsConsole).LockState);

        SnapshotSessions blank = new(ConsoleSnapshot(" "));
        Assert.Equal("unknown", ReadCapabilities(blank).Value!.Sessions.ConsoleLockState);
        Assert.Equal(1, blank.Reads);
        Assert.Equal(0, blank.ConsoleLockReads);

        SnapshotSessions missing = new(SessionSnapshot.Ok(
            9,
            false,
            [
                new RawLogonSession(2, "Console", 0, @"LAB\other", null, null, null, null, "Console", "unlocked", true)
            ]));
        Assert.Equal("unknown", ReadCapabilities(missing).Value!.Sessions.ConsoleLockState);
        Assert.Equal(1, missing.Reads);
        Assert.Equal(0, missing.ConsoleLockReads);
    }

    [Fact]
    public void GetHostCapabilities_DefaultsWhenRuntimeMetadataIsOmitted()
    {
        VestigoOptions options = new();
        HostCapabilitiesService service = new(new SystemService(new BarePlatform(), options), options, sessions: new FakeSessions());

        OperationResult<HostCapabilitiesResult> result = service.GetHostCapabilities();

        Assert.True(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Value!.Vestigo.Version));
        Assert.Contains(result.Value.Modules.Enabled, name => name == "System");
        Assert.DoesNotContain("processes.allowSessionTargeting", result.Value.ActionGates.Keys);
        Assert.Contains("updates.allowSelfUpdate", result.Value.ActionGates.Keys);
        Assert.False(result.Value.ActionGates["updates.allowSelfUpdate"]);
    }

    [Fact]
    public void GetHostCapabilities_FailsWhenTheServiceWasNotInjected()
    {
        OperationResult<HostCapabilitiesResult> result = new SystemTools(new SystemService(new BarePlatform(), new VestigoOptions()))
            .GetHostCapabilities();

        Assert.False(result.Success);
        Assert.Equal("capabilities_unavailable", result.ErrorCode);
    }

    private static SystemInfoResult Info(ISystemPlatform platform) =>
        new SystemTools(new SystemService(platform, new VestigoOptions())).GetSystemInfo().Value!;

    private static OperationResult<HostCapabilitiesResult> ReadCapabilities(ISessionPlatform sessions) =>
        new HostCapabilitiesService(new SystemService(new BarePlatform(), new VestigoOptions()), new VestigoOptions(), sessions)
            .GetHostCapabilities();

    private static SessionSnapshot ConsoleSnapshot(string? lockState) =>
        SessionSnapshot.Ok(
            2,
            true,
            [
                new RawLogonSession(2, "Console", 0, @"LAB\console", null, null, null, null, "Console", lockState, true)
            ]);

    private static (HostCapabilitiesService Service, VestigoOptions Options) Capabilities(
        DateTimeOffset started,
        bool processes,
        bool desktop,
        bool updates = false)
    {
        ExternalModuleAdapter plugin = new(
            new PluginFeature("Playwright"),
            "playwright",
            "0.0.85",
            new PluginContext(new ConfigurationBuilder().Build(), PluginPath, false));
        List<Modules.VestigoModule> all =
        [
            new NamedModule("System"),
            new NamedModule("Files"),
            new NamedModule("Updates"),
            new NamedModule("Processes", enabledByDefault: false),
            new NamedModule("Desktop", enabledByDefault: false),
            new NamedModule("Software"),
            new NamedModule("ScheduledTasks"),
            plugin
        ];
        VestigoOptions options = new()
        {
            ApiTokens = [ApiToken],
            Tls = new TlsOptions { Mode = TlsMode.Certificate, CertificatePassword = TlsPassword },
            SymbolServerAuth = new SymbolServerAuthOptions { Secret = SymbolSecret },
            VolumeRoots = VolumeRootMode.FixedVolumes,
            Roots =
            [
                new RootDefinition { Name = "lab", Path = RootPath, Access = RootAccess.Read | RootAccess.Write }
            ],
            MaxConcurrentJobs = 3,
            MaxJobOutputBytes = 1024,
            MaxJobReadBytes = 2048,
            Modules = new Dictionary<string, ModuleSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["Files"] = new() { Enabled = false },
                ["Updates"] = new() { Enabled = updates },
                ["Processes"] = new() { Enabled = processes },
                ["Desktop"] = new() { Enabled = desktop },
                ["Playwright"] = new() { Enabled = true },
                ["Trace"] = new() { Enabled = false }
            },
            System = { AllowReboot = true, AllowInteractiveLogon = false },
            Software = { AllowUninstall = true },
            ScheduledTasks = { AllowChanges = false },
            Processes = { AllowPathLookup = true, AllowSessionTargeting = true },
            Desktop = { AllowScreenshots = true, AllowDesktopSessions = true },
            Updates = { AllowSelfUpdate = true }
        };
        IdentityPlatform platform = new()
        {
            MachineName = "LAB-PC",
            NetBiosName = "LAB-PC",
            DnsHostName = "lab-pc",
            DnsDomain = "corp.example",
            Fqdn = "lab-pc.corp.example",
            BuildVersion = 26100
        };
        HostRuntimeMetadata runtime = new(started, all, ModuleRegistry.Enabled(options, all));
        HostCapabilitiesService service = new(
            new SystemService(platform, options),
            options,
            new FakeSessions(),
            new FakeVersions("4.5.6"),
            runtime);
        return (service, options);
    }

    private static void AssertSecretsAbsent(OperationResult<HostCapabilitiesResult> result)
    {
        JsonSerializerOptions web = new(JsonSerializerDefaults.Web);
        string json = JsonSerializer.Serialize(result, web) + JsonSerializer.Serialize(result);
        foreach (string secret in new[]
        {
            ApiToken, SymbolSecret, TlsPassword, "vestigo-test-root-path-7f3c9a", "vestigo-plugin-dir-7f3c9a",
            ClientHost, ClientAddress, OtherHost, OtherAddress, ListenerAddress, "listener-host"
        })
        {
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        }
    }

    private static McpServerToolAttribute ToolAttribute(string name) =>
        typeof(SystemTools).GetMethod(name)!.GetCustomAttribute<McpServerToolAttribute>()!;

    private sealed class FakeVersions(string version) : IInstalledVersionSource
    {
        public InstalledVersion Read() => new(version, "test");
    }

    private sealed class FakeSessions : ISessionPlatform
    {
        public SessionSnapshot Read() => SessionSnapshot.Ok(
            2,
            true,
            [
                new RawLogonSession(0, "Services", 1, null, null, null, null, null, "Services", "not_applicable", false),
                new RawLogonSession(
                    2, "Console", 0, @"LAB\console", DateTimeOffset.UnixEpoch,
                    ClientHost, ClientAddress, 0, "Console", "unlocked", true),
                new RawLogonSession(
                    3, "RDP-Tcp#1", 4, @"LAB\remote", DateTimeOffset.UnixEpoch,
                    OtherHost, OtherAddress, 2, "RDP-Tcp#1", "not_applicable", true),
                new RawLogonSession(
                    4, "RDP-Tcp", 6, null, null, "listener-host", ListenerAddress, 2, "RDP-Tcp", "not_applicable", false)
            ]);

        public SessionTokenRead ReadToken(uint sessionId) =>
            sessionId == 2
                ? new SessionTokenRead(true, "limited", true, "0x1:2")
                : new SessionTokenRead(false, null, null, null);

        public ConsoleLockRead ReadConsoleLock() =>
            throw new InvalidOperationException("Host capabilities must read the console lock from the session snapshot.");
    }

    /// <summary>
    ///     Returns a fixed snapshot. <see cref="ReadConsoleLock" /> records a second enumeration
    ///     and reports a different state so a caller that uses it cannot pass.
    /// </summary>
    private sealed class SnapshotSessions(SessionSnapshot snapshot) : ISessionPlatform
    {
        public int Reads { get; private set; }

        public int ConsoleLockReads { get; private set; }

        public SessionSnapshot Read()
        {
            Reads++;
            return snapshot;
        }

        public SessionTokenRead ReadToken(uint sessionId) => new(false, null, null, null);

        public ConsoleLockRead ReadConsoleLock()
        {
            ConsoleLockReads++;
            return ConsoleLockRead.Ok("unlocked", snapshot.ConsoleSessionId, true, @"LAB\console");
        }
    }

    private sealed class NamedModule(string name, bool enabledByDefault = true) : Modules.VestigoModule
    {
        public override string Name => name;
        public override string Description => name;
        public override IReadOnlyList<Type> ToolTypes { get; } = [];
        public override bool EnabledByDefault => enabledByDefault;
    }

    private sealed class PluginFeature(string name) : Vestigo.Extensibility.VestigoModule
    {
        public override string Name => name;
        public override string Description => name;
        public override IReadOnlyList<Type> ToolTypes { get; } = [];
    }

    private class BarePlatform : ISystemPlatform
    {
        public string MachineName { get; set; } = "TEST-PC";
        public string Name { get; set; } = "Windows 11";
        public string Edition { get; set; } = "Pro";
        public string DisplayVersion { get; set; } = "24H2";
        public string VersionString { get; set; } = "Windows 11 Pro";
        public int MajorVersion { get; set; } = 10;
        public int MinorVersion { get; set; }
        public int? BuildVersion { get; set; } = 26100;
        public int RevisionVersion { get; set; } = 1;
        public bool IsWindows11 { get; set; } = true;
        public bool IsWindowsServer { get; set; }
        public bool IsGrandfathered { get; set; }
        public bool IsUacDisabled { get; set; }
        public string OsBits { get; set; } = "64";
        public string ProcessorBits { get; set; } = "64";
        public bool IsArm64 { get; set; }
        public bool IsRunningInUefiMode { get; set; } = true;
        public bool? IsSecureBootEnabled { get; set; } = false;
        public bool TestSigningConfigured { get; set; }
        public bool TestSigningActive { get; set; }
        public bool WhqlDeveloperTestMode { get; set; }
        public void SetTestSigning(bool enabled) { }
        public void SetWhqlDeveloperTestMode(bool enabled) { }
        public UacSettings ReadUac() => new(null, null, null, null);
        public void WriteUac(UacSettings settings) { }
    }

    private sealed class IdentityPlatform : BarePlatform, ISystemPlatform
    {
        public string? NetBiosName { get; init; }
        public string? DnsHostName { get; init; }
        public string? DnsDomain { get; init; }
        public string? Fqdn { get; init; }
    }
}
