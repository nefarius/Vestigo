using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;

using Vestigo.Desktop;
using Vestigo.Processes;

namespace Vestigo.Jobs;

/// <summary>Normalized <c>wait_for_condition</c> kind names.</summary>
public static class WaitConditionKind
{
    public const string ProcessStarted = "process_started";

    public const string ProcessExited = "process_exited";

    public const string ServiceState = "service_state";

    public const string PathExists = "path_exists";

    public const string PathAbsent = "path_absent";

    public const string FileContentMatch = "file_content_match";

    public const string TcpEndpointReady = "tcp_endpoint_ready";

    public const string WindowPresent = "window_present";

    public const string WindowAbsent = "window_absent";

    public const string JobTerminal = "job_terminal";

    public static readonly IReadOnlyList<string> All =
    [
        ProcessStarted,
        ProcessExited,
        ServiceState,
        PathExists,
        PathAbsent,
        FileContentMatch,
        TcpEndpointReady,
        WindowPresent,
        WindowAbsent,
        JobTerminal
    ];

    public static string? Normalize(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        string text = kind.Trim().Replace('-', '_').Replace(' ', '_').ToLowerInvariant();
        while (text.Contains("__", StringComparison.Ordinal))
        {
            text = text.Replace("__", "_", StringComparison.Ordinal);
        }

        return All.Contains(text) ? text : null;
    }

    public static bool IsWindow(string kind) => kind is WindowPresent or WindowAbsent;
}

/// <summary>Arguments for one <c>wait_for_condition</c> call. Unused fields are ignored for the selected kind.</summary>
public sealed record WaitConditionRequest
{
    public string? Kind { get; init; }

    public int? Pid { get; init; }

    public string? ProcessName { get; init; }

    public int? SessionId { get; init; }

    public DateTimeOffset? ExpectedStartTimeUtc { get; init; }

    public string? ServiceName { get; init; }

    public string? ExpectedState { get; init; }

    public string? Path { get; init; }

    public string? EntryType { get; init; }

    public string? Pattern { get; init; }

    public bool IsRegex { get; init; }

    public long? FromOffset { get; init; }

    public int? TailBytes { get; init; }

    public string? Host { get; init; }

    public int? Port { get; init; }

    public string? TitleRegex { get; init; }

    public string? ClassName { get; init; }

    public string? Context { get; init; }

    public string? JobId { get; init; }

    public IReadOnlyList<string>? ExpectedStates { get; init; }

    public int TimeoutSeconds { get; init; } = 30;

    public int PollIntervalMs { get; init; } = 500;

    public int StabilityMs { get; init; }
}

/// <summary>Final observation from <c>wait_for_condition</c>. Timeout is a successful result with <see cref="Satisfied" /> false.</summary>
public sealed record WaitConditionResult(
    string Kind,
    bool Satisfied,
    bool TimedOut,
    long ElapsedMs,
    int ChecksPerformed,
    long StableForMs,
    object? Observed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Diagnostics);

/// <summary>Process row used to decide <c>process_started</c> and <c>process_exited</c>.</summary>
public sealed record ProcessSnapshot(int Pid, string Name, int SessionId, DateTimeOffset? StartTimeUtc);

/// <summary>Last process check. <see cref="Present" /> is the matched process, not merely any pid reuse.</summary>
public sealed record ProcessWaitObservation(bool Present, int? Pid, string? Name, int? SessionId, DateTimeOffset? StartTimeUtc);

/// <summary>Last service check. <see cref="State" /> is null when the service does not exist yet.</summary>
public sealed record ServiceWaitObservation(string ServiceName, bool Found, string? State);

/// <summary>Last path check. <see cref="Path" /> is a root alias when one exists.</summary>
public sealed record PathWaitObservation(string Path, string EntryType, bool Exists, string? ActualKind);

/// <summary>
///     Last file match. <see cref="Snippet" /> is at most 512 characters from the matching line.
///     The file itself is not returned.
/// </summary>
public sealed record FileMatchObservation(
    string Path,
    bool Matched,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Snippet,
    long WindowStart,
    int WindowBytes);

/// <summary>Last TCP connect attempt. Resolved addresses are not included.</summary>
public sealed record TcpWaitObservation(string Host, int Port, bool Connected, bool Loopback);

/// <summary>Last window check. <see cref="Title" /> is one sample, truncated to 128 characters.</summary>
public sealed record WindowWaitObservation(
    int MatchCount,
    bool Truncated,
    int? Pid,
    string? ProcessName,
    string? ClassName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title);

/// <summary>Job state after <c>JobManager.WaitAsync</c>.</summary>
public sealed record JobWaitObservation(string JobId, string StateName, string FailureKind, int? ExitCode, bool Terminal);

/// <summary>Lists processes for a wait. Implementations must not log command lines.</summary>
public interface IProcessWaitProbe
{
    IReadOnlyList<ProcessSnapshot> Query(string? processName, int? pid, int? sessionId);
}

