using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

using Vestigo.Configuration;
using Vestigo.Processes;
using Vestigo.Security;

namespace Vestigo.Jobs;

/// <summary>Lifecycle state of a job.</summary>
public enum JobState
{
    Running,
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>Snapshot of one job returned to clients.</summary>
public sealed record JobInfo(
    string Id,
    string Kind,
    string Description,
    JobState State,
    int? ExitCode,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    long OutputBytes,
    string? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProcessLaunchReport? Launch = null,
    string StateName = "running",
    string FailureKind = "none",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ErrorCode = null,
    bool? CommandSucceeded = null,
    long StdoutBytes = 0,
    long StderrBytes = 0,
    bool OutputTruncated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JobOutputPage? Output = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? TimedOut = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? StillRunning = null);

/// <summary>One page of job output. Pass <see cref="NextOffset" /> to the next read.</summary>
public sealed record JobOutputPage(
    string Text,
    long NextOffset,
    bool Completed,
    string Stream = "combined",
    long StartOffset = 0,
    int ReturnedBytes = 0,
    long TotalBytes = 0,
    long RemainingBytes = 0,
    bool Truncated = false,
    bool HasMore = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LineStart = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LineCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalLines = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? JobStateName = null);

/// <summary>
///     Handed to job work so it can append output or redirect a child process to the spool files.
/// </summary>
public sealed class JobContext
{
    private readonly object _gate = new();
    private readonly long _limit;
    private TaskCompletionSource<bool> _outputReady = NewPulse();
    private volatile bool _truncated;
    private volatile bool _outputLimitKilled;
    private bool _markerWritten;
    private bool _purged;
    private bool _directSpools;
    private long _syncedStdout;
    private long _syncedStderr;

    internal JobContext(string id, string outputPath, long limit)
    {
        JobId = id;
        OutputPath = outputPath;
        string? directory = Path.GetDirectoryName(outputPath);
        string folder = string.IsNullOrEmpty(directory) ? "." : directory;
        string stem = Path.GetFileNameWithoutExtension(outputPath);
        StdoutPath = Path.Combine(folder, stem + ".stdout.log");
        StderrPath = Path.Combine(folder, stem + ".stderr.log");
        _limit = limit;
    }

    public string JobId { get; }

    /// <summary>
    ///     Combined spool. <see cref="WriteStdout" /> and <see cref="WriteStderr" /> append here in call order.
    ///     Direct child writes are copied here as they are observed, so this file only grows.
    /// </summary>
    public string OutputPath { get; }

    /// <summary>Stdout spool. Interactive children write this file directly.</summary>
    public string StdoutPath { get; }

    /// <summary>Stderr spool. Interactive children write this file directly.</summary>
    public string StderrPath { get; }

    public long StdoutBytes => FileLength(StdoutPath);

    public long StderrBytes => FileLength(StderrPath);

    /// <summary>
    ///     Combined spool length. When that file is empty, or smaller than the split spools a child wrote directly,
    ///     this is <see cref="StdoutBytes" /> plus <see cref="StderrBytes" />.
    /// </summary>
    public long OutputBytes
    {
        get
        {
            long combined = FileLength(OutputPath);
            long split = FileLength(StdoutPath) + FileLength(StderrPath);
            if (combined == 0 || split > combined)
            {
                return split;
            }

            return combined;
        }
    }

    public bool OutputTruncated => _truncated;

    /// <summary>True after <see cref="MarkOutputLimitKilled" />. The job ends as <c>output_limit_exceeded</c>.</summary>
    public bool OutputLimitKilled => _outputLimitKilled;

    public void Write(string text) => AppendCapped(streamPath: null, text);

    public void WriteLine(string text) => Write(text + Environment.NewLine);

    public void WriteStdout(string text) => AppendCapped(StdoutPath, text);

    public void WriteStderr(string text) => AppendCapped(StderrPath, text);

    /// <summary>True once the spool, including bytes a child wrote directly, has passed the output limit.</summary>
    public bool LimitExceeded => OutputBytes > _limit;

    /// <summary>Records that the process was killed for passing <c>MaxJobOutputBytes</c>.</summary>
    public void MarkOutputLimitKilled()
    {
        lock (_gate)
        {
            _outputLimitKilled = true;
            _truncated = true;
        }
    }

