using System.Text.Json.Serialization;

using Vestigo.Modules;

namespace Vestigo.SystemInfo;

/// <summary>
///     Startup facts captured once so <see cref="HostCapabilitiesService" /> can brief a client
///     without walking the module registry again. Unit tests may omit the registration.
/// </summary>
/// <param name="StartedAtUtc">UTC time the host finished selecting modules.</param>
/// <param name="AllModules">Built-in modules plus plugins that loaded.</param>
/// <param name="EnabledModules">Modules that passed the enablement and dependency check.</param>
public sealed record HostRuntimeMetadata(
    DateTimeOffset StartedAtUtc,
    IReadOnlyList<VestigoModule> AllModules,
    IReadOnlyList<VestigoModule> EnabledModules);

/// <summary>Physical computer and OS identity. DNS domain is null when no primary DNS suffix is configured or available. FQDN falls back to the DNS host name when no suffix is available.</summary>
public sealed record HostIdentitySummary(
    string? NetBiosName,
    string? DnsHostName,
    string? DnsDomain,
    string? Fqdn,
    string? OsName,
    string? OsEdition,
    string? OsDisplayVersion,
    int? OsBuild,
    string? OsArchitecture);

/// <summary>
///     Vestigo process facts. Authentication is a bool only: no tokens, hashes, or token counts.
///     <paramref name="TlsMode" /> is <c>Off</c>, <c>AutoSelfSigned</c>, or <c>Certificate</c>.
/// </summary>
public sealed record VestigoHostSummary(
    string Version,
    bool RunningAsService,
    int ProcessId,
    int SessionId,
    bool AuthenticationEnabled,
    string TlsMode,
    DateTimeOffset StartedAtUtc)
{
    /// <summary>Configured outbound tunnel mode: Off, EndToEndTls, or DirectHttps.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<Configuration.TunnelMode>))]
    public Configuration.TunnelMode TunnelMode { get; init; }
}

/// <summary>Account and runtime of the Vestigo process itself.</summary>
public sealed record ExecutionIdentitySummary(
    string? UserName,
    string? UserSid,
    bool IsElevated,
    string IntegrityLevel,
    string? ProcessArchitecture,
    string? DotNetVersion);

/// <summary>One logon session without client name or client address.</summary>
public sealed record SessionCompactSummary(
    uint SessionId,
    string State,
    string? UserName,
    bool IsConsole,
    bool HasUserToken,
    string LockState);

/// <summary>Console lock plus counts. <see cref="Summaries" /> omits listener rows and client addresses.</summary>
public sealed record SessionOverviewSummary(
    uint? ConsoleSessionId,
    string ConsoleLockState,
    bool ConsoleHasToken,
    int ActiveCount,
    int DisconnectedCount,
    IReadOnlyList<SessionCompactSummary> Summaries);

/// <summary>Explicit WTS session targeting. Ids are empty when the gate is off.</summary>
public sealed record SessionTargetingAvailability(
    bool Enabled,
    IReadOnlyList<uint> TargetableSessionIds);

/// <summary>Which <c>run_process</c> and desktop contexts the current configuration can use.</summary>
public sealed record ExecutionContextAvailability(
    bool Service,
    bool Interactive,
    bool InteractiveElevated,
    SessionTargetingAvailability SessionTargeting,
    bool ManagedDesktops);

/// <summary>One loaded plugin. Paths and package hashes are not included.</summary>
public sealed record PluginModuleSummary(
    string Id,
    string Version,
    IReadOnlyList<string> Modules);

/// <summary>Module names and loaded plugins. Disabled modules stay listed so a client can see what is absent.</summary>
public sealed record ModuleOverview(
    IReadOnlyList<string> Enabled,
    IReadOnlyList<string> Disabled,
    IReadOnlyList<PluginModuleSummary> Plugins);

/// <summary>A configured root by name and access flags. The filesystem path is not included.</summary>
public sealed record NamedRootAccess(string Name, string Access);

/// <summary>Path and job bounds that shape what a client may ask the host to do.</summary>
public sealed record HostRestrictionsSummary(
    string VolumeRootMode,
    IReadOnlyList<NamedRootAccess> Roots,
    int MaxConcurrentJobs,
    long MaxJobOutputBytes,
    int MaxJobReadBytes);

/// <summary>
///     Compact briefing returned by <c>get_host_capabilities</c>.
///     Secrets, raw paths, and session client addresses are never fields of this result.
/// </summary>
public sealed record HostCapabilitiesResult(
    HostIdentitySummary Identity,
    VestigoHostSummary Vestigo,
    ExecutionIdentitySummary ExecutionIdentity,
    SessionOverviewSummary Sessions,
    ExecutionContextAvailability ExecutionContexts,
    ModuleOverview Modules,
    IReadOnlyDictionary<string, bool> ActionGates,
    HostRestrictionsSummary Restrictions);