/// <summary>One bounded TCP connect used by <c>tcp_endpoint_ready</c>.</summary>
public interface ITcpConnectProbe
{
    Task<bool> TryConnectAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Filters passed to a window listing.</summary>
public sealed record WindowWaitQuery(string Context, int? Pid, string? ProcessName, string? TitleRegex, string? ClassName, int? SessionId);

/// <summary>One window row. <see cref="SessionId" /> is the session that was enumerated.</summary>
public sealed record WindowSnapshot(int Pid, string ProcessName, string Title, string ClassName, int? SessionId);

/// <summary>Windows returned for one check. <see cref="Truncated" /> means absence cannot be proved.</summary>
public sealed record WindowWaitList(IReadOnlyList<WindowSnapshot> Windows, bool Truncated);

/// <summary>Lists windows for <c>window_present</c> and <c>window_absent</c>.</summary>
public interface IWindowWaitProbe
{
    Task<OperationResult<WindowWaitList>> ListAsync(WindowWaitQuery query, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Process listing backed by <see cref="ProcessControl" />.</summary>
public sealed class ProcessControlWaitProbe : IProcessWaitProbe
{
    /// <summary>
    ///     <paramref name="processName" /> is matched as given.
    ///     <see cref="Process.ProcessName" /> already omits <c>.exe</c>, and the wait removes one trailing suffix before this call.
    /// </summary>
    public IReadOnlyList<ProcessSnapshot> Query(string? processName, int? pid, int? sessionId)
    {
        if (pid is int id)
        {
            return QueryPid(id, sessionId);
        }

        string? name = string.IsNullOrWhiteSpace(processName) ? null : processName.Trim();
        Process[] processes = string.IsNullOrEmpty(name) ? Process.GetProcesses() : Process.GetProcessesByName(name);
        List<ProcessSnapshot> result = [];
        foreach (Process process in processes)
        {
            using (process)
            {
                if (TrySnapshot(process, sessionId) is { } snapshot)
                {
                    result.Add(snapshot);
                }
            }
        }

        return result;
    }

    private static IReadOnlyList<ProcessSnapshot> QueryPid(int pid, int? sessionId)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return TrySnapshot(process, sessionId) is { } snapshot ? [snapshot] : [];
        }
        catch (ArgumentException)
        {
            return [];
        }
    }

    private static ProcessSnapshot? TrySnapshot(Process process, int? sessionId)
    {
        try
        {
            if (sessionId is int session && process.SessionId != session)
            {
                return null;
            }

            string name;
            try
            {
                name = process.ProcessName;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                name = "";
            }

            return new ProcessSnapshot(process.Id, name, process.SessionId, ReadStart(process));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static DateTimeOffset? ReadStart(Process process)
    {
        try
        {
            return new DateTimeOffset(process.StartTime);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>TCP connect with a caller-supplied budget. Connection refused and attempt timeout are false.</summary>
public sealed class SocketTcpConnectProbe : ITcpConnectProbe
{
    public async Task<bool> TryConnectAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using TcpClient client = new();
        try
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(timeout);
            await client.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is SocketException or IOException or TimeoutException)
        {
            return false;
        }
    }
}

/// <summary>Window listing through <see cref="DesktopInventory" />. Hidden top-level windows count as present.</summary>
public sealed class DesktopWindowWaitProbe(DesktopInventory inventory) : IWindowWaitProbe
{
    public Task<OperationResult<WindowWaitList>> ListAsync(WindowWaitQuery query, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!ProcessTools.TryParseContext(query.Context, out LaunchContext launch))
        {
            return Task.FromResult(OperationResult<WindowWaitList>.Fail("invalid_request", "context must be 'service' or 'interactive'."));
        }

        return ListSelectedAsync(query, launch, timeout, cancellationToken);
    }

    /// <summary>
    ///     Builds the helper filter. <see cref="WindowSelector" /> treats pid and process name as alternatives,
    ///     so a combined filter passes only the pid. The pid already narrows the 500-row cap; the caller still
    ///     checks <see cref="WindowWaitQuery.ProcessName" /> on the returned rows.
    /// </summary>
    internal static WindowSelector CreateSelector(WindowWaitQuery query)
    {
        bool hasPid = query.Pid is int;
        string? processName = string.IsNullOrWhiteSpace(query.ProcessName) ? null : query.ProcessName.Trim();
        return new WindowSelector(
            hasPid ? [query.Pid!.Value] : [],
            hasPid || processName is null ? [] : [processName],
            string.IsNullOrWhiteSpace(query.TitleRegex) ? null : query.TitleRegex,
            string.IsNullOrWhiteSpace(query.ClassName) ? null : query.ClassName.Trim(),
            true,
            false,
            WindowSelector.DefaultLimit);
    }

    private async Task<OperationResult<WindowWaitList>> ListSelectedAsync(
        WindowWaitQuery query,
        LaunchContext launch,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        WindowSelector selector = CreateSelector(query);
        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero)
        {
            budget.CancelAfter(timeout);
        }

        OperationResult<WindowListResult> listed = await inventory.ListWindowsAsync(
            selector,
            launch,
            elevated: false,
            budget.Token).ConfigureAwait(false);
        if (!listed.Success)
        {
            if (listed.ErrorCode == "invalid_request" &&
                listed.Error?.Contains("timed out", StringComparison.OrdinalIgnoreCase) == true)
            {
                return OperationResult<WindowWaitList>.Fail("regex_timeout", "titleRegex timed out.");
            }

            return listed.FailAs<WindowWaitList>();
        }

        return OperationResult<WindowWaitList>.Ok(SelectWindows(query, listed.Value!));
    }

    /// <summary>
    ///     Applies the caller's session and combined pid/name filters.
    ///     A truncated listing from a different known session cannot hide a match, so that result is not truncated.
    /// </summary>
    internal static WindowWaitList SelectWindows(WindowWaitQuery query, WindowListResult listed)
    {
        if (query.SessionId is int session && listed.SessionId != session)
        {
            return new WindowWaitList([], false);
        }

        IEnumerable<WindowSnapshot> windows = listed.Windows
            .Select(window => new WindowSnapshot(window.ProcessId, window.ProcessName, window.Title, window.ClassName, listed.SessionId));
        if (query.Pid is int && !string.IsNullOrWhiteSpace(query.ProcessName))
        {
            string processName = query.ProcessName.Trim();
            windows = windows.Where(window =>
                string.Equals(processName, window.ProcessName, StringComparison.OrdinalIgnoreCase));
        }

        return new WindowWaitList(windows.ToArray(), listed.Truncated);
    }
}