    /// <summary>Appends the truncation marker once; later writes are dropped.</summary>
    public void WriteTruncationMarker()
    {
        lock (_gate)
        {
            if (_markerWritten || _purged)
            {
                return;
            }

            if (_directSpools)
            {
                SyncPendingUnlocked(flushIncompleteUtf8: true);
            }

            _markerWritten = true;
            _truncated = true;
            byte[] bytes = TruncationMarker();
            if (_directSpools)
            {
                Append(OutputPath, bytes);
            }
            else
            {
                long combined = FileLength(OutputPath);
                long stdout = FileLength(StdoutPath);
                long stderr = FileLength(StderrPath);
                if (combined == 0 && (stdout > 0 || stderr > 0))
                {
                    // No combined bytes yet: keep the marker on a split spool the child is already writing.
                    Append(stderr > 0 ? StderrPath : StdoutPath, bytes);
                }
                else
                {
                    Append(OutputPath, bytes);
                }
            }

            SignalOutput();
        }
    }

    /// <summary>Marks this job purged so late combined-log syncs cannot recreate deleted spool files.</summary>
    internal void MarkPurged()
    {
        lock (_gate)
        {
            _purged = true;
        }
    }

    /// <summary>Wakes <see cref="JobManager" /> readers blocked in <c>ReadOutputAsync</c>.</summary>
    public void PulseOutput()
    {
        lock (_gate)
        {
            SignalOutput();
        }
    }

    /// <summary>
    ///     Interactive children write <see cref="StdoutPath" /> and <see cref="StderrPath" /> themselves.
    ///     Combined reads then append newly observed bytes onto <see cref="OutputPath" /> so offsets never move.
    /// </summary>
    internal void UseDirectSpools()
    {
        lock (_gate)
        {
            _directSpools = true;
        }
    }

    /// <summary>
    ///     Appends direct-child bytes not yet copied into <see cref="OutputPath" />.
    ///     Pending stdout is copied before pending stderr. Incomplete trailing UTF-8 sequences
    ///     stay in their respective direct spool until completed or flushed at exit. The combined file only grows.
    /// </summary>
    internal void SyncDirectSpools() => SyncDirectSpools(flushIncompleteUtf8: false);

    private void SyncDirectSpools(bool flushIncompleteUtf8)
    {
        lock (_gate)
        {
            if (SyncPendingUnlocked(flushIncompleteUtf8) > 0)
            {
                SignalOutput();
            }
        }
    }

    /// <summary>
    ///     Reads the three spool lengths under the same lock <see cref="AppendCapped" /> holds.
    ///     A combined read copies direct-child bytes first so the combined length matches that append-only file.
    /// </summary>
    internal (long Combined, long Stdout, long Stderr) SnapshotLengths(bool syncDirectSpools, bool flushIncompleteUtf8 = false)
    {
        lock (_gate)
        {
            if (syncDirectSpools && SyncPendingUnlocked(flushIncompleteUtf8) > 0)
            {
                SignalOutput();
            }

            return (FileLength(OutputPath), FileLength(StdoutPath), FileLength(StderrPath));
        }
    }

    /// <summary>
    ///     Copies any direct child stdout and stderr bytes not yet appended to <see cref="OutputPath" />,
    ///     flushing any incomplete trailing UTF-8 bytes at process completion.
    ///     Interactive launches and job completion call this when the process exits.
    /// </summary>
    internal void MaterializeCombined() => SyncDirectSpools(flushIncompleteUtf8: true);

