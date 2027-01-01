using System.ComponentModel;

using ModelContextProtocol.Server;

namespace Vestigo.Jobs;

/// <summary>MCP tool that waits until a host condition holds.</summary>
[McpServerToolType]
public sealed class WaitTools(WaitConditionService waits)
{
    [McpServerTool(Name = "wait_for_condition", UseStructuredContent = true)]
    [Description(
        "Waits until a condition stays true, or until the timeout elapses. "
        + "kind is process_started, process_exited, service_state, path_exists, path_absent, file_content_match, "
        + "tcp_endpoint_ready, window_present, window_absent, or job_terminal. "
        + "A disabled owning module fails with module_disabled and does not poll. "
        + "timeoutSeconds is clamped to 1..300, pollIntervalMs to 100..5000 (at least 500 for window kinds), and stabilityMs to 0..30000. "
        + "The condition must remain true for stabilityMs; a false check restarts that clock. "
        + "Timeout returns success with Satisfied false and TimedOut true. "
        + "file_content_match returns only a short snippet and does not log file contents. "
        + "Loopback tcp_endpoint_ready is allowed directly. Any other destination requires Diagnostics, AllowNetworkProbes, and AllowedProbeDestinations. "
        + "job_terminal waits on the job instead of polling.")]
    public Task<OperationResult<WaitConditionResult>> WaitForCondition(
        [Description("process_started, process_exited, service_state, path_exists, path_absent, file_content_match, tcp_endpoint_ready, window_present, window_absent, or job_terminal.")] string kind,
        [Description("Process id. For process_exited, a later start time means the original process exited.")] int? pid = null,
        [Description("Process name, with or without .exe. Case-insensitive.")] string? processName = null,
        [Description("Windows session id. For windows, this filters the enumerated session and does not retarget the helper.")] int? sessionId = null,
        [Description("Process start time. For process_exited this requires pid. A different start time on that pid means the original process exited. An unreadable start time does not.")] DateTimeOffset? expectedStartTimeUtc = null,
        [Description("Windows service name.")] string? serviceName = null,
        [Description("stopped, start_pending, stop_pending, running, continue_pending, pause_pending, or paused.")] string? expectedState = null,
        [Description("root:relative\\path or an absolute path inside a root with Read access.")] string? path = null,
        [Description("any (default), file, or directory.")] string? entryType = null,
        [Description("Literal text, or a regular expression when isRegex is true. Required for file_content_match.")] string? pattern = null,
        [Description("When true, pattern is a regular expression with a one-second timeout. Default is an ordinal literal.")] bool isRegex = false,
        [Description("Byte offset to start reading. Cannot be combined with tailBytes. The read is at most 1 MiB.")] long? fromOffset = null,
        [Description("Read only the last N bytes, clamped to 1 MiB. Cannot be combined with fromOffset.")] int? tailBytes = null,
        [Description("Host name or IP address. Loopback and localhost skip the Diagnostics probe gate.")] string? host = null,
        [Description("TCP port, 1-65535.")] int? port = null,
        [Description("Case-insensitive regular expression matched against window titles, with a one-second timeout.")] string? titleRegex = null,
        [Description("Window class name, case-insensitive.")] string? className = null,
        [Description("interactive (default) or service.")] string? context = null,
        [Description("Job id for job_terminal.")] string? jobId = null,
        [Description("Terminal states to accept: succeeded, failed, or cancelled. Omit to accept any finished job.")] string[]? expectedStates = null,
        [Description("Maximum seconds to wait. Clamped to 1..300.")] int timeoutSeconds = 30,
        [Description("Milliseconds between checks. Clamped to 100..5000, and at least 500 for window kinds.")] int pollIntervalMs = 500,
        [Description("Milliseconds the condition must stay true. A false check resets the clock. Clamped to 0..30000. Ignored for job_terminal.")] int stabilityMs = 0,
        CancellationToken cancellationToken = default) =>
        waits.WaitAsync(
            new WaitConditionRequest
            {
                Kind = kind,
                Pid = pid,
                ProcessName = processName,
                SessionId = sessionId,
                ExpectedStartTimeUtc = expectedStartTimeUtc,
                ServiceName = serviceName,
                ExpectedState = expectedState,
                Path = path,
                EntryType = entryType,
                Pattern = pattern,
                IsRegex = isRegex,
                FromOffset = fromOffset,
                TailBytes = tailBytes,
                Host = host,
                Port = port,
                TitleRegex = titleRegex,
                ClassName = className,
                Context = context,
                JobId = jobId,
                ExpectedStates = expectedStates,
                TimeoutSeconds = timeoutSeconds,
                PollIntervalMs = pollIntervalMs,
                StabilityMs = stabilityMs
            },
            cancellationToken);
}
