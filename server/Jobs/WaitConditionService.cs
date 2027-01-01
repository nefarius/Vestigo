using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;

using Vestigo.Configuration;
using Vestigo.Desktop;
using Vestigo.Diagnostics;
using Vestigo.Modules;
using Vestigo.Processes;
using Vestigo.Security;
using Vestigo.Services;

namespace Vestigo.Jobs;

/// <summary>
///     Polls a condition until it stays true for the stability window, the timeout elapses, or the call is cancelled.
///     A timeout is <see cref="OperationResult{T}.Ok" /> with <see cref="WaitConditionResult.TimedOut" /> set.
/// </summary>
public sealed class WaitConditionService
{
    public const int MaxSnippetChars = 512;

    public const int MaxFileWindowBytes = 1024 * 1024;

    public const int MinWindowPollMilliseconds = 500;

    public const int MaxTcpAttemptMilliseconds = 2000;

    /// <summary>Limits synchronous probes so a stuck stat or service call cannot queue unbounded workers.</summary>
    private const int MaxInFlightProbes = 4;

    /// <summary>How long a probe already in flight may publish a match after the deadline fires.</summary>
    private static readonly TimeSpan GracePeriod = TimeSpan.FromMilliseconds(100);

    private readonly TimeProvider _time;
    private readonly JobManager _jobs;
    private readonly RootPolicy _roots;
    private readonly VestigoOptions _options;
    private readonly IReadOnlySet<string> _enabled;
    private readonly IProcessWaitProbe _processes;
    private readonly IServiceControl? _services;
    private readonly IWindowWaitProbe? _windows;
    private readonly ITcpConnectProbe _tcp;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delay;
    private readonly ILogger<WaitConditionService>? _logger;
    private readonly SemaphoreSlim _probeSlots = new(MaxInFlightProbes, MaxInFlightProbes);

    public WaitConditionService(
        TimeProvider time,
        JobManager jobs,
        RootPolicy roots,
        VestigoOptions options,
        EnabledModules? enabled = null,
        IProcessWaitProbe? processes = null,
        IServiceControl? services = null,
        IWindowWaitProbe? windows = null,
        ITcpConnectProbe? tcp = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        ILogger<WaitConditionService>? logger = null,
        DesktopInventory? desktop = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(options);
        _time = time;
        _jobs = jobs;
        _roots = roots;
        _options = options;
        _enabled = enabled?.Names ?? ModuleRegistry.ResolveEnabled(options);
        _processes = processes ?? new ProcessControlWaitProbe();
        _services = services;
        _windows = windows ?? (desktop is null ? null : new DesktopWindowWaitProbe(desktop));
        _tcp = tcp ?? new SocketTcpConnectProbe();
        _delay = delay;
        _logger = logger;
    }