    internal Task WaitForOutputAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return _outputReady.Task.WaitAsync(cancellationToken);
        }
    }

    private void AppendCapped(string? streamPath, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        lock (_gate)
        {
            if (_truncated)
            {
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            if (OutputBytes + bytes.Length > _limit)
            {
                bytes = TruncationMarker();
                _truncated = true;
                _markerWritten = true;
            }

            if (_directSpools)
            {
                SyncPendingUnlocked(flushIncompleteUtf8: true);
            }

            if (streamPath is not null)
            {
                Append(streamPath, bytes);
            }

            Append(OutputPath, bytes);
            if (streamPath == StdoutPath)
            {
                // Already mirrored into the combined log. A later direct sync must not copy these bytes again.
                _syncedStdout += bytes.Length;
            }
            else if (streamPath == StderrPath)
            {
                _syncedStderr += bytes.Length;
            }

            SignalOutput();
        }
    }

    /// <summary>Caller holds <see cref="_gate" />. Returns how many new bytes were appended to the combined log.</summary>
    private long SyncPendingUnlocked(bool flushIncompleteUtf8)
    {
        if (!_directSpools || _purged || _markerWritten)
        {
            return 0;
        }

        long copied = CopyNew(StdoutPath, ref _syncedStdout, flushIncompleteUtf8);
        copied += CopyNew(StderrPath, ref _syncedStderr, flushIncompleteUtf8);
        return copied;
    }

    private long CopyNew(string source, ref long synced, bool flushIncompleteUtf8)
    {
        if (!File.Exists(source))
        {
            return 0;
        }

        long copied = CopyRange(source, synced, OutputPath, flushIncompleteUtf8);
        synced += copied;
        return copied;
    }

    private void SignalOutput()
    {
        TaskCompletionSource<bool> ready = _outputReady;
        _outputReady = NewPulse();
        ready.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> NewPulse() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Append(string path, byte[] bytes)
    {
        using FileStream stream = new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes);
    }

    private static long CopyRange(string source, long offset, string destination, bool flushIncompleteUtf8)
    {
        long copied = 0;
        try
        {
            using FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = input.Length;
            if (length <= offset)
            {
                return 0;
            }

            long targetEnd = length;
            if (!flushIncompleteUtf8)
            {
                long available = length - offset;
                int tailLength = (int)Math.Min(available, 4);
                byte[] tail = new byte[tailLength];
                input.Seek(length - tailLength, SeekOrigin.Begin);
                int tailRead = ReadAll(input, tail, tailLength);
                int safeTail = JobManager.Utf8SafeLength(tail, tailRead, endOfData: false);
                targetEnd = (length - tailLength) + safeTail;
                if (targetEnd <= offset)
                {
                    return 0;
                }
            }

            using FileStream output = new(destination, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            input.Seek(offset, SeekOrigin.Begin);

            byte[] buffer = new byte[8192];
            long remaining = targetEnd - offset;
            while (remaining > 0)
            {
                int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read <= 0)
                {
                    break;
                }

                output.Write(buffer, 0, read);
                copied += read;
                remaining -= read;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A later sync retries from the last byte that reached the combined log.
        }

        return copied;
    }

    private static int ReadAll(FileStream input, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = input.Read(buffer, total, count - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static byte[] TruncationMarker() =>
        Encoding.UTF8.GetBytes(Environment.NewLine + "[output truncated by MaxJobOutputBytes]" + Environment.NewLine);

    private static long FileLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}

/// <summary>
///     Runs bounded, cancellable background jobs with a paged text output spool. Used by long operations
///     such as process runs and installers so MCP calls stay short.
/// </summary>
public sealed class JobManager : BackgroundService
{
    private const string FailureNone = "none";
    private const string FailureLaunch = "launch_failed";
    private const string FailureNonZero = "non_zero_exit";
    private const string FailureTimedOut = "timed_out";
    private const string FailureCancelled = "cancelled";
    private const string FailureOutputLimit = "output_limit_exceeded";
    private const string FailureInternal = "internal_error";

    private readonly ConcurrentDictionary<string, JobEntry> _jobs = new(StringComparer.Ordinal);
    private readonly VestigoOptions _options;
    private readonly string _directory;
    private readonly ILogger<JobManager>? _logger;
    private readonly object _startLock = new();

    public JobManager(VestigoOptions options, ILogger<JobManager>? logger = null)
        : this(options, StateDirectories.EnsureSubdirectory(Path.Combine(VestigoPaths.SpoolDirectory, "jobs")), logger)
    {
    }

    internal JobManager(VestigoOptions options, string directory, ILogger<JobManager>? logger = null)
    {
        _options = options;
        _directory = directory;
        _logger = logger;
        Directory.CreateDirectory(_directory);
        DeleteStaleSpoolFiles();
    }

    /// <summary>Removes spool logs left by earlier process runs that are older than the retention window.</summary>
    private void DeleteStaleSpoolFiles()
    {
        DateTime cutoff = DateTime.UtcNow - _options.JobRetention;
        HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
        foreach (string pattern in new[] { "*.log", "*.stdout.log", "*.stderr.log" })
        {
            foreach (string file in Directory.EnumerateFiles(_directory, pattern))
            {
                files.Add(file);
            }
        }

        foreach (string file in files)
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Could not delete stale job log {File}", file);
            }
        }
    }

    public OperationResult<JobInfo> Start(
        string kind,
        string description,
        Func<JobContext, CancellationToken, Task<int>> work,
        TimeSpan? executionTimeout = null)
    {
        string id = Guid.NewGuid().ToString("N")[..12];
        string outputPath = Path.Combine(_directory, id + ".log");
        JobEntry entry;
        lock (_startLock)
        {
            if (_jobs.Values.Count(e => e.State == JobState.Running) >= _options.MaxConcurrentJobs)
            {
                return OperationResult<JobInfo>.Fail("too_many_jobs", $"At most {_options.MaxConcurrentJobs} jobs may run at once.");
            }

            File.WriteAllBytes(outputPath, []);
            JobContext context = new(id, outputPath, _options.MaxJobOutputBytes);
            File.WriteAllBytes(context.StdoutPath, []);
            File.WriteAllBytes(context.StderrPath, []);
            entry = new JobEntry(id, kind, description, context);
            _jobs[id] = entry;
            CancellationTokenSource? timeoutSource = null;
            if (executionTimeout is { } timeout && timeout > TimeSpan.Zero)
            {
                timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token);
                timeoutSource.CancelAfter(timeout);
            }

            entry.Task = Task.Run(() => RunAsync(entry, work, timeoutSource, executionTimeout));
        }

        return OperationResult<JobInfo>.Ok(entry.Snapshot());
    }

    public IReadOnlyList<JobInfo> List() =>
        _jobs.Values.OrderByDescending(entry => entry.StartedAt).Select(entry => entry.Snapshot()).ToList();

    public OperationResult<JobInfo> Get(string id) =>
        _jobs.TryGetValue(id, out JobEntry? entry)
            ? OperationResult<JobInfo>.Ok(entry.Snapshot())
            : OperationResult<JobInfo>.Fail("job_not_found", $"Job '{id}' does not exist.");

    /// <summary>Attaches the launch report published after the process exists. Later snapshots include it.</summary>
    public void SetLaunch(string id, ProcessLaunchReport launch)
    {
        if (_jobs.TryGetValue(id, out JobEntry? entry))
        {
            entry.SetLaunch(launch);
        }
    }

    public OperationResult<JobInfo> Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out JobEntry? entry))
        {
            return OperationResult<JobInfo>.Fail("job_not_found", $"Job '{id}' does not exist.");
        }

        entry.Cancellation.Cancel();
        return OperationResult<JobInfo>.Ok(entry.Snapshot());
    }

    /// <summary>Waits for a job to finish, up to <paramref name="timeout" />.</summary>
    public async Task<OperationResult<JobInfo>> WaitAsync(string id, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!_jobs.TryGetValue(id, out JobEntry? entry))
        {
            return OperationResult<JobInfo>.Fail("job_not_found", $"Job '{id}' does not exist.");
        }

        if (!entry.Completion.Task.IsCompleted)
        {
            // Completion is signaled from RunAsync's finally, so a wait that observes the entry
            // before Task is assigned still blocks until the job finishes.
            using CancellationTokenSource delay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task pause = Task.Delay(timeout, delay.Token);
            try
            {
                await Task.WhenAny(entry.Completion.Task, pause).ConfigureAwait(false);
            }
            finally
            {
                delay.Cancel();
            }
        }

        return OperationResult<JobInfo>.Ok(entry.Snapshot());
    }

    public OperationResult<JobOutputPage> ReadOutput(string id, long offset, int? limit) =>
        ReadOutput(id, offset, limit, "combined");

    public OperationResult<JobOutputPage> ReadOutput(
        string id,
        long offset,
        int? limit,
        string stream,
        bool fromEnd = false,
        int? startLine = null,
        int? lineCount = null)
    {
        if (!_jobs.TryGetValue(id, out JobEntry? entry))
        {
            return OperationResult<JobOutputPage>.Fail("job_not_found", $"Job '{id}' does not exist.");
        }

        if (ValidateRead(stream, offset, fromEnd, startLine, lineCount) is { } invalid)
        {
            return invalid;
        }

        return ReadPage(entry, offset, limit, stream, fromEnd, startLine, lineCount);
    }

    public async Task<OperationResult<JobOutputPage>> ReadOutputAsync(
        string id,
        long offset,
        int? limit,
        string stream = "combined",
        bool fromEnd = false,
        int? startLine = null,
        int? lineCount = null,
        int waitSeconds = 0,
        CancellationToken cancellationToken = default)
    {
        TimeSpan wait = ClampWait(waitSeconds);
        Task? ready = null;
        JobEntry? live = null;
        if (wait > TimeSpan.Zero && _jobs.TryGetValue(id, out live))
        {
            // A combined read copies direct-child bytes into the shared log, and that copy
            // signals output. Copy first so the signal cannot complete the wait subscribed
            // below when the copied tail is still an incomplete character.
            if (stream == "combined")
            {
                live.Context.SyncDirectSpools();
            }

            ready = live.Context.WaitForOutputAsync(cancellationToken);
        }

        OperationResult<JobOutputPage> page = ReadOutput(id, offset, limit, stream, fromEnd, startLine, lineCount);
        if (!page.Success || ready is null || live is null || page.Value is not { } first)
        {
            return page;
        }

        // Progress is returned bytes. A line-range read can skip earlier lines and withhold
        // a trailing incomplete UTF-8 sequence, so NextOffset moves while ReturnedBytes stays
        // 0. A running byte read at the live end does the same. Waiting here avoids a tight
        // poll until the process writes the rest of the character, or the job finishes.
        // Bytes that land after the subscription are copied by the read above and can
        // complete that same wait without returning text. Re-arm before the confirming
        // read so a write during that read is still observed, then wait only on a signal
        // that this read did not raise itself.
        long waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        TimeSpan remaining = wait;
        while (live.State == JobState.Running && first.ReturnedBytes == 0 && ready.IsCompletedSuccessfully)
        {
            cancellationToken.ThrowIfCancellationRequested();
            remaining = wait - System.Diagnostics.Stopwatch.GetElapsedTime(waitStarted);
            if (remaining <= TimeSpan.Zero)
            {
                return page;
            }

            ready = live.Context.WaitForOutputAsync(cancellationToken);
            page = ReadOutput(id, offset, limit, stream, fromEnd, startLine, lineCount);
            if (!page.Success || page.Value is not { } confirmed)
            {
                return page;
            }

            first = confirmed;
        }

        if (live.State != JobState.Running || first.ReturnedBytes > 0)
        {
            return page;
        }

        remaining = wait - System.Diagnostics.Stopwatch.GetElapsedTime(waitStarted);
        if (remaining <= TimeSpan.Zero)
        {
            return page;
        }

        try
        {
            await ready.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The wait elapsed with no new bytes and the job still running.
        }

        return ReadOutput(id, offset, limit, stream, fromEnd, startLine, lineCount);
    }

    /// <summary>Removes finished jobs older than the retention period. Returns the number removed.</summary>
    internal int Purge(DateTimeOffset now)
    {
        int removed = 0;
        foreach (JobEntry entry in _jobs.Values)
        {
            if (entry.EndedAt is { } ended && now - ended > _options.JobRetention && _jobs.TryRemove(entry.Id, out _))
            {
                entry.Context.MarkPurged();
                TryDelete(entry.Context.OutputPath);
                TryDelete(entry.Context.StdoutPath);
                TryDelete(entry.Context.StderrPath);
                entry.Cancellation.Dispose();
                removed++;
            }
        }

        return removed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                Purge(DateTimeOffset.UtcNow);
            }
        }
        catch (OperationCanceledException)
        {
            // Host is stopping.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (JobEntry entry in _jobs.Values)
        {
            entry.Cancellation.Cancel();
        }

        Task[] running = _jobs.Values.Select(entry => entry.Task).OfType<Task>().ToArray();
        await Task.WhenAny(Task.WhenAll(running), Task.Delay(TimeSpan.FromSeconds(10), cancellationToken)).ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static int Utf8SafeLength(byte[] buffer, int length, bool endOfData)
    {
        if (endOfData || length == 0)
        {
            return length;
        }

        int index = length - 1;
        int continuation = 0;
        while (index >= 0 && (buffer[index] & 0xC0) == 0x80 && continuation < 3)
        {
            index--;
            continuation++;
        }

        if (index < 0)
        {
            return length;
        }

        byte lead = buffer[index];
        int expected = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
        return continuation + 1 < expected ? index : length;
    }

    private static int CountRetainedLines(ReadOnlySpan<byte> data)
    {
        int lines = 0;
        for (int index = 0; index < data.Length; index++)
        {
            if (data[index] == (byte)'\n')
            {
                lines++;
            }
        }

        if (data.Length > 0 && data[data.Length - 1] != (byte)'\n')
        {
            lines++;
        }

        return lines;
    }

    private static OperationResult<JobOutputPage>? ValidateRead(string stream, long offset, bool fromEnd, int? startLine, int? lineCount)
    {
        if (stream is not ("combined" or "stdout" or "stderr"))
        {
            return OperationResult<JobOutputPage>.Fail("invalid_request", "stream must be 'combined', 'stdout', or 'stderr'.");
        }

        if (offset < 0)
        {
            return OperationResult<JobOutputPage>.Fail("invalid_request", "offset cannot be negative.");
        }

        if (startLine is < 1)
        {
            return OperationResult<JobOutputPage>.Fail("invalid_request", "startLine must be at least 1.");
        }

        if (lineCount is < 1)
        {
            return OperationResult<JobOutputPage>.Fail("invalid_request", "lineCount must be at least 1.");
        }

        if (fromEnd && (startLine is not null || lineCount is not null))
        {
            return OperationResult<JobOutputPage>.Fail("invalid_request", "fromEnd cannot be combined with startLine.");
        }

        return null;
    }

    private TimeSpan ClampWait(int waitSeconds)
    {
        if (waitSeconds <= 0 || _options.MaxReadWait <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        TimeSpan requested = TimeSpan.FromSeconds(waitSeconds);
        return requested <= _options.MaxReadWait ? requested : _options.MaxReadWait;
    }

    private OperationResult<JobOutputPage> ReadPage(
        JobEntry entry,
        long offset,
        int? limit,
        string stream,
        bool fromEnd,
        int? startLine,
        int? lineCount)
    {
        // Read the terminal state before measuring. Complete runs only after the work method returns,
        // and an interactive run flushes the combined spool before that. If the job is already terminal,
        // this page sees every flushed byte. If it becomes terminal while the lengths are measured,
        // finished stays false so the caller polls once more and cannot miss the tail.
        bool finished = entry.State != JobState.Running;
        List<SpoolSpan> spans = SpansFor(entry.Context, stream, flushIncompleteUtf8: finished);
        if (spans.Any(span => !File.Exists(span.Path)))
        {
            return OperationResult<JobOutputPage>.Fail("job_output_expired", $"Output for job '{entry.Id}' is no longer on disk.");
        }

        long total = 0;
        foreach (SpoolSpan span in spans)
        {
            total += span.Length;
        }
        int budget = Math.Clamp(limit ?? _options.MaxJobReadBytes, 1, _options.MaxJobReadBytes);
        if (startLine is not null || lineCount is not null)
        {
            return ReadLines(entry, stream, spans, total, finished, startLine ?? 1, lineCount, budget);
        }

        long start = fromEnd
            ? AlignUtf8Start(spans, Math.Max(0, total - budget), total)
            : offset > total ? total : offset;
        int count = (int)Math.Min(budget, Math.Max(0, total - start));
        byte[] buffer = count == 0 ? [] : new byte[count];
        int read = count == 0 ? 0 : ReadAt(spans, start, buffer, count);
        bool toEnd = start + read >= total;
        int safe = Utf8SafeLength(buffer, read, endOfData: finished && toEnd);
        // A running job at the live end may be mid-character. Leave that 1-3 byte tail
        // in place so the next read can decode it, instead of emitting U+FFFD and skipping it.
        // A finished job, or a limit that stops before the live end, still replaces a window
        // smaller than one character so the reader cannot stall short of EOF.
        bool withholdLiveTail = !finished && toEnd;
        if (!fromEnd && safe == 0 && read > 0 && !withholdLiveTail)
        {
            safe = read;
        }

        string text = Encoding.UTF8.GetString(buffer, 0, safe);
        return Page(entry, stream, text, start, start + safe, total, finished, null, null, null);
    }

    private static OperationResult<JobOutputPage> ReadLines(
        JobEntry entry,
        string stream,
        IReadOnlyList<SpoolSpan> spans,
        long total,
        bool finished,
        int startLine,
        int? lineCount,
        int budget)
    {
        int maxLines = lineCount ?? int.MaxValue;
        byte[] chunk = new byte[8192];
        using MemoryStream window = new();
        long position = 0;
        int line = 1;
        int totalLines = 0;
        int taken = 0;
        // Negative until the first captured byte. Later lines must not move it.
        long windowStart = -1;
        bool lineOpen = false;
        bool capturing = false;
        bool capturedAny = false;
        bool budgetFull = false;

        while (position < total)
        {
            int count = (int)Math.Min(chunk.Length, total - position);
            int read = ReadAt(spans, position, chunk, count);
            if (read == 0)
            {
                break;
            }

            for (int index = 0; index < read; index++)
            {
                long at = position + index;
                if (!lineOpen)
                {
                    totalLines++;
                    lineOpen = true;
                    capturing = !budgetFull && line >= startLine && taken < maxLines;
                }

                byte value = chunk[index];
                if (capturing)
                {
                    if (window.Length >= budget)
                    {
                        budgetFull = true;
                        capturing = false;
                        if (capturedAny)
                        {
                            taken++;
                            capturedAny = false;
                        }
                    }
                    else
                    {
                        if (windowStart < 0)
                        {
                            windowStart = at;
                        }

                        window.WriteByte(value);
                        capturedAny = true;
                    }
                }

                if (value == (byte)'\n')
                {
                    if (capturedAny)
                    {
                        taken++;
                        capturedAny = false;
                    }

                    line++;
                    lineOpen = false;
                    capturing = false;
                }
            }

            position += read;
        }

        byte[] data = window.ToArray();
        int safe = data.Length;
        // readEnd is the first byte after the captured slice. windowStart is the first
        // captured byte, so this equals the live length when the range reached the end.
        long readEnd = data.Length == 0 ? total : windowStart + data.Length;
        bool withholdLiveTail = !finished && readEnd == total;
        if (budgetFull || withholdLiveTail)
        {
            safe = Utf8SafeLength(data, data.Length, endOfData: false);
            // A limit that stops before the live end still replaces a window smaller than
            // one character. At the live end of a running job, leave that 1-3 byte tail
            // unread so the next page can decode it instead of emitting U+FFFD.
            if (safe == 0 && data.Length > 0 && !withholdLiveTail)
            {
                safe = data.Length;
            }
        }

        // Capture counts the line before UTF-8 trimming. A live tail and a budget cut
        // can both drop that trailing incomplete sequence, so count the bytes returned.
        taken = CountRetainedLines(data.AsSpan(0, safe));

        string text = Encoding.UTF8.GetString(data, 0, safe);
        // An empty capture starts at the live end. A withheld tail still starts at the
        // first captured byte, even when every captured byte was incomplete.
        long start = data.Length == 0 ? total : windowStart;
        return Page(entry, stream, text, start, start + safe, total, finished, startLine, taken, totalLines);
    }

    private static OperationResult<JobOutputPage> Page(
        JobEntry entry,
        string stream,
        string text,
        long start,
        long next,
        long total,
        bool finished,
        int? lineStart,
        int? lineCount,
        int? totalLines)
    {
        long remaining = Math.Max(0, total - next);
        bool hasMore = next < total;
        bool completed = finished && !hasMore;
        return OperationResult<JobOutputPage>.Ok(new JobOutputPage(
            text,
            next,
            completed,
            stream,
            start,
            checked((int)Math.Min(int.MaxValue, next - start)),
            total,
            remaining,
            entry.Context.OutputTruncated,
            hasMore,
            lineStart,
            lineCount,
            totalLines,
            StateName(entry.State)));
    }

    private static List<SpoolSpan> SpansFor(JobContext context, string stream, bool flushIncompleteUtf8 = false)
    {
        // One locked snapshot. AppendCapped updates a stream file and the combined file under the same lock,
        // so a service job's combined length cannot be observed mid-write. Interactive jobs copy new
        // split-spool bytes onto the combined file first; that file is append-only, so combined offsets do not shift.
        (long combined, long stdout, long stderr) = context.SnapshotLengths(
            syncDirectSpools: stream == "combined",
            flushIncompleteUtf8: flushIncompleteUtf8);
        if (stream == "stdout")
        {
            return [new SpoolSpan(context.StdoutPath, stdout)];
        }

        if (stream == "stderr")
        {
            return [new SpoolSpan(context.StderrPath, stderr)];
        }

        return [new SpoolSpan(context.OutputPath, combined)];
    }

    private static long AlignUtf8Start(IReadOnlyList<SpoolSpan> spans, long start, long total)
    {
        long index = start;
        if (index <= 0)
        {
            return 0;
        }

        byte[] probe = new byte[1];
        while (index < total && index - start <= 3)
        {
            if (ReadAt(spans, index, probe, 1) != 1)
            {
                break;
            }

            if ((probe[0] & 0xC0) != 0x80)
            {
                break;
            }

            index++;
        }

        return index > total ? total : index;
    }

    private static int ReadAt(IReadOnlyList<SpoolSpan> spans, long offset, byte[] buffer, int count)
    {
        if (count <= 0 || offset < 0)
        {
            return 0;
        }

        int written = 0;
        long cursor = 0;
        foreach (SpoolSpan span in spans)
        {
            long next = cursor + span.Length;
            if (written < count && offset + written < next && span.Length > 0)
            {
                long spanOffset = Math.Max(0, offset + written - cursor);
                int want = (int)Math.Min(count - written, span.Length - spanOffset);
                if (want > 0)
                {
                    try
                    {
                        using FileStream stream = new(span.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        if (spanOffset < stream.Length)
                        {
                            stream.Seek(spanOffset, SeekOrigin.Begin);
                            int got = stream.Read(buffer, written, (int)Math.Min(want, stream.Length - spanOffset));
                            written += got;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        break;
                    }
                }
            }

            cursor = next;
            if (written >= count)
            {
                break;
            }
        }

        return written;
    }

    private async Task RunAsync(
        JobEntry entry,
        Func<JobContext, CancellationToken, Task<int>> work,
        CancellationTokenSource? timeoutSource,
        TimeSpan? executionTimeout)
    {
        CancellationToken token = timeoutSource?.Token ?? entry.Cancellation.Token;
        try
        {
            int exitCode = await work(entry.Context, token).ConfigureAwait(false);
            if (entry.Context.OutputLimitKilled)
            {
                entry.Complete(
                    JobState.Failed,
                    exitCode,
                    "Process terminated because output exceeded MaxJobOutputBytes.",
                    FailureOutputLimit,
                    FailureOutputLimit);
            }
            else if (exitCode != 0)
            {
                entry.Complete(JobState.Failed, exitCode, null, FailureNonZero, FailureNonZero);
            }
            else
            {
                entry.Complete(JobState.Succeeded, exitCode, null, FailureNone, null);
            }
        }
        catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested)
        {
            entry.Complete(JobState.Cancelled, null, "Cancelled.", FailureCancelled, FailureCancelled);
        }
        catch (OperationCanceledException) when (timeoutSource is { IsCancellationRequested: true })
        {
            // ServiceProcessRunner (CliWrap) and InteractiveProcessRunner (TerminateJobObject) already
            // end the process tree when this token is cancelled. Killing by bare PID after that returns
            // can hit an unrelated process that reused the id.
            string seconds = (executionTimeout ?? TimeSpan.Zero).TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture);
            entry.Complete(
                JobState.Failed,
                null,
                $"Execution timed out after {seconds} seconds.",
                FailureTimedOut,
                "execution_timed_out");
        }
        catch (ProcessLaunchException ex)
        {
            TryWriteFailure(entry, $"{ex.GetType().Name}: {ex.Message}");
            entry.Complete(JobState.Failed, null, ex.Message, FailureLaunch, ex.Code);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger?.LogWarning(ex, "Job {JobId} ({Kind}) failed", entry.Id, entry.Kind);
            TryWriteFailure(entry, $"{ex.GetType().Name}: {ex.Message}");
            entry.Complete(JobState.Failed, null, $"{ex.GetType().Name}: {ex.Message}", FailureInternal, FailureInternal);
        }
        finally
        {
            if (timeoutSource is not null)
            {
                try
                {
                    timeoutSource.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // The timer callback can race with disposal.
                }
            }

            // A spool or logging failure must not leave the entry Running when Completion is signaled.
            if (entry.State == JobState.Running)
            {
                entry.Complete(
                    JobState.Failed,
                    null,
                    "The job failed before its terminal state was recorded.",
                    FailureInternal,
                    FailureInternal);
            }

            entry.Context.PulseOutput();
            entry.Completion.TrySetResult();
        }
    }

    private static void TryWriteFailure(JobEntry entry, string line)
    {
        try
        {
            entry.Context.WriteLine(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The terminal state is still published when the spool cannot be appended.
        }
    }
    private static string StateName(JobState state) => state switch
    {
        JobState.Succeeded => "succeeded",
        JobState.Failed => "failed",
        JobState.Cancelled => "cancelled",
        _ => "running"
    };

    private static bool? CommandSucceededFor(JobState state, int? exitCode) => state switch
    {
        JobState.Running => null,
        JobState.Succeeded when exitCode == 0 => true,
        _ => false
    };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retention cleanup is best effort.
        }
    }

    private readonly record struct SpoolSpan(string Path, long Length);

    private sealed class JobEntry(string id, string kind, string description, JobContext context)
    {
        private int _state;
        private int? _exitCode;
        private string? _error;
        private string _failureKind = FailureNone;
        private string? _errorCode;
        private long _endedTicks;
        private ProcessLaunchReport? _launch;

        public string Id { get; } = id;

        public string Kind { get; } = kind;

        public string Description { get; } = description;

        public JobContext Context { get; } = context;

        public CancellationTokenSource Cancellation { get; } = new();

        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

        public Task? Task { get; set; }

        /// <summary>Completes when the job finishes, including cancellation and failure.</summary>
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public JobState State => (JobState)Volatile.Read(ref _state);

        public ProcessLaunchReport? Launch => Volatile.Read(ref _launch);

        public DateTimeOffset? EndedAt
        {
            get
            {
                long ticks = Interlocked.Read(ref _endedTicks);
                return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
            }
        }

        public void Complete(JobState state, int? exitCode, string? error, string failureKind, string? errorCode)
        {
            _exitCode = exitCode;
            _error = error;
            _failureKind = failureKind;
            _errorCode = errorCode;
            Interlocked.Exchange(ref _endedTicks, DateTimeOffset.UtcNow.UtcTicks);
            Volatile.Write(ref _state, (int)state);
        }

        public void SetLaunch(ProcessLaunchReport launch) => Volatile.Write(ref _launch, launch);

        public JobInfo Snapshot()
        {
            JobState state = State;
            return new JobInfo(
                Id,
                Kind,
                Description,
                state,
                _exitCode,
                StartedAt,
                EndedAt,
                Context.OutputBytes,
                _error,
                Volatile.Read(ref _launch),
                StateName(state),
                _failureKind,
                _errorCode,
                CommandSucceededFor(state, _exitCode),
                Context.StdoutBytes,
                Context.StderrBytes,
                Context.OutputTruncated);
        }
    }
}
