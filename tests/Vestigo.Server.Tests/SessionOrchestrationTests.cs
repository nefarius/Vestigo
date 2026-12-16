using Microsoft.Extensions.Logging.Abstractions;

using Vestigo.Configuration;
using Vestigo.Installer.Actions.Logic;
using Vestigo.Jobs;
using Vestigo.Modules;
using Vestigo.Processes;
using Vestigo.Security;
using Vestigo.SystemInfo;

namespace Vestigo.Server.Tests;

public class SessionOrchestrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vestigo-session-").FullName;

    public SessionOrchestrationTests() => File.WriteAllText(Path.Combine(_root, "tool.exe"), "x");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ConsoleSession_ClassifiesATableWithoutAConsoleSession()
    {
        Assert.Equal("active_non_console_session_only", ConsoleSessionReasons.ActiveNonConsoleSessionOnly);
        Assert.Equal(
            ConsoleSessionReasons.ActiveNonConsoleSessionOnly,
            ConsoleSession.ExplainTable([new SessionPresence(0, 0), new SessionPresence(2, 0)]));
        Assert.Equal(
            ConsoleSessionReasons.OnlyDisconnectedSessions,
            ConsoleSession.ExplainTable([new SessionPresence(0, 0), new SessionPresence(2, 4)]));
        Assert.Equal(
            ConsoleSessionReasons.Session0Only,
            ConsoleSession.ExplainTable([new SessionPresence(0, 0)]));
    }

    [Fact]
    public void ConsoleSession_FormatNoConsoleMessageNamesTheOtherSession()
    {
        string message = ConsoleSession.FormatNoConsoleMessage(
            "console_session_has_no_token",
            [new SessionPresence(2, 4)]);

        Assert.Contains("session 2", message, StringComparison.Ordinal);
        Assert.Contains("list_logon_sessions", message, StringComparison.Ordinal);
        Assert.Contains("AllowSessionTargeting", message, StringComparison.Ordinal);
        Assert.Contains("service", message, StringComparison.Ordinal);
    }

    [Fact]
    public void List_ProjectsDesktopAvailabilityForConsoleLockAndSessionZero()
    {
        SessionTools tools = Sessions(
            allowSessionTargeting: false,
            new SessionTokenRead(true, "full", true, "0x1:1"),
            console: 1,
            consoleHasToken: true,
            Session(0, "Services", state: 0, user: null, lockState: null, hasUserToken: false),
            Session(1, "Console", state: 0, user: @"LAB\user", lockState: "unlocked", hasUserToken: true),
            Session(2, "RDP-Tcp#4", state: 4, user: @"LAB\other", lockState: null, hasUserToken: true));

        LogonSessionList listed = tools.ListLogonSessions().Value!;
        LogonSession services = Assert.Single(listed.Sessions, item => item.SessionId == 0);
        LogonSession console = Assert.Single(listed.Sessions, item => item.SessionId == 1);
        LogonSession remote = Assert.Single(listed.Sessions, item => item.SessionId == 2);

        Assert.Equal("session_0", services.DesktopAvailability);
        Assert.False(services.Capabilities.CanLaunchUserProcess);
        Assert.False(services.Capabilities.CanElevate);
        Assert.False(services.Capabilities.CanRunGuiCapture);
        Assert.False(services.Capabilities.CanInjectInput);
        Assert.False(services.Capabilities.CanReadUserHive);
        Assert.Empty(services.ManagedDesktopIds);

        Assert.True(console.IsConsole);
        Assert.True(console.IsCurrentInput);
        Assert.Equal("unlocked", console.LockState);
        Assert.Equal(true, console.HasUserToken);
        Assert.Equal("interactive_ready", console.DesktopAvailability);
        Assert.True(console.Capabilities.CanLaunchUserProcess);
        Assert.True(console.Capabilities.CanRunGuiCapture);
        Assert.True(console.Capabilities.CanInjectInput);
        Assert.True(console.Capabilities.CanReadUserHive);
        Assert.Empty(console.ManagedDesktopIds);

        Assert.False(remote.IsConsole);
        Assert.Equal(true, remote.HasUserToken);
        Assert.Equal("disconnected_no_display", remote.DesktopAvailability);
        Assert.False(remote.Capabilities.CanLaunchUserProcess);
        Assert.False(remote.Capabilities.CanRunGuiCapture);
        Assert.False(remote.Capabilities.CanInjectInput);
    }

    [Fact]
    public void List_DisconnectedSessionCanLaunchWhenTargetingIsAllowed()
    {
        SessionTools tools = Sessions(
            allowSessionTargeting: true,
            new SessionTokenRead(true, "limited", true, "0x1:2"),
            console: 1,
            consoleHasToken: true,
            Session(1, "Console", state: 0, user: @"LAB\user", lockState: "unlocked", hasUserToken: true),
            Session(2, "RDP-Tcp#4", state: 4, user: @"LAB\other", lockState: null, hasUserToken: true));

        LogonSession remote = Assert.Single(tools.ListLogonSessions().Value!.Sessions, item => item.SessionId == 2);
        LogonSessionDetail detail = tools.GetLogonSession(2).Value!;

        Assert.Equal("disconnected_no_display", remote.DesktopAvailability);
        Assert.True(remote.Capabilities.CanLaunchUserProcess);
        Assert.False(remote.Capabilities.CanRunGuiCapture);
        Assert.False(remote.Capabilities.CanInjectInput);
        Assert.Equal("disconnected_no_display", detail.DesktopAvailability);
        Assert.Equal(true, detail.HasUserToken);
        Assert.True(detail.Capabilities.CanLaunchUserProcess);
        Assert.False(detail.Capabilities.CanRunGuiCapture);
        Assert.False(detail.Capabilities.CanInjectInput);

        LogonSession console = Assert.Single(tools.ListLogonSessions().Value!.Sessions, item => item.SessionId == 1);
        Assert.Equal("interactive_ready", console.DesktopAvailability);
        Assert.True(console.Capabilities.CanRunGuiCapture);
        Assert.True(console.Capabilities.CanInjectInput);
    }

    [Fact]
    public void List_LockedConsoleCanLaunchButNotCaptureOrInject()
    {
        SessionTools tools = Sessions(
            allowSessionTargeting: false,
            new SessionTokenRead(true, "full", true, "0x1:1"),
            console: 1,
            consoleHasToken: true,
            Session(1, "Console", state: 0, user: @"LAB\user", lockState: "locked", hasUserToken: true));

        LogonSession console = Assert.Single(tools.ListLogonSessions().Value!.Sessions);
        LogonSessionDetail detail = tools.GetLogonSession(1).Value!;

        Assert.Equal("locked", console.LockState);
        Assert.Equal(true, console.HasUserToken);
        Assert.Equal("locked_secure_desktop", console.DesktopAvailability);
        Assert.True(console.Capabilities.CanLaunchUserProcess);
        Assert.False(console.Capabilities.CanRunGuiCapture);
        Assert.False(console.Capabilities.CanInjectInput);
        Assert.Equal("locked_secure_desktop", detail.DesktopAvailability);
        Assert.Equal("locked", detail.LockState);
        Assert.True(detail.Capabilities.CanLaunchUserProcess);
        Assert.False(detail.Capabilities.CanRunGuiCapture);
        Assert.False(detail.Capabilities.CanInjectInput);
    }

    [Fact]
    public void Get_NonAdminDefaultTokenCannotElevate()
    {
        SessionTools tools = Sessions(
            allowSessionTargeting: false,
            new SessionTokenRead(true, "default", false, "0x0:3E7"),
            console: 1,
            consoleHasToken: true,
            Session(1, "Console", state: 0, user: @"LAB\user", lockState: "unlocked", hasUserToken: true));

        LogonSessionDetail detail = tools.GetLogonSession(1).Value!;

        Assert.Equal("default", detail.Elevation);
        Assert.Equal(false, detail.IsAdministrator);
        Assert.Equal("interactive_ready", detail.DesktopAvailability);
        Assert.Equal(true, detail.HasUserToken);
        Assert.False(detail.Capabilities.CanElevate);
        Assert.True(detail.Capabilities.CanLaunchUserProcess);
        Assert.True(detail.Capabilities.CanRunGuiCapture);
        Assert.True(detail.Capabilities.CanInjectInput);
        Assert.True(detail.Capabilities.CanReadUserHive);
    }

    [Fact]
    public async Task RunProcess_RejectsSessionTargetingThatIsNotAnInteractiveUserSession()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        (ProcessTools service, JobManager serviceJobs, _) = CreateProcessTools(allowSessionTargeting: true);
        Assert.Equal(
            "invalid_request",
            (await service.RunProcess("tools:tool.exe", context: "service", sessionId: 2, cancellationToken: cancellationToken)).ErrorCode);
        Assert.Empty(serviceJobs.List());

        (ProcessTools negative, JobManager negativeJobs, _) = CreateProcessTools(allowSessionTargeting: true);
        Assert.Equal(
            "invalid_request",
            (await negative.RunProcess("tools:tool.exe", context: "interactive", sessionId: -1, cancellationToken: cancellationToken)).ErrorCode);
        Assert.Empty(negativeJobs.List());

        (ProcessTools sessionZero, JobManager sessionZeroJobs, _) = CreateProcessTools(allowSessionTargeting: true);
        Assert.Equal(
            "session_0_refused",
            (await sessionZero.RunProcess("tools:tool.exe", context: "interactive", sessionId: 0, cancellationToken: cancellationToken)).ErrorCode);
        Assert.Empty(sessionZeroJobs.List());

        (ProcessTools disabled, JobManager disabledJobs, _) = CreateProcessTools(allowSessionTargeting: false);
        Assert.Equal(
            "session_targeting_disabled",
            (await disabled.RunProcess("tools:tool.exe", context: "interactive", sessionId: 2, cancellationToken: cancellationToken)).ErrorCode);
        Assert.Empty(disabledJobs.List());

        (ProcessTools combined, JobManager combinedJobs, _) = CreateProcessTools(allowSessionTargeting: true);
        Assert.Equal(
            "invalid_request",
            (await combined.RunProcess(
                "tools:tool.exe",
                context: "interactive",
                sessionId: 2,
                desktopSessionId: "0123456789ab",
                cancellationToken: cancellationToken)).ErrorCode);
        Assert.Empty(combinedJobs.List());
    }

    [Fact]
    public async Task RunProcess_TargetsTheRequestedSessionAndPersistsTheLaunch()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        (ProcessTools tools, JobManager jobs, RecordingLauncher launcher) = CreateProcessTools(allowSessionTargeting: true);
        ProcessLaunchReport published = new(4242, 2, "winsta0", "default", false, "limited")
        {
            Context = "interactive",
            UserName = @"LAB\user",
            UserSid = "S-1-5-21-1001",
            IntegrityLevel = "medium",
            SessionState = "active"
        };
        launcher.Report = published;

        OperationResult<RunProcessResult> result = await tools.RunProcess(
            "tools:tool.exe",
            context: "interactive",
            sessionId: 2,
            wait: 0,
            cancellationToken: cancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Contains("session 2", result.Value!.Job.Description, StringComparison.Ordinal);
        AvailabilityCall availability = Assert.Single(launcher.Availability);
        Assert.Equal(LaunchContext.Interactive, availability.Context);
        Assert.False(availability.Elevated);
        Assert.Equal(2, availability.SessionId);
        LaunchRequest request = Assert.Single(launcher.Requests);
        Assert.Equal(LaunchContext.Interactive, request.Context);
        Assert.False(request.Elevated);
        Assert.Equal(2, request.TargetSessionId);

        OperationResult<JobInfo> finished = await jobs.WaitAsync(result.Value.Job.Id, TimeSpan.FromSeconds(5), cancellationToken);
        Assert.True(finished.Success, finished.Error);
        AssertLaunch(published, result.Value.Launch);
        AssertLaunch(published, jobs.Get(result.Value.Job.Id).Value!.Launch);
        JobInfo listed = Assert.Single(jobs.List(), job => job.Id == result.Value.Job.Id);
        AssertLaunch(published, listed.Launch);
        Assert.Contains("session 2", listed.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void ProcessesOptions_SessionTargetingDefaultsOff()
    {
        Assert.False(new ProcessesOptions().AllowSessionTargeting);
        Assert.False(new VestigoOptions().Processes.AllowSessionTargeting);
    }

    [Fact]
    public void PrivilegedWarning_NamesSessionTargetingWhenProcessesCanTargetSessionsWithoutTokens()
    {
        VestigoOptions open = new()
        {
            Modules = { ["Processes"] = new ModuleSettings { Enabled = true } },
            Processes = new ProcessesOptions { AllowSessionTargeting = true }
        };
        string warning = ModuleRegistry.GetPrivilegedModuleWarning(open)!;
        Assert.Contains("session targeting", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "Processes session targeting (run processes in explicit user sessions)",
            warning,
            StringComparison.Ordinal);

        VestigoOptions closed = new()
        {
            Modules = { ["Processes"] = new ModuleSettings { Enabled = true } }
        };
        string processesOnly = ModuleRegistry.GetPrivilegedModuleWarning(closed)!;
        Assert.Contains("Processes", processesOnly, StringComparison.Ordinal);
        Assert.DoesNotContain("session targeting", processesOnly, StringComparison.OrdinalIgnoreCase);

        VestigoOptions tokens = new()
        {
            ApiTokens = ["token"],
            Modules = { ["Processes"] = new ModuleSettings { Enabled = true } },
            Processes = new ProcessesOptions { AllowSessionTargeting = true }
        };
        Assert.Null(ModuleRegistry.GetPrivilegedModuleWarning(tokens));
    }

    [Fact]
    public void ModuleSelection_ProcessesSessionTargetingIsAnOptInChildOfProcesses()
    {
        ModuleDefinition definition = ModuleSelection.Find(ModuleSelection.ProcessesSessionTargeting)!;
        OptionToggle toggle = ModuleSelection.FindOptionToggle(ModuleSelection.ProcessesSessionTargeting)!;

        Assert.False(definition.DefaultOn);
        Assert.Equal("Processes", definition.Parent);
        Assert.False(ModuleSelection.Defaults()[ModuleSelection.ProcessesSessionTargeting]);
        Assert.True(ModuleSelection.PreservesExistingWhenUnselected(ModuleSelection.ProcessesSessionTargeting));
        Assert.Equal("Processes", toggle.Section);
        Assert.Equal("AllowSessionTargeting", toggle.Key);
        Assert.Equal(ModuleSelection.ProcessesSessionTargeting, toggle.Name);

        const string existing = """{ "Vestigo": { "Processes": { "AllowSessionTargeting": true } } }""";
        string kept = ListenSettings.Merge(existing, Settings(), new Dictionary<string, bool> { ["Processes"] = true });
        Assert.Contains("\"AllowSessionTargeting\": true", kept, StringComparison.Ordinal);
        Assert.True(ModuleSelection.ReadExisting(kept)[ModuleSelection.ProcessesSessionTargeting]);

        string enabled = ListenSettings.Merge(
            """{ "Vestigo": { } }""",
            Settings(),
            new Dictionary<string, bool>
            {
                ["Processes"] = true,
                [ModuleSelection.ProcessesSessionTargeting] = true
            });
        Assert.Contains("\"AllowSessionTargeting\": true", enabled, StringComparison.Ordinal);
        Assert.True(ModuleSelection.ReadExisting(enabled)[ModuleSelection.ProcessesSessionTargeting]);
    }

    private static void AssertLaunch(ProcessLaunchReport expected, ProcessLaunchReport? actual)
    {
        Assert.NotNull(actual);
        ProcessLaunchReport launch = actual!;
        Assert.Equal(expected.ProcessId, launch.ProcessId);
        Assert.Equal(expected.SessionId, launch.SessionId);
        Assert.Equal(expected.WindowStation, launch.WindowStation);
        Assert.Equal(expected.Desktop, launch.Desktop);
        Assert.Equal(expected.Elevated, launch.Elevated);
        Assert.Equal(expected.ElevationType, launch.ElevationType);
        Assert.Equal(expected.Context, launch.Context);
        Assert.Equal(expected.UserName, launch.UserName);
        Assert.Equal(expected.UserSid, launch.UserSid);
        Assert.Equal(expected.IntegrityLevel, launch.IntegrityLevel);
        Assert.Equal(expected.SessionState, launch.SessionState);
    }

    private (ProcessTools Tools, JobManager Jobs, RecordingLauncher Launcher) CreateProcessTools(bool allowSessionTargeting)
    {
        VestigoOptions options = new()
        {
            Roots = [new RootDefinition { Name = "tools", Path = _root, Access = RootAccess.Read | RootAccess.Execute }],
            Processes = new ProcessesOptions { AllowPathLookup = true, AllowSessionTargeting = allowSessionTargeting }
        };
        RootPolicy roots = new(options);
        JobManager jobs = new(options, Path.Combine(_root, "jobs", Guid.NewGuid().ToString("N")));
        RecordingLauncher launcher = new();
        ProcessTools tools = new(
            roots,
            new ExecutableResolver(roots, options),
            jobs,
            launcher,
            new AppCloser(new SessionHelperClient(launcher)),
            desktops: null,
            options: options);
        return (tools, jobs, launcher);
    }

    private static SessionTools Sessions(
        bool allowSessionTargeting,
        SessionTokenRead token,
        uint? console,
        bool consoleHasToken,
        params RawLogonSession[] sessions)
    {
        VestigoOptions options = new()
        {
            Processes = new ProcessesOptions { AllowSessionTargeting = allowSessionTargeting }
        };
        return new SessionTools(
            new FakeSessions(SessionSnapshot.Ok(console, consoleHasToken, sessions), token),
            NullLogger<SessionTools>.Instance,
            desktops: null,
            options: options);
    }

    private static RawLogonSession Session(
        uint id,
        string station,
        int state,
        string? user,
        string? lockState,
        bool? hasUserToken) =>
        new(
            id,
            station,
            state,
            user,
            DateTimeOffset.Parse("2026-04-05T06:07:08Z"),
            null,
            null,
            0,
            station,
            LockState: lockState,
            HasUserToken: hasUserToken);

    private static ResolvedSettings Settings() =>
        new(ListenSettings.ListenAny, ListenSettings.AuthNone, 5098, string.Empty, null);

    private sealed class FakeSessions(SessionSnapshot snapshot, SessionTokenRead token) : ISessionPlatform
    {
        public SessionSnapshot Read() => snapshot;

        public SessionTokenRead ReadToken(uint sessionId) => token;

        public ConsoleLockRead ReadConsoleLock()
        {
            RawLogonSession? console = snapshot.Sessions.FirstOrDefault(session => session.SessionId == snapshot.ConsoleSessionId);
            string state = console?.LockState ?? (snapshot.ConsoleHasToken ? "unlocked" : "logonScreen");
            return ConsoleLockRead.Ok(state, snapshot.ConsoleSessionId, snapshot.ConsoleHasToken, console?.UserName);
        }
    }

    private sealed record AvailabilityCall(LaunchContext Context, bool Elevated, int? SessionId);

    private sealed class RecordingLauncher : IProcessLauncher
    {
        public List<AvailabilityCall> Availability { get; } = [];

        public List<LaunchRequest> Requests { get; } = [];

        public ProcessLaunchReport? Report { get; set; }

        public OperationResult<bool> CheckAvailability(LaunchContext context, bool elevated) =>
            CheckAvailability(context, elevated, null);

        public OperationResult<bool> CheckAvailability(LaunchContext context, bool elevated, int? sessionId)
        {
            Availability.Add(new AvailabilityCall(context, elevated, sessionId));
            return OperationResult<bool>.Ok(true);
        }

        public Task<int> RunAsync(LaunchRequest request, JobContext output, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (Report is not null)
            {
                request.Report?.Publish(Report);
            }

            return Task.FromResult(0);
        }
    }
}
