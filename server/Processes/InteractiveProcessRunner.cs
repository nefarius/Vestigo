using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

using Microsoft.Win32.SafeHandles;

using Vestigo.Desktop;
using Vestigo.Jobs;
using Vestigo.SystemInfo;

using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace Vestigo.Processes;

/// <summary>
///     Starts a process as the active console user on <c>winsta0\default</c>. The approach (console session token,
///     optional linked elevated token, environment block, inheritable spool handles, NUL stdin) is ported from
///     SignRelay's <c>InteractiveUserProcessLauncher</c> (MIT, same author) using CsWin32 instead of hand-written
///     P/Invoke. A job object with KILL_ON_JOB_CLOSE provides tree kill on cancellation. When
///     <see cref="LaunchRequest.StandardInputText" /> is set, an anonymous pipe replaces NUL: the child inherits only
///     the read end, and the parent writes UTF-8 after the child resumes so a payload larger than the pipe buffer
///     cannot deadlock a suspended process.
/// </summary>
internal static class InteractiveProcessRunner
{
    private const int TokenElevationTypeDefault = 1;
    private const int TokenElevationTypeFull = 2;
    private const int TokenElevationTypeLimited = 3;
    private const uint ProcThreadAttributeHandleList = 0x00020002;

    public static OperationResult<bool> CheckAvailability(bool elevated, int? targetSessionId = null)
    {
        try
        {
            using PreparedToken token = OpenUserToken(elevated, targetSessionId);
            return OperationResult<bool>.Ok(true);
        }
        catch (ProcessLaunchException ex)
        {
            return OperationResult<bool>.Fail(ex.Code, ex.Message[(ex.Code.Length + 2)..], ex.Reason);
        }
    }

