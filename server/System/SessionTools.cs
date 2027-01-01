using System.ComponentModel;

using Microsoft.Extensions.Logging;

using ModelContextProtocol.Server;

using Vestigo.Configuration;
using Vestigo.Desktop;

namespace Vestigo.SystemInfo;

/// <summary>MCP tools that list Windows logon sessions. Client names and addresses are not written to the log.</summary>
[McpServerToolType]
public sealed class SessionTools(
    ISessionPlatform platform,
    ILogger<SessionTools> logger,
    IManagedDesktopDirectory? desktops = null,
    VestigoOptions? options = null)
{
    [McpServerTool(Name = "list_logon_sessions", ReadOnly = true, Destructive = false)]
    [Description("Lists Windows logon sessions. isCurrentInput marks the session interactive tools would use. Each row includes lockState (locked, unlocked, logonScreen, no_token, not_applicable, or unknown), hasUserToken, desktopAvailability (interactive_ready, locked_secure_desktop, disconnected_no_display, non_console_active, no_user_token, session_0, listener, or unavailable), and capabilities (canLaunchUserProcess, canElevate, canRunGuiCapture, canInjectInput, canReadUserHive). canLaunchUserProcess is true for a console session with a user token, and for another session only when Processes:AllowSessionTargeting is enabled. canElevate follows that rule, then is false when the opened token is a default non-administrator token. managedDesktopIds lists open or active managed desktops whose recorded Windows session id matches this logon session and is empty when none belong to it. includeClientAddresses adds the client name and address; otherwise those fields are null and are not written to the log. Station names are displayed, not interpreted. There is no logoff or connect tool.")]
    public OperationResult<LogonSessionList> ListLogonSessions(
        [Description("Include disconnected sessions. Default true.")] bool includeDisconnected = true,
        [Description("Include listener rows such as RDP-Tcp. Default false.")] bool includeListeners = false,
        [Description("Include client name and address. Default false. These values are not written to the log.")] bool includeClientAddresses = false)
    {
        SessionSnapshot snapshot = platform.Read();
        if (!snapshot.Success)
        {
            return FailList(snapshot.ErrorCode!, snapshot.Error!);
        }

        List<LogonSession> sessions = [];
        foreach (RawLogonSession session in snapshot.Sessions)
        {
            if (!includeDisconnected && SessionMaps.State(session.State) == "disconnected")
            {
                continue;
            }

            if (!includeListeners && SessionMaps.State(session.State) == "listen")
            {
                continue;
            }

            sessions.Add(Project(session, snapshot, includeClientAddresses));
        }

        logger.LogInformation(
            "list_logon_sessions count {Count} clientAddresses {ClientAddresses}",
            sessions.Count,
            includeClientAddresses);
        return OperationResult<LogonSessionList>.Ok(new LogonSessionList(sessions, sessions.Count));
    }

    [McpServerTool(Name = "get_logon_session", ReadOnly = true, Destructive = false)]
    [Description("Returns one Windows logon session, including token elevation, local Administrators membership, and the logon id when the session token can be opened. Those token fields are null when the token cannot be read. Also returns lockState, hasUserToken, desktopAvailability, and capabilities. canElevate is false when the opened token is a default non-administrator token. includeClientAddresses adds the client name and address; otherwise those fields are null and are not written to the log.")]
    public OperationResult<LogonSessionDetail> GetLogonSession(
        [Description("WTS session id from list_logon_sessions.")] int sessionId,
        [Description("Include client name and address. Default false. These values are not written to the log.")] bool includeClientAddresses = false)
    {
        if (sessionId < 0)
        {
            return FailDetail("invalid_request", "sessionId must not be negative.");
        }

        SessionSnapshot snapshot = platform.Read();
        if (!snapshot.Success)
        {
            return FailDetail(snapshot.ErrorCode!, snapshot.Error!);
        }

        RawLogonSession? session = snapshot.Sessions.FirstOrDefault(item => item.SessionId == (uint)sessionId);
        if (session is null)
        {
            return FailDetail("session_not_found", "Logon session was not found.");
        }

        LogonSession projected = Project(session, snapshot, includeClientAddresses);
        SessionTokenRead token = platform.ReadToken(session.SessionId);
        SessionExecutionCapabilities? capabilities = projected.Capabilities;
        if (capabilities is not null)
        {
            capabilities = capabilities with
            {
                CanElevate = ComputeCanElevate(capabilities.CanLaunchUserProcess, token)
            };
        }

        logger.LogInformation(
            "get_logon_session session {SessionId} token {TokenOpened} clientAddresses {ClientAddresses}",
            session.SessionId,
            token.Opened,
            includeClientAddresses);
        return OperationResult<LogonSessionDetail>.Ok(new LogonSessionDetail(
            projected.SessionId,
            projected.StationName,
            projected.State,
            projected.UserName,
            projected.LogonTimeUtc,
            projected.ClientName,
            projected.ClientAddress,
            projected.IsConsole,
            projected.IsCurrentInput,
            projected.WinStationName,
            projected.Protocol,
            token.Opened ? token.Elevation : null,
            token.Opened ? token.IsAdministrator : null,
            token.Opened ? token.LogonId : null,
            projected.LockState,
            projected.HasUserToken,
            projected.DesktopAvailability,
            projected.ManagedDesktopIds,
            capabilities));
    }

    private LogonSession Project(RawLogonSession session, SessionSnapshot snapshot, bool includeClientAddresses)
    {
        bool isConsole = snapshot.ConsoleSessionId == session.SessionId;
        string state = SessionMaps.State(session.State);
        bool hasUserToken = session.HasUserToken ?? (isConsole && snapshot.ConsoleHasToken);
        string lockState = session.LockState ?? (session.SessionId == 0 || state == "listen"
            ? "not_applicable"
            : !hasUserToken
                ? isConsole ? "logonScreen" : "no_token"
                : "unknown");
        string desktopAvailability = DesktopAvailability(session.SessionId, state, hasUserToken, lockState, isConsole);
        bool allowTargeting = options?.Processes.AllowSessionTargeting ?? false;
        bool canLaunchUserProcess = session.SessionId != 0 && hasUserToken && (isConsole || allowTargeting);
        SessionTokenRead? token = canLaunchUserProcess ? platform.ReadToken(session.SessionId) : null;
        SessionExecutionCapabilities capabilities = new(
            canLaunchUserProcess,
            ComputeCanElevate(canLaunchUserProcess, token),
            desktopAvailability == "interactive_ready",
            desktopAvailability == "interactive_ready",
            isConsole && hasUserToken);
        return new LogonSession(
            session.SessionId,
            session.StationName,
            state,
            session.UserName,
            session.LogonTimeUtc,
            includeClientAddresses ? session.ClientName : null,
            includeClientAddresses ? session.ClientAddress : null,
            isConsole,
            isConsole && snapshot.ConsoleHasToken,
            string.IsNullOrWhiteSpace(session.WinStationName) ? session.StationName : session.WinStationName,
            SessionMaps.Protocol(session.Protocol),
            lockState,
            hasUserToken,
            desktopAvailability,
            ManagedDesktopIds(session.SessionId),
            capabilities);
    }

    private IReadOnlyList<string> ManagedDesktopIds(uint sessionId)
    {
        if (desktops is null)
        {
            return [];
        }

        return desktops.ListSessionIds(sessionId);
    }

    /// <summary>
    ///     A launch can request the linked administrator token only when a user process can be started
    ///     and the opened token is not a standard (default, non-administrator) token.
    /// </summary>
    private static bool ComputeCanElevate(bool canLaunchUserProcess, SessionTokenRead? token) =>
        canLaunchUserProcess && token is not { Opened: true, Elevation: "default", IsAdministrator: false };

    private static string DesktopAvailability(uint sessionId, string state, bool hasUserToken, string lockState, bool isConsole)
    {
        if (sessionId == 0)
        {
            return "session_0";
        }

        if (state == "listen")
        {
            return "listener";
        }

        if (!hasUserToken)
        {
            return "no_user_token";
        }

        if (state == "disconnected")
        {
            return "disconnected_no_display";
        }

        if (lockState == "locked")
        {
            return "locked_secure_desktop";
        }

        if (isConsole && (state == "active" || state == "connected"))
        {
            return "interactive_ready";
        }

        if (state == "active" || state == "connected")
        {
            return "non_console_active";
        }

        return "unavailable";
    }

    private OperationResult<LogonSessionList> FailList(string code, string error)
    {
        logger.LogInformation("list_logon_sessions failed {Code}", code);
        return OperationResult<LogonSessionList>.Fail(code, error);
    }

    private OperationResult<LogonSessionDetail> FailDetail(string code, string error)
    {
        logger.LogInformation("get_logon_session failed {Code}", code);
        return OperationResult<LogonSessionDetail>.Fail(code, error);
    }
}
