using System.ComponentModel;

using ModelContextProtocol.Server;

namespace Vestigo.Jobs;

/// <summary>MCP tools for inspecting and cancelling long-running jobs started by other tools.</summary>
[McpServerToolType]
public sealed class JobTools(JobManager jobs)
{
    [McpServerTool(Name = "list_jobs", UseStructuredContent = true)]
    [Description("Lists background jobs owned by this Vestigo process, newest first.")]
    public IReadOnlyList<JobInfo> ListJobs() => jobs.List();

    [McpServerTool(Name = "get_job", UseStructuredContent = true)]
    [Description("Returns state, exit code, failure kind, and output size for one job.")]
    public OperationResult<JobInfo> GetJob([Description("Job identifier.")] string jobId) => jobs.Get(jobId);

    [McpServerTool(Name = "read_job_output", UseStructuredContent = true)]
    [Description("Reads a page of job output. Pass the returned NextOffset to continue. stream is combined, stdout, or stderr.")]
    public Task<OperationResult<JobOutputPage>> ReadJobOutput(
        [Description("Job identifier.")] string jobId,
        [Description("Byte offset to read from. Use 0 for the beginning. Ignored when fromEnd or startLine is set.")] long offset = 0,
        [Description("Maximum bytes to return. Clamped to MaxJobReadBytes.")] int? limit = null,
        [Description("combined, stdout, or stderr.")] string stream = "combined",
        [Description("Return the last limit bytes instead of reading from offset.")] bool fromEnd = false,
        [Description("1-based line number to start from. Cannot be combined with fromEnd.")] int? startLine = null,
        [Description("Number of lines to return from startLine.")] int? lineCount = null,
        [Description("When offset is already at the end of a running job, wait this many seconds for new output. Clamped to MaxReadWait.")] int waitSeconds = 0,
        CancellationToken cancellationToken = default) =>
        jobs.ReadOutputAsync(jobId, offset, limit, stream, fromEnd, startLine, lineCount, waitSeconds, cancellationToken);

    [McpServerTool(Name = "wait_job", UseStructuredContent = true)]
    [Description("Waits up to the given number of seconds for a job to finish and returns its state. includeOutput attaches one output page.")]
    public async Task<OperationResult<JobInfo>> WaitJob(
        [Description("Job identifier.")] string jobId,
        [Description("Maximum seconds to wait, 0 to 300.")] int timeoutSeconds = 30,
        [Description("When true, attach one page of output.")] bool includeOutput = false,
        [Description("combined, stdout, or stderr. Used when includeOutput is true.")] string stream = "combined",
        [Description("Byte offset used when tail is false.")] long outputOffset = 0,
        [Description("Maximum bytes of output to attach. Clamped to MaxJobReadBytes.")] int? outputLimit = null,
        [Description("When true, attach the end of the stream instead of reading from outputOffset.")] bool tail = true,
        CancellationToken cancellationToken = default)
    {
        if (includeOutput && stream is not ("combined" or "stdout" or "stderr"))
        {
            return OperationResult<JobInfo>.Fail("invalid_request", "stream must be 'combined', 'stdout', or 'stderr'.");
        }

        OperationResult<JobInfo> result = await jobs.WaitAsync(
            jobId,
            TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 0, 300)),
            cancellationToken).ConfigureAwait(false);
        if (!result.Success || result.Value is not { } info)
        {
            return result;
        }

        bool running = info.State == JobState.Running;
        JobOutputPage? output = null;
        string? error = info.Error;
        if (includeOutput)
        {
            OperationResult<JobOutputPage> page = await jobs.ReadOutputAsync(
                jobId,
                tail ? 0 : outputOffset,
                outputLimit,
                stream,
                fromEnd: tail,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!page.Success)
            {
                string note = $"Output page was not read ({page.ErrorCode}): {page.Error}";
                error = string.IsNullOrEmpty(info.Error) ? note : info.Error + " " + note;
            }
            else
            {
                output = page.Value;
            }
        }

        return OperationResult<JobInfo>.Ok(info with
        {
            Output = output,
            Error = error,
            TimedOut = running,
            StillRunning = running
        });
    }

    [McpServerTool(Name = "cancel_job", UseStructuredContent = true)]
    [Description("Requests cancellation of a running job. Process jobs kill their process tree.")]
    public OperationResult<JobInfo> CancelJob([Description("Job identifier.")] string jobId) => jobs.Cancel(jobId);
}