    public static async Task<int> RunAsync(LaunchRequest request, JobContext output, CancellationToken cancellationToken)
    {
        // The child writes the split spools directly. Copy newly appended bytes into the combined log
        // while it runs so stream=combined offsets stay append-only.
        output.UseDirectSpools();
        using PreparedToken token = OpenUserToken(request.Elevated, request.TargetSessionId);
        using SafeFileHandle stdoutSpool = OpenSpool(output.StdoutPath);
        using SafeFileHandle stderrSpool = OpenSpool(output.StderrPath);
        using SafeFileHandle nul = OpenNul();
        using SafeFileHandle job = CreateKillOnCloseJob();

        SafeFileHandle? pipeRead = null;
        SafeFileHandle? pipeWrite = null;
        Task? stdinTask = null;
        try
        {
            if (request.StandardInputText is not null)
            {
                if (request.StandardInput is not null)
                {
                    throw new ProcessLaunchException(
                        "invalid_request",
                        "Standard input text cannot be combined with an inherited input handle.");
                }

                CreateStdinPipe(out pipeRead, out pipeWrite);
            }

            Dictionary<string, string> environment = ReadUserEnvironment(token.Handle);
            char[] block = EnvironmentBlock.Build(environment, request.Environment);
            string desktop = ResolveDesktop(request);
            // Own both handles before any other work. The child is created suspended; it must join the job and
            // resume before a display-name lookup, which can block on a directory call.
            using StartedProcess started = StartSuspended(
                token.Handle,
                request,
                stderrSpool,
                pipeRead ?? request.StandardInput ?? nul,
                request.StandardOutput ?? stdoutSpool,
                block,
                desktop);
            // The child inherited its own read handle. Close the parent's copy so a later write sees a broken
            // pipe when the child exits, instead of filling a pipe that this process is also reading.
            pipeRead?.Dispose();
            pipeRead = null;
            bool assigned = false;
            try
            {
                request.ReleaseInheritedInput?.Invoke();
                request.ReleaseInheritedOutput?.Invoke();
                if (!PInvoke.AssignProcessToJobObject(job, started.Process))
                {
                    int error = Marshal.GetLastWin32Error();
                    PInvoke.TerminateProcess(started.Process, 1);
                    throw new ProcessLaunchException("start_failed", "Could not assign the process to a job object: " + new Win32Exception(error).Message);
                }

                assigned = true;
                using CancellationTokenRegistration registration = cancellationToken.Register(() => PInvoke.TerminateJobObject(job, 1));
                if (PInvoke.ResumeThread(started.Thread) == uint.MaxValue)
                {
                    int error = Marshal.GetLastWin32Error();
                    PInvoke.TerminateJobObject(job, 1);
                    throw new ProcessLaunchException("start_failed", new Win32Exception(error).Message);
                }

                if (pipeWrite is not null)
                {
                    SafeFileHandle write = pipeWrite;
                    pipeWrite = null;
                    string payload = request.StandardInputText ?? string.Empty;
                    // The child is resumed and can drain the pipe. Writing earlier would block once the payload
                    // passed the anonymous-pipe buffer (often 4 KiB) while the child was still suspended.
                    stdinTask = Task.Run(() => WriteUtf8Stdin(write, payload));
                }

                Publish(request, started.Process, started.ProcessId, token);

                using CancellationTokenSource monitorStop = new();
                Task monitor = MonitorOutputLimitAsync(output, job, monitorStop.Token);
                await Task.Run(() => PInvoke.WaitForSingleObject(started.Process, PInvoke.INFINITE), CancellationToken.None).ConfigureAwait(false);
                await monitorStop.CancelAsync().ConfigureAwait(false);
                await monitor.ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                return PInvoke.GetExitCodeProcess(started.Process, out uint exitCode) ? unchecked((int)exitCode) : -1;
            }
            finally
            {
                if (!assigned)
                {
                    PInvoke.TerminateProcess(started.Process, 1);
                }

                // KILL_ON_JOB_CLOSE: closing the job (by disposing `job`) ends any descendants still running.
                // Kill before waiting for stdin so a blocked write observes a broken pipe.
                PInvoke.TerminateJobObject(job, 1);
                // The process tree is stopped, so the split spools will not grow.
                // Write the truncation marker here (after exit) so an in-flight UTF-8 character is never split,
                // and nothing is appended after the marker.
                if (output.OutputLimitKilled)
                {
                    output.WriteTruncationMarker();
                }
                else
                {
                    output.MaterializeCombined();
                }
                if (stdinTask is not null)
                {
                    try
                    {
                        await stdinTask.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
                    {
                        // The child closed its read end before the payload was finished.
                    }
                }

                pipeWrite?.Dispose();
                pipeWrite = null;
            }
        }
        finally
        {
            pipeRead?.Dispose();
            pipeWrite?.Dispose();
        }
    }

    /// <summary>
    ///     Anonymous pipe whose read end is inheritable and whose write end stays private to this process.
    /// </summary>
    private static unsafe void CreateStdinPipe(out SafeFileHandle read, out SafeFileHandle write)
    {
        SECURITY_ATTRIBUTES attributes = new() { nLength = (uint)sizeof(SECURITY_ATTRIBUTES), bInheritHandle = true };
        if (!PInvoke.CreatePipe(out read, out write, attributes, 0))
        {
            throw new ProcessLaunchException("start_failed", "Could not create the stdin pipe: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        try
        {
            if (!PInvoke.SetHandleInformation(write, (uint)HANDLE_FLAGS.HANDLE_FLAG_INHERIT, 0))
            {
                throw new ProcessLaunchException(
                    "start_failed",
                    "Could not keep the stdin write handle private: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }
        }
        catch
        {
            read.Dispose();
            write.Dispose();
            throw;
        }
    }

    /// <summary>Writes UTF-8 without a BOM, then closes the write end so the child observes EOF.</summary>
    private static void WriteUtf8Stdin(SafeFileHandle write, string text)
    {
        try
        {
            byte[] bytes = ProcessText.Utf8Bytes(text);
            using FileStream stream = new(write, FileAccess.Write, 16 * 1024, isAsync: false);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException or ArgumentException)
        {
            write.Dispose();
        }
    }

    /// <summary>
    ///     The child writes the split spools directly, bypassing <see cref="JobContext.Write" />. Copy newly appended
    ///     stdout, then stderr, onto the combined log so its offsets stay stable, and end the job tree once the
    ///     spool passes the output limit.
    /// </summary>
    private static async Task MonitorOutputLimitAsync(JobContext output, SafeFileHandle job, CancellationToken stop)
    {
        try
        {
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250));
            long seen = output.OutputBytes;
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                output.SyncDirectSpools();
                long now = output.OutputBytes;
                if (now != seen)
                {
                    seen = now;
                    output.PulseOutput();
                }

                if (output.LimitExceeded)
                {
                    output.MarkOutputLimitKilled();
                    PInvoke.TerminateJobObject(job, 1);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The process ended first.
        }
    }

    internal static string ResolveDesktop(LaunchRequest request)
    {
        if (request.Desktop is null)
        {
            return DesktopSessionPolicy.DefaultPath;
        }

        if (!DesktopSessionPolicy.IsLaunchPath(request.Desktop))
        {
            throw new ProcessLaunchException(
                "invalid_request",
                "Interactive launch can target winsta0\\default or a Vestigo- managed desktop. Secure desktops are refused.");
        }

        return request.Desktop;
    }

    private static unsafe void Publish(LaunchRequest request, SafeFileHandle process, uint processId, PreparedToken token)
    {
        if (request.Report is null || !DesktopSessionPolicy.TrySplitPath(request.Desktop ?? DesktopSessionPolicy.DefaultPath, out string station, out string desktop))
        {
            return;
        }

        uint session;
        int? sessionId = PInvoke.ProcessIdToSessionId(processId, &session) ? (int)session : null;
        DateTimeOffset? started = ProcessStartTime.TryRead(process, out DateTimeOffset start, out _) ? start : null;
        ProcessTokenIdentity identity = ProcessIdentityReader.ReadFromToken(token.Handle);
        request.Report.Publish(new ProcessLaunchReport(
            unchecked((int)processId),
            sessionId,
            station,
            desktop,
            ReadTokenElevated(token.Handle),
            token.ElevationType,
            started,
            Context: "interactive",
            UserName: identity.UserName,
            UserSid: identity.UserSid,
            IntegrityLevel: identity.IntegrityLevel,
            SessionState: SessionState(sessionId)));
    }

    private static string? SessionState(int? sessionId)
    {
        if (sessionId is not int sid || sid < 0)
        {
            return null;
        }

        IReadOnlyList<SessionPresence>? table = ConsoleSession.TryList();
        if (table is null)
        {
            return null;
        }

        foreach (SessionPresence row in table)
        {
            if (row.SessionId == (uint)sid)
            {
                return SessionMaps.State(row.State);
            }
        }

        return null;
    }

    private static unsafe StartedProcess StartSuspended(
        SafeFileHandle token,
        LaunchRequest request,
        SafeHandle stderr,
        SafeHandle stdin,
        SafeHandle stdout,
        char[] block,
        string desktop)
    {
        char[] commandLine = (CommandLineBuilder.Build(request.Executable, request.Arguments) + '\0').ToCharArray();
        HANDLE stdinHandle = (HANDLE)stdin.DangerousGetHandle();
        HANDLE stdoutHandle = (HANDLE)stdout.DangerousGetHandle();
        HANDLE stderrHandle = (HANDLE)stderr.DangerousGetHandle();
        // CreateProcess rejects a handle list that names the same handle twice. Stdin may be NUL and stdout may equal stderr.
        HANDLE* inherited = stackalloc HANDLE[3];
        int inheritedCount = AddInheritedHandle(inherited, 0, stdinHandle);
        inheritedCount = AddInheritedHandle(inherited, inheritedCount, stdoutHandle);
        inheritedCount = AddInheritedHandle(inherited, inheritedCount, stderrHandle);

        // Only these handles are inherited, so concurrent launches cannot leak each other's spool files.
        nuint attributeSize = 0;
        PInvoke.InitializeProcThreadAttributeList(default, 1, 0, &attributeSize);
        byte[] attributeStorage = new byte[attributeSize];
        PROCESS_INFORMATION info = default;
        StartedProcess? adopted = null;
        fixed (char* environmentPointer = block)
        fixed (char* commandLinePointer = commandLine)
        fixed (char* desktopPointer = desktop)
        fixed (char* workingDirectory = request.WorkingDirectory)
        fixed (byte* attributeList = attributeStorage)
        {
            LPPROC_THREAD_ATTRIBUTE_LIST list = new(attributeList);
            if (!PInvoke.InitializeProcThreadAttributeList(list, 1, 0, &attributeSize))
            {
                throw new ProcessLaunchException("start_failed", new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            try
            {
                if (!PInvoke.UpdateProcThreadAttribute(
                        list,
                        0,
                        ProcThreadAttributeHandleList,
                        inherited,
                        (nuint)(sizeof(HANDLE) * inheritedCount),
                        null,
                        null))
                {
                    throw new ProcessLaunchException("start_failed", new Win32Exception(Marshal.GetLastWin32Error()).Message);
                }

                STARTUPINFOEXW startup = default;
                startup.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
                startup.StartupInfo.lpDesktop = desktopPointer;
                startup.StartupInfo.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES;
                startup.StartupInfo.hStdInput = stdinHandle;
                startup.StartupInfo.hStdOutput = stdoutHandle;
                startup.StartupInfo.hStdError = stderrHandle;
                startup.lpAttributeList = list;

                PROCESS_CREATION_FLAGS flags = PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT
                                               | PROCESS_CREATION_FLAGS.CREATE_SUSPENDED
                                               | PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW
                                               | PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT;
                fixed (char* application = request.Executable)
                {
                    if (!PInvoke.CreateProcessAsUser(
                            (HANDLE)token.DangerousGetHandle(),
                            new PCWSTR(application),
                            new PWSTR(commandLinePointer),
                            null,
                            null,
                            true,
                            flags,
                            environmentPointer,
                            new PCWSTR(workingDirectory),
                            (STARTUPINFOW*)&startup,
                            &info))
                    {
                        throw new ProcessLaunchException("start_failed", new Win32Exception(Marshal.GetLastWin32Error()).Message);
                    }

                    adopted = Adopt(info);
                }
            }
            finally
            {
                PInvoke.DeleteProcThreadAttributeList(list);
            }
        }

        if (adopted is not StartedProcess started)
        {
            throw new ProcessLaunchException("start_failed", "CreateProcessAsUser returned no process.");
        }

        return started;
    }

    /// <summary>Takes ownership of both process handles before the caller does anything else with the child.</summary>
    private static StartedProcess Adopt(PROCESS_INFORMATION info)
    {
        SafeFileHandle process = new(info.hProcess, ownsHandle: true);
        SafeFileHandle? thread = null;
        try
        {
            thread = new SafeFileHandle(info.hThread, ownsHandle: true);
            return new StartedProcess(process, thread, info.dwProcessId);
        }
        catch
        {
            process.Dispose();
            thread?.Dispose();
            throw;
        }
    }

    private static unsafe int AddInheritedHandle(HANDLE* handles, int count, HANDLE handle)
    {
        nint value = (nint)handle;
        for (int index = 0; index < count; index++)
        {
            if ((nint)handles[index] == value)
            {
                return count;
            }
        }

        handles[count] = handle;
        return count + 1;
    }

    private readonly struct StartedProcess(SafeFileHandle process, SafeFileHandle thread, uint processId) : IDisposable
    {
        public SafeFileHandle Process { get; } = process;

        public SafeFileHandle Thread { get; } = thread;

        public uint ProcessId { get; } = processId;

        public void Dispose()
        {
            Process.Dispose();
            Thread.Dispose();
        }
    }

    private readonly struct PreparedToken(SafeFileHandle handle, string elevationType) : IDisposable
    {
        public SafeFileHandle Handle { get; } = handle;

        public string ElevationType { get; } = elevationType;

        public void Dispose() => Handle.Dispose();
    }

    private static PreparedToken OpenUserToken(bool elevated, int? targetSessionId = null)
    {
        if (targetSessionId is int requested)
        {
            if (requested < 0)
            {
                throw new ProcessLaunchException("invalid_request", "sessionId must not be negative.");
            }

            if (requested == 0)
            {
                throw new ProcessLaunchException(
                    "session_0_refused",
                    "Refusing to launch an interactive process in Windows session 0 (services). Use context 'service' instead.");
            }

            IReadOnlyList<SessionPresence>? table = ConsoleSession.TryList();
            if (table is not null && !table.Any(row => row.SessionId == (uint)requested))
            {
                throw new ProcessLaunchException(
                    "session_not_found",
                    $"Windows logon session {requested} was not found. Call list_logon_sessions to inspect available sessions.");
            }

            SafeFileHandle? requestedToken = ConsoleSession.TryOpenToken((uint)requested, out int requestedError);
            if (requestedToken is null && requestedError == ConsoleSession.ErrorNoToken)
            {
                throw new ProcessLaunchException(
                    "session_has_no_token",
                    $"Windows session {requested} has no logged-on user token. Call list_logon_sessions to find a session with hasUserToken: true.",
                    "session_has_no_token");
            }

            if (requestedToken is null)
            {
                throw new ProcessLaunchException(
                    "token_unavailable",
                    $"Could not get the user token for session {requested} (the service needs SYSTEM): " + new Win32Exception(requestedError).Message);
            }

            return Prepare(requestedToken, elevated);
        }

        uint session = ConsoleSession.ActiveConsoleSessionId();
        if (session is ConsoleSession.NoSession or 0)
        {
            IReadOnlyList<SessionPresence>? table = ConsoleSession.TryList();
            string? reason = ConsoleSession.Explain(
                session,
                tokenError: null,
                session == ConsoleSession.NoSession ? table : null,
                sessionZeroIsUnusable: true);
            throw new ProcessLaunchException(
                "no_interactive_session",
                ConsoleSession.FormatNoConsoleMessage(reason, table),
                reason);
        }

        SafeFileHandle? token = ConsoleSession.TryOpenToken(session, out int error);
        if (token is null)
        {
            throw error == ConsoleSession.ErrorNoToken
                ? new ProcessLaunchException(
                    "no_interactive_session",
                    ConsoleSession.FormatNoConsoleMessage(ConsoleSessionReasons.ConsoleSessionHasNoToken, ConsoleSession.TryList()),
                    ConsoleSessionReasons.ConsoleSessionHasNoToken)
                : new ProcessLaunchException(
                    "token_unavailable",
                    "Could not get the console user token (the service needs SYSTEM): " + new Win32Exception(error).Message);
        }

        return Prepare(token, elevated);
    }

    private static PreparedToken Prepare(SafeFileHandle token, bool elevated)
    {
        if (!elevated)
        {
            return Finish(token);
        }

        try
        {
            return Finish(ElevateToken(token));
        }
        catch
        {
            token.Dispose();
            throw;
        }
    }

    private static PreparedToken Finish(SafeFileHandle token) => new(token, ReadElevationType(token));

    private static unsafe string ReadElevationType(SafeFileHandle token)
    {
        int type = 0;
        if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevationType, &type, sizeof(int), out _))
        {
            return "unknown";
        }

        return SessionMaps.Elevation(type) ?? "unknown";
    }

    private static unsafe bool ReadTokenElevated(SafeFileHandle token)
    {
        TOKEN_ELEVATION value = default;
        if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevation, &value, (uint)sizeof(TOKEN_ELEVATION), out _))
        {
            return false;
        }

        return value.TokenIsElevated != 0;
    }

    private static unsafe SafeFileHandle ElevateToken(SafeFileHandle token)
    {
        int type = 0;
        uint length;
        if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevationType, &type, sizeof(int), out length))
        {
            throw new ProcessLaunchException("elevation_unavailable", new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        switch (type)
        {
            case TokenElevationTypeFull:
                return token;
            case TokenElevationTypeDefault:
            {
                using WindowsIdentity identity = new(token.DangerousGetHandle());
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    return token;
                }

                throw new ProcessLaunchException("elevation_unavailable", "The console user is not an administrator.");
            }
            case TokenElevationTypeLimited:
            {
                TOKEN_LINKED_TOKEN linked = default;
                if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenLinkedToken, &linked, (uint)sizeof(TOKEN_LINKED_TOKEN), out length))
                {
                    throw new ProcessLaunchException("elevation_unavailable", new Win32Exception(Marshal.GetLastWin32Error()).Message);
                }

                using SafeFileHandle linkedToken = new(linked.LinkedToken, ownsHandle: true);
                if (!PInvoke.DuplicateTokenEx(
                        linkedToken,
                        TOKEN_ACCESS_MASK.TOKEN_ALL_ACCESS,
                        null,
                        SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation,
                        TOKEN_TYPE.TokenPrimary,
                        out SafeFileHandle primary))
                {
                    throw new ProcessLaunchException("elevation_unavailable", new Win32Exception(Marshal.GetLastWin32Error()).Message);
                }

                token.Dispose();
                return primary;
            }
            default:
                throw new ProcessLaunchException("elevation_unavailable", $"Unexpected token elevation type {type}.");
        }
    }

    private static unsafe Dictionary<string, string> ReadUserEnvironment(SafeFileHandle token)
    {
        void* block;
        if (!PInvoke.CreateEnvironmentBlock(out block, token, false))
        {
            throw new ProcessLaunchException("start_failed", "CreateEnvironmentBlock failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        try
        {
            // The block is terminated by an empty entry; scan to the double NUL to find its length.
            char* start = (char*)block;
            int length = 0;
            while (start[length] != '\0' || start[length + 1] != '\0')
            {
                length++;
            }

            return EnvironmentBlock.Parse(new ReadOnlySpan<char>(start, length + 2));
        }
        finally
        {
            PInvoke.DestroyEnvironmentBlock(block);
        }
    }

    private static unsafe SafeFileHandle OpenSpool(string path)
    {
        SECURITY_ATTRIBUTES attributes = new() { nLength = (uint)sizeof(SECURITY_ATTRIBUTES), bInheritHandle = true };
        // FILE_APPEND_DATA only: every write lands at the end, next to JobContext.Write appends.
        SafeFileHandle handle = PInvoke.CreateFile(
            path,
            (uint)FILE_ACCESS_RIGHTS.FILE_APPEND_DATA,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            attributes,
            FILE_CREATION_DISPOSITION.OPEN_ALWAYS,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
            null);
        if (handle.IsInvalid)
        {
            throw new ProcessLaunchException("start_failed", "Could not open the job spool: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        return handle;
    }

    private static unsafe SafeFileHandle OpenNul()
    {
        SECURITY_ATTRIBUTES attributes = new() { nLength = (uint)sizeof(SECURITY_ATTRIBUTES), bInheritHandle = true };
        SafeFileHandle handle = PInvoke.CreateFile(
            "NUL",
            (uint)(FILE_ACCESS_RIGHTS.FILE_GENERIC_READ | FILE_ACCESS_RIGHTS.FILE_GENERIC_WRITE),
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
            attributes,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
            null);
        if (handle.IsInvalid)
        {
            throw new ProcessLaunchException("start_failed", "Could not open NUL: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        return handle;
    }

    private static unsafe SafeFileHandle CreateKillOnCloseJob()
    {
        SafeFileHandle job = PInvoke.CreateJobObject(null, (string?)null);
        if (job.IsInvalid)
        {
            throw new ProcessLaunchException("start_failed", "Could not create a job object: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = default;
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!PInvoke.SetInformationJobObject(
                (HANDLE)job.DangerousGetHandle(),
                JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                &limits,
                (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))
        {
            int error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new ProcessLaunchException("start_failed", "Could not configure the job object: " + new Win32Exception(error).Message);
        }

        return job;
    }
}
