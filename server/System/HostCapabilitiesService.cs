using System.Diagnostics;
using System.Runtime.InteropServices;

using Microsoft.Extensions.Hosting.WindowsServices;

using Vestigo.Configuration;
using Vestigo.Modules;
using Vestigo.Plugins;
using Vestigo.Processes;
using Vestigo.Security;
using Vestigo.Updates;

namespace Vestigo.SystemInfo;

/// <summary>
///     Builds the compact <c>get_host_capabilities</c> briefing.
///     Client names, client addresses, tokens, secrets, and filesystem paths are dropped here.
/// </summary>
public sealed class HostCapabilitiesService(
    SystemService system,
    VestigoOptions options,
    ISessionPlatform? sessions = null,
    IInstalledVersionSource? versions = null,
    HostRuntimeMetadata? runtime = null)
{
    public OperationResult<HostCapabilitiesResult> GetHostCapabilities()
    {
        try
        {
            return OperationResult<HostCapabilitiesResult>.Ok(Build());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return OperationResult<HostCapabilitiesResult>.Fail(
                "capabilities_unavailable",
                "Host capabilities could not be read.");
        }
    }

    private HostCapabilitiesResult Build()
    {
        (IReadOnlyList<VestigoModule> all, IReadOnlyList<VestigoModule> enabled, DateTimeOffset started) = ResolveRuntime();
        SystemInfoResult info = system.GetSystemInfo().Value!;
        (SessionOverviewSummary overview, bool interactive, bool elevated, IReadOnlyList<uint> targetable) = ReadSessions(sessions);
        bool processes = Contains(enabled, "Processes");
        bool targeting = processes && options.Processes.AllowSessionTargeting;
        ProcessTokenIdentity identity = ProcessIdentityReader.ReadCurrentProcess();
        string architecture = RuntimeInformation.ProcessArchitecture.ToString();
        string dotNet = Environment.Version.ToString();

        return new HostCapabilitiesResult(
            new HostIdentitySummary(
                info.NetBiosName,
                info.DnsHostName,
                info.DnsDomain,
                info.Fqdn,
                info.Name,
                info.Edition,
                info.DisplayVersion,
                info.Build,
                info.OsArchitecture),
            new VestigoHostSummary(
                ReadVersion(versions),
                RunningAsService(),
                Environment.ProcessId,
                CurrentSessionId(),
                options.AuthenticationEnabled,
                options.Tls.Mode.ToString(),
                started)
            {
                TunnelMode = options.Tunnel.Mode
            },
            new ExecutionIdentitySummary(
                identity.UserName,
                identity.UserSid,
                identity.Elevated,
                identity.IntegrityLevel,
                architecture,
                dotNet),
            overview,
            new ExecutionContextAvailability(
                Service: true,
                interactive,
                interactive && elevated,
                new SessionTargetingAvailability(targeting, targeting ? targetable : []),
                Contains(enabled, "Desktop") && options.Desktop.AllowDesktopSessions),
            DescribeModules(all, enabled),
            ActionGates(options, enabled),
            Restrictions(options));
    }

    private (IReadOnlyList<VestigoModule> All, IReadOnlyList<VestigoModule> Enabled, DateTimeOffset Started) ResolveRuntime()
    {
        if (runtime is not null)
        {
            return (runtime.AllModules, runtime.EnabledModules, runtime.StartedAtUtc);
        }

        IReadOnlyList<VestigoModule> all = ModuleRegistry.All;
        try
        {
            return (all, ModuleRegistry.Enabled(options, all), DateTimeOffset.UtcNow);
        }
        catch (InvalidOperationException)
        {
            return (all, [], DateTimeOffset.UtcNow);
        }
    }

    private static string ReadVersion(IInstalledVersionSource? source)
    {
        try
        {
            string? version = (source ?? new InstalledVersionReader()).Read().Version;
            return string.IsNullOrWhiteSpace(version) ? "0.0.0.0" : version.Trim();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "0.0.0.0";
        }
    }

    private static bool RunningAsService()
    {
        try
        {
            return OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static int CurrentSessionId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        try
        {
            return Process.GetCurrentProcess().SessionId;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 0;
        }
    }

    private static bool Contains(IReadOnlyList<VestigoModule> modules, string name) =>
        modules.Any(module => string.Equals(module.Name, name, StringComparison.OrdinalIgnoreCase));

    private static ModuleOverview DescribeModules(IReadOnlyList<VestigoModule> all, IReadOnlyList<VestigoModule> enabled)
    {
        HashSet<string> enabledNames = new(enabled.Select(module => module.Name), StringComparer.OrdinalIgnoreCase);
        PluginModuleSummary[] plugins = all.OfType<ExternalModuleAdapter>()
            .GroupBy(module => module.PluginId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PluginModuleSummary(
                group.First().PluginId,
                group.First().PluginVersion,
                group.Select(module => module.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()))
            .ToArray();
        return new ModuleOverview(
            enabled.Select(module => module.Name).ToArray(),
            all.Where(module => !enabledNames.Contains(module.Name)).Select(module => module.Name).ToArray(),
            plugins);
    }

    private static Dictionary<string, bool> ActionGates(VestigoOptions options, IReadOnlyList<VestigoModule> enabled)
    {
        Dictionary<string, bool> gates = new(StringComparer.Ordinal);
        if (Contains(enabled, "Processes"))
        {
            gates["processes.allowPathLookup"] = options.Processes.AllowPathLookup;
            gates["processes.allowSessionTargeting"] = options.Processes.AllowSessionTargeting;
        }

        if (Contains(enabled, "Desktop"))
        {
            gates["desktop.allowScreenshots"] = options.Desktop.AllowScreenshots;
            gates["desktop.allowWindowPlacement"] = options.Desktop.AllowWindowPlacement;
            gates["desktop.allowDisplayLayoutChanges"] = options.Desktop.AllowDisplayLayoutChanges;
            gates["desktop.allowDesktopSessions"] = options.Desktop.AllowDesktopSessions;
        }

        if (Contains(enabled, "Input"))
        {
            gates["input.allowInput"] = options.Input.AllowInput;
        }

        if (Contains(enabled, "Audio"))
        {
            gates["audio.allowSetDefault"] = options.Audio.AllowSetDefault;
        }

        if (Contains(enabled, "System"))
        {
            gates["system.allowBootConfigurationChanges"] = options.System.AllowBootConfigurationChanges;
            gates["system.allowUacChanges"] = options.System.AllowUacChanges;
            gates["system.allowReboot"] = options.System.AllowReboot;
            gates["system.allowAutoLogonChanges"] = options.System.AllowAutoLogonChanges;
            gates["system.allowInteractiveLogon"] = options.System.AllowInteractiveLogon;
        }

        if (Contains(enabled, "Software"))
        {
            gates["software.allowUninstall"] = options.Software.AllowUninstall;
        }

        if (Contains(enabled, "ScheduledTasks"))
        {
            gates["scheduledTasks.allowChanges"] = options.ScheduledTasks.AllowChanges;
        }

        if (Contains(enabled, "Updates"))
        {
            gates["updates.allowSelfUpdate"] = options.Updates.AllowSelfUpdate;
        }

        if (Contains(enabled, "Diagnostics"))
        {
            gates["diagnostics.allowOnlineRevocation"] = options.Diagnostics.AllowOnlineRevocation;
            gates["diagnostics.allowCaptureProbes"] = options.Diagnostics.AllowCaptureProbes;
            gates["diagnostics.allowNetworkProbes"] = options.Diagnostics.AllowNetworkProbes;
            gates["diagnostics.allowAudioPlayback"] = options.Diagnostics.AllowAudioPlayback;
            gates["diagnostics.allowProcessDumps"] = options.Diagnostics.AllowProcessDumps;
            gates["diagnostics.allowDriverVerifier"] = options.Diagnostics.AllowDriverVerifier;
            gates["diagnostics.allowFirewallInventory"] = options.Diagnostics.AllowFirewallInventory;
            gates["diagnostics.allowKernelDumpStaging"] = options.Diagnostics.AllowKernelDumpStaging;
            gates["diagnostics.allowEvidenceBundles"] = options.Diagnostics.AllowEvidenceBundles;
        }

        if (Contains(enabled, "Performance"))
        {
            gates["performance.allowKernelTrace"] = options.Performance.AllowKernelTrace;
            gates["performance.allowRawEtlCapture"] = options.Performance.AllowRawEtlCapture;
            gates["performance.allowStorageProbes"] = options.Performance.AllowStorageProbes;
            gates["performance.allowPacketDropCapture"] = options.Performance.AllowPacketDropCapture;
        }

        if (Contains(enabled, "Registry"))
        {
            gates["registry.allowSnapshotRestore"] = options.Registry.AllowSnapshotRestore;
        }

        return gates;
    }

    private static HostRestrictionsSummary Restrictions(VestigoOptions options)
    {
        List<NamedRootAccess> roots = [];
        foreach (RootDefinition root in options.Roots)
        {
            if (string.IsNullOrWhiteSpace(root.Name))
            {
                continue;
            }

            roots.Add(new NamedRootAccess(root.Name, root.Access.ToString()));
        }

        if (options.ShouldGenerateTracesRoot &&
            !roots.Any(root => string.Equals(root.Name, PathPolicy.TracesRootName, StringComparison.OrdinalIgnoreCase)))
        {
            roots.Add(new NamedRootAccess(PathPolicy.TracesRootName, (RootAccess.Read | RootAccess.Write).ToString()));
        }

        return new HostRestrictionsSummary(
            options.VolumeRoots.ToString(),
            roots,
            options.MaxConcurrentJobs,
            options.MaxJobOutputBytes,
            options.MaxJobReadBytes);
    }

    private static (SessionOverviewSummary Overview, bool Interactive, bool Elevated, IReadOnlyList<uint> Targetable) ReadSessions(
        ISessionPlatform? platform)
    {
        if (platform is null)
        {
            return (new SessionOverviewSummary(null, "unknown", false, 0, 0, []), false, false, []);
        }

        SessionSnapshot snapshot;
        try
        {
            snapshot = platform.Read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            snapshot = SessionSnapshot.Fail("sessions_unavailable", "Logon sessions could not be read.");
        }

        if (!snapshot.Success)
        {
            return (new SessionOverviewSummary(null, "unknown", false, 0, 0, []), false, false, []);
        }

        uint? consoleId = snapshot.ConsoleSessionId is uint.MaxValue ? null : snapshot.ConsoleSessionId;
        List<SessionCompactSummary> summaries = [];
        List<uint> targetable = [];
        int active = 0;
        int disconnected = 0;
        foreach (RawLogonSession session in snapshot.Sessions.OrderBy(session => session.SessionId))
        {
            string state = SessionMaps.State(session.State);
            if (state == "listen")
            {
                continue;
            }

            bool isConsole = consoleId == session.SessionId;
            bool hasToken = session.HasUserToken ?? (isConsole && snapshot.ConsoleHasToken);
            if (state == "active")
            {
                active++;
            }

            if (state == "disconnected")
            {
                disconnected++;
            }

            summaries.Add(new SessionCompactSummary(
                session.SessionId,
                state,
                string.IsNullOrWhiteSpace(session.UserName) ? null : session.UserName.Trim(),
                isConsole,
                hasToken,
                string.IsNullOrWhiteSpace(session.LockState) ? "unknown" : session.LockState!));
            if (session.SessionId != 0 && hasToken)
            {
                targetable.Add(session.SessionId);
            }
        }

        RawLogonSession? consoleRow = consoleId is uint consoleSessionId
            ? snapshot.Sessions.FirstOrDefault(session => session.SessionId == consoleSessionId)
            : null;
        bool interactive = false;
        bool elevated = false;
        if (consoleId is uint console && console != 0 && snapshot.ConsoleHasToken)
        {
            string consoleState = consoleRow is null ? "unknown" : SessionMaps.State(consoleRow.State);
            if (consoleState is "active" or "connected")
            {
                interactive = true;
                elevated = TokenCanElevate(platform, console);
            }
        }

        string? lockState = consoleRow?.LockState;
        string consoleLock = string.IsNullOrWhiteSpace(lockState) ? "unknown" : lockState;
        return (
            new SessionOverviewSummary(consoleId, consoleLock, snapshot.ConsoleHasToken, active, disconnected, summaries),
            interactive,
            elevated,
            targetable);
    }

    private static bool TokenCanElevate(ISessionPlatform platform, uint sessionId)
    {
        try
        {
            SessionTokenRead token = platform.ReadToken(sessionId);
            if (!token.Opened)
            {
                return false;
            }

            return token.Elevation is "full" or "limited" || token.IsAdministrator == true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
