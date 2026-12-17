using System.ComponentModel;
using System.Text;

using CliWrap;

using Vestigo.Desktop;
using Vestigo.Jobs;

namespace Vestigo.Processes;

/// <summary>
///     Runs a process under the Vestigo service account through CliWrap with output appended to the job spool.
/// </summary>
internal static class ServiceProcessRunner
{
    public static async Task<int> RunAsync(LaunchRequest request, JobContext output, CancellationToken cancellationToken)
    {
        Command command = Cli.Wrap(request.Executable)
            .WithArguments(request.Arguments, escape: true)
            .WithEnvironmentVariables(builder =>
            {
                foreach ((string name, string value) in request.Environment)
                {
                    builder.Set(name, value);
                }
            })
            .WithValidation(CommandResultValidation.None)
            .WithStandardOutputPipe(new JobOutputPipe(output, isError: false))
            .WithStandardErrorPipe(new JobOutputPipe(output, isError: true));
        if (request.WorkingDirectory is not null)
        {
            command = command.WithWorkingDirectory(request.WorkingDirectory);
        }

        if (request.Desktop is not null || request.StandardInput is not null || request.StandardOutput is not null)
        {
            throw new ProcessLaunchException("invalid_request", "A managed desktop session requires context 'interactive'.");
        }

        if (request.StandardInputText is not null)
        {
            // FromBytes writes the exact UTF-8 payload and closes the pipe. Encoding.UTF8 would prepend a BOM.
            command = command.WithStandardInputPipe(PipeSource.FromBytes(ProcessText.Utf8Bytes(request.StandardInputText)));
        }

        try
        {
            // CliWrap kills the whole process tree when the forceful token is cancelled and throws
            // OperationCanceledException once the process is gone.
            CommandTask<CommandResult> running = command.ExecuteAsync(cancellationToken);
            ProcessTokenIdentity identity = ProcessIdentityReader.ReadCurrentProcess();
            // ServiceProcessRunnerTests does not require the historical "service" label.
            // Keep it only when the token elevation type could not be read.
            string elevationType = identity.ElevationType is "default" or "full" or "limited"
                ? identity.ElevationType
                : "service";
            request.Report?.Publish(new ProcessLaunchReport(
                running.ProcessId,
                SessionId(running.ProcessId),
                WindowsDesktopStation.CurrentWindowStation(),
                null,
                identity.Elevated,
                elevationType,
                Context: "service",
                UserName: identity.UserName,
                UserSid: identity.UserSid,
                IntegrityLevel: identity.IntegrityLevel,
                SessionState: "service"));
            CommandResult result = await running.ConfigureAwait(false);
            return result.ExitCode;
        }
        catch (Win32Exception ex)
        {
            throw new ProcessLaunchException("start_failed", ex.Message);
        }
    }

    private static unsafe int? SessionId(int processId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        uint session;
        return Windows.Win32.PInvoke.ProcessIdToSessionId((uint)processId, &session) ? (int)session : null;
    }

    /// <summary>Decodes UTF-8 chunks and appends them to the job spool, which enforces the output cap.</summary>
    private sealed class JobOutputPipe(JobContext output, bool isError) : PipeTarget
    {
        public override async Task CopyFromAsync(Stream source, CancellationToken cancellationToken = default)
        {
            using StreamReader reader = new(source, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            char[] buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                string text = new(buffer, 0, read);
                if (isError)
                {
                    output.WriteStderr(text);
                }
                else
                {
                    output.WriteStdout(text);
                }
            }
        }
    }
}