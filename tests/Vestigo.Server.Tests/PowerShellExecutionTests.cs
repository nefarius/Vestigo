using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;

using ModelContextProtocol.Server;

using Vestigo.Configuration;
using Vestigo.Jobs;
using Vestigo.Processes;
using Vestigo.Security;

namespace Vestigo.Server.Tests;

public class PowerShellExecutionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vestigo-pwsh-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Auto_PrefersPwshThenFallsBackToWindowsPowerShell()
    {
        FakeProbe programFiles = Probe();
        string pwsh = Pwsh(programFiles);
        programFiles.Files.Add(pwsh);
        programFiles.PathPwsh = Path.Combine(programFiles.ProgramFiles!, "elsewhere", "pwsh.exe");
        ResolvedPowerShellRuntime preferred = Resolve(programFiles, "auto");
        Assert.Equal("pwsh", preferred.Kind);
        Assert.Equal(pwsh, preferred.Executable);

        FakeProbe x86 = Probe();
        string x86Pwsh = PwshX86(x86);
        x86.Files.Add(x86Pwsh);
        x86.Files.Add(WindowsPowerShell(x86));
        ResolvedPowerShellRuntime x86Preferred = Resolve(x86, "auto");
        Assert.Equal(x86Pwsh, x86Preferred.Executable);

        FakeProbe path = Probe();
        path.PathPwsh = Path.Combine(path.ProgramFiles!, "portable", "pwsh.exe");
        ResolvedPowerShellRuntime fromPath = Resolve(path, "auto");
        Assert.Equal("pwsh", fromPath.Kind);
        Assert.Equal(path.PathPwsh, fromPath.Executable);

        FakeProbe windows = Probe();
        string powershell = WindowsPowerShell(windows);
        windows.Files.Add(powershell);
        ResolvedPowerShellRuntime fallback = Resolve(windows, "auto");
        Assert.Equal("windowsPowerShell", fallback.Kind);
        Assert.Equal(powershell, fallback.Executable);

        OperationResult<ResolvedPowerShellRuntime> missing = new PowerShellRuntimeResolver(Probe()).Resolve("auto");
        Assert.False(missing.Success);
        Assert.Equal("powershell_not_found", missing.ErrorCode);
    }

    [Fact]
    public void ExplicitRuntime_MissingHost_IsPowershellNotFound()
    {
        FakeProbe probe = Probe();
        probe.Files.Add(WindowsPowerShell(probe));
        OperationResult<ResolvedPowerShellRuntime> pwsh = new PowerShellRuntimeResolver(probe).Resolve("pwsh");
        Assert.Equal("powershell_not_found", pwsh.ErrorCode);

        FakeProbe core = Probe();
        core.Files.Add(Pwsh(core));
        OperationResult<ResolvedPowerShellRuntime> windows = new PowerShellRuntimeResolver(core).Resolve("windowsPowerShell");
        Assert.Equal("powershell_not_found", windows.ErrorCode);

        OperationResult<ResolvedPowerShellRuntime> invalid = new PowerShellRuntimeResolver(probe).Resolve("powershell");
        Assert.Equal("invalid_request", invalid.ErrorCode);
        Assert.Contains("windowsPowerShell", invalid.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunPowerShell_RejectsMutuallyExclusiveEmptyAndOversizedScripts()
    {
        (ProcessTools tools, JobManager jobs, RecordingLauncher launcher) = Create(Fixed());

        OperationResult<RunPowerShellResult> both = await tools.RunPowerShell(
            script: "Write-Output 1",
            scriptPath: "tools:run.ps1",
            cancellationToken: Cancel);
        Assert.Equal("invalid_request", both.ErrorCode);
        Assert.Contains("mutually exclusive", both.Error, StringComparison.Ordinal);

        OperationResult<RunPowerShellResult> neither = await tools.RunPowerShell(cancellationToken: Cancel);
        Assert.Equal("invalid_request", neither.ErrorCode);

        OperationResult<RunPowerShellResult> empty = await tools.RunPowerShell(script: "  \n", cancellationToken: Cancel);
        Assert.Equal("invalid_request", empty.ErrorCode);
        Assert.Contains("empty", empty.Error, StringComparison.Ordinal);

        OperationResult<RunPowerShellResult> huge = await tools.RunPowerShell(
            script: new string('Q', PowerShellLaunchPlanner.MaxScriptBytes + 1),
            cancellationToken: Cancel);
        Assert.Equal("invalid_request", huge.ErrorCode);
        Assert.Contains("512 KiB", huge.Error, StringComparison.Ordinal);

        Assert.Empty(launcher.Requests);
        Assert.Empty(jobs.List());
    }

    [Fact]
    public async Task RunPowerShell_RejectsInvalidRuntimeOutputModeAndErrorAction()
    {
        (ProcessTools tools, _, RecordingLauncher launcher) = Create(new PowerShellRuntimeResolver(Probe()));

        Assert.Equal("invalid_request", (await tools.RunPowerShell(script: "1", runtime: "cmd", cancellationToken: Cancel)).ErrorCode);
        Assert.Equal("invalid_request", (await tools.RunPowerShell(script: "1", outputMode: "xml", cancellationToken: Cancel)).ErrorCode);
        Assert.Equal("invalid_request", (await tools.RunPowerShell(script: "1", errorAction: "ignore", cancellationToken: Cancel)).ErrorCode);
        Assert.Empty(launcher.Requests);
    }

    [Fact]
    public async Task RunPowerShell_RejectsNestedEmptyParameterNamesBeforeLaunch()
    {
        (ProcessTools tools, JobManager jobs, RecordingLauncher launcher) = Create(Fixed());
        JsonElement options;
        using (JsonDocument document = JsonDocument.Parse("{\"\":\"default\"}"))
        {
            options = document.RootElement.Clone();
        }

        OperationResult<RunPowerShellResult> result = await tools.RunPowerShell(
            script: "Write-Output 1",
            parameters: new Dictionary<string, JsonElement> { ["Options"] = options },
            cancellationToken: Cancel);

        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Contains("parameter names", result.Error, StringComparison.Ordinal);
        Assert.Empty(launcher.Requests);
        Assert.Empty(jobs.List());
    }

    [Fact]
    public async Task RunPowerShell_RejectsCaseCollidingAndOverDepthParametersBeforeLaunch()
    {
        (ProcessTools tools, JobManager jobs, RecordingLauncher launcher) = Create(Fixed());

        OperationResult<RunPowerShellResult> topCollision = await tools.RunPowerShell(
            script: "Write-Output 1",
            parameters: new Dictionary<string, JsonElement>
            {
                ["Target"] = JsonSerializer.SerializeToElement("a"),
                ["target"] = JsonSerializer.SerializeToElement("b")
            },
            cancellationToken: Cancel);
        Assert.Equal("invalid_request", topCollision.ErrorCode);
        Assert.Contains("case", topCollision.Error, StringComparison.OrdinalIgnoreCase);

        JsonElement nestedCollisionElement;
        using (JsonDocument document = JsonDocument.Parse("{\"Inner\":{\"Mode\":1,\"mode\":2}}"))
        {
            nestedCollisionElement = document.RootElement.Clone();
        }

        OperationResult<RunPowerShellResult> nestedCollision = await tools.RunPowerShell(
            script: "Write-Output 1",
            parameters: new Dictionary<string, JsonElement> { ["Options"] = nestedCollisionElement },
            cancellationToken: Cancel);
        Assert.Equal("invalid_request", nestedCollision.ErrorCode);
        Assert.Contains("case", nestedCollision.Error, StringComparison.OrdinalIgnoreCase);

        // 32 nested arrays around a scalar reaches depth 33 (> MaxParameterDepth = 32).
        string tooDeepJson = new string('[', 32) + "1" + new string(']', 32);
        JsonElement tooDeepElement;
        using (JsonDocument document = JsonDocument.Parse(tooDeepJson))
        {
            tooDeepElement = document.RootElement.Clone();
        }

        OperationResult<RunPowerShellResult> tooDeep = await tools.RunPowerShell(
            script: "Write-Output 1",
            parameters: new Dictionary<string, JsonElement> { ["Nested"] = tooDeepElement },
            cancellationToken: Cancel);
        Assert.Equal("invalid_request", tooDeep.ErrorCode);
        Assert.Contains("depth", tooDeep.Error, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(launcher.Requests);
        Assert.Empty(jobs.List());

        // 31 nested arrays around a scalar reaches depth 32 (== MaxParameterDepth) and is accepted.
        string boundaryJson = new string('[', 31) + "1" + new string(']', 31);
        JsonElement boundaryElement;
        using (JsonDocument document = JsonDocument.Parse(boundaryJson))
        {
            boundaryElement = document.RootElement.Clone();
        }

        OperationResult<RunPowerShellResult> accepted = await tools.RunPowerShell(
            script: "Write-Output 1",
            parameters: new Dictionary<string, JsonElement> { ["Nested"] = boundaryElement },
            wait: 1,
            cancellationToken: Cancel);
        Assert.True(accepted.Success, accepted.Error);
        LaunchRequest request = Assert.Single(launcher.Requests);
        string stdin = request.StandardInputText!;
        Assert.Contains("ConvertFrom-Json", stdin, StringComparison.Ordinal);
        Assert.Contains("-ErrorAction Stop", stdin, StringComparison.Ordinal);
        Assert.Contains("throw 'Parameters exceed the maximum nesting depth of 32.'", stdin, StringComparison.Ordinal);
        Assert.True(
            stdin.IndexOf("try {", StringComparison.Ordinal) < stdin.IndexOf("ConvertFrom-Json", StringComparison.Ordinal),
            "Parameter decoding must run inside the fail-closed try block before invoking the script.");
    }

    [Fact]
    public async Task RunPowerShell_SelectorConflict_IsReportedBeforeSessionTargetingGate()
    {
        (ProcessTools tools, JobManager jobs, RecordingLauncher launcher) = Create(Fixed(), allowSessionTargeting: false);

        OperationResult<RunPowerShellResult> conflict = await tools.RunPowerShell(
            script: "Write-Output 1",
            context: "interactive",
            sessionId: 2,
            desktopSessionId: "0123456789ab",
            cancellationToken: Cancel);

        Assert.Equal("invalid_request", conflict.ErrorCode);
        Assert.Contains("desktopSessionId", conflict.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowSessionTargeting", conflict.Error, StringComparison.Ordinal);
        Assert.Empty(launcher.Requests);
        Assert.Empty(jobs.List());

        OperationResult<RunPowerShellResult> gate = await tools.RunPowerShell(
            script: "Write-Output 1",
            context: "interactive",
            sessionId: 2,
            cancellationToken: Cancel);
        Assert.Equal("session_targeting_disabled", gate.ErrorCode);
        Assert.Empty(jobs.List());
    }

    [Fact]
    public async Task Bootstrap_PreservesScriptAndKeepsParametersOffTheCommandLine()
    {
        string script = "line1\n$msg = \"say 'hi'\"\nWrite-Output 'café ☃'\n";
        string secret = "super-secret-value";
        Dictionary<string, JsonElement> parameters = new()
        {
            ["Token"] = JsonSerializer.SerializeToElement(secret),
            ["Count"] = JsonSerializer.SerializeToElement(3)
        };
        ListLogger log = new();
        (ProcessTools tools, _, RecordingLauncher launcher) = Create(Fixed("/opt/pwsh/pwsh"), logger: log);

        OperationResult<RunPowerShellResult> result = await tools.RunPowerShell(
            script: script,
            parameters: parameters,
            errorAction: "stop",
            jsonDepth: 99,
            wait: 2,
            cancellationToken: Cancel);

        Assert.True(result.Success, result.Error);
        LaunchRequest request = Assert.Single(launcher.Requests);
        Assert.Equal("/opt/pwsh/pwsh", request.Executable);
        Assert.Equal(PowerShellLaunchPlanner.Arguments, request.Arguments);
        string joined = string.Join(" ", request.Arguments);
        Assert.DoesNotContain(script, joined, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, joined, StringComparison.Ordinal);
        Assert.DoesNotContain("$msg", joined, StringComparison.Ordinal);
        string stdin = request.StandardInputText!;
        Assert.Contains(
            "[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [System.Text.UTF8Encoding]::new($false)",
            stdin,
            StringComparison.Ordinal);
        Assert.Contains("$ErrorActionPreference = 'Stop'", stdin, StringComparison.Ordinal);
        Assert.Contains("$VestigoJsonDepth = 16", stdin, StringComparison.Ordinal);
        Assert.Equal(script, Decode(stdin, "VestigoScriptBody"));
        Assert.Equal(string.Empty, Decode(stdin, "VestigoScriptFile"));
        using JsonDocument parsed = JsonDocument.Parse(Decode(stdin, "VestigoParamJson"));
        Assert.Equal(secret, parsed.RootElement.GetProperty("Token").GetString());
        Assert.Equal(3, parsed.RootElement.GetProperty("Count").GetInt32());
        string logged = log.Text.ToString();
        Assert.DoesNotContain(secret, logged, StringComparison.Ordinal);
        Assert.DoesNotContain("$msg", logged, StringComparison.Ordinal);
        Assert.Contains("runtime pwsh", logged, StringComparison.Ordinal);
        Assert.Equal("powershell", result.Value!.Job.Kind);
    }

    [Fact]
    public async Task Bootstrap_SendsLargeScriptOnStdin()
    {
        string script = new string('Q', 40 * 1024);
        (ProcessTools tools, _, RecordingLauncher launcher) = Create(Fixed("/opt/pwsh/pwsh"));

        OperationResult<RunPowerShellResult> result = await tools.RunPowerShell(script: script, wait: 2, cancellationToken: Cancel);

        Assert.True(result.Success, result.Error);
        LaunchRequest request = Assert.Single(launcher.Requests);
        Assert.True(request.StandardInputText!.Length > 32 * 1024);
        Assert.True(string.Join(" ", request.Arguments).Length < 200);
        Assert.Equal(script, Decode(request.StandardInputText, "VestigoScriptBody"));
        Assert.DoesNotContain(script[..64], string.Join(" ", request.Arguments), StringComparison.Ordinal);
    }

    [Fact]
    public void Bootstrap_BlankLineFollowsEveryTopLevelMultilineBlock()
    {
        foreach (string mode in new[] { PowerShellLaunchPlanner.OutputText, PowerShellLaunchPlanner.OutputJson })
        {
            PowerShellBootstrap bootstrap = PowerShellLaunchPlanner.Create("Write-Output 1", null, """{"Name":"a"}""", mode, 4, "continue");
            Assert.Equal(5, CountSubmittedTopLevelBlocks(bootstrap.StandardInput));
            Assert.Contains("ConvertFrom-VestigoJsonElement", bootstrap.StandardInput, StringComparison.Ordinal);
            Assert.Contains("[System.Text.Json.JsonDocument]::Parse", bootstrap.StandardInput, StringComparison.Ordinal);
            Assert.Contains("TryGetUInt64", bootstrap.StandardInput, StringComparison.Ordinal);
            Assert.Contains("[System.Numerics.BigInteger]::Parse", bootstrap.StandardInput, StringComparison.Ordinal);
            if (mode == PowerShellLaunchPlanner.OutputJson)
            {
                Assert.Contains("$vestigoDepth = $VestigoJsonDepth + 3", bootstrap.StandardInput, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Bootstrap_EmitsErrorListToArray()
    {
        PowerShellBootstrap bootstrap = PowerShellLaunchPlanner.Create("1", null, null, "text", 4, "continue");
        Assert.Contains("errors = $vestigoErrors.ToArray()", bootstrap.StandardInput, StringComparison.Ordinal);
        Assert.DoesNotContain("@($vestigoErrors)", bootstrap.StandardInput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bootstrap_ResolvesScriptPathWithExecuteAndNotOnTheCommandLine()
    {
        string file = Path.Combine(_root, "nested run.ps1");
        File.WriteAllText(file, "Write-Output 1");
        (ProcessTools tools, _, RecordingLauncher launcher) = Create(Fixed("/opt/pwsh/pwsh"));

        OperationResult<RunPowerShellResult> result = await tools.RunPowerShell(
            scriptPath: "tools:nested run.ps1",
            wait: 2,
            cancellationToken: Cancel);

        Assert.True(result.Success, result.Error);
        LaunchRequest request = Assert.Single(launcher.Requests);
        Assert.Equal(file, Decode(request.StandardInputText!, "VestigoScriptFile"));
        Assert.DoesNotContain("nested run.ps1", string.Join(" ", request.Arguments), StringComparison.Ordinal);
        Assert.Contains("& $vestigoPath @VestigoParams", request.StandardInputText, StringComparison.Ordinal);

        string outsidePath = Path.Combine(Path.GetTempPath(), "vestigo-pwsh-outside-" + Guid.NewGuid().ToString("N") + ".ps1");
        OperationResult<RunPowerShellResult> outside = await tools.RunPowerShell(
            scriptPath: outsidePath,
            cancellationToken: Cancel);
        Assert.False(outside.Success);
        Assert.Single(launcher.Requests);
    }

    [Fact]
    public void Parser_TextMode_StripsOnlyTheMatchingTrailer()
    {
        string sentinel = "VESTIGO_PS_META_" + new string('1', 32);
        string json = """{"version":"7.4.6","edition":"Core","hadTerminatingError":false,"hadNonTerminatingErrors":false,"nativeExitCode":null,"errors":[],"data":null}""";
        string stdout = "hello café\n";
        string stderr = "warn\n" + Trailer(sentinel, json);

        PowerShellMetadata parsed = PowerShellResultParser.Parse(stdout, stderr, sentinel);

        Assert.Equal(stdout, parsed.Stdout);
        Assert.Equal("warn\n", parsed.Stderr);
        Assert.Equal("Core", parsed.Edition);
        Assert.Equal("7.4.6", parsed.Version);
        Assert.False(parsed.HadTerminatingError);
        Assert.Null(parsed.Data);
        Assert.False(parsed.TrailerIncomplete);
    }

    [Fact]
    public void Parser_JsonMode_ReturnsParsedElementNotAString()
    {
        string sentinel = "VESTIGO_PS_META_" + new string('2', 32);
        string json = """{"version":"7.4.6","edition":"Core","hadTerminatingError":false,"hadNonTerminatingErrors":false,"nativeExitCode":0,"errors":[],"data":{"name":"ok","n":2}}""";
        PowerShellMetadata parsed = PowerShellResultParser.Parse("host-line\n", Trailer(sentinel, json), sentinel);

        Assert.Equal("host-line\n", parsed.Stdout);
        Assert.Equal(string.Empty, parsed.Stderr.Trim());
        Assert.Equal(JsonValueKind.Object, parsed.Data!.Value.ValueKind);
        Assert.Equal("ok", parsed.Data.Value.GetProperty("name").GetString());
        Assert.Equal(2, parsed.Data.Value.GetProperty("n").GetInt32());
        Assert.False(parsed.Data.Value.GetRawText().StartsWith('"'));
        Assert.Equal(0, parsed.NativeExitCode);
    }

    [Fact]
    public void Parser_CapturesTerminatingAndNonTerminatingErrorsAndNativeExitCode()
    {
        string sentinel = "VESTIGO_PS_META_" + new string('3', 32);
        string json = """
            {"version":"5.1.19041.1320","edition":"Desktop","hadTerminatingError":true,"hadNonTerminatingErrors":true,"nativeExitCode":3,"errors":[{"fullyQualifiedErrorId":"CommandNotFoundException","categoryInfo":"ObjectNotFound","message":"missing","scriptStackTrace":"at line 1"},{"fullyQualifiedErrorId":"NativeCommandError","categoryInfo":"NotSpecified","message":"boom","scriptStackTrace":null}],"data":null}
            """;
        PowerShellMetadata parsed = PowerShellResultParser.Parse(string.Empty, Trailer(sentinel, json.Trim()), sentinel);

        Assert.True(parsed.HadTerminatingError);
        Assert.True(parsed.HadNonTerminatingErrors);
        Assert.Equal(3, parsed.NativeExitCode);
        Assert.Equal("Desktop", parsed.Edition);
        Assert.Equal(2, parsed.Errors.Count);
        Assert.Equal("CommandNotFoundException", parsed.Errors[0].FullyQualifiedErrorId);
        Assert.Equal("ObjectNotFound", parsed.Errors[0].CategoryInfo);
        Assert.Equal("missing", parsed.Errors[0].Message);
        Assert.Equal("at line 1", parsed.Errors[0].ScriptStackTrace);
        Assert.Equal("boom", parsed.Errors[1].Message);
        Assert.Null(parsed.Data);
    }

    [Fact]
    public void Parser_IgnoresSpoofedSentinelInUserOutput()
    {
        string sentinel = "VESTIGO_PS_META_" + new string('4', 32);
        string fake = "VESTIGO_PS_META_" + new string('a', 32);
        string stdout = "before " + Trailer(fake, """{"data":{"spoof":true},"hadTerminatingError":true}""") + "after";
        string stderr = "real\n" + Trailer(sentinel, """{"version":"7.4.6","edition":"Core","hadTerminatingError":false,"hadNonTerminatingErrors":false,"nativeExitCode":null,"errors":[],"data":{"name":"ok"}}""");

        PowerShellMetadata parsed = PowerShellResultParser.Parse(stdout, stderr, sentinel);

        Assert.Equal(stdout, parsed.Stdout);
        Assert.Contains("spoof", parsed.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, parsed.Stderr, StringComparison.Ordinal);
        Assert.Equal("ok", parsed.Data!.Value.GetProperty("name").GetString());
        Assert.False(parsed.HadTerminatingError);
    }

    [Fact]
    public void Parser_MalformedTrailer_DegradesWithoutThrowing()
    {
        string sentinel = "VESTIGO_PS_META_" + new string('5', 32);
        string truncated = "kept\n" + sentinel + "_BEGIN\n{\"version\":";
        PowerShellMetadata incomplete = PowerShellResultParser.Parse("stdout", truncated, sentinel);
        Assert.True(incomplete.TrailerIncomplete);
        Assert.Equal("stdout", incomplete.Stdout);
        Assert.Equal(truncated, incomplete.Stderr);
        Assert.Null(incomplete.Data);
        Assert.Empty(incomplete.Errors);

        string broken = "kept\n" + Trailer(sentinel, "{");
        PowerShellMetadata malformed = PowerShellResultParser.Parse("safe", broken, sentinel);
        Assert.True(malformed.TrailerIncomplete);
        Assert.Equal("safe", malformed.Stdout);
        Assert.Equal("kept\n", malformed.Stderr);
        Assert.Null(malformed.Data);
    }

    [Fact]
    public async Task RunPowerShell_TextAndJsonResults_ParseTheTrailer()
    {
        string textScript = "text-script-marker";
        (ProcessTools textTools, _, RecordingLauncher textLauncher) = Create(Fixed("/opt/pwsh/pwsh"));
        textLauncher.OnRun = (request, output) =>
        {
            string sentinel = Sentinel(request.StandardInputText!);
            output.WriteStdout("formatted\n");
            output.WriteStderr("noise\n" + Trailer(sentinel, """{"version":"7.4.6","edition":"Core","hadTerminatingError":false,"hadNonTerminatingErrors":false,"nativeExitCode":null,"errors":[],"data":null}"""));
        };

        OperationResult<RunPowerShellResult> text = await textTools.RunPowerShell(script: textScript, outputMode: "text", wait: 5, cancellationToken: Cancel);
        Assert.True(text.Success, text.Error);
        Assert.Equal("formatted\n", text.Value!.Stdout);
        Assert.Equal("noise\n", text.Value.Stderr);
        Assert.Null(text.Value.Data);
        Assert.Equal("Core", text.Value.Runtime.Edition);
        Assert.Equal("7.4.6", text.Value.Runtime.Version);
        Assert.Equal("/opt/pwsh/pwsh", text.Value.Runtime.Executable);
        Assert.False(text.Value.StillRunning);
        Assert.True(text.Value.CommandSucceeded);

        (ProcessTools jsonTools, _, RecordingLauncher jsonLauncher) = Create(Fixed("/opt/pwsh/pwsh"));
        jsonLauncher.OnRun = (request, output) =>
        {
            string sentinel = Sentinel(request.StandardInputText!);
            string fake = "VESTIGO_PS_META_" + new string('b', 32);
            output.WriteStdout("host\n" + Trailer(fake, """{"data":{"spoof":true}}"""));
            output.WriteStderr(Trailer(sentinel, """{"version":"7.5.0","edition":"Core","hadTerminatingError":true,"hadNonTerminatingErrors":true,"nativeExitCode":9,"errors":[{"fullyQualifiedErrorId":"X","categoryInfo":"Y","message":"Z","scriptStackTrace":"S"}],"data":{"name":"ok"}}"""));
        };
        jsonLauncher.ExitCode = 1;

        OperationResult<RunPowerShellResult> json = await jsonTools.RunPowerShell(script: "json-script", outputMode: "json", wait: 5, cancellationToken: Cancel);
        Assert.True(json.Success, json.Error);
        Assert.Contains("spoof", json.Value!.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("VESTIGO_PS_META_", json.Value.Stderr, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Object, json.Value.Data!.Value.ValueKind);
        Assert.Equal("ok", json.Value.Data.Value.GetProperty("name").GetString());
        Assert.True(json.Value.HadTerminatingError);
        Assert.True(json.Value.HadNonTerminatingErrors);
        Assert.Equal(9, json.Value.NativeExitCode);
        Assert.Equal("Z", Assert.Single(json.Value.Errors).Message);
        Assert.False(json.Value.CommandSucceeded);
        Assert.False(json.Value.TimedOut);
    }

    [Fact]
    public async Task RunPowerShell_MalformedTrailerFromTheProcess_DoesNotFailTheCall()
    {
        (ProcessTools tools, _, RecordingLauncher launcher) = Create(Fixed("/opt/pwsh/pwsh"));
        launcher.OnRun = (request, output) =>
        {
            string sentinel = Sentinel(request.StandardInputText!);
            output.WriteStdout("kept");
            output.WriteStderr(sentinel + "_BEGIN\n{\"version\":");
        };

        OperationResult<RunPowerShellResult> result = await tools.RunPowerShell(script: "1", wait: 5, cancellationToken: Cancel);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Value!.Truncated);
        Assert.Equal("kept", result.Value.Stdout);
        Assert.Null(result.Value.Data);
        Assert.Empty(result.Value.Errors);
    }

    [Fact]
    public async Task RunPowerShell_WaitZero_ReturnsWhileStillRunning()
    {
        (ProcessTools tools, JobManager jobs, RecordingLauncher launcher) = Create(Fixed("/opt/pwsh/pwsh"));
        launcher.Hold = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            OperationResult<RunPowerShellResult> result = await tools.RunPowerShell(script: "Start-Sleep 30", wait: 0, cancellationToken: Cancel);

            Assert.True(result.Success, result.Error);
            Assert.True(result.Value!.StillRunning);
            Assert.False(result.Value.TimedOut);
            Assert.Null(result.Value.CommandSucceeded);
            Assert.Null(result.Value.Data);
            Assert.Equal(string.Empty, result.Value.Stdout);
            Assert.Equal(JobState.Running, result.Value.Job.State);
            Assert.Equal("powershell", result.Value.Job.Kind);
            Assert.NotNull(jobs.Get(result.Value.Job.Id).Value!.Launch);
        }
        finally
        {
            launcher.Hold.TrySetResult(0);
        }
    }

    [Fact]
    public async Task RunPowerShell_TimeoutAndNonZeroExit_SetCommandSucceededFalse()
    {
        (ProcessTools timeoutTools, _, RecordingLauncher timeoutLauncher) = Create(Fixed("/opt/pwsh/pwsh"));
        timeoutLauncher.Hold = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationResult<RunPowerShellResult> timed = await timeoutTools.RunPowerShell(
            script: "Start-Sleep 100",
            timeoutSeconds: 1,
            wait: 5,
            cancellationToken: Cancel);
        Assert.True(timed.Success, timed.Error);
        Assert.False(timed.Value!.CommandSucceeded);
        Assert.True(timed.Value.TimedOut);
        Assert.False(timed.Value.StillRunning);
        Assert.Equal("timed_out", timed.Value.Job.FailureKind);
        Assert.Equal("execution_timed_out", timed.Value.Job.ErrorCode);

        (ProcessTools exitTools, _, RecordingLauncher exitLauncher) = Create(Fixed("/opt/pwsh/pwsh"));
        exitLauncher.ExitCode = 4;
        exitLauncher.OnRun = (request, output) =>
        {
            string sentinel = Sentinel(request.StandardInputText!);
            output.WriteStderr(Trailer(sentinel, """{"version":"7.4.6","edition":"Core","hadTerminatingError":false,"hadNonTerminatingErrors":false,"nativeExitCode":4,"errors":[],"data":null}"""));
        };
        OperationResult<RunPowerShellResult> failed = await exitTools.RunPowerShell(script: "exit 4", wait: 5, cancellationToken: Cancel);
        Assert.True(failed.Success, failed.Error);
        Assert.False(failed.Value!.CommandSucceeded);
        Assert.False(failed.Value.TimedOut);
        Assert.False(failed.Value.StillRunning);
        Assert.Equal(4, failed.Value.Job.ExitCode);
        Assert.Equal(4, failed.Value.NativeExitCode);
    }

    [Fact]
    public async Task RunPowerShell_SmallReadPage_ReadsFullStdoutOrMarksTruncated()
    {
        const int pageBytes = 64;
        string payload = new string('A', 4096 * pageBytes) + "TAIL";
        (ProcessTools tools, _, RecordingLauncher launcher) = Create(Fixed("/opt/pwsh/pwsh"), maxJobReadBytes: pageBytes);
        launcher.OnRun = (request, output) =>
        {
            output.WriteStdout(payload);
            string sentinel = Sentinel(request.StandardInputText!);
            output.WriteStderr(Trailer(sentinel, """{"version":"7.4.6","edition":"Core","hadTerminatingError":false,"hadNonTerminatingErrors":false,"nativeExitCode":null,"errors":[],"data":null}"""));
        };

        OperationResult<RunPowerShellResult> result = await tools.RunPowerShell(script: "Write-Output 1", wait: 5, cancellationToken: Cancel);

        Assert.True(result.Success, result.Error);
        RunPowerShellResult value = result.Value!;
        Assert.True(
            value.Stdout == payload || value.Truncated,
            $"Read {value.Stdout.Length} of {payload.Length} characters with Truncated={value.Truncated}.");
    }

    [Fact]
    public void RunPowerShell_UseStructuredContent()
    {
        MethodInfo method = typeof(ProcessTools).GetMethod(nameof(ProcessTools.RunPowerShell))!;
        McpServerToolAttribute attribute = method.GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.Equal("run_powershell", attribute.Name);
        Assert.True(attribute.UseStructuredContent);
    }

    [Fact]
    public async Task ServiceRunner_FeedsUtf8StdinWithoutDeadlock()
    {
        (string? executable, string[] arguments) = StdinEcho();
        if (executable is null)
        {
            Assert.Skip("Neither /bin/cat nor Windows PowerShell (powershell.exe) is available to echo stdin.");
        }

        string payload = string.Concat(Enumerable.Repeat("café\n", 8 * 1024));
        Assert.True(Encoding.UTF8.GetByteCount(payload) > 32 * 1024);
        string outputPath = Path.Combine(_root, "stdin.log");
        File.WriteAllBytes(outputPath, []);
        JobContext output = new("stdin", outputPath, 1024 * 1024);
        LaunchRequest request = new(
            executable,
            arguments,
            null,
            new Dictionary<string, string>(),
            LaunchContext.Service,
            false,
            StandardInputText: payload);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, Cancel);

        int exit = await new ProcessLauncher().RunAsync(request, output, linked.Token);

        Assert.Equal(0, exit);
        string echoed = File.ReadAllText(output.StdoutPath);
        Assert.False(echoed.StartsWith('\uFEFF'));
        Assert.Contains("café", echoed, StringComparison.Ordinal);
        Assert.True(echoed.Length >= payload.Length - 4);
    }

    private (ProcessTools Tools, JobManager Jobs, RecordingLauncher Launcher) Create(
        IPowerShellRuntimeResolver runtimes,
        bool allowSessionTargeting = false,
        ILogger<ProcessTools>? logger = null,
        int? maxJobReadBytes = null)
    {
        VestigoOptions options = new()
        {
            Roots = [new RootDefinition { Name = "tools", Path = _root, Access = RootAccess.Read | RootAccess.Execute }],
            Processes = new ProcessesOptions { AllowPathLookup = true, AllowSessionTargeting = allowSessionTargeting }
        };
        if (maxJobReadBytes is int readBytes)
        {
            options.MaxJobReadBytes = readBytes;
        }
        RootPolicy roots = new(options);
        JobManager jobs = new(options, Path.Combine(_root, "jobs", Guid.NewGuid().ToString("N")));
        RecordingLauncher launcher = new();
        ProcessTools tools = new(
            roots,
            new ExecutableResolver(roots, options),
            jobs,
            launcher,
            new AppCloser(new SessionHelperClient(launcher)),
            options: options,
            powerShellRuntimes: runtimes,
            logger: logger);
        return (tools, jobs, launcher);
    }

    private static FixedResolver Fixed(string path = "/opt/pwsh/pwsh") => new(path);

    private static ResolvedPowerShellRuntime Resolve(FakeProbe probe, string runtime)
    {
        OperationResult<ResolvedPowerShellRuntime> result = new PowerShellRuntimeResolver(probe).Resolve(runtime);
        Assert.True(result.Success, result.Error);
        return result.Value!;
    }

    private static FakeProbe Probe() => new()
    {
        ProgramFiles = OperatingSystem.IsWindows() ? @"C:\Program Files" : "/opt/Program Files",
        ProgramFilesX86 = OperatingSystem.IsWindows() ? @"C:\Program Files (x86)" : "/opt/Program Files (x86)",
        SystemRoot = OperatingSystem.IsWindows() ? @"C:\Windows" : "/opt/Windows"
    };

    private static string Pwsh(FakeProbe probe) => Path.Combine(probe.ProgramFiles!, "PowerShell", "7", "pwsh.exe");

    private static string PwshX86(FakeProbe probe) => Path.Combine(probe.ProgramFilesX86!, "PowerShell", "7", "pwsh.exe");

    private static string WindowsPowerShell(FakeProbe probe) =>
        Path.Combine(probe.SystemRoot!, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    private static string Decode(string stdin, string variable)
    {
        Match match = Regex.Match(stdin, @"\$" + variable + @" = '([^']*)'");
        Assert.True(match.Success, variable);
        string encoded = match.Groups[1].Value;
        return encoded.Length == 0 ? string.Empty : Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
    }

    private static int CountSubmittedTopLevelBlocks(string stdin)
    {
        string[] lines = stdin.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int depth = 0;
        int statementStart = -1;
        int blocks = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (depth == 0 && line.Length == 0)
            {
                statementStart = -1;
                continue;
            }

            if (depth == 0)
            {
                statementStart = i;
            }

            depth = BraceDepth(line, depth);
            Assert.True(depth >= 0, $"Brace depth went negative on: {line}");
            if (depth == 0 && statementStart >= 0 && i > statementStart)
            {
                Assert.True(
                    i + 1 < lines.Length && lines[i + 1].Length == 0,
                    $"Expected a blank line after the top-level block ending with '{line}'.");
                blocks++;
                statementStart = -1;
            }
            else if (depth == 0)
            {
                statementStart = -1;
            }
        }

        Assert.Equal(0, depth);
        return blocks;
    }

    private static int BraceDepth(string line, int depth)
    {
        bool single = false;
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (single)
            {
                if (c == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
                    {
                        i++;
                        continue;
                    }

                    single = false;
                }

                continue;
            }

            if (quoted)
            {
                if (c == '`')
                {
                    i++;
                    continue;
                }

                if (c == '"')
                {
                    quoted = false;
                }

                continue;
            }

            if (c == '\'')
            {
                single = true;
                continue;
            }

            if (c == '"')
            {
                quoted = true;
                continue;
            }

            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
            }
        }

        return depth;
    }

    private static string Sentinel(string stdin)
    {
        Match match = Regex.Match(stdin, @"VESTIGO_PS_META_[0-9a-f]{32}");
        Assert.True(match.Success);
        return match.Value;
    }

    private static string Trailer(string sentinel, string json) =>
        "\n" + sentinel + "_BEGIN\n" + json + "\n" + sentinel + "_END\n";

    private static (string? Executable, string[] Arguments) StdinEcho()
    {
        if (File.Exists("/bin/cat"))
        {
            return ("/bin/cat", []);
        }

        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(powershell))
        {
            return (powershell,
            [
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "[Console]::InputEncoding = New-Object System.Text.UTF8Encoding $false; [Console]::OutputEncoding = [Console]::InputEncoding; [Console]::Out.Write([Console]::In.ReadToEnd())"
            ]);
        }

        return (null, []);
    }

    private sealed class FixedResolver(string path) : IPowerShellRuntimeResolver
    {
        public OperationResult<ResolvedPowerShellRuntime> Resolve(string runtime) =>
            OperationResult<ResolvedPowerShellRuntime>.Ok(new ResolvedPowerShellRuntime("pwsh", path));
    }

    private sealed class FakeProbe : IPowerShellRuntimeProbe
    {
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? PathPwsh { get; set; }

        public string? ProgramFiles { get; set; }

        public string? ProgramFilesX86 { get; set; }

        public string? SystemRoot { get; set; }

        public bool Exists(string path) => Files.Contains(path);

        public string? FindOnPath(string fileName) =>
            fileName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) ? PathPwsh : null;
    }

    private sealed class RecordingLauncher : IProcessLauncher
    {
        public List<LaunchRequest> Requests { get; } = [];

        public ProcessLaunchReport Report { get; set; } = new(2_147_483_646, 0, null, null, false, "service", Context: "service");

        public TaskCompletionSource<int>? Hold { get; set; }

        public int ExitCode { get; set; }

        public Action<LaunchRequest, JobContext>? OnRun { get; set; }

        public OperationResult<bool> CheckAvailability(LaunchContext context, bool elevated) =>
            OperationResult<bool>.Ok(true);

        public OperationResult<bool> CheckAvailability(LaunchContext context, bool elevated, int? targetSessionId) =>
            OperationResult<bool>.Ok(true);

        public async Task<int> RunAsync(LaunchRequest request, JobContext output, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            request.Report?.Publish(Report);
            OnRun?.Invoke(request, output);
            if (Hold is not null)
            {
                return await Hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return ExitCode;
        }
    }

    private sealed class ListLogger : ILogger<ProcessTools>
    {
        public StringBuilder Text { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Text.AppendLine(formatter(state, exception));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
