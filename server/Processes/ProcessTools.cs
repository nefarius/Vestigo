using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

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
    VestigoOptions? options = null,
    IPowerShellRuntimeResolver? powerShellRuntimes = null,
    ILogger<ProcessTools>? logger = null)
{
    private readonly IPowerShellRuntimeResolver _powerShell =
        powerShellRuntimes ?? PowerShellRuntimeResolver.CreateDefault(resolver);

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

        if (LaunchSelectorError(launchContext, desktopSessionId, sessionId) is { } selectorError)
        {
            return Fail(selectorError.Code, selectorError.Message);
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

    [McpServerTool(Name = "run_powershell", UseStructuredContent = true)]
    [Description(
        "Runs PowerShell as a job in the Processes module. script is inline text (at most 512 KiB) or scriptPath is a file "
        + "under a root with Execute access; the two are mutually exclusive. parameters are a JSON object passed on stdin "
        + "and splatted for a script file, or exposed as $VestigoParams for inline script. Stdin keeps submitted payloads out of "
        + "the PowerShell command line, disk, and Vestigo's launch log, though PowerShell logging policies can still record scripts "
        + "and parameters and job spools retain anything the script emits. runtime is auto (pwsh, then Windows PowerShell 5.1), pwsh, or windowsPowerShell. "
        + "outputMode text formats the success pipeline to stdout; json returns those objects as Data (parsed JSON, not a string) "
        + "and leaves Write-Host on stdout. errorAction is continue or stop. context, elevated, desktopSessionId, and sessionId "
        + "match run_process, including Vestigo:Processes:AllowSessionTargeting. timeoutSeconds is the execution limit "
        + "(clamped to 1..600, default 60). wait is seconds to wait (clamped to 0..300, default 30); 0 returns after launch is observed.")]
    public async Task<OperationResult<RunPowerShellResult>> RunPowerShell(
        [Description("Inline PowerShell script. Mutually exclusive with scriptPath. At most 512 KiB of UTF-8.")] string? script = null,
        [Description("Script file under a root with Execute access (name:relative\\path or absolute). Mutually exclusive with script.")] string? scriptPath = null,
        [Description("JSON object passed on stdin. Script files receive it as splatted parameters. Inline scripts read $VestigoParams. Never interpolated into the command line.")] Dictionary<string, JsonElement>? parameters = null,
        [Description("auto (default: pwsh, then Windows PowerShell 5.1), pwsh, or windowsPowerShell.")] string runtime = "auto",
        [Description("text (default) formats pipeline output to stdout. json returns it as Data and leaves Write-Host on stdout.")] string outputMode = "text",
        [Description("ConvertTo-Json depth for outputMode json. Clamped to 1..16.")] int jsonDepth = 4,
        [Description("continue (default) or stop. Sets $ErrorActionPreference.")] string errorAction = "continue",
        [Description("'service' (default) or 'interactive'.")] string context = "service",
        [Description("Interactive only: target an explicit WTS session id. Requires Vestigo:Processes:AllowSessionTargeting. Refused together with desktopSessionId before that gate is checked.")] int? sessionId = null,
        [Description("Interactive only: run with the elevated linked token.")] bool elevated = false,
        [Description("Managed desktop session id from create_desktop_session. Requires context interactive. Cannot be combined with sessionId.")] string? desktopSessionId = null,
        [Description("Working directory under a root with Read access. Defaults to the PowerShell executable's directory.")] string? workingDirectory = null,
        [Description("Environment variable overrides.")] Dictionary<string, string>? env = null,
        [Description("Execution limit in seconds. Clamped to 1..600. The process tree is killed and the job fails with execution_timed_out.")] int timeoutSeconds = 60,
        [Description("Seconds to wait (clamped to 0..300) before returning. 0 returns after launch is observed.")] int wait = 30,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseContext(context, out LaunchContext launchContext))
        {
            return FailPowerShell("invalid_request", "context must be 'service' or 'interactive'.");
        }

        if (!TryNormalizeOutputMode(outputMode, out string mode))
        {
            return FailPowerShell("invalid_request", "outputMode must be 'text' or 'json'.");
        }

        if (!TryNormalizeErrorAction(errorAction, out string action))
        {
            return FailPowerShell("invalid_request", "errorAction must be 'continue' or 'stop'.");
        }

        int depth = Math.Clamp(jsonDepth, PowerShellLaunchPlanner.MinJsonDepth, PowerShellLaunchPlanner.MaxJsonDepth);
        int timeout = Math.Clamp(timeoutSeconds, PowerShellLaunchPlanner.MinTimeoutSeconds, PowerShellLaunchPlanner.MaxTimeoutSeconds);
        int seconds = Math.Clamp(wait, PowerShellLaunchPlanner.MinWaitSeconds, PowerShellLaunchPlanner.MaxWaitSeconds);
        if (LaunchScriptError(script, scriptPath) is { } scriptError)
        {
            return FailPowerShell(scriptError.Code, scriptError.Message);
        }

        IReadOnlyDictionary<string, string> environment = env ?? new Dictionary<string, string>();
        if (LaunchPlanner.Validate([], environment, workingDirectory) is { } invalid)
        {
            return FailPowerShell("invalid_request", invalid);
        }

        string? resolvedScriptPath = null;
        if (scriptPath is not null)
        {
            PathCheck scriptCheck = roots.ResolveExisting(scriptPath, RootAccess.Execute);
            if (!scriptCheck.Success)
            {
                return FailPowerShell(scriptCheck.ErrorCode!, scriptCheck.Error!);
            }

            if (!File.Exists(scriptCheck.FullPath))
            {
                return FailPowerShell("invalid_path", "scriptPath is not a file.");
            }

            resolvedScriptPath = scriptCheck.FullPath;
        }

        string? directory = null;
        if (workingDirectory is not null)
        {
            PathCheck check = roots.ResolveExisting(workingDirectory, RootAccess.Read);
            if (!check.Success)
            {
                return FailPowerShell(check.ErrorCode!, check.Error!);
            }

            if (!Directory.Exists(check.FullPath))
            {
                return FailPowerShell("invalid_path", "workingDirectory is not a directory.");
            }

            directory = check.FullPath;
        }

        OperationResult<ResolvedPowerShellRuntime> resolvedRuntime = _powerShell.Resolve(runtime);
        if (!resolvedRuntime.Success)
        {
            return resolvedRuntime.FailAs<RunPowerShellResult>();
        }

        ResolvedPowerShellRuntime resolved = resolvedRuntime.Value!;
        directory ??= Path.GetDirectoryName(resolved.Executable);
        if (ParameterJson(parameters) is { } parameterError)
        {
            return FailPowerShell(parameterError.Code, parameterError.Message);
        }

        string? parameterJson = parameters is { Count: > 0 } ? JsonSerializer.Serialize(parameters) : null;
        if (LaunchSelectorError(launchContext, desktopSessionId, sessionId) is { } selectorError)
        {
            return FailPowerShell(selectorError.Code, selectorError.Message);
        }

        OperationResult<bool> available = launcher.CheckAvailability(launchContext, elevated, sessionId);
        if (!available.Success)
        {
            return available.FailAs<RunPowerShellResult>();
        }

        PowerShellBootstrap bootstrap = PowerShellLaunchPlanner.Create(
            script,
            resolvedScriptPath,
            parameterJson,
            mode,
            depth,
            action);
        int stdinBytes = ProcessText.Utf8NoBom.GetByteCount(bootstrap.StandardInput);
        ManagedDesktopLease? lease = null;
        ProcessLaunchReportBox? report = null;
        string? startedId = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(desktopSessionId))
            {
                if (desktops is null)
                {
                    return FailPowerShell("desktop_sessions_disabled", "Managed desktop sessions require the Desktop module and Vestigo:Desktop:AllowDesktopSessions.");
                }

                OperationResult<ManagedDesktopLease> leased = await desktops.LeaseForLaunchAsync(desktopSessionId, cancellationToken).ConfigureAwait(false);
                if (!leased.Success)
                {
                    return leased.FailAs<RunPowerShellResult>();
                }

                lease = leased.Value;
            }

            report = new ProcessLaunchReportBox();
            LaunchRequest request = new(
                resolved.Executable,
                bootstrap.Arguments,
                directory,
                environment,
                launchContext,
                elevated,
                lease?.DesktopPath,
                report,
                StandardInputText: bootstrap.StandardInput,
                TargetSessionId: sessionId);
            string description = sessionId is int sid
                ? $"interactive(session {sid}): {resolved.Kind}"
                : $"{launchContext.ToString().ToLowerInvariant()}: {resolved.Kind}";
            OperationResult<JobInfo> started = jobs.Start(
                "powershell",
                description,
                (output, token) => launcher.RunAsync(request, output, token),
                TimeSpan.FromSeconds(timeout));
            if (!started.Success)
            {
                return FailPowerShell(started.ErrorCode!, started.Error!);
            }

            startedId = started.Value!.Id;
            string launchJobId = startedId;
            _ = report.Ready.ContinueWith(
                completed => jobs.SetLaunch(launchJobId, completed.Result),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
            ProcessLaunchReport? launch = await WaitForLaunchAsync(report, startedId, cancellationToken).ConfigureAwait(false);
            if (lease is not null && launch is null)
            {
                launch = await WaitUntilPublishedOrStoppedAsync(report, startedId, cancellationToken).ConfigureAwait(false);
            }

            if (launch is not null)
            {
                jobs.SetLaunch(startedId, launch);
            }

            if (lease is not null && launch is not null)
            {
                lease.Attach(new OwnedDesktopProcess(started.Value.Id, launch.ProcessId, launch.Elevated, launch.StartedAt));
            }

            lease?.Dispose();
            lease = null;

            JobInfo current = WithLaunch(jobs.Get(startedId).Value ?? started.Value, launch);
            if (seconds > 0)
            {
                OperationResult<JobInfo> finished = await jobs.WaitAsync(startedId, TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
                current = WithLaunch(finished.Value!, launch);
            }

            bool stillRunning = current.State == JobState.Running;
            bool executionTimedOut = current.FailureKind == "timed_out" || current.ErrorCode == "execution_timed_out";
            RunPowerShellResult result = stillRunning
                ? new RunPowerShellResult(
                    current,
                    new PowerShellRuntimeInfo(null, null, resolved.Executable),
                    false,
                    false,
                    null,
                    null,
                    string.Empty,
                    string.Empty,
                    [],
                    current.OutputTruncated,
                    seconds > 0,
                    true,
                    current.CommandSucceeded)
                : ParseFinished(current, resolved.Executable, bootstrap.Sentinel);
            if (!stillRunning && executionTimedOut)
            {
                result = result with { TimedOut = true, CommandSucceeded = false };
            }

            LogPowerShell(resolved.Kind, context, sessionId, result.Job, stdinBytes);
            return OperationResult<RunPowerShellResult>.Ok(result);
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

    private void LogPowerShell(string runtimeKind, string context, int? sessionId, JobInfo job, int stdinBytes) =>
        logger?.LogInformation(
            "run_powershell runtime {Runtime} context {Context} session {SessionId} job {JobId} exit {ExitCode} stdinBytes {StdinBytes} stdoutBytes {StdoutBytes} stderrBytes {StderrBytes}",
            runtimeKind,
            context,
            sessionId,
            job.Id,
            job.ExitCode,
            stdinBytes,
            job.StdoutBytes,
            job.StderrBytes);

    private RunPowerShellResult ParseFinished(JobInfo job, string executable, string sentinel)
    {
        (string stdout, bool stdoutIncomplete) = ReadStream(job.Id, "stdout");
        (string stderr, bool stderrIncomplete) = ReadStream(job.Id, "stderr");
        PowerShellMetadata metadata = PowerShellResultParser.Parse(stdout, stderr, sentinel);
        bool executionTimedOut = job.FailureKind == "timed_out" || job.ErrorCode == "execution_timed_out";
        return new RunPowerShellResult(
            job,
            new PowerShellRuntimeInfo(metadata.Edition, metadata.Version, executable),
            metadata.HadTerminatingError,
            metadata.HadNonTerminatingErrors,
            metadata.NativeExitCode,
            metadata.Data,
            metadata.Stdout,
            metadata.Stderr,
            metadata.Errors,
            job.OutputTruncated || metadata.TrailerIncomplete || stdoutIncomplete || stderrIncomplete,
            executionTimedOut,
            false,
            job.CommandSucceeded);
    }

    /// <summary>
    ///     Reads a finished spool to the end. A safety ceiling past <c>MaxJobOutputBytes</c> sets the incomplete flag
    ///     so <see cref="RunPowerShellResult.Truncated" /> stays true instead of reporting a partial stream as complete.
    /// </summary>
    private (string Text, bool Incomplete) ReadStream(string jobId, string stream)
    {
        System.Text.StringBuilder builder = new();
        long offset = 0;
        long ceiling = (options?.MaxJobOutputBytes > 0 ? options.MaxJobOutputBytes : 64L * 1024 * 1024) + 4096;
        while (true)
        {
            OperationResult<JobOutputPage> read = jobs.ReadOutput(jobId, offset, null, stream);
            if (!read.Success || read.Value is not { } chunk)
            {
                return (builder.ToString(), true);
            }

            if (chunk.Text.Length > 0)
            {
                builder.Append(chunk.Text);
            }

            if (!chunk.HasMore)
            {
                return (builder.ToString(), false);
            }

            if (chunk.NextOffset <= offset || builder.Length > ceiling)
            {
                return (builder.ToString(), true);
            }

            offset = chunk.NextOffset;
        }
    }

    private (string Code, string Message)? LaunchSelectorError(LaunchContext launchContext, string? desktopSessionId, int? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(desktopSessionId) && launchContext != LaunchContext.Interactive)
        {
            return ("invalid_request", "desktopSessionId requires context 'interactive'. A managed desktop is on the console user's window station.");
        }

        if (sessionId is int target)
        {
            if (launchContext != LaunchContext.Interactive)
            {
                return ("invalid_request", "sessionId requires context 'interactive'.");
            }

            if (target < 0)
            {
                return ("invalid_request", "sessionId must not be negative.");
            }

            if (target == 0)
            {
                return ("session_0_refused", "Refusing to launch an interactive process in Windows session 0 (services). Use context 'service' instead.");
            }

            if (!string.IsNullOrWhiteSpace(desktopSessionId))
            {
                return ("invalid_request", "desktopSessionId cannot be combined with explicit sessionId; managed desktops live in the console user's window station.");
            }

            if (options?.Processes.AllowSessionTargeting != true)
            {
                return ("session_targeting_disabled", "Targeting an explicit Windows session requires Vestigo:Processes:AllowSessionTargeting to be enabled.");
            }
        }

        return null;
    }

    private static (string Code, string Message)? LaunchScriptError(string? script, string? scriptPath)
    {
        bool hasScript = script is not null;
        bool hasPath = scriptPath is not null;
        if (hasScript && hasPath)
        {
            return ("invalid_request", "script and scriptPath are mutually exclusive.");
        }

        if (!hasScript && !hasPath)
        {
            return ("invalid_request", "Provide script or scriptPath.");
        }

        if (hasScript)
        {
            if (script!.Contains('\0'))
            {
                return ("invalid_request", "script contains a NUL character.");
            }

            if (string.IsNullOrWhiteSpace(script))
            {
                return ("invalid_request", "script is empty.");
            }

            if (PowerShellLaunchPlanner.ScriptBytes(script) > PowerShellLaunchPlanner.MaxScriptBytes)
            {
                return ("invalid_request", "script exceeds 512 KiB.");
            }
        }
        else if (scriptPath!.Contains('\0'))
        {
            return ("invalid_request", "scriptPath contains a NUL character.");
        }

        return null;
    }

    private static (string Code, string Message)? ParameterJson(Dictionary<string, JsonElement>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return null;
        }

        HashSet<string> topLevelKeys = new(StringComparer.OrdinalIgnoreCase);
        foreach (string key in parameters.Keys)
        {
            if (string.IsNullOrEmpty(key) || key.Contains('\0'))
            {
                return ("invalid_request", "parameter names cannot be empty or contain NUL characters.");
            }

            if (!topLevelKeys.Add(key))
            {
                return ("invalid_request", "parameter names cannot differ only by case.");
            }
        }

        foreach (JsonElement value in parameters.Values)
        {
            (string Code, string Message)? error = ValidateParameterElement(value, depth: 1);
            if (error is not null)
            {
                return error;
            }
        }

        string json = JsonSerializer.Serialize(parameters);
        if (ProcessText.Utf8NoBom.GetByteCount(json) > PowerShellLaunchPlanner.MaxParameterBytes)
        {
            return ("invalid_request", "parameters exceed 256 KiB.");
        }

        return null;
    }

    private static (string Code, string Message)? ValidateParameterElement(JsonElement element, int depth)
    {
        if (depth > PowerShellLaunchPlanner.MaxParameterDepth)
        {
            return ("invalid_request", $"parameters exceed the maximum nesting depth of {PowerShellLaunchPlanner.MaxParameterDepth}.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Name.Length == 0 || property.Name.Contains('\0'))
                    {
                        return ("invalid_request", "parameter names cannot be empty or contain NUL characters.");
                    }

                    if (!seen.Add(property.Name))
                    {
                        return ("invalid_request", "parameter names cannot differ only by case.");
                    }

                    (string Code, string Message)? nested = ValidateParameterElement(property.Value, depth + 1);
                    if (nested is not null)
                    {
                        return nested;
                    }
                }

                return null;
            }
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    (string Code, string Message)? nested = ValidateParameterElement(item, depth + 1);
                    if (nested is not null)
                    {
                        return nested;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    private static bool TryNormalizeOutputMode(string? value, out string mode)
    {
        if (string.Equals(value, PowerShellLaunchPlanner.OutputText, StringComparison.OrdinalIgnoreCase))
        {
            mode = PowerShellLaunchPlanner.OutputText;
            return true;
        }

        if (string.Equals(value, PowerShellLaunchPlanner.OutputJson, StringComparison.OrdinalIgnoreCase))
        {
            mode = PowerShellLaunchPlanner.OutputJson;
            return true;
        }

        mode = string.Empty;
        return false;
    }

    private static bool TryNormalizeErrorAction(string? value, out string action)
    {
        if (string.Equals(value, PowerShellLaunchPlanner.ErrorContinue, StringComparison.OrdinalIgnoreCase))
        {
            action = PowerShellLaunchPlanner.ErrorContinue;
            return true;
        }

        if (string.Equals(value, PowerShellLaunchPlanner.ErrorStop, StringComparison.OrdinalIgnoreCase))
        {
            action = PowerShellLaunchPlanner.ErrorStop;
            return true;
        }

        action = string.Empty;
        return false;
    }

    private static OperationResult<RunPowerShellResult> FailPowerShell(string code, string message) =>
        OperationResult<RunPowerShellResult>.Fail(code, message);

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
