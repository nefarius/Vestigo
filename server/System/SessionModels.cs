namespace Vestigo.SystemInfo;

/// <summary>What Vestigo can do in one Windows session with the current configuration.</summary>
/// <param name="CanLaunchUserProcess">True when <c>run_process</c> can start a process as this session's user.</param>
/// <param name="CanElevate">True when that launch can request the linked administrator token.</param>
/// <param name="CanRunGuiCapture">True when the session desktop can be captured.</param>
/// <param name="CanInjectInput">True when input can be sent to the session desktop.</param>
/// <param name="CanReadUserHive">True when the console user's registry hive can be read.</param>
public sealed record SessionExecutionCapabilities(
    bool CanLaunchUserProcess,
    bool CanElevate,
    bool CanRunGuiCapture,
    bool CanInjectInput,
    bool CanReadUserHive);

/// <summary>One logon session returned by <c>list_logon_sessions</c>.</summary>
/// <param name="SessionId">WTS session id.</param>
/// <param name="StationName">Window station name, such as <c>Console</c> or <c>RDP-Tcp#3</c>. Displayed, not interpreted.</param>
/// <param name="State"><c>active</c>, <c>connected</c>, <c>connectQuery</c>, <c>shadow</c>, <c>disconnected</c>, <c>idle</c>, <c>listen</c>, <c>reset</c>, <c>down</c>, <c>init</c>, or <c>unknown</c>.</param>
/// <param name="UserName">Domain and user, or null when the session has no user.</param>
/// <param name="LogonTimeUtc">Logon time in UTC, or null when Windows did not report one.</param>
/// <param name="ClientName">Client machine name. Null unless <c>includeClientAddresses</c> is true.</param>
/// <param name="ClientAddress">Client address. Null unless <c>includeClientAddresses</c> is true.</param>
/// <param name="IsConsole">True when this session is <c>WTSGetActiveConsoleSessionId</c>.</param>
/// <param name="IsCurrentInput">True when interactive helpers would attach to this session.</param>
/// <param name="WinStationName">Window station name reported for the session.</param>
/// <param name="Protocol"><c>console</c>, <c>ica</c>, <c>rdp</c>, or <c>unknown</c>.</param>
/// <param name="LockState"><c>locked</c>, <c>unlocked</c>, <c>logonScreen</c>, <c>no_token</c>, <c>not_applicable</c>, or <c>unknown</c>.</param>
/// <param name="HasUserToken">True when the session has a logged-on user token.</param>
/// <param name="DesktopAvailability"><c>interactive_ready</c>, <c>locked_secure_desktop</c>, <c>disconnected_no_display</c>, <c>non_console_active</c>, <c>no_user_token</c>, <c>session_0</c>, <c>listener</c>, or <c>unavailable</c>.</param>
/// <param name="ManagedDesktopIds">Managed desktop session ids recorded for this Windows session, or empty when none belong to it.</param>
/// <param name="Capabilities">What the current configuration can do in this session.</param>
public sealed record LogonSession(
    uint SessionId,
    string StationName,
    string State,
    string? UserName,
    DateTimeOffset? LogonTimeUtc,
    string? ClientName,
    string? ClientAddress,
    bool IsConsole,
    bool IsCurrentInput,
    string WinStationName,
    string Protocol,
    string LockState = "unknown",
    bool HasUserToken = false,
    string DesktopAvailability = "unknown",
    IReadOnlyList<string>? ManagedDesktopIds = null,
    SessionExecutionCapabilities? Capabilities = null);

/// <summary>Result of <c>list_logon_sessions</c>.</summary>
/// <param name="Sessions">Sessions that matched the include flags.</param>
/// <param name="Total">Number of sessions returned.</param>
public sealed record LogonSessionList(IReadOnlyList<LogonSession> Sessions, int Total);

/// <summary>One logon session returned by <c>get_logon_session</c>, including token facts when the token could be opened.</summary>
/// <param name="SessionId">WTS session id.</param>
/// <param name="StationName">Window station name. Displayed, not interpreted.</param>
/// <param name="State">Connection state name.</param>
/// <param name="UserName">Domain and user, or null.</param>
/// <param name="LogonTimeUtc">Logon time in UTC, or null.</param>
/// <param name="ClientName">Client machine name. Null unless <c>includeClientAddresses</c> is true.</param>
/// <param name="ClientAddress">Client address. Null unless <c>includeClientAddresses</c> is true.</param>
/// <param name="IsConsole">True when this session is the active console session.</param>
/// <param name="IsCurrentInput">True when interactive helpers would attach to this session.</param>
/// <param name="WinStationName">Window station name reported for the session.</param>
/// <param name="Protocol"><c>console</c>, <c>ica</c>, <c>rdp</c>, or <c>unknown</c>.</param>
/// <param name="Elevation"><c>default</c>, <c>full</c>, <c>limited</c>, or <c>unknown</c>. Null when the token was not opened or the elevation type was not read.</param>
/// <param name="IsAdministrator">True when the token is in the local Administrators group. Null when that check did not run.</param>
/// <param name="LogonId">Authentication id, or null when the token statistics were not read.</param>
/// <param name="LockState"><c>locked</c>, <c>unlocked</c>, <c>logonScreen</c>, <c>no_token</c>, <c>not_applicable</c>, or <c>unknown</c>.</param>
/// <param name="HasUserToken">True when the session has a logged-on user token.</param>
/// <param name="DesktopAvailability"><c>interactive_ready</c>, <c>locked_secure_desktop</c>, <c>disconnected_no_display</c>, <c>non_console_active</c>, <c>no_user_token</c>, <c>session_0</c>, <c>listener</c>, or <c>unavailable</c>.</param>
/// <param name="ManagedDesktopIds">Managed desktop session ids recorded for this Windows session, or empty when none belong to it.</param>
/// <param name="Capabilities">What the current configuration can do in this session. <c>canElevate</c> is refined from the token.</param>
public sealed record LogonSessionDetail(
    uint SessionId,
    string StationName,
    string State,
    string? UserName,
    DateTimeOffset? LogonTimeUtc,
    string? ClientName,
    string? ClientAddress,
    bool IsConsole,
    bool IsCurrentInput,
    string WinStationName,
    string Protocol,
    string? Elevation,
    bool? IsAdministrator,
    string? LogonId,
    string LockState = "unknown",
    bool HasUserToken = false,
    string DesktopAvailability = "unknown",
    IReadOnlyList<string>? ManagedDesktopIds = null,
    SessionExecutionCapabilities? Capabilities = null);
