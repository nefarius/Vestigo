using System.Text.Json;

using Vestigo.Jobs;

namespace Vestigo.Processes;

/// <summary>PowerShell host selected for one <c>run_powershell</c> call.</summary>
/// <param name="Edition"><c>Core</c> or <c>Desktop</c> once the bootstrap trailer is parsed. Null until then.</param>
/// <param name="Version"><c>$PSVersionTable.PSVersion</c> from the trailer. Null until then.</param>
/// <param name="Executable">Absolute path of <c>pwsh.exe</c> or <c>powershell.exe</c>.</param>
public sealed record PowerShellRuntimeInfo(string? Edition, string? Version, string Executable);

/// <summary>One PowerShell error record captured from the bootstrap, with bounded text.</summary>
public sealed record PowerShellErrorRecord(
    string? FullyQualifiedErrorId,
    string? CategoryInfo,
    string? Message,
    string? ScriptStackTrace);

/// <summary>Result of <c>run_powershell</c>. <see cref="Data" /> is parsed JSON, not a JSON string.</summary>
public sealed record RunPowerShellResult(
    JobInfo Job,
    PowerShellRuntimeInfo Runtime,
    bool HadTerminatingError,
    bool HadNonTerminatingErrors,
    int? NativeExitCode,
    JsonElement? Data,
    string Stdout,
    string Stderr,
    IReadOnlyList<PowerShellErrorRecord> Errors,
    bool Truncated,
    bool TimedOut,
    bool StillRunning,
    bool? CommandSucceeded);

/// <summary>A resolved PowerShell executable.</summary>
/// <param name="Kind"><c>pwsh</c> or <c>windowsPowerShell</c>.</param>
/// <param name="Executable">Absolute path.</param>
public sealed record ResolvedPowerShellRuntime(string Kind, string Executable);

/// <summary>Stdin bootstrap for one invocation. Arguments never contain the script or parameter values.</summary>
public sealed record PowerShellBootstrap(string Sentinel, string StandardInput, IReadOnlyList<string> Arguments);

/// <summary>Stdout and stderr after the matching sentinel block is removed, plus the parsed trailer.</summary>
public sealed record PowerShellMetadata(
    string Stdout,
    string Stderr,
    string? Edition,
    string? Version,
    bool HadTerminatingError,
    bool HadNonTerminatingErrors,
    int? NativeExitCode,
    JsonElement? Data,
    IReadOnlyList<PowerShellErrorRecord> Errors,
    bool TrailerIncomplete);

/// <summary>Looks up pwsh and Windows PowerShell. Tests supply a fake.</summary>
public interface IPowerShellRuntimeProbe
{
    bool Exists(string path);

    string? FindOnPath(string fileName);

    string? ProgramFiles { get; }

    string? ProgramFilesX86 { get; }

    string? SystemRoot { get; }
}

/// <summary>Selects the PowerShell executable for <c>runtime</c>.</summary>
public interface IPowerShellRuntimeResolver
{
    OperationResult<ResolvedPowerShellRuntime> Resolve(string runtime);
}
