using System.ComponentModel;
using System.Text.Json.Serialization;

using ModelContextProtocol.Server;

using Vestigo.Configuration;
using Vestigo.Desktop;
using Vestigo.Jobs;
using Vestigo.Security;

namespace Vestigo.Processes;

/// <summary>Result of <c>run_process</c>: the job plus the end of its output when the caller waited.</summary>
public sealed record RunProcessResult(
    JobInfo Job,
    string? OutputTail,
    long NextOffset,
    bool StillRunning,
    ProcessLaunchReport? Launch = null,
    bool TimedOut = false,
    bool? CommandSucceeded = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JobOutputPage? Output = null);

/// <summary>
///     MCP tools that start, list, close, and kill processes. They execute arbitrary code as the Vestigo service
///     account or the console user by design; see docs/security.md.
/// </summary>
[McpServerToolType]
public sealed class ProcessTools(
    RootPolicy roots,
    ExecutableResolver resolver,
    JobManager jobs,
    IProcessLauncher launcher,
    AppCloser closer,
    IManagedDesktopDirectory? desktops = null,
    VestigoOptions? options = null)
{
    private const int TailBytes = 16 * 1024;

    [McpServerTool(Name = "run_process", UseStructuredContent = true)]
    [Description(
        "Starts a process as a job. path is a file under a root with Execute access (name:relative\\path or absolute), "
        + "or a bare name such as cmd.exe when AllowPathLookup is enabled. .ps1 files run through pwsh.exe, else powershell.exe. "
        + "context 'service' runs as the Vestigo service account; 'interactive' runs as the console user on winsta0\\default "
        + "unless desktopSessionId selects a managed test desktop or sessionId targets an explicit Windows session "
        + "(requires Vestigo:Processes:AllowSessionTargeting). elevated: true uses the linked administrator token. "
        + "The result reports the process id, Windows session, window station, desktop, and elevation actually used. "
        + "stdout and stderr go to separate job spools. outputStream selects the tail returned when wait > 0. "
        + "timeoutSeconds is an execution limit. wait > 0 waits that many seconds and returns the output tail; "
        + "wait 0 returns after launch is observed, including an immediate launch failure.")]
    public async Task<OperationResult<RunProcessResult>> RunProcess(
        [Description("Executable or script path, or a bare name resolved from PATH.")] string path,
        [Description("Command-line arguments, one array element per argument.")] string[]? args = null,
        [Description("Working directory under a root with Read access. Defaults to the executable's directory.")] string? workingDirectory = null,
        [Description("Environment variable overrides.")] Dictionary<string, string>? env = null,
        [Description("'service' (default) or 'interactive'.")] string context = "service",
        [Description("Interactive only: run with the elevated linked token.")] bool elevated = false,
        [Description("Managed desktop session id from create_desktop_session. Requires context interactive. Omit to keep winsta0\\default.")] string? desktopSessionId = null,
        [Description("Interactive only: target an explicit WTS session id from list_logon_sessions (including active RDP or disconnected user sessions). Requires Vestigo:Processes:AllowSessionTargeting. Never reconnects, unlocks, or elevates silently.")] int? sessionId = null,
        [Description("Seconds to wait (0 to 300) before returning. 0 returns after launch is observed.")] int wait = 0,
        [Description("Execution limit in seconds, from 1 to 3600. The process tree is killed and the job fails with execution_timed_out.")] int? timeoutSeconds = null,
        [Description("Stream returned when wait > 0: combined, stdout, or stderr.")] string outputStream = "combined",
        CancellationToken cancellationToken = default)
    {
        if (!TryParseContext(context, out LaunchContext launchContext))
        {
            return Fail("invalid_request", "context must be 'service' or 'interactive'.");
        }

        if (timeoutSeconds is int timeout && (timeout < 1 || timeout > 3600))
        {
            return Fail("invalid_request", "timeoutSeconds must be between 1 and 3600.");
        }

        if (outputStream is not ("combined" or "stdout" or "stderr"))
        {
            return Fail("invalid_request", "outputStream must be 'combined', 'stdout', or 'stderr'.");
        }

        IReadOnlyList<string> arguments = args ?? [];
        IReadOnlyDictionary<string, string> environment = env ?? new Dictionary<string, string>();
        if (LaunchPlanner.Validate(arguments, environment, workingDirectory) is { } invalid)
        {
            return Fail("invalid_request", invalid);
        }

        OperationResult<ResolvedExecutable> resolved = resolver.Resolve(path);
        if (!resolved.Success)
        {
            return Fail(resolved.ErrorCode!, resolved.Error!);
        }

        string? directory;
        if (workingDirectory is null)
        {
            directory = Path.GetDirectoryName(resolved.Value!.Path);
        }
        else
        {
            PathCheck check = roots.ResolveExisting(workingDirectory, RootAccess.Read);
            if (!check.Success)
            {
                return Fail(check.ErrorCode!, check.Error!);
            }

            if (!Directory.Exists(check.FullPath))
            {
                return Fail("invalid_path", "workingDirectory is not a directory.");
            }

            directory = check.FullPath;
        }

        LaunchPlan plan = LaunchPlanner.Plan(
            resolved.Value!.Path,
            arguments,
            FindPwsh,
            LaunchPlanner.WindowsPowerShellPath(Environment.SystemDirectory));
        if (LaunchPlanner.ValidateCommandLine(plan) is { } tooLong)
        {
            return Fail("invalid_request", tooLong);
        }

        if (!string.IsNullOrWhiteSpace(desktopSessionId) && launchContext != LaunchContext.Interactive)
        {
            return Fail("invalid_request", "desktopSessionId requires context 'interactive'. A managed desktop is on the console user's window station.");
        }

        if (sessionId is int target)
        {
            if (launchContext != LaunchContext.Interactive)
            {
                return Fail("invalid_request", "sessionId requires context 'interactive'.");
            }

            if (target < 0)
            {
                return Fail("invalid_request", "sessionId must not be negative.");
            }

            if (target == 0)
            {
                return Fail("session_0_refused", "Refusing to launch an interactive process in Windows session 0 (services). Use context 'service' instead.");
            }

            if (!string.IsNullOrWhiteSpace(desktopSessionId))
            {
                return Fail("invalid_request", "desktopSessionId cannot be combined with explicit sessionId; managed desktops live in the console user's window station.");
            }

            if (options?.Processes.AllowSessionTargeting != true)
            {
                return Fail("session_targeting_disabled", "Targeting an explicit Windows session requires Vestigo:Processes:AllowSessionTargeting to be enabled.");
            }
        }

        OperationResult<bool> available = launcher.CheckAvailability(launchContext, elevated, sessionId);
        if (!available.Success)
        {
            return available.FailAs<RunProcessResult>();
        }

        ManagedDesktopLease? lease = null;
        ProcessLaunchReportBox? report = null;
        string? startedId = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(desktopSessionId))
            {
                if (desktops is null)
                {
                    return Fail("desktop_sessions_disabled", "Managed desktop sessions require the Desktop module and Vestigo:Desktop:AllowDesktopSessions.");
                }

                OperationResult<ManagedDesktopLease> leased = await desktops.LeaseForLaunchAsync(desktopSessionId, cancellationToken).ConfigureAwait(false);
                if (!leased.Success)
                {
                    return leased.FailAs<RunProcessResult>();
                }

                lease = leased.Value;
            }

            report = new ProcessLaunchReportBox();
            LaunchRequest request = new(
                plan.Executable,
                plan.Arguments,
                directory,
                environment,
                launchContext,
                elevated,
                lease?.DesktopPath,
                report,
                TargetSessionId: sessionId);
            string fileName = Path.GetFileName(resolved.Value.Path);
            string description = sessionId is int sid
                ? $"interactive(session {sid}): {fileName}"
                : $"{launchContext.ToString().ToLowerInvariant()}: {fileName}";
            TimeSpan? executionTimeout = timeoutSeconds is int limit ? TimeSpan.FromSeconds(limit) : null;
            OperationResult<JobInfo> started = jobs.Start(
                "process",
                description,
                (output, token) => launcher.RunAsync(request, output, token),
                executionTimeout);
            if (!started.Success)
            {
                return Fail(started.ErrorCode!, started.Error!);
            }

            startedId = started.Value!.Id;
            // The request wait below only fills this response. Ready still stores the launch if that wait
            // returns early or the caller cancels, for service, console, and managed-desktop launches.
            string launchJobId = startedId;
            _ = report.Ready.ContinueWith(
                completed => jobs.SetLaunch(launchJobId, completed.Result),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
            ProcessLaunchReport? launch = await WaitForLaunchAsync(report, startedId, cancellationToken).ConfigureAwait(false);
            if (lease is not null && launch is null)
            {
                launch = await WaitUntilPublishedOrStoppedAsync(report!, startedId, cancellationToken).ConfigureAwait(false);
            }

            if (launch is not null && startedId is not null)
            {
                jobs.SetLaunch(startedId, launch);
            }

            if (lease is not null && launch is not null)
            {
                lease.Attach(new OwnedDesktopProcess(started.Value.Id, launch.ProcessId, launch.Elevated, launch.StartedAt));
            }

            lease?.Dispose();
            lease = null;

            JobInfo current = jobs.Get(startedId!).Value ?? started.Value!;
            current = WithLaunch(current, launch);
            int seconds = Math.Clamp(wait, 0, 300);
            if (seconds == 0)
            {
                return OperationResult<RunProcessResult>.Ok(new RunProcessResult(
                    current,
                    null,
                    0,
                    current.State == JobState.Running,
                    launch,
                    TimedOut: false,
                    CommandSucceeded: current.CommandSucceeded));
            }

            OperationResult<JobInfo> finished = await jobs.WaitAsync(started.Value.Id, TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
            JobInfo info = WithLaunch(finished.Value!, launch);
            long offset = Math.Max(0, info.OutputBytes - TailBytes);
            OperationResult<JobOutputPage> page = jobs.ReadOutput(info.Id, offset, TailBytes, stream: outputStream, fromEnd: true);
            bool stillRunning = info.State == JobState.Running;
            return OperationResult<RunProcessResult>.Ok(new RunProcessResult(
                info,
                page.Value?.Text,
                page.Value?.NextOffset ?? 0,
                stillRunning,
                launch,
                TimedOut: stillRunning,
                CommandSucceeded: info.CommandSucceeded,
                Output: page.Value));
        }
        catch (OperationCanceledException)
        {
            if (lease is not null && startedId is not null && report is not null)
            {
                ProcessLaunchReport? published = report.Value
                    ?? await WaitUntilPublishedOrStoppedAsync(report, startedId, CancellationToken.None).ConfigureAwait(false);
                if (published is not null)
                {
                    lease.Attach(new OwnedDesktopProcess(startedId, published.ProcessId, published.Elevated, published.StartedAt));
                }
            }

            throw;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private static JobInfo WithLaunch(JobInfo info, ProcessLaunchReport? launch) =>
        launch is null || info.Launch is not null ? info : info with { Launch = launch };

    private async Task<ProcessLaunchReport?> WaitForLaunchAsync(ProcessLaunchReportBox report, string jobId, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (report.Value is { } published)
            {
                return published;
            }

            OperationResult<JobInfo> current = jobs.Get(jobId);
            if (current.Value is { State: not JobState.Running })
            {
                return report.Value;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return report.Value;
    }

    private async Task<ProcessLaunchReport?> WaitUntilPublishedOrStoppedAsync(
        ProcessLaunchReportBox report,
        string jobId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            if (report.Value is { } published)
            {
                return published;
            }

            OperationResult<JobInfo> current = jobs.Get(jobId);
            if (current.Value is not { State: JobState.Running })
            {
                return report.Value;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    [McpServerTool(Name = "list_processes", UseStructuredContent = true)]
    [Description("Lists running processes with pid, name, session id and start time. Filters are optional.")]
    public IReadOnlyList<ProcessSummary> ListProcesses(
        [Description("Case-insensitive substring of the process name.")] string? nameFilter = null,
        [Description("Only this process id.")] int? pid = null,
        [Description("Only this session id (0 is services, the console session is usually 1).")] int? sessionId = null,
        [Description("Maximum rows, 1 to 2000.")] int limit = 500) =>
        ProcessControl.List(nameFilter, pid, sessionId, Math.Clamp(limit, 1, 2000));

    [McpServerTool(Name = "close_app", UseStructuredContent = true)]
    [Description(
        "Politely closes applications by posting WM_CLOSE to their top-level windows. Select by pid, processName and/or "
        + "titleRegex (filters combine: pid or name, narrowed by title). Waits gracefulTimeoutSeconds, then returns per-process "
        + "outcomes exited, stillRunning, and unknown, with windowsPosted, postError, verificationError, and pidReused. "
        + "stillRunning lists only processes confirmed still alive. It never kills them. "
        + "context 'interactive' (default) acts on the console user's desktop.")]
    public async Task<OperationResult<CloseReport>> CloseApp(
        [Description("Process id.")] int? pid = null,
        [Description("Process name, with or without .exe.")] string? processName = null,
        [Description(".NET regular expression matched against window titles (case-insensitive).")] string? titleRegex = null,
        [Description("Seconds to wait for exit after WM_CLOSE, 0 to 600.")] int gracefulTimeoutSeconds = 10,
        [Description("'interactive' (default) or 'service'.")] string context = "interactive",
        [Description("Interactive only: use the elevated token so elevated windows can be closed.")] bool elevated = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseContext(context, out LaunchContext launchContext))
        {
            return OperationResult<CloseReport>.Fail("invalid_request", "context must be 'service' or 'interactive'.");
        }

        CloseSelector selector = new(
            pid is { } id ? [id] : [],
            string.IsNullOrWhiteSpace(processName) ? [] : [processName.Trim()],
            string.IsNullOrWhiteSpace(titleRegex) ? null : titleRegex);
        if (selector.IsEmpty)
        {
            return OperationResult<CloseReport>.Fail("invalid_request", "Provide pid, processName, or titleRegex.");
        }

        if (pid is { } own && own == Environment.ProcessId)
        {
            return OperationResult<CloseReport>.Fail("refused", "Refusing to close the Vestigo process itself.");
        }

        return await closer.CloseAsync(selector, Math.Clamp(gracefulTimeoutSeconds, 0, 600), launchContext, elevated, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "kill_process", UseStructuredContent = true)]
    [Description(
        "Terminates a process by pid or exact name. entireTree also kills its descendants. "
        + "Refuses the Vestigo process, pid 0 and pid 4.")]
    public OperationResult<IReadOnlyList<KillOutcome>> KillProcess(
        [Description("Process id.")] int? pid = null,
        [Description("Exact process name, with or without .exe. Every match is killed.")] string? processName = null,
        [Description("Also kill child processes.")] bool entireTree = false) =>
        ProcessControl.Kill(pid, processName, entireTree, Environment.ProcessId);

    internal static bool TryParseContext(string? value, out LaunchContext context)
    {
        context = LaunchContext.Service;
        if (string.Equals(value, "service", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(value, "interactive", StringComparison.OrdinalIgnoreCase))
        {
            context = LaunchContext.Interactive;
            return true;
        }

        return false;
    }

    private string? FindPwsh()
    {
        string? found = resolver.FindOnPath("pwsh.exe");
        if (found is not null)
        {
            return found;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string standard = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
        return File.Exists(standard) ? standard : null;
    }

    private static OperationResult<RunProcessResult> Fail(string code, string message) =>
        OperationResult<RunProcessResult>.Fail(code, message);
}
