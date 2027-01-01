using System.Diagnostics;
using System.Reflection;
using System.Text;

using Microsoft.Extensions.Logging;

using ModelContextProtocol.Server;

using Vestigo.Configuration;
using Vestigo.Jobs;
using Vestigo.Processes;
using Vestigo.Security;

namespace Vestigo.Server.Tests;

public class JobOutputErgonomicsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vestigo-job-output-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ReadOutputAsync_SeparatesStdoutStderrAndPagesByteCounts()
    {
        const string stdout = "alpha-stdout\n";
        const string stderr = "beta-stderr\n";
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, (context, _) =>
        {
            context.WriteStdout(stdout);
            context.WriteStderr(stderr);
            return Task.FromResult(0);
        });

        JobInfo info = await AwaitJob(jobs, id);

        Assert.Equal(JobState.Succeeded, info.State);
        Assert.Equal("succeeded", info.StateName);
        Assert.Equal("none", info.FailureKind);
        Assert.Equal((bool?)true, info.CommandSucceeded);
        Assert.Equal(0, info.ExitCode);
        Assert.False(info.OutputTruncated);
        Assert.Equal(Encoding.UTF8.GetByteCount(stdout), checked((int)info.StdoutBytes));
        Assert.Equal(Encoding.UTF8.GetByteCount(stderr), checked((int)info.StderrBytes));
        Assert.Equal(info.StdoutBytes + info.StderrBytes, info.OutputBytes);

        JobOutputPage stdoutHead = await Read(jobs, id, limit: 6, stream: "stdout");
        Assert.Equal("stdout", stdoutHead.Stream);
        Assert.Equal("alpha-", stdoutHead.Text);
        Assert.Equal(0L, stdoutHead.StartOffset);
        Assert.Equal(Encoding.UTF8.GetByteCount(stdoutHead.Text), stdoutHead.ReturnedBytes);
        Assert.Equal(info.StdoutBytes, stdoutHead.TotalBytes);
        Assert.Equal(stdoutHead.TotalBytes - stdoutHead.NextOffset, stdoutHead.RemainingBytes);
        Assert.True(stdoutHead.HasMore);
        Assert.False(stdoutHead.Completed);
        Assert.False(stdoutHead.Truncated);
        Assert.Equal("succeeded", stdoutHead.JobStateName);

        JobOutputPage stdoutRest = await Read(jobs, id, stdoutHead.NextOffset, stream: "stdout");
        Assert.Equal(stdout, stdoutHead.Text + stdoutRest.Text);
        Assert.False(stdoutRest.HasMore);
        Assert.Equal(0L, stdoutRest.RemainingBytes);
        Assert.True(stdoutRest.Completed);
        Assert.DoesNotContain("beta", stdoutHead.Text + stdoutRest.Text, StringComparison.Ordinal);

        JobOutputPage stderrPage = await Read(jobs, id, stream: "stderr");
        Assert.Equal("stderr", stderrPage.Stream);
        Assert.Equal(stderr, stderrPage.Text);
        Assert.Equal(info.StderrBytes, stderrPage.TotalBytes);
        Assert.Equal(0L, stderrPage.RemainingBytes);
        Assert.False(stderrPage.HasMore);
        Assert.True(stderrPage.Completed);
        Assert.DoesNotContain("alpha", stderrPage.Text, StringComparison.Ordinal);

        JobOutputPage combined = await Read(jobs, id, stream: "combined");
        Assert.Equal("combined", combined.Stream);
        Assert.Equal(stdout + stderr, combined.Text);
        Assert.Equal(info.OutputBytes, combined.TotalBytes);
        Assert.False(combined.HasMore);
        Assert.Equal(0L, combined.RemainingBytes);
        Assert.True(combined.Completed);
    }

    [Fact]
    public async Task ReadOutputAsync_InteractiveCombinedOffsetsStayStableWhenStdoutGrows()
    {
        JobManager jobs = CreateJobs();
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource grew = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (context, token) =>
        {
            context.UseDirectSpools();
            await AppendSpoolAsync(context.StdoutPath, "AAAA", token);
            await AppendSpoolAsync(context.StderrPath, "EE", token);
            ready.TrySetResult();
            await grew.Task.WaitAsync(token);
            await AppendSpoolAsync(context.StdoutPath, "BB", token);
            release.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            JobOutputPage first = await Read(jobs, id, offset: 0, stream: "combined");
            Assert.Equal("AAAAEE", first.Text);
            Assert.Equal(6L, first.NextOffset);
            Assert.Equal(6L, first.TotalBytes);
            Assert.False(first.Completed);
            Assert.Equal("running", first.JobStateName);

            grew.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);

            JobOutputPage second = await Read(jobs, id, first.NextOffset, stream: "combined");
            Assert.Equal("BB", second.Text);
            Assert.Equal(first.NextOffset + Encoding.UTF8.GetByteCount("BB"), second.NextOffset);
            Assert.DoesNotContain("EE", second.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("AAAA", second.Text, StringComparison.Ordinal);
            Assert.False(second.Completed);

            JobOutputPage all = await Read(jobs, id, offset: 0, stream: "combined");
            Assert.Equal("AAAAEEBB", all.Text);
            Assert.Equal(first.Text + second.Text, all.Text);
            Assert.Equal("AAAABB", (await Read(jobs, id, stream: "stdout")).Text);
            Assert.Equal("EE", (await Read(jobs, id, stream: "stderr")).Text);
        }
        finally
        {
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task ReadOutputAsync_WithholdsIncompleteUtf8AtLiveEndUntilTheByteArrives()
    {
        JobManager jobs = CreateJobs();
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishCharacter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (context, token) =>
        {
            context.UseDirectSpools();
            await AppendSpoolBytesAsync(context.StdoutPath, [0xE2, 0x82], token);
            ready.TrySetResult();
            await finishCharacter.Task.WaitAsync(token);
            await AppendSpoolBytesAsync(context.StdoutPath, [0xAC], token);
            context.PulseOutput();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            JobOutputPage partial = await Read(jobs, id, stream: "stdout");

            Assert.Equal(string.Empty, partial.Text);
            Assert.DoesNotContain('\uFFFD', partial.Text);
            Assert.Equal(0L, partial.StartOffset);
            Assert.Equal(0L, partial.NextOffset);
            Assert.Equal(0, partial.ReturnedBytes);
            Assert.Equal(2L, partial.TotalBytes);
            Assert.Equal(2L, partial.RemainingBytes);
            Assert.True(partial.HasMore);
            Assert.False(partial.Completed);
            Assert.Equal("running", partial.JobStateName);

            Task<JobOutputPage> pending = Read(jobs, id, partial.NextOffset, stream: "stdout", waitSeconds: 8);
            await Task.Delay(200, Cancel);
            Assert.False(pending.IsCompleted);

            finishCharacter.TrySetResult();
            JobOutputPage complete = await pending.WaitAsync(TimeSpan.FromSeconds(5), Cancel);

            Assert.Equal("\u20AC", complete.Text);
            Assert.DoesNotContain('\uFFFD', complete.Text);
            Assert.Equal(partial.NextOffset, complete.StartOffset);
            Assert.Equal(3L, complete.NextOffset);
            Assert.Equal(Encoding.UTF8.GetByteCount("\u20AC"), complete.ReturnedBytes);
            Assert.Equal(3L, complete.TotalBytes);
            Assert.Equal(0L, complete.RemainingBytes);
            Assert.False(complete.HasMore);
            Assert.False(complete.Completed);
            Assert.Equal("running", complete.JobStateName);
        }
        finally
        {
            finishCharacter.TrySetResult();
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task ReadOutputAsync_CombinedWaitDoesNotCompleteOnItsOwnSpoolSync()
    {
        JobManager jobs = CreateJobs();
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishCharacter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (context, token) =>
        {
            context.UseDirectSpools();
            await AppendSpoolBytesAsync(context.StdoutPath, [0xE2, 0x82], token);
            ready.TrySetResult();
            await finishCharacter.Task.WaitAsync(token);
            await AppendSpoolBytesAsync(context.StdoutPath, [0xAC], token);
            context.PulseOutput();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            Task<JobOutputPage> pending = Read(jobs, id, offset: 0, stream: "combined", waitSeconds: 8);
            await Task.Delay(200, Cancel);
            Assert.False(pending.IsCompleted);

            finishCharacter.TrySetResult();
            JobOutputPage page = await pending.WaitAsync(TimeSpan.FromSeconds(5), Cancel);

            Assert.Equal("\u20AC", page.Text);
            Assert.DoesNotContain('\uFFFD', page.Text);
            Assert.Equal(0L, page.StartOffset);
            Assert.Equal(3L, page.NextOffset);
            Assert.Equal(Encoding.UTF8.GetByteCount("\u20AC"), page.ReturnedBytes);
            Assert.Equal(3L, page.TotalBytes);
            Assert.Equal(0L, page.RemainingBytes);
            Assert.False(page.HasMore);
            Assert.False(page.Completed);
            Assert.Equal("running", page.JobStateName);
            Assert.Equal("combined", page.Stream);
        }
        finally
        {
            finishCharacter.TrySetResult();
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task ReadOutputAsync_LineRangeWithholdsIncompleteUtf8UntilTheByteArrives()
    {
        JobManager jobs = CreateJobs();
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishCharacter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource appended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (context, token) =>
        {
            context.UseDirectSpools();
            await AppendSpoolAsync(context.StdoutPath, "one\n", token);
            await AppendSpoolBytesAsync(context.StdoutPath, [0xE2, 0x82], token);
            ready.TrySetResult();
            await finishCharacter.Task.WaitAsync(token);
            await AppendSpoolBytesAsync(context.StdoutPath, [0xAC], token);
            appended.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            JobOutputPage partial = await Read(jobs, id, stream: "stdout", startLine: 2, lineCount: 1);
            long incompleteAt = Encoding.UTF8.GetByteCount("one\n");

            Assert.Equal(string.Empty, partial.Text);
            Assert.DoesNotContain('\uFFFD', partial.Text);
            Assert.Equal(incompleteAt, partial.StartOffset);
            Assert.Equal(incompleteAt, partial.NextOffset);
            Assert.Equal(0, partial.ReturnedBytes);
            Assert.Equal(partial.StartOffset + partial.ReturnedBytes, partial.NextOffset);
            Assert.Equal(incompleteAt + 2, partial.TotalBytes);
            Assert.Equal(2L, partial.RemainingBytes);
            Assert.True(partial.HasMore);
            Assert.False(partial.Completed);
            Assert.Equal("running", partial.JobStateName);
            Assert.Equal("stdout", partial.Stream);
            Assert.Equal(2, partial.LineStart);
            Assert.Equal(0, partial.LineCount);
            Assert.Equal(2, partial.TotalLines);

            finishCharacter.TrySetResult();
            await appended.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            JobOutputPage complete = await Read(jobs, id, partial.NextOffset, stream: "stdout");

            Assert.Equal("\u20AC", complete.Text);
            Assert.DoesNotContain('\uFFFD', complete.Text);
            Assert.Equal(partial.NextOffset, complete.StartOffset);
            Assert.Equal(partial.NextOffset + Encoding.UTF8.GetByteCount("\u20AC"), complete.NextOffset);
            Assert.Equal(Encoding.UTF8.GetByteCount("\u20AC"), complete.ReturnedBytes);
            Assert.Equal(incompleteAt + 3, complete.TotalBytes);
            Assert.Equal(0L, complete.RemainingBytes);
            Assert.False(complete.HasMore);
            Assert.False(complete.Completed);
            Assert.Equal("running", complete.JobStateName);
        }
        finally
        {
            finishCharacter.TrySetResult();
            appended.TrySetResult();
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task ReadOutputAsync_LineRangeWaitsUntilSkippedIncompleteCharacterArrives()
    {
        JobManager jobs = CreateJobs();
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishCharacter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (context, token) =>
        {
            context.UseDirectSpools();
            await AppendSpoolAsync(context.StdoutPath, "one\n", token);
            await AppendSpoolBytesAsync(context.StdoutPath, [0xE2, 0x82], token);
            ready.TrySetResult();
            await finishCharacter.Task.WaitAsync(token);
            await AppendSpoolBytesAsync(context.StdoutPath, [0xAC], token);
            context.PulseOutput();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            Task<JobOutputPage> pending = Read(
                jobs,
                id,
                stream: "stdout",
                startLine: 2,
                lineCount: 1,
                waitSeconds: 8);
            await Task.Delay(200, Cancel);
            Assert.False(pending.IsCompleted);

            finishCharacter.TrySetResult();
            JobOutputPage page = await pending.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            long incompleteAt = Encoding.UTF8.GetByteCount("one\n");

            Assert.Equal("\u20AC", page.Text);
            Assert.DoesNotContain('\uFFFD', page.Text);
            Assert.Equal(incompleteAt, page.StartOffset);
            Assert.Equal(incompleteAt + Encoding.UTF8.GetByteCount("\u20AC"), page.NextOffset);
            Assert.Equal(Encoding.UTF8.GetByteCount("\u20AC"), page.ReturnedBytes);
            Assert.Equal(page.StartOffset + page.ReturnedBytes, page.NextOffset);
            Assert.Equal(1, page.LineCount);
            Assert.Equal(2, page.LineStart);
            Assert.False(page.Completed);
            Assert.Equal("running", page.JobStateName);
            Assert.Equal("stdout", page.Stream);
        }
        finally
        {
            finishCharacter.TrySetResult();
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task ReadOutputAsync_FinishedJobEmitsTrailingInvalidUtf8()
    {
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, async (context, token) =>
        {
            context.UseDirectSpools();
            await AppendSpoolBytesAsync(context.StdoutPath, [0xE2, 0x82], token);
            return 0;
        });
        await AwaitJob(jobs, id);

        JobOutputPage page = await Read(jobs, id, stream: "stdout");

        Assert.Contains('\uFFFD', page.Text);
        Assert.DoesNotContain('\u20AC', page.Text);
        Assert.Equal(2L, page.NextOffset);
        Assert.Equal(2L, page.TotalBytes);
        Assert.Equal(0L, page.RemainingBytes);
        Assert.False(page.HasMore);
        Assert.True(page.Completed);
        Assert.Equal("succeeded", page.JobStateName);
    }

    [Fact]
    public async Task ReadOutputAsync_DirectSpoolsKeepUtf8IntactAcrossInterleavedStdoutAndStderr()
    {
        JobManager jobs = CreateJobs();
        TaskCompletionSource firstChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishCharacter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (context, token) =>
        {
            context.UseDirectSpools();
            await AppendSpoolBytesAsync(context.StdoutPath, [0xE2, 0x82], token);
            await AppendSpoolAsync(context.StderrPath, "X\n", token);
            context.SyncDirectSpools();
            firstChunk.TrySetResult();
            await finishCharacter.Task.WaitAsync(token);
            await AppendSpoolBytesAsync(context.StdoutPath, [0xAC], token);
            context.SyncDirectSpools();
            secondChunk.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            JobOutputPage first = await Read(jobs, id, stream: "combined");
            Assert.Equal("X\n", first.Text);
            Assert.DoesNotContain('\uFFFD', first.Text);
            Assert.Equal(2L, first.NextOffset);

            finishCharacter.TrySetResult();
            await secondChunk.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            JobOutputPage second = await Read(jobs, id, offset: first.NextOffset, stream: "combined");
            Assert.Equal("\u20AC", second.Text);
            Assert.DoesNotContain('\uFFFD', second.Text);
            Assert.Equal(2L, second.StartOffset);
            Assert.Equal(5L, second.NextOffset);
        }
        finally
        {
            finishCharacter.TrySetResult();
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task ReadOutputAsync_DirectSpoolsFlushIncompleteUtf8OnCompletion()
    {
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, async (context, token) =>
        {
            context.UseDirectSpools();
            await AppendSpoolBytesAsync(context.StdoutPath, [0xE2, 0x82], token);
            await AppendSpoolAsync(context.StderrPath, "X\n", token);
            context.SyncDirectSpools();
            return 0;
        });
        await AwaitJob(jobs, id);

        JobOutputPage page = await Read(jobs, id, stream: "combined");
        Assert.StartsWith("X\n", page.Text, StringComparison.Ordinal);
        Assert.Contains('\uFFFD', page.Text);
        Assert.Equal(4L, page.NextOffset);
        Assert.Equal(4L, page.TotalBytes);
        Assert.True(page.Completed);
    }

    [Fact]
    public async Task DirectSpools_TruncationMarkerEndsCombinedOutputAndPurgePreventsRecreation()
    {
        JobManager jobs = new(new VestigoOptions { MaxJobOutputBytes = 8 }, Path.Combine(_root, Guid.NewGuid().ToString("N")));
        JobContext? captured = null;
        string id = await Start(jobs, async (context, token) =>
        {
            captured = context;
            context.UseDirectSpools();
            await AppendSpoolBytesAsync(context.StdoutPath, [.. Encoding.UTF8.GetBytes("01234567"), 0xE2, 0x82], token);
            context.SyncDirectSpools();
            Assert.True(context.LimitExceeded);
            context.MarkOutputLimitKilled();
            // Remaining UTF-8 byte arrives before the process tree stops; marker is written after exit.
            await AppendSpoolBytesAsync(context.StdoutPath, [0xAC], token);
            context.WriteTruncationMarker();
            // Late split bytes or a redundant finalize call must never append after the truncation marker.
            await AppendSpoolAsync(context.StderrPath, "after-marker\n", token);
            context.MaterializeCombined();
            return 1;
        });
        await AwaitJob(jobs, id);

        JobOutputPage page = await Read(jobs, id, stream: "combined");
        Assert.Contains("01234567\u20AC", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', page.Text);
        Assert.EndsWith("[output truncated by MaxJobOutputBytes]" + Environment.NewLine, page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("after-marker", page.Text, StringComparison.Ordinal);

        // Purging must prevent any retained JobContext from recreating the deleted combined log.
        Assert.NotNull(captured);
        Assert.Equal(1, jobs.Purge(DateTimeOffset.UtcNow + TimeSpan.FromDays(2)));
        Assert.False(File.Exists(captured.OutputPath));
        await AppendSpoolAsync(captured.StdoutPath, "orphan\n", Cancel);
        captured.MaterializeCombined();
        Assert.False(File.Exists(captured.OutputPath));
    }

    [Fact]
    public async Task ReadOutputAsync_FromEndKeepsUtf8CharactersIntact()
    {
        string tail = "\u00E9\u00DF\u20AC\U0001F642";
        string payload = new string('A', 32) + tail;
        string? stdoutPath = null;
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, (context, _) =>
        {
            stdoutPath = context.StdoutPath;
            context.WriteStdout(payload);
            return Task.FromResult(0);
        });
        await AwaitJob(jobs, id);
        byte[] raw = await File.ReadAllBytesAsync(stdoutPath!, Cancel);
        int tailBytes = Encoding.UTF8.GetByteCount(tail);
        int emojiBytes = Encoding.UTF8.GetByteCount("\U0001F642");

        JobOutputPage aligned = await Read(jobs, id, limit: tailBytes, stream: "stdout", fromEnd: true);
        AssertTail(payload, raw, aligned, tail);

        JobOutputPage emoji = await Read(jobs, id, limit: emojiBytes, stream: "stdout", fromEnd: true);
        AssertTail(payload, raw, emoji, "\U0001F642");

        JobOutputPage split = await Read(jobs, id, limit: emojiBytes + 1, stream: "stdout", fromEnd: true);
        Assert.EndsWith("\U0001F642", split.Text, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', split.Text);
        Assert.True(payload.EndsWith(split.Text, StringComparison.Ordinal), split.Text);
        AssertLeadByte(raw, split);

        JobOutputPage single = await Read(jobs, id, limit: 1, stream: "stdout", fromEnd: true);
        Assert.DoesNotContain('\uFFFD', single.Text);
        Assert.True(payload.EndsWith(single.Text, StringComparison.Ordinal), single.Text);
        AssertLeadByte(raw, single);
    }

    [Fact]
    public async Task ReadOutputAsync_SlicesOneBasedLineRange()
    {
        const string text = "one\ntwo\nthree\nfour";
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, (context, _) =>
        {
            context.WriteStdout(text);
            return Task.FromResult(0);
        });
        await AwaitJob(jobs, id);

        JobOutputPage page = await Read(jobs, id, stream: "stdout", startLine: 2, lineCount: 2);

        Assert.Equal("two\nthree", page.Text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'));
        Assert.Equal((int?)2, page.LineStart);
        Assert.Equal((int?)2, page.LineCount);
        Assert.Equal((int?)4, page.TotalLines);
        Assert.Equal("stdout", page.Stream);
        Assert.DoesNotContain("one", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("four", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadOutputAsync_LineRangeReportsOffsetsFromTheFirstCapturedByte()
    {
        const string text = "one\ntwo\nthree\n";
        const string slice = "one\ntwo\n";
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, (context, _) =>
        {
            context.WriteStdout(text);
            return Task.FromResult(0);
        });
        await AwaitJob(jobs, id);

        JobOutputPage page = await Read(jobs, id, stream: "stdout", startLine: 1, lineCount: 2);
        int sliceBytes = Encoding.UTF8.GetByteCount(slice);

        Assert.Equal(slice, page.Text);
        Assert.Equal(0L, page.StartOffset);
        Assert.Equal(sliceBytes, page.ReturnedBytes);
        Assert.Equal(page.StartOffset + page.ReturnedBytes, page.NextOffset);
        Assert.Equal((long)sliceBytes, page.NextOffset);
        Assert.Equal(Encoding.UTF8.GetByteCount(text), page.TotalBytes);
        Assert.Equal(2, page.LineCount);
        Assert.Equal(1, page.LineStart);
        Assert.Equal("stdout", page.Stream);
    }

    [Fact]
    public async Task ReadOutputAsync_LineRangeCountsLinesAfterBudgetUtf8Trim()
    {
        const string text = "one\n\u20ACX";
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, (context, _) =>
        {
            context.WriteStdout(text);
            return Task.FromResult(0);
        });
        await AwaitJob(jobs, id);

        JobOutputPage page = await Read(jobs, id, limit: 5, stream: "stdout", startLine: 1);

        Assert.Equal("one\n", page.Text);
        Assert.DoesNotContain('\uFFFD', page.Text);
        Assert.DoesNotContain('\u20AC', page.Text);
        Assert.Equal(1, page.LineCount);
        Assert.Equal(4, page.ReturnedBytes);
        Assert.Equal(0L, page.StartOffset);
        Assert.Equal(4L, page.NextOffset);
        Assert.Equal("succeeded", page.JobStateName);
    }

    [Fact]
    public async Task ReadOutputAsync_RejectsInvalidStreamOffsetAndLineArguments()
    {
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, (context, _) =>
        {
            context.WriteStdout("one\ntwo\n");
            return Task.FromResult(0);
        });
        await AwaitJob(jobs, id);

        Assert.Equal("job_not_found", (await jobs.ReadOutputAsync("missing", 0, null, "stdout", false, null, null, 0, Cancel)).ErrorCode);
        Assert.Equal("invalid_request", (await jobs.ReadOutputAsync(id, 0, null, "both", false, null, null, 0, Cancel)).ErrorCode);
        Assert.Equal("invalid_request", (await jobs.ReadOutputAsync(id, -1, null, "stdout", false, null, null, 0, Cancel)).ErrorCode);
        Assert.Equal("invalid_request", (await jobs.ReadOutputAsync(id, 0, null, "stdout", false, 0, 1, 0, Cancel)).ErrorCode);
        Assert.Equal("invalid_request", (await jobs.ReadOutputAsync(id, 0, null, "stdout", false, 1, 0, 0, Cancel)).ErrorCode);
        Assert.Equal("invalid_request", (await jobs.ReadOutputAsync(id, 0, 8, "stdout", true, 1, 1, 0, Cancel)).ErrorCode);
    }

    [Fact]
    public async Task ReadOutputAsync_LongPollWakesWhenRunningJobWrites()
    {
        JobManager jobs = CreateJobs();
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (context, token) =>
        {
            ready.TrySetResult();
            await release.Task.WaitAsync(token);
            context.WriteStdout("woke-up\n");
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            Task<OperationResult<JobOutputPage>> pending = jobs.ReadOutputAsync(
                id, 0, null, "stdout", false, null, null, waitSeconds: 8, Cancel);
            await Task.Delay(200, Cancel);
            Assert.False(pending.IsCompleted);

            Stopwatch elapsed = Stopwatch.StartNew();
            release.TrySetResult();
            OperationResult<JobOutputPage> page = await pending.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            elapsed.Stop();

            Assert.True(page.Success, page.Error);
            Assert.Equal("woke-up\n", page.Value!.Text);
            Assert.Equal("stdout", page.Value.Stream);
            Assert.False(page.Value.Completed);
            Assert.Equal("running", page.Value.JobStateName);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"long-poll took {elapsed.Elapsed}");
        }
        finally
        {
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task WaitJob_IncludeOutputReturnsStderrTail()
    {
        const string suffix = "TAILMARK";
        string stderr = new string('S', 3000) + suffix;
        JobManager jobs = CreateJobs();
        JobTools tools = new(jobs);
        string id = await Start(jobs, (context, _) =>
        {
            context.WriteStdout("ONLYSTDOUT");
            context.WriteStderr(stderr);
            return Task.FromResult(0);
        });

        OperationResult<JobInfo> plain = await tools.WaitJob(id, timeoutSeconds: 10, cancellationToken: Cancel);
        Assert.True(plain.Success, plain.Error);
        Assert.Null(plain.Value!.Output);
        Assert.Equal((bool?)false, plain.Value.TimedOut);
        Assert.Equal((bool?)false, plain.Value.StillRunning);
        Assert.Equal("succeeded", plain.Value.StateName);
        Assert.Equal("none", plain.Value.FailureKind);

        OperationResult<JobInfo> withOutput = await tools.WaitJob(
            id,
            timeoutSeconds: 10,
            includeOutput: true,
            stream: "stderr",
            outputOffset: 0,
            outputLimit: 32,
            tail: true,
            cancellationToken: Cancel);

        Assert.True(withOutput.Success, withOutput.Error);
        JobInfo info = withOutput.Value!;
        Assert.NotNull(info.Output);
        Assert.Equal("stderr", info.Output.Stream);
        Assert.Contains(suffix, info.Output.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ONLYSTDOUT", info.Output.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('S', 40), info.Output.Text, StringComparison.Ordinal);
        Assert.True(stderr.EndsWith(info.Output.Text, StringComparison.Ordinal), info.Output.Text);
        Assert.InRange(info.Output.ReturnedBytes, suffix.Length, 32);
        Assert.Equal(Encoding.UTF8.GetByteCount(stderr), checked((int)info.Output.TotalBytes));
        Assert.Equal((bool?)false, info.TimedOut);
        Assert.Equal((bool?)false, info.StillRunning);
            Assert.Equal((bool?)true, info.CommandSucceeded);
    }

    [Fact]
    public async Task WaitJob_InvalidStreamFailsBeforeTheWait()
    {
        JobManager jobs = CreateJobs();
        JobTools tools = new(jobs);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            Stopwatch elapsed = Stopwatch.StartNew();
            OperationResult<JobInfo> result = await tools.WaitJob(
                id,
                timeoutSeconds: 30,
                includeOutput: true,
                stream: "both",
                cancellationToken: Cancel);
            elapsed.Stop();

            Assert.False(result.Success);
            Assert.Equal("invalid_request", result.ErrorCode);
            Assert.Null(result.Value);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"invalid stream waited {elapsed.Elapsed}");
            Assert.Equal(JobState.Running, jobs.Get(id).Value!.State);
        }
        finally
        {
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task WaitJob_KeepsJobStateWhenOutputPageCannotBeRead()
    {
        JobManager jobs = CreateJobs();
        JobTools tools = new(jobs);
        string id = await Start(jobs, (context, _) =>
        {
            context.WriteStdout("kept\n");
            return Task.FromResult(0);
        });

        OperationResult<JobInfo> result = await tools.WaitJob(
            id,
            timeoutSeconds: 10,
            includeOutput: true,
            stream: "stdout",
            outputOffset: -1,
            tail: false,
            cancellationToken: Cancel);

        Assert.True(result.Success, result.Error);
        JobInfo info = result.Value!;
        Assert.Equal(JobState.Succeeded, info.State);
        Assert.Equal("succeeded", info.StateName);
        Assert.Equal("none", info.FailureKind);
        Assert.Equal((bool?)true, info.CommandSucceeded);
        Assert.Null(info.Output);
        Assert.Contains("invalid_request", info.Error, StringComparison.Ordinal);
        Assert.Contains("offset cannot be negative", info.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitJob_IncludeOutputSetsTimedOutWhileJobIsRunning()
    {
        JobManager jobs = CreateJobs();
        JobTools tools = new(jobs);
        TaskCompletionSource wrote = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (context, token) =>
        {
            context.WriteStderr("err-live\n");
            context.WriteStdout("out-live\n");
            wrote.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });

        try
        {
            await wrote.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            OperationResult<JobInfo> waited = await tools.WaitJob(
                id,
                timeoutSeconds: 1,
                includeOutput: true,
                stream: "stderr",
                tail: true,
                cancellationToken: Cancel);

            Assert.True(waited.Success, waited.Error);
            JobInfo info = waited.Value!;
            Assert.Equal(JobState.Running, info.State);
            Assert.Equal("running", info.StateName);
            Assert.Equal((bool?)true, info.TimedOut);
            Assert.Equal((bool?)true, info.StillRunning);
            Assert.Null(info.CommandSucceeded);
            Assert.NotNull(info.Output);
            Assert.Equal("stderr", info.Output.Stream);
            Assert.Contains("err-live", info.Output.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("out-live", info.Output.Text, StringComparison.Ordinal);
        }
        finally
        {
            jobs.Cancel(id);
        }
    }

    [Fact]
    public async Task JobManager_ClassifiesTerminalFailures()
    {
        JobInfo launched = await Finish((_, _) =>
            Task.FromException<int>(new ProcessLaunchException("start_failed", "The executable could not be started.")));
        Assert.Equal(JobState.Failed, launched.State);
        Assert.Equal("failed", launched.StateName);
        Assert.Equal("launch_failed", launched.FailureKind);
        Assert.Equal("start_failed", launched.ErrorCode);
        Assert.Contains("The executable could not be started.", launched.Error, StringComparison.Ordinal);
        Assert.Equal((bool?)false, launched.CommandSucceeded);

        JobInfo exited = await Finish((_, _) => Task.FromResult(4));
        Assert.Equal(JobState.Failed, exited.State);
        Assert.Equal("failed", exited.StateName);
        Assert.Equal("non_zero_exit", exited.FailureKind);
        Assert.Equal("non_zero_exit", exited.ErrorCode);
        Assert.Equal(4, exited.ExitCode);
        Assert.Equal((bool?)false, exited.CommandSucceeded);

        JobInfo timedOut = await Finish(
            async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return 0;
            },
            TimeSpan.FromMilliseconds(250));
        Assert.Equal(JobState.Failed, timedOut.State);
        Assert.Equal("failed", timedOut.StateName);
        Assert.Equal("timed_out", timedOut.FailureKind);
        Assert.Equal("execution_timed_out", timedOut.ErrorCode);
        Assert.Null(timedOut.ExitCode);
        Assert.Equal((bool?)false, timedOut.CommandSucceeded);

        JobManager jobs = CreateJobs();
        TaskCompletionSource running = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = await Start(jobs, async (_, token) =>
        {
            running.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });
        await running.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        jobs.Cancel(id);
        JobInfo cancelled = await AwaitJob(jobs, id);
        Assert.Equal(JobState.Cancelled, cancelled.State);
        Assert.Equal("cancelled", cancelled.StateName);
        Assert.Equal("cancelled", cancelled.FailureKind);
        Assert.Equal("cancelled", cancelled.ErrorCode);
        Assert.Equal((bool?)false, cancelled.CommandSucceeded);

        JobInfo limited = await Finish((context, _) =>
        {
            context.WriteStdout("partial");
            context.MarkOutputLimitKilled();
            return Task.FromResult(0);
        });
        Assert.Equal(JobState.Failed, limited.State);
        Assert.Equal("failed", limited.StateName);
        Assert.Equal("output_limit_exceeded", limited.FailureKind);
        Assert.Equal("output_limit_exceeded", limited.ErrorCode);
        Assert.True(limited.OutputTruncated);
        Assert.Equal((bool?)false, limited.CommandSucceeded);

        JobInfo broken = await Finish((_, _) => Task.FromException<int>(new InvalidOperationException("boom")));
        Assert.Equal(JobState.Failed, broken.State);
        Assert.Equal("failed", broken.StateName);
        Assert.Equal("internal_error", broken.FailureKind);
        Assert.Equal("internal_error", broken.ErrorCode);
        Assert.Equal((bool?)false, broken.CommandSucceeded);
    }

    [Fact]
    public async Task JobManager_SpoolWriteFailureStillPublishesTerminalState()
    {
        JobInfo launched = await FinishWithUnwritableSpool(context =>
            Task.FromException<int>(new ProcessLaunchException("start_failed", "The executable could not be started.")));
        Assert.Equal(JobState.Failed, launched.State);
        Assert.NotEqual(JobState.Running, launched.State);
        Assert.NotNull(launched.EndedAt);
        Assert.Equal("launch_failed", launched.FailureKind);
        Assert.Equal("start_failed", launched.ErrorCode);
        Assert.Contains("could not be started", launched.Error, StringComparison.Ordinal);

        JobInfo broken = await FinishWithUnwritableSpool(_ =>
            Task.FromException<int>(new InvalidOperationException("boom")));
        Assert.Equal(JobState.Failed, broken.State);
        Assert.NotNull(broken.EndedAt);
        Assert.Equal("internal_error", broken.FailureKind);
        Assert.Equal("internal_error", broken.ErrorCode);
        Assert.Contains("boom", broken.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobManager_SignalsCompletionOnlyAfterATerminalState()
    {
        JobManager jobs = new(
            new VestigoOptions(),
            Path.Combine(_root, Guid.NewGuid().ToString("N")),
            new ThrowingJobLogger());
        string id = await Start(jobs, (_, _) => Task.FromException<int>(new InvalidOperationException("boom")));
        Task task = JobTask(jobs, id);

        OperationResult<JobInfo> waited = await jobs.WaitAsync(id, TimeSpan.FromSeconds(5), Cancel);
        Assert.True(waited.Success, waited.Error);
        Assert.Equal(JobState.Failed, waited.Value!.State);
        Assert.NotNull(waited.Value.EndedAt);
        Assert.Equal("internal_error", waited.Value.FailureKind);
        Assert.Equal("The job failed before its terminal state was recorded.", waited.Value.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => task);
    }

    [Fact]
    public async Task RunProcess_WaitZeroReportsImmediateLaunchFailure()
    {
        ScriptedLauncher launcher = new((_, _) =>
            Task.FromException<int>(new ProcessLaunchException("start_failed", "The executable could not be started.")));
        (ProcessTools tools, _) = CreateProcessTools(launcher);

        OperationResult<RunProcessResult> result = await tools.RunProcess("tools:tool.exe", wait: 0, cancellationToken: Cancel);

        Assert.True(result.Success, result.Error);
        RunProcessResult value = result.Value!;
        Assert.Equal(JobState.Failed, value.Job.State);
        Assert.Equal("failed", value.Job.StateName);
        Assert.Equal("launch_failed", value.Job.FailureKind);
        Assert.Equal("start_failed", value.Job.ErrorCode);
        Assert.False(value.StillRunning);
        Assert.Equal((bool?)false, value.CommandSucceeded);
        Assert.Equal((bool?)false, value.Job.CommandSucceeded);
    }

    [Fact]
    public async Task RunProcess_OutputStreamAndExecutionTimeout()
    {
        ScriptedLauncher launcher = new((output, _) =>
        {
            output.WriteStdout("from-stdout\n");
            output.WriteStderr("from-stderr\n");
            return Task.FromResult(0);
        });
        (ProcessTools tools, _) = CreateProcessTools(launcher);

        OperationResult<RunProcessResult> stderr = await tools.RunProcess(
            "tools:tool.exe",
            wait: 5,
            outputStream: "stderr",
            cancellationToken: Cancel);

        Assert.True(stderr.Success, stderr.Error);
        Assert.False(stderr.Value!.TimedOut);
        Assert.False(stderr.Value.StillRunning);
        Assert.Equal((bool?)true, stderr.Value.CommandSucceeded);
        Assert.Equal(JobState.Succeeded, stderr.Value.Job.State);
        Assert.NotNull(stderr.Value.Output);
        Assert.Equal("stderr", stderr.Value.Output.Stream);
        Assert.Contains("from-stderr", stderr.Value.Output.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("from-stdout", stderr.Value.Output.Text, StringComparison.Ordinal);
        Assert.Contains("from-stderr", stderr.Value.OutputTail, StringComparison.Ordinal);

        ScriptedLauncher blocking = new(async (output, token) =>
        {
            output.WriteStdout("still-going\n");
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }, publishLaunch: true);
        (ProcessTools timed, JobManager jobs) = CreateProcessTools(blocking);
        try
        {
            OperationResult<RunProcessResult> killed = await timed.RunProcess(
                "tools:tool.exe",
                wait: 10,
                timeoutSeconds: 1,
                cancellationToken: Cancel);

            Assert.True(killed.Success, killed.Error);
            Assert.Equal(JobState.Failed, killed.Value!.Job.State);
            Assert.Equal("timed_out", killed.Value.Job.FailureKind);
            Assert.Equal("execution_timed_out", killed.Value.Job.ErrorCode);
            Assert.False(killed.Value.StillRunning);
            Assert.False(killed.Value.TimedOut);
            Assert.Equal((bool?)false, killed.Value.CommandSucceeded);
        }
        finally
        {
            foreach (JobInfo job in jobs.List())
            {
                jobs.Cancel(job.Id);
            }
        }
    }

    [Fact]
    public async Task RunProcess_ShortWaitSetsTimedOutWhileStillRunning()
    {
        ScriptedLauncher blocking = new(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }, publishLaunch: true);
        (ProcessTools tools, JobManager jobs) = CreateProcessTools(blocking);
        try
        {
            OperationResult<RunProcessResult> result = await tools.RunProcess(
                "tools:tool.exe",
                wait: 1,
                cancellationToken: Cancel);

            Assert.True(result.Success, result.Error);
            Assert.True(result.Value!.StillRunning);
            Assert.True(result.Value.TimedOut);
            Assert.Equal(JobState.Running, result.Value.Job.State);
            Assert.Null(result.Value.CommandSucceeded);
            Assert.Null(result.Value.Job.CommandSucceeded);
        }
        finally
        {
            foreach (JobInfo job in jobs.List())
            {
                jobs.Cancel(job.Id);
            }
        }
    }

    [Fact]
    public void JobAndProcessTools_UseStructuredContent()
    {
        AssertStructuredTools(typeof(JobTools), ["cancel_job", "get_job", "list_jobs", "read_job_output", "wait_job"]);
        AssertStructuredTools(typeof(ProcessTools), ["close_app", "kill_process", "list_processes", "run_powershell", "run_process"]);
    }

    private JobManager CreateJobs() => new(new VestigoOptions(), Path.Combine(_root, Guid.NewGuid().ToString("N")));

    private (ProcessTools Tools, JobManager Jobs) CreateProcessTools(IProcessLauncher launcher)
    {
        string executable = Path.Combine(_root, "tool.exe");
        if (!File.Exists(executable))
        {
            File.WriteAllText(executable, "fixture");
        }

        VestigoOptions options = new()
        {
            Roots = [new RootDefinition { Name = "tools", Path = _root, Access = RootAccess.Read | RootAccess.Execute }]
        };
        RootPolicy roots = new(options);
        JobManager jobs = CreateJobs();
        ProcessTools tools = new(
            roots,
            new ExecutableResolver(roots, options),
            jobs,
            launcher,
            new AppCloser(new SessionHelperClient(launcher)));
        return (tools, jobs);
    }

    private async Task<JobInfo> FinishWithUnwritableSpool(Func<JobContext, Task<int>> work)
    {
        JobManager jobs = new(new VestigoOptions { MaxConcurrentJobs = 1 }, Path.Combine(_root, Guid.NewGuid().ToString("N")));
        string id = await Start(jobs, (context, _) =>
        {
            ReplaceSpoolWithDirectory(context.OutputPath);
            return work(context);
        });
        JobInfo info = await AwaitJob(jobs, id);
        OperationResult<JobInfo> next = jobs.Start("test", "next", (_, _) => Task.FromResult(0));
        Assert.True(next.Success, next.Error);
        return info;
    }

    private static void ReplaceSpoolWithDirectory(string path)
    {
        File.Delete(path);
        Directory.CreateDirectory(path);
    }

    private static Task JobTask(JobManager jobs, string id)
    {
        FieldInfo jobsField = typeof(JobManager).GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object map = jobsField.GetValue(jobs)!;
        object?[] args = [id, null];
        bool found = (bool)map.GetType().GetMethod("TryGetValue")!.Invoke(map, args)!;
        Assert.True(found);
        return (Task)args[1]!.GetType().GetProperty("Task")!.GetValue(args[1])!;
    }

    private async Task<string> Start(JobManager jobs, Func<JobContext, CancellationToken, Task<int>> work, TimeSpan? executionTimeout = null)
    {
        OperationResult<JobInfo> started = jobs.Start("test", "case", work, executionTimeout);
        Assert.True(started.Success, started.Error);
        return started.Value!.Id;
    }

    private async Task<JobInfo> Finish(Func<JobContext, CancellationToken, Task<int>> work, TimeSpan? executionTimeout = null)
    {
        JobManager jobs = CreateJobs();
        string id = await Start(jobs, work, executionTimeout);
        return await AwaitJob(jobs, id, executionTimeout is null ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(5));
    }

    private static async Task AppendSpoolAsync(string path, string text, CancellationToken cancellationToken)
    {
        await AppendSpoolBytesAsync(path, Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    private static async Task AppendSpoolBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        await stream.WriteAsync(bytes, cancellationToken);
    }

    private static async Task<JobInfo> AwaitJob(JobManager jobs, string id, TimeSpan? timeout = null)
    {
        OperationResult<JobInfo> done = await jobs.WaitAsync(id, timeout ?? TimeSpan.FromSeconds(10), Cancel);
        Assert.True(done.Success, done.Error);
        return done.Value!;
    }

    private static async Task<JobOutputPage> Read(
        JobManager jobs,
        string id,
        long offset = 0,
        int? limit = null,
        string stream = "combined",
        bool fromEnd = false,
        int? startLine = null,
        int? lineCount = null,
        int waitSeconds = 0)
    {
        OperationResult<JobOutputPage> page = await jobs.ReadOutputAsync(
            id,
            offset,
            limit,
            stream,
            fromEnd,
            startLine,
            lineCount,
            waitSeconds,
            Cancel);
        Assert.True(page.Success, page.Error);
        return page.Value!;
    }

    private static void AssertTail(string payload, byte[] raw, JobOutputPage page, string expected)
    {
        Assert.Equal(expected, page.Text);
        Assert.Equal("stdout", page.Stream);
        Assert.DoesNotContain('\uFFFD', page.Text);
        Assert.True(payload.EndsWith(page.Text, StringComparison.Ordinal));
        Assert.Equal(Encoding.UTF8.GetByteCount(page.Text), page.ReturnedBytes);
        AssertLeadByte(raw, page);
    }

    private static void AssertLeadByte(byte[] raw, JobOutputPage page)
    {
        if (page.Text.Length == 0)
        {
            return;
        }

        int start = checked((int)page.StartOffset);
        Assert.InRange(start, 0, raw.Length - 1);
        Assert.NotEqual(0x80, raw[start] & 0xC0);
        Assert.Equal(page.StartOffset + page.ReturnedBytes, page.NextOffset);
    }

    private static void AssertStructuredTools(Type type, string[] names)
    {
        List<string> found = [];
        foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            McpServerToolAttribute? attribute = method.GetCustomAttribute<McpServerToolAttribute>();
            if (attribute is null)
            {
                continue;
            }

            Assert.False(string.IsNullOrEmpty(attribute.Name));
            Assert.True(attribute.UseStructuredContent, attribute.Name);
            found.Add(attribute.Name);
        }

        Assert.Equal(names, found.OrderBy(name => name, StringComparer.Ordinal).ToArray());
    }

    private sealed class ThrowingJobLogger : ILogger<JobManager>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("logger failed");
    }

    private sealed class ScriptedLauncher(Func<JobContext, CancellationToken, Task<int>> run, bool publishLaunch = false) : IProcessLauncher
    {
        public OperationResult<bool> CheckAvailability(LaunchContext context, bool elevated) =>
            OperationResult<bool>.Ok(true);

        public Task<int> RunAsync(LaunchRequest request, JobContext output, CancellationToken cancellationToken)
        {
            if (publishLaunch)
            {
                request.Report?.Publish(new ProcessLaunchReport(
                    4242,
                    1,
                    "winsta0",
                    "default",
                    false,
                    "limited",
                    Context: "service"));
            }

            return run(output, cancellationToken);
        }
    }
}