    public async Task<OperationResult<WaitConditionResult>> WaitAsync(WaitConditionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? kind = WaitConditionKind.Normalize(request.Kind);
        if (kind is null)
        {
            return Refuse("invalid_request", "kind must be one of " + string.Join(", ", WaitConditionKind.All) + ".");
        }

        if (!TryPrepare(kind, request, out Prepared? prepared, out OperationResult<WaitConditionResult>? failure))
        {
            return failure!;
        }

        if (kind == WaitConditionKind.JobTerminal)
        {
            return await WaitForJobAsync(request, prepared!, cancellationToken).ConfigureAwait(false);
        }

        return await PollAsync(kind, request, prepared!, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OperationResult<WaitConditionResult>> PollAsync(
        string kind,
        WaitConditionRequest request,
        Prepared prepared,
        CancellationToken cancellationToken)
    {
        long started = _time.GetTimestamp();
        long deadlineAt = DeadlineAfter(started, TimeSpan.FromMilliseconds(prepared.TimeoutMs));
        long? stableSince = null;
        int checks = 0;
        object? observed = null;
        string? hint = null;
        int maxChecks = Math.Max(2, (prepared.TimeoutMs / Math.Max(prepared.PollMs, 1)) + 3);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long elapsed = ElapsedMs(started);
            if (elapsed >= prepared.TimeoutMs || checks >= maxChecks)
            {
                long partial = stableSince is long since ? ElapsedMs(since) : 0;
                return Finish(kind, false, true, elapsed, checks, partial, observed, TimeoutHint(kind, elapsed, hint));
            }

            checks++;
            ProbeResult probe = await ProbeAsync(kind, request, prepared, deadlineAt, cancellationToken).ConfigureAwait(false);
            if (probe.CallerCanceled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (probe.Deadline)
            {
                long now = Math.Max(ElapsedMs(started), prepared.TimeoutMs);
                long partial = stableSince is long since ? ElapsedMs(since) : 0;
                return Finish(kind, false, true, now, checks, partial, observed, TimeoutHint(kind, now, hint));
            }

            CheckOutcome check = probe.Check;
            if (check.Failed)
            {
                return Refuse(check.Code!, check.Error!);
            }

            observed = check.Observed;
            hint = check.Hint;
            if (check.Satisfied)
            {
                stableSince ??= _time.GetTimestamp();
                long stableFor = ElapsedMs(stableSince.Value);
                if (stableFor >= prepared.StabilityMs)
                {
                    return Finish(kind, true, false, ElapsedMs(started), checks, stableFor, observed, null);
                }

                hint = $"The condition has been true for {stableFor} ms.";
            }
            else
            {
                stableSince = null;
            }

            elapsed = ElapsedMs(started);
            if (elapsed >= prepared.TimeoutMs || checks >= maxChecks)
            {
                long partial = stableSince is long since ? ElapsedMs(since) : 0;
                return Finish(kind, false, true, elapsed, checks, partial, observed, TimeoutHint(kind, elapsed, hint));
            }

            int waitMs = (int)Math.Min(prepared.PollMs, prepared.TimeoutMs - elapsed);
            if (waitMs <= 0)
            {
                long partial = stableSince is long since ? ElapsedMs(since) : 0;
                return Finish(kind, false, true, elapsed, checks, partial, observed, TimeoutHint(kind, elapsed, hint));
            }

            await DelayAsync(TimeSpan.FromMilliseconds(waitMs), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ProbeResult> ProbeAsync(
        string kind,
        WaitConditionRequest request,
        Prepared prepared,
        long deadlineAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (PastDeadline(deadlineAt))
        {
            return new ProbeResult(true, false, default);
        }

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using ITimer timer = _time.CreateTimer(
            static state => CancelQuietly(state as CancellationTokenSource),
            deadline,
            RemainingUntil(deadlineAt),
            Timeout.InfiniteTimeSpan);
        if (PastDeadline(deadlineAt))
        {
            return new ProbeResult(true, false, default);
        }

        bool slotHeld = false;
        if (UsesBlockingProbe(kind))
        {
            slotHeld = await _probeSlots.WaitAsync(RemainingUntil(deadlineAt), cancellationToken).ConfigureAwait(false);
            if (!slotHeld || PastDeadline(deadlineAt))
            {
                if (slotHeld)
                {
                    _probeSlots.Release();
                }

                return new ProbeResult(true, false, default);
            }
        }

        Task<CheckOutcome> pending;
        try
        {
            pending = CheckAsync(kind, request, prepared, RemainingUntil(deadlineAt), deadline.Token);
        }
        catch
        {
            if (slotHeld)
            {
                _probeSlots.Release();
            }

            throw;
        }

        if (slotHeld)
        {
            ReleaseSlotWhenFinished(pending);
        }

        try
        {
            CheckOutcome check = await pending.WaitAsync(deadline.Token).ConfigureAwait(false);
            return IsLateMatch(check, deadlineAt)
                ? new ProbeResult(true, false, default)
                : new ProbeResult(false, false, check);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CheckOutcome? match = await CompletedMatch(pending).ConfigureAwait(false);
            return AcceptedMatch(match, deadlineAt, callerCanceled: true);
        }
        catch (OperationCanceledException)
        {
            CheckOutcome? match = await CompletedMatch(pending).ConfigureAwait(false);
            return AcceptedMatch(match, deadlineAt, callerCanceled: false);
        }
    }

    private static ProbeResult AcceptedMatch(CheckOutcome? match, long deadlineAt, bool callerCanceled)
    {
        // Caller cancellation is overridden only by a match already observed at or before the deadline.
        // A failure or an unsatisfied check published during the grace period stays a cancellation.
        if (match is CheckOutcome observed &&
            !IsLateMatch(observed, deadlineAt) &&
            (!callerCanceled || observed.Satisfied))
        {
            return new ProbeResult(false, false, observed);
        }

        return new ProbeResult(!callerCanceled, callerCanceled, default);
    }

    /// <summary>A satisfied check is kept only when the probe observed it at or before the monotonic deadline.</summary>
    private static bool IsLateMatch(CheckOutcome check, long deadlineAt) =>
        check.Satisfied && (check.ObservedAt is not long observed || observed > deadlineAt);

    private static bool UsesBlockingProbe(string kind) => kind is
        WaitConditionKind.ProcessStarted or
        WaitConditionKind.ProcessExited or
        WaitConditionKind.ServiceState or
        WaitConditionKind.PathExists or
        WaitConditionKind.PathAbsent or
        WaitConditionKind.FileContentMatch;

    private void ReleaseSlotWhenFinished(Task pending)
    {
        _ = pending.ContinueWith(
            static (completed, state) =>
            {
                _ = completed.Exception;
                ((SemaphoreSlim)state!).Release();
            },
            _probeSlots,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<CheckOutcome?> CompletedMatch(Task<CheckOutcome> pending)
    {
        if (!pending.IsCompleted)
        {
            using CancellationTokenSource grace = new();
            try
            {
                // The deadline can win the race with a probe that is already publishing its match.
                Task graceElapsed = Task.Delay(GracePeriod, _time, grace.Token);
                await Task.WhenAny(pending, graceElapsed).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
            finally
            {
                grace.Cancel();
            }
        }

        if (pending.IsCompletedSuccessfully)
        {
            return await pending.ConfigureAwait(false);
        }

        if (pending.IsFaulted)
        {
            _ = pending.Exception;
        }
        else if (!pending.IsCompleted)
        {
            Forget(pending);
        }

        return null;
    }

    private static void CancelQuietly(CancellationTokenSource? source)
    {
        if (source is null)
        {
            return;
        }

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The probe already finished and disposed the source.
        }
    }

    private static void Forget(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<OperationResult<WaitConditionResult>> WaitForJobAsync(
        WaitConditionRequest request,
        Prepared prepared,
        CancellationToken cancellationToken)
    {
        long started = _time.GetTimestamp();
        OperationResult<JobInfo> waited = await _jobs.WaitAsync(
            request.JobId!,
            TimeSpan.FromMilliseconds(prepared.TimeoutMs),
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!waited.Success || waited.Value is not { } info)
        {
            _logger?.LogInformation("wait_for_condition refused {Code}", waited.ErrorCode);
            return waited.FailAs<WaitConditionResult>();
        }

        bool terminal = info.State != JobState.Running;
        bool expected = prepared.JobStates is null || prepared.JobStates.Contains(info.StateName, StringComparer.Ordinal);
        bool satisfied = terminal && expected;
        string? diagnostics = satisfied
            ? null
            : terminal
                ? $"Job '{info.Id}' ended as {info.StateName}."
                : $"Timed out waiting for job '{info.Id}' to finish. It is still running.";
        JobWaitObservation observed = new(info.Id, info.StateName, info.FailureKind, info.ExitCode, terminal);
        return Finish(WaitConditionKind.JobTerminal, satisfied, !terminal, ElapsedMs(started), 1, 0, observed, diagnostics);
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (_delay is not null)
        {
            await _delay(delay, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
    }

    private bool TryPrepare(
        string kind,
        WaitConditionRequest request,
        out Prepared? prepared,
        out OperationResult<WaitConditionResult>? failure)
    {
        prepared = null;
        failure = null;
        int timeoutMs = Math.Clamp(request.TimeoutSeconds, 1, 300) * 1000;
        int pollMs = Math.Clamp(request.PollIntervalMs, 100, 5000);
        if (WaitConditionKind.IsWindow(kind))
        {
            pollMs = Math.Max(pollMs, MinWindowPollMilliseconds);
        }

        int stabilityMs = Math.Clamp(request.StabilityMs, 0, 30_000);
        Prepared state = new()
        {
            TimeoutMs = timeoutMs,
            PollMs = pollMs,
            StabilityMs = stabilityMs
        };

        switch (kind)
        {
            case WaitConditionKind.ProcessStarted:
            case WaitConditionKind.ProcessExited:
                if (!Enabled("Processes"))
                {
                    failure = ModuleDisabled("Processes");
                    return false;
                }

                if (request.Pid is < 0)
                {
                    failure = Refuse("invalid_request", "pid must be zero or positive.");
                    return false;
                }

                if (request.SessionId is < 0)
                {
                    failure = Refuse("invalid_request", "sessionId must be zero or positive.");
                    return false;
                }

                if (!TryNormalizeProcessName(request.ProcessName, out string? processName, out string? nameError))
                {
                    failure = Refuse("invalid_request", nameError!);
                    return false;
                }

                state.ProcessName = processName;
                if (request.Pid is null && processName is null)
                {
                    failure = Refuse("invalid_request", "Provide pid or processName.");
                    return false;
                }

                if (kind == WaitConditionKind.ProcessExited &&
                    request.ExpectedStartTimeUtc is not null &&
                    request.Pid is null)
                {
                    failure = Refuse("invalid_request", "expectedStartTimeUtc requires pid.");
                    return false;
                }

                break;

            case WaitConditionKind.ServiceState:
                if (!Enabled("Services") || _services is null)
                {
                    failure = ModuleDisabled("Services");
                    return false;
                }

                if (string.IsNullOrWhiteSpace(request.ServiceName))
                {
                    failure = Refuse("invalid_request", "serviceName is required.");
                    return false;
                }

                state.ServiceState = NormalizeServiceState(request.ExpectedState);
                if (state.ServiceState is null)
                {
                    failure = Refuse("invalid_request", "expectedState must be one of " + string.Join(", ", ServiceStates.All) + ".");
                    return false;
                }

                break;

            case WaitConditionKind.PathExists:
            case WaitConditionKind.PathAbsent:
            case WaitConditionKind.FileContentMatch:
                if (!Enabled("Files"))
                {
                    failure = ModuleDisabled("Files");
                    return false;
                }

                if (string.IsNullOrWhiteSpace(request.Path))
                {
                    failure = Refuse("invalid_request", "path is required.");
                    return false;
                }

                string? entryType = NormalizeEntryType(request.EntryType);
                if (entryType is null)
                {
                    failure = Refuse("invalid_request", "entryType must be any, file, or directory.");
                    return false;
                }

                state.EntryType = entryType;
                if (kind == WaitConditionKind.FileContentMatch)
                {
                    if (string.IsNullOrEmpty(request.Pattern))
                    {
                        failure = Refuse("invalid_request", "pattern is required.");
                        return false;
                    }

                    if (request.Pattern.Length > 4096)
                    {
                        failure = Refuse("invalid_request", "pattern must be at most 4096 characters.");
                        return false;
                    }

                    if (request.FromOffset is < 0)
                    {
                        failure = Refuse("invalid_request", "fromOffset must be zero or positive.");
                        return false;
                    }

                    if (request.TailBytes is < 1)
                    {
                        failure = Refuse("invalid_request", "tailBytes must be at least 1.");
                        return false;
                    }

                    if (request.FromOffset is not null && request.TailBytes is not null)
                    {
                        failure = Refuse("invalid_request", "Provide fromOffset or tailBytes, not both.");
                        return false;
                    }

                    if (request.IsRegex)
                    {
                        try
                        {
                            state.FilePattern = new Regex(request.Pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
                        }
                        catch (ArgumentException ex)
                        {
                            failure = Refuse("invalid_request", "pattern is not a valid regular expression: " + ex.Message);
                            return false;
                        }
                    }
                }

                break;

            case WaitConditionKind.TcpEndpointReady:
                if (string.IsNullOrWhiteSpace(request.Host) || !ProbeDestinationPolicy.IsValidHost(request.Host))
                {
                    failure = Refuse("invalid_request", "host must be a single host name or IP address.");
                    return false;
                }

                if (request.Port is not (>= 1 and <= 65535))
                {
                    failure = Refuse("invalid_request", "port must be between 1 and 65535.");
                    return false;
                }

                state.Host = ProbeDestinationPolicy.NormalizeHost(request.Host);
                state.Port = request.Port.Value;
                state.Loopback = IsLoopback(state.Host);
                if (!state.Loopback)
                {
                    if (!Enabled("Diagnostics"))
                    {
                        failure = ModuleDisabled("Diagnostics");
                        return false;
                    }

                    if (!_options.Diagnostics.AllowNetworkProbes)
                    {
                        failure = Refuse(
                            "network_probes_disabled",
                            "Network probes are disabled. Set Vestigo:Diagnostics:AllowNetworkProbes to true.");
                        return false;
                    }

                    if (!ProbeDestinationPolicy.Allows(state.Host, state.Port, _options.Diagnostics.AllowedProbeDestinations))
                    {
                        failure = Refuse(
                            "destination_not_allowed",
                            "The destination is not listed in Vestigo:Diagnostics:AllowedProbeDestinations.");
                        return false;
                    }
                }

                break;

            case WaitConditionKind.WindowPresent:
            case WaitConditionKind.WindowAbsent:
                if (!Enabled("Desktop") || _windows is null)
                {
                    failure = ModuleDisabled("Desktop");
                    return false;
                }

                if (!TryNormalizeProcessName(request.ProcessName, out string? windowProcess, out string? windowNameError))
                {
                    failure = Refuse("invalid_request", windowNameError!);
                    return false;
                }

                state.ProcessName = windowProcess;
                if (request.Pid is null &&
                    windowProcess is null &&
                    string.IsNullOrWhiteSpace(request.TitleRegex) &&
                    string.IsNullOrWhiteSpace(request.ClassName))
                {
                    failure = Refuse("invalid_request", "Provide pid, processName, titleRegex, or className.");
                    return false;
                }

                if (request.Pid is < 0 || request.SessionId is < 0)
                {
                    failure = Refuse("invalid_request", "pid and sessionId must be zero or positive.");
                    return false;
                }

                state.Context = string.IsNullOrWhiteSpace(request.Context) ? "interactive" : request.Context.Trim().ToLowerInvariant();
                if (state.Context is not ("interactive" or "service"))
                {
                    failure = Refuse("invalid_request", "context must be 'service' or 'interactive'.");
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(request.TitleRegex))
                {
                    if (request.TitleRegex.Length > 1024)
                    {
                        failure = Refuse("invalid_request", "titleRegex must be at most 1024 characters.");
                        return false;
                    }

                    try
                    {
                        state.TitlePattern = CloseSelector.CompileTitle(request.TitleRegex);
                    }
                    catch (ArgumentException ex)
                    {
                        failure = Refuse("invalid_request", "titleRegex is not a valid regular expression: " + ex.Message);
                        return false;
                    }
                }

                break;

            case WaitConditionKind.JobTerminal:
                if (string.IsNullOrWhiteSpace(request.JobId))
                {
                    failure = Refuse("invalid_request", "jobId is required.");
                    return false;
                }

                if (!TryJobStates(request.ExpectedStates, out string[]? states, out string? error))
                {
                    failure = Refuse("invalid_request", error!);
                    return false;
                }

                state.JobStates = states;
                break;
        }

        prepared = state;
        return true;
    }

    private Task<CheckOutcome> CheckAsync(
        string kind,
        WaitConditionRequest request,
        Prepared prepared,
        TimeSpan remaining,
        CancellationToken cancellationToken)
    {
        // Synchronous probes run on the pool so a stuck call cannot hold the wait past the deadline.
        // The token keeps a queued probe from starting after the deadline; the slot continuation
        // still runs if the task is cancelled before the delegate. Soft() records GetTimestamp()
        // on that probe, before the returned task completes.
        return kind switch
        {
            WaitConditionKind.ProcessStarted or WaitConditionKind.ProcessExited =>
                Task.Run(() => CheckProcess(kind, request, prepared), cancellationToken),
            WaitConditionKind.ServiceState => Task.Run(() => CheckService(request, prepared), cancellationToken),
            WaitConditionKind.PathExists or WaitConditionKind.PathAbsent =>
                Task.Run(() => CheckPath(kind, request, prepared), cancellationToken),
            WaitConditionKind.FileContentMatch =>
                Task.Run(() => CheckFileAsync(request, prepared, cancellationToken), cancellationToken),
            WaitConditionKind.TcpEndpointReady => CheckTcpAsync(prepared, remaining, cancellationToken),
            WaitConditionKind.WindowPresent or WaitConditionKind.WindowAbsent =>
                CheckWindowAsync(kind, request, prepared, remaining, cancellationToken),
            _ => Task.FromResult(CheckOutcome.Fail("invalid_request", "kind is not supported."))
        };
    }

    /// <summary>Stamps a satisfied check with the monotonic time the probe produced it.</summary>
    private CheckOutcome Soft(bool satisfied, object? observed, string? hint) =>
        new(false, null, null, satisfied, observed, hint, satisfied ? _time.GetTimestamp() : null);

    private CheckOutcome CheckProcess(string kind, WaitConditionRequest request, Prepared prepared)
    {
        IReadOnlyList<ProcessSnapshot> matches;
        try
        {
            matches = _processes.Query(prepared.ProcessName, request.Pid, request.SessionId)
                .Where(item => ProcessMatches(item, request, prepared.ProcessName, kind))
                .ToArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or PlatformNotSupportedException)
        {
            return CheckOutcome.Fail("process_query_failed", "The process list could not be read.");
        }

        if (kind == WaitConditionKind.ProcessStarted)
        {
            ProcessSnapshot? match = matches.FirstOrDefault(item => StartMatches(item, request.ExpectedStartTimeUtc));
            return Soft(
                match is not null,
                ObserveProcess(match, match is not null),
                match is null ? "No matching process is running." : null);
        }

        if (request.Pid is int pid)
        {
            ProcessSnapshot? current = matches.FirstOrDefault(item => item.Pid == pid);
            CaptureIdentity(prepared.ProcessIdentity, request, current);
            bool unreadable = current is not null && prepared.ProcessIdentity.Known && current.StartTimeUtc is null;
            bool same = IsSameProcess(current, prepared.ProcessIdentity);
            string? hint = same
                ? unreadable
                    ? "The process is still running, but its start time could not be read."
                    : "The process is still running."
                : null;
            return Soft(!same, ObserveProcess(current, same), hint);
        }

        bool gone = matches.Count == 0;
        ProcessSnapshot? sample = matches.FirstOrDefault();
        return Soft(
            gone,
            ObserveProcess(sample, !gone),
            gone ? null : "A matching process is still running.");
    }

    private CheckOutcome CheckService(WaitConditionRequest request, Prepared prepared)
    {
        string name = request.ServiceName!.Trim();
        try
        {
            ServiceInfo? info = _services!.Get(name);
            bool found = info is not null;
            bool satisfied = found && string.Equals(info!.State, prepared.ServiceState, StringComparison.Ordinal);
            string? hint = satisfied
                ? null
                : found
                    ? $"Service '{name}' is {info!.State}."
                    : $"Service '{name}' was not found.";
            return Soft(satisfied, new ServiceWaitObservation(name, found, info?.State), hint);
        }
        catch (ServiceControlException ex)
        {
            return CheckOutcome.Fail(ex.Code, ex.Message);
        }
    }

    private CheckOutcome CheckPath(string kind, WaitConditionRequest request, Prepared prepared)
    {
        if (!TryRefreshPath(request, prepared, out CheckOutcome? failure))
        {
            return failure!.Value;
        }

        PathEntryLookup entry = DescribeEntry(prepared.FullPath!);
        if (entry.Failed)
        {
            return Soft(
                false,
                new PathWaitObservation(prepared.DisplayPath!, prepared.EntryType, false, null),
                "The path could not be read.");
        }

        bool exists = prepared.EntryType switch
        {
            "file" => entry.Kind == "file",
            "directory" => entry.Kind == "directory",
            _ => !entry.Absent
        };
        bool satisfied = kind == WaitConditionKind.PathExists ? exists : !exists;
        string hint = satisfied
            ? null!
            : kind == WaitConditionKind.PathExists
                ? "The path does not exist as the requested entry type."
                : "The path still exists.";
        return Soft(
            satisfied,
            new PathWaitObservation(prepared.DisplayPath!, prepared.EntryType, exists, entry.Kind),
            satisfied ? null : hint);
    }

    private async Task<CheckOutcome> CheckFileAsync(
        WaitConditionRequest request,
        Prepared prepared,
        CancellationToken cancellationToken)
    {
        if (!TryRefreshPath(request, prepared, out CheckOutcome? denied))
        {
            return denied!.Value;
        }

        string fullPath = prepared.FullPath!;
        PathEntryLookup entry = DescribeEntry(fullPath);
        if (entry.Failed)
        {
            return Soft(false, new FileMatchObservation(prepared.DisplayPath!, false, null, 0, 0), "The file could not be read.");
        }

        if (entry.Kind == "directory")
        {
            return Soft(false, new FileMatchObservation(prepared.DisplayPath!, false, null, 0, 0), "The path is a directory.");
        }

        if (entry.Absent)
        {
            return Soft(false, new FileMatchObservation(prepared.DisplayPath!, false, null, 0, 0), "The file does not exist.");
        }

        try
        {
            await using FileStream stream = new(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = stream.Length;
            long start;
            int count;
            if (request.TailBytes is int tail)
            {
                int window = Math.Min(tail, MaxFileWindowBytes);
                start = Math.Max(0, length - window);
                count = (int)Math.Min(window, Math.Max(0, length - start));
            }
            else
            {
                long offset = Math.Max(0, request.FromOffset ?? 0);
                if (offset >= length)
                {
                    return Soft(
                        false,
                        new FileMatchObservation(prepared.DisplayPath!, false, null, offset, 0),
                        "The file is shorter than fromOffset.");
                }

                start = offset;
                count = (int)Math.Min(MaxFileWindowBytes, length - start);
            }

            if (count == 0)
            {
                return Soft(false, new FileMatchObservation(prepared.DisplayPath!, false, null, start, 0), "The file is empty.");
            }

            stream.Seek(start, SeekOrigin.Begin);
            byte[] buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int got = await stream.ReadAsync(buffer.AsMemory(read, count - read), cancellationToken).ConfigureAwait(false);
                if (got == 0)
                {
                    break;
                }

                read += got;
            }

            int textStart = 0;
            if (start == 0 && read >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            {
                textStart = 3;
            }

            string text = Encoding.UTF8.GetString(buffer, textStart, Math.Max(0, read - textStart));
            int matchIndex;
            int matchLength;
            try
            {
                if (request.IsRegex)
                {
                    Match match = prepared.FilePattern!.Match(text);
                    if (!match.Success)
                    {
                        return Soft(
                            false,
                            new FileMatchObservation(prepared.DisplayPath!, false, null, start, read),
                            "No match in the bounded read window.");
                    }

                    matchIndex = match.Index;
                    matchLength = match.Length;
                }
                else
                {
                    matchIndex = text.IndexOf(request.Pattern!, StringComparison.Ordinal);
                    if (matchIndex < 0)
                    {
                        return Soft(
                            false,
                            new FileMatchObservation(prepared.DisplayPath!, false, null, start, read),
                            "No match in the bounded read window.");
                    }

                    matchLength = request.Pattern!.Length;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return CheckOutcome.Fail("regex_timeout", "The regular expression timed out.");
            }

            string snippet = Snippet(text, matchIndex, matchLength);
            return Soft(true, new FileMatchObservation(prepared.DisplayPath!, true, snippet, start, read), null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Soft(false, new FileMatchObservation(prepared.DisplayPath!, false, null, 0, 0), "The file could not be read.");
        }
    }

    private async Task<CheckOutcome> CheckTcpAsync(Prepared prepared, TimeSpan remaining, CancellationToken cancellationToken)
    {
        int attempt = (int)Math.Min(MaxTcpAttemptMilliseconds, Math.Max(1, remaining.TotalMilliseconds));
        bool connected = await _tcp.TryConnectAsync(
            prepared.Host!,
            prepared.Port,
            TimeSpan.FromMilliseconds(attempt),
            cancellationToken).ConfigureAwait(false);
        return Soft(
            connected,
            new TcpWaitObservation(prepared.Host!, prepared.Port, connected, prepared.Loopback),
            connected ? null : "The endpoint did not accept a TCP connection.");
    }

    private async Task<CheckOutcome> CheckWindowAsync(
        string kind,
        WaitConditionRequest request,
        Prepared prepared,
        TimeSpan remaining,
        CancellationToken cancellationToken)
    {
        WindowWaitQuery query = new(
            prepared.Context!,
            request.Pid,
            prepared.ProcessName,
            request.TitleRegex,
            request.ClassName,
            request.SessionId);
        OperationResult<WindowWaitList> listed;
        try
        {
            listed = await _windows!.ListAsync(query, remaining, cancellationToken).ConfigureAwait(false);
        }
        catch (RegexMatchTimeoutException)
        {
            return CheckOutcome.Fail("regex_timeout", "titleRegex timed out.");
        }

        if (!listed.Success)
        {
            return CheckOutcome.Fail(listed.ErrorCode ?? "window_query_failed", listed.Error ?? "The window list could not be read.");
        }

        WindowWaitList value = listed.Value!;
        List<WindowSnapshot> matches = [];
        try
        {
            foreach (WindowSnapshot window in value.Windows)
            {
                if (WindowMatches(window, request, prepared))
                {
                    matches.Add(window);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return CheckOutcome.Fail("regex_timeout", "titleRegex timed out.");
        }

        bool present = matches.Count > 0;
        bool satisfied = kind == WaitConditionKind.WindowPresent
            ? present
            : matches.Count == 0 && !value.Truncated;
        WindowSnapshot? sample = matches.FirstOrDefault();
        string? hint = satisfied
            ? null
            : value.Truncated && matches.Count == 0
                ? "The window list was truncated."
                : present
                    ? "A matching window is still present."
                    : "No matching window was found.";
        WindowWaitObservation observed = new(
            matches.Count,
            value.Truncated,
            sample?.Pid,
            sample?.ProcessName,
            sample?.ClassName,
            SampleTitle(sample?.Title));
        return Soft(satisfied, observed, hint);
    }

    private OperationResult<WaitConditionResult> Finish(
        string kind,
        bool satisfied,
        bool timedOut,
        long elapsedMs,
        int checks,
        long stableForMs,
        object? observed,
        string? diagnostics)
    {
        _logger?.LogInformation(
            "wait_for_condition {Kind} satisfied {Satisfied} timedOut {TimedOut} checks {Checks}",
            kind,
            satisfied,
            timedOut,
            checks);
        return OperationResult<WaitConditionResult>.Ok(new WaitConditionResult(
            kind,
            satisfied,
            timedOut,
            elapsedMs,
            checks,
            stableForMs,
            observed,
            satisfied ? null : diagnostics));
    }

    private OperationResult<WaitConditionResult> Refuse(string code, string error)
    {
        _logger?.LogInformation("wait_for_condition refused {Code}", code);
        return OperationResult<WaitConditionResult>.Fail(code, error);
    }

    private OperationResult<WaitConditionResult> ModuleDisabled(string module) =>
        Refuse("module_disabled", $"The {module} module is disabled.");

    private bool Enabled(string module) => _enabled.Contains(module);

    private long ElapsedMs(long started) =>
        Math.Max(0, (long)_time.GetElapsedTime(started).TotalMilliseconds);

    /// <summary>One absolute monotonic deadline for admission, probe budgets, and match acceptance.</summary>
    private long DeadlineAfter(long startedAt, TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return startedAt;
        }

        long frequency = _time.TimestampFrequency;
        long add = frequency == TimeSpan.TicksPerSecond
            ? timeout.Ticks
            : (long)(timeout.TotalSeconds * frequency);
        if (add < 0)
        {
            add = 0;
        }

        return startedAt > long.MaxValue - add ? long.MaxValue : startedAt + add;
    }

    private bool PastDeadline(long deadlineAt) => _time.GetTimestamp() > deadlineAt;

    private TimeSpan RemainingUntil(long deadlineAt)
    {
        long now = _time.GetTimestamp();
        if (now >= deadlineAt)
        {
            return TimeSpan.Zero;
        }

        TimeSpan remaining = _time.GetElapsedTime(now, deadlineAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    ///     Compares an already-normalized process name. <c>Process.ProcessName</c> and window
    ///     process names omit <c>.exe</c>, and <see cref="TryNormalizeProcessName" /> strips one suffix.
    /// </summary>
    private static bool ProcessNamesEqual(string requested, string actual) =>
        string.Equals(requested, actual, StringComparison.OrdinalIgnoreCase);

    private static string TimeoutHint(string kind, long elapsedMs, string? hint)
    {
        string detail = string.IsNullOrWhiteSpace(hint) ? "The condition was not satisfied." : hint;
        return $"Timed out after {elapsedMs} ms waiting for {kind}. {detail}";
    }

    private static bool ProcessMatches(ProcessSnapshot item, WaitConditionRequest request, string? processName, string kind)
    {
        if (request.Pid is int pid && item.Pid != pid)
        {
            return false;
        }

        if (request.SessionId is int session && item.SessionId != session)
        {
            return false;
        }

        if (processName is null)
        {
            return true;
        }

        // An empty name means the pid is live but ProcessName could not be read. Dropping that row
        // makes process_exited succeed while the process is still running.
        if (string.IsNullOrEmpty(item.Name) && kind == WaitConditionKind.ProcessExited && request.Pid is int)
        {
            return true;
        }

        return ProcessNamesEqual(processName, item.Name);
    }

    private static bool StartMatches(ProcessSnapshot item, DateTimeOffset? expected) =>
        expected is not DateTimeOffset start || SameInstant(item.StartTimeUtc, start);

    private static void CaptureIdentity(ProcessIdentityTracker tracker, WaitConditionRequest request, ProcessSnapshot? current)
    {
        if (tracker.Captured)
        {
            return;
        }

        tracker.Captured = true;
        if (request.ExpectedStartTimeUtc is DateTimeOffset expected)
        {
            tracker.Known = true;
            tracker.Start = expected;
            return;
        }

        if (current?.StartTimeUtc is DateTimeOffset start)
        {
            tracker.Known = true;
            tracker.Start = start;
        }
    }

    private static bool IsSameProcess(ProcessSnapshot? current, ProcessIdentityTracker tracker)
    {
        if (current is null)
        {
            return false;
        }

        // A missing start time is not evidence of a different process. Only a known, different
        // start time (or a missing pid) confirms process_exited.
        if (!tracker.Known || current.StartTimeUtc is null)
        {
            return true;
        }

        return SameInstant(current.StartTimeUtc, tracker.Start);
    }

    private static bool SameInstant(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        return left.Value.UtcTicks / TimeSpan.TicksPerMillisecond == right.Value.UtcTicks / TimeSpan.TicksPerMillisecond;
    }

    private static ProcessWaitObservation ObserveProcess(ProcessSnapshot? item, bool present) =>
        new(present, item?.Pid, item?.Name, item?.SessionId, item?.StartTimeUtc);

    private static string? NormalizeServiceState(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        List<string> words = [];
        foreach (string token in value.Trim().Replace('-', ' ').Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int start = 0;
            for (int index = 1; index < token.Length; index++)
            {
                if (char.IsUpper(token[index]) && char.IsLower(token[index - 1]))
                {
                    words.Add(token[start..index]);
                    start = index;
                }
            }

            words.Add(token[start..]);
        }

        string snake = string.Join('_', words).ToLowerInvariant();
        return ServiceStates.All.Contains(snake) ? snake : null;
    }

    private static string? NormalizeEntryType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "any";
        }

        string text = value.Trim().ToLowerInvariant();
        return text is "any" or "file" or "directory" ? text : null;
    }

    private bool TryRefreshPath(WaitConditionRequest request, Prepared prepared, out CheckOutcome? failure)
    {
        PathCheck resolved = _roots.Resolve(request.Path!, RootAccess.Read);
        if (!resolved.Success)
        {
            failure = CheckOutcome.Fail(resolved.ErrorCode!, resolved.Error!);
            return false;
        }

        prepared.FullPath = resolved.FullPath;
        (string? alias, _) = _roots.DescribeRead(resolved.FullPath!);
        prepared.DisplayPath = alias ?? request.Path;
        failure = null;
        return true;
    }

    internal static PathEntryLookup DescribeEntry(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            return new PathEntryLookup(false, false, directory ? "directory" : "file");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new PathEntryLookup(true, false, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new PathEntryLookup(false, true, null);
        }
    }

    private static bool TryNormalizeProcessName(string? processName, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(processName))
        {
            return true;
        }

        normalized = CloseSelector.Normalize(processName.Trim());
        if (normalized.Length == 0)
        {
            error = "processName is not a process name.";
            return false;
        }

        return true;
    }

    private static bool WindowMatches(WindowSnapshot window, WaitConditionRequest request, Prepared prepared)
    {
        if (request.Pid is int pid && window.Pid != pid)
        {
            return false;
        }

        if (request.SessionId is int session && window.SessionId != session)
        {
            return false;
        }

        if (prepared.ProcessName is not null &&
            !ProcessNamesEqual(prepared.ProcessName, window.ProcessName ?? ""))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.ClassName) &&
            !string.Equals(request.ClassName.Trim(), window.ClassName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return prepared.TitlePattern is null || prepared.TitlePattern.IsMatch(window.Title ?? "");
    }

    private static string? SampleTitle(string? title)
    {
        if (string.IsNullOrEmpty(title) || title.Length <= 128)
        {
            return title;
        }

        return title[..128];
    }

    private static string Snippet(string text, int matchIndex, int matchLength)
    {
        int lineStart = matchIndex == 0 ? -1 : text.LastIndexOf('\n', matchIndex - 1);
        lineStart = lineStart < 0 ? 0 : lineStart + 1;
        int lineEnd = text.IndexOf('\n', matchIndex);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        string line = text[lineStart..lineEnd].TrimEnd('\r');
        if (line.Length <= MaxSnippetChars)
        {
            return line;
        }

        int local = Math.Clamp(matchIndex - lineStart, 0, Math.Max(0, line.Length - 1));
        int start = local;
        if (start + Math.Min(Math.Max(matchLength, 1), MaxSnippetChars) > line.Length)
        {
            start = Math.Max(0, line.Length - MaxSnippetChars);
        }

        if (start > local)
        {
            start = local;
        }

        if (start + MaxSnippetChars > line.Length)
        {
            start = Math.Max(0, line.Length - MaxSnippetChars);
        }

        return line.Substring(start, Math.Min(MaxSnippetChars, line.Length - start));
    }

    private static bool TryJobStates(IReadOnlyList<string>? states, out string[]? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (states is null || states.Count == 0)
        {
            return true;
        }

        if (states.Count > 4)
        {
            error = "expectedStates accepts at most 4 entries.";
            return false;
        }

        string[] values = new string[states.Count];
        for (int index = 0; index < states.Count; index++)
        {
            string text = states[index]?.Trim().ToLowerInvariant() ?? "";
            text = text == "canceled" ? "cancelled" : text;
            if (text is not ("succeeded" or "failed" or "cancelled"))
            {
                error = "expectedStates must be succeeded, failed, or cancelled.";
                return false;
            }

            values[index] = text;
        }

        normalized = values;
        return true;
    }

    private static bool IsLoopback(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out IPAddress? address) && IPAddress.IsLoopback(address);
    }

    private sealed class Prepared
    {
        public int TimeoutMs { get; init; }

        public int PollMs { get; init; }

        public int StabilityMs { get; init; }

        public Regex? FilePattern { get; set; }

        public Regex? TitlePattern { get; set; }

        public string? FullPath { get; set; }

        public string? DisplayPath { get; set; }

        public string EntryType { get; set; } = "any";

        public string? ServiceState { get; set; }

        public string? Host { get; set; }

        public int Port { get; set; }

        public bool Loopback { get; set; }

        public string? Context { get; set; }

        public string? ProcessName { get; set; }

        public string[]? JobStates { get; set; }

        public ProcessIdentityTracker ProcessIdentity { get; } = new();
    }

    private sealed class ProcessIdentityTracker
    {
        public bool Captured { get; set; }

        public bool Known { get; set; }

        public DateTimeOffset? Start { get; set; }
    }

    private readonly record struct CheckOutcome(
        bool Failed,
        string? Code,
        string? Error,
        bool Satisfied,
        object? Observed,
        string? Hint,
        long? ObservedAt)
    {
        public static CheckOutcome Fail(string code, string error) => new(true, code, error, false, null, null, null);
    }

    private readonly record struct ProbeResult(bool Deadline, bool CallerCanceled, CheckOutcome Check);

    internal readonly record struct PathEntryLookup(bool Absent, bool Failed, string? Kind);
}
