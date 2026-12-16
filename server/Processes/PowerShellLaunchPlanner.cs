using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vestigo.Processes;

/// <summary>
///     Builds the <c>run_powershell</c> command line and the UTF-8 bootstrap sent on stdin.
///     Script text and parameter values stay in that stdin payload. They are not command-line arguments.
/// </summary>
public static class PowerShellLaunchPlanner
{
    public const int MaxScriptBytes = 512 * 1024;

    public const int MaxParameterBytes = 256 * 1024;

    public const int MaxParameterDepth = 32;

    public const int MinJsonDepth = 1;

    public const int MaxJsonDepth = 16;

    public const int DefaultJsonDepth = 4;

    public const int MinTimeoutSeconds = 1;

    public const int MaxTimeoutSeconds = 600;

    public const int DefaultTimeoutSeconds = 60;

    public const int MinWaitSeconds = 0;

    public const int MaxWaitSeconds = 300;

    public const int DefaultWaitSeconds = 30;

    public const int MaxErrorRecords = 32;

    public const int MaxErrorFieldChars = 4096;

    public const string RuntimeAuto = "auto";

    public const string RuntimePwsh = "pwsh";

    public const string RuntimeWindowsPowerShell = "windowsPowerShell";

    public const string OutputText = "text";

    public const string OutputJson = "json";

    public const string ErrorContinue = "continue";

    public const string ErrorStop = "stop";

    /// <summary>
    ///     Fixed host arguments. <c>-Command -</c> reads the bootstrap from stdin.
    /// </summary>
    public static IReadOnlyList<string> Arguments { get; } =
    [
        "-NoProfile",
        "-NonInteractive",
        "-ExecutionPolicy",
        "Bypass",
        "-InputFormat",
        "Text",
        "-OutputFormat",
        "Text",
        "-Command",
        "-"
    ];

    public static string CreateSentinel()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return "VESTIGO_PS_META_" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static PowerShellBootstrap Create(
        string? script,
        string? scriptPath,
        string? parametersJson,
        string outputMode,
        int jsonDepth,
        string errorAction)
    {
        string sentinel = CreateSentinel();
        string stdin = BuildStandardInput(sentinel, script, scriptPath, parametersJson, outputMode, jsonDepth, errorAction);
        return new PowerShellBootstrap(sentinel, stdin, Arguments);
    }

    /// <summary>UTF-8 byte length of <paramref name="script" />, excluding a BOM.</summary>
    public static int ScriptBytes(string script) => ProcessText.Utf8NoBom.GetByteCount(script);

    private static string BuildStandardInput(
        string sentinel,
        string? script,
        string? scriptPath,
        string? parametersJson,
        string outputMode,
        int jsonDepth,
        string errorAction)
    {
        string preference = string.Equals(errorAction, ErrorStop, StringComparison.OrdinalIgnoreCase) ? "Stop" : "Continue";
        string mode = string.Equals(outputMode, OutputJson, StringComparison.OrdinalIgnoreCase) ? OutputJson : OutputText;
        string parameterBase64 = string.IsNullOrEmpty(parametersJson)
            ? string.Empty
            : Convert.ToBase64String(ProcessText.Utf8Bytes(parametersJson));
        string bodyBase64 = script is null ? string.Empty : Convert.ToBase64String(ProcessText.Utf8Bytes(script));
        string pathBase64 = scriptPath is null ? string.Empty : Convert.ToBase64String(ProcessText.Utf8Bytes(scriptPath));
        string begin = sentinel + "_BEGIN";
        string end = sentinel + "_END";

        StringBuilder builder = new(capacity: 4096 + parameterBase64.Length + bodyBase64.Length + pathBase64.Length);
        builder.AppendLine("$ErrorActionPreference = 'Continue'");
        builder.AppendLine("[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [System.Text.UTF8Encoding]::new($false)");
        builder.AppendLine("$ProgressPreference = 'SilentlyContinue'");
        // -Command - submits a top-level multiline block only after a blank line. Without that line it holds the block and discards the rest at EOF.
        builder.AppendLine("function Limit-VestigoText {");
        builder.AppendLine("    param($Text)");
        builder.AppendLine("    if ($null -eq $Text) { return $null }");
        builder.AppendLine("    $vestigoText = [string]$Text");
        builder.AppendLine("    if ($vestigoText.Length -le 4096) { return $vestigoText }");
        builder.AppendLine("    return $vestigoText.Substring(0, 4096)");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("function ConvertTo-VestigoValue {");
        builder.AppendLine("    param($Value, [int]$Depth = 0)");
        builder.AppendLine("    if ($null -eq $Value) { return $null }");
        builder.Append("    if ($Depth -gt ").Append(MaxParameterDepth).Append(") { throw 'Parameters exceed the maximum nesting depth of ").Append(MaxParameterDepth).AppendLine(".' }");
        builder.AppendLine("    if ($Value -is [string] -or $Value -is [bool] -or $Value -is [byte] -or $Value -is [int16] -or $Value -is [int] -or $Value -is [int64] -or $Value -is [uint16] -or $Value -is [uint32] -or $Value -is [uint64] -or $Value -is [single] -or $Value -is [double] -or $Value -is [decimal] -or $Value -is [datetime]) {");
        builder.AppendLine("        return $Value");
        builder.AppendLine("    }");
        builder.AppendLine("    if ($Value -is [System.Collections.IDictionary]) {");
        builder.AppendLine("        $table = @{}");
        builder.AppendLine("        foreach ($key in @($Value.Keys)) {");
        builder.AppendLine("            $table[[string]$key] = ConvertTo-VestigoValue -Value $Value[$key] -Depth ($Depth + 1)");
        builder.AppendLine("        }");
        builder.AppendLine("        return $table");
        builder.AppendLine("    }");
        builder.AppendLine("    if ($Value -is [System.Management.Automation.PSCustomObject]) {");
        builder.AppendLine("        $table = @{}");
        builder.AppendLine("        foreach ($property in $Value.PSObject.Properties) {");
        builder.AppendLine("            $table[$property.Name] = ConvertTo-VestigoValue -Value $property.Value -Depth ($Depth + 1)");
        builder.AppendLine("        }");
        builder.AppendLine("        return $table");
        builder.AppendLine("    }");
        builder.AppendLine("    if ($Value -is [System.Collections.IEnumerable]) {");
        builder.AppendLine("        $items = New-Object System.Collections.Generic.List[object]");
        builder.AppendLine("        foreach ($item in $Value) {");
        builder.AppendLine("            [void]$items.Add((ConvertTo-VestigoValue -Value $item -Depth ($Depth + 1)))");
        builder.AppendLine("        }");
        builder.AppendLine("        return ,$items.ToArray()");
        builder.AppendLine("    }");
        builder.AppendLine("    return $Value");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("function ConvertFrom-VestigoJsonElement {");
        builder.AppendLine("    param([System.Text.Json.JsonElement]$Element, [int]$Depth = 0)");
        builder.Append("    if ($Depth -gt ").Append(MaxParameterDepth).Append(") { throw 'Parameters exceed the maximum nesting depth of ").Append(MaxParameterDepth).AppendLine(".' }");
        builder.AppendLine("    switch ($Element.ValueKind.ToString()) {");
        builder.AppendLine("        'Null' { return $null }");
        builder.AppendLine("        'True' { return $true }");
        builder.AppendLine("        'False' { return $false }");
        builder.AppendLine("        'String' { return $Element.GetString() }");
        builder.AppendLine("        'Number' {");
        builder.AppendLine("            [int64]$vestigoInt = 0");
        builder.AppendLine("            if ($Element.TryGetInt64([ref]$vestigoInt)) { return $vestigoInt }");
        builder.AppendLine("            [uint64]$vestigoUInt = 0");
        builder.AppendLine("            if ($Element.TryGetUInt64([ref]$vestigoUInt)) { return $vestigoUInt }");
        builder.AppendLine("            $vestigoRaw = $Element.GetRawText()");
        builder.AppendLine("            if ($vestigoRaw -match '^-?[0-9]+$') { return [System.Numerics.BigInteger]::Parse($vestigoRaw, [System.Globalization.CultureInfo]::InvariantCulture) }");
        builder.AppendLine("            return $Element.GetDouble()");
        builder.AppendLine("        }");
        builder.AppendLine("        'Object' {");
        builder.AppendLine("            $table = @{}");
        builder.AppendLine("            foreach ($prop in $Element.EnumerateObject()) {");
        builder.AppendLine("                $table[$prop.Name] = ConvertFrom-VestigoJsonElement -Element $prop.Value -Depth ($Depth + 1)");
        builder.AppendLine("            }");
        builder.AppendLine("            return $table");
        builder.AppendLine("        }");
        builder.AppendLine("        'Array' {");
        builder.AppendLine("            $items = New-Object System.Collections.Generic.List[object]");
        builder.AppendLine("            foreach ($item in $Element.EnumerateArray()) {");
        builder.AppendLine("                [void]$items.Add((ConvertFrom-VestigoJsonElement -Element $item -Depth ($Depth + 1)))");
        builder.AppendLine("            }");
        builder.AppendLine("            return ,$items.ToArray()");
        builder.AppendLine("        }");
        builder.AppendLine("        default { return $Element.GetRawText() }");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.Append("$VestigoParamJson = '").Append(parameterBase64).AppendLine("'");
        builder.Append("$VestigoScriptBody = '").Append(bodyBase64).AppendLine("'");
        builder.Append("$VestigoScriptFile = '").Append(pathBase64).AppendLine("'");
        builder.Append("$VestigoJsonDepth = ").Append(jsonDepth).AppendLine();
        builder.AppendLine("$VestigoParams = @{}");
        builder.AppendLine("$vestigoBefore = $Error.Count");
        builder.AppendLine("$vestigoTerm = $false");
        builder.AppendLine("$vestigoCollected = New-Object System.Collections.Generic.List[object]");
        builder.AppendLine("try {");
        builder.AppendLine("    if ($VestigoParamJson.Length -gt 0) {");
        builder.AppendLine("        $ErrorActionPreference = 'Stop'");
        builder.AppendLine("        $vestigoParamText = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($VestigoParamJson))");
        builder.AppendLine("        if ($PSVersionTable.PSEdition -eq 'Core' -and $null -ne ('System.Text.Json.JsonDocument' -as [type])) {");
        builder.AppendLine("            $vestigoDoc = [System.Text.Json.JsonDocument]::Parse($vestigoParamText)");
        builder.AppendLine("            try {");
        builder.AppendLine("                if ($vestigoDoc.RootElement.ValueKind.ToString() -ne 'Object') { throw 'Parameters must decode to a JSON object.' }");
        builder.AppendLine("                $VestigoParams = ConvertFrom-VestigoJsonElement -Element $vestigoDoc.RootElement");
        builder.AppendLine("            } finally {");
        builder.AppendLine("                $vestigoDoc.Dispose()");
        builder.AppendLine("            }");
        builder.AppendLine("        } else {");
        builder.AppendLine("            $vestigoParsed = ConvertFrom-Json -InputObject $vestigoParamText -ErrorAction Stop");
        builder.AppendLine("            $vestigoConverted = ConvertTo-VestigoValue -Value $vestigoParsed");
        builder.AppendLine("            if ($vestigoConverted -isnot [System.Collections.IDictionary]) { throw 'Parameters must decode to a JSON object.' }");
        builder.AppendLine("            $VestigoParams = $vestigoConverted");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.Append("    $ErrorActionPreference = '").Append(preference).AppendLine("'");
        builder.AppendLine("    if ($VestigoScriptFile.Length -gt 0) {");
        builder.AppendLine("        $vestigoPath = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($VestigoScriptFile))");
        if (mode == OutputJson)
        {
            builder.AppendLine("        & $vestigoPath @VestigoParams | ForEach-Object { [void]$vestigoCollected.Add($_) }");
        }
        else
        {
            builder.AppendLine("        & $vestigoPath @VestigoParams");
        }

        builder.AppendLine("    } else {");
        builder.AppendLine("        $vestigoBody = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($VestigoScriptBody))");
        builder.AppendLine("        $vestigoBlock = [scriptblock]::Create($vestigoBody)");
        if (mode == OutputJson)
        {
            builder.AppendLine("        . $vestigoBlock | ForEach-Object { [void]$vestigoCollected.Add($_) }");
        }
        else
        {
            builder.AppendLine("        . $vestigoBlock");
        }

        builder.AppendLine("    }");
        builder.AppendLine("} catch {");
        builder.AppendLine("    $vestigoTerm = $true");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("$vestigoAdded = [Math]::Max(0, $Error.Count - $vestigoBefore)");
        builder.AppendLine("$vestigoNonTerm = $false");
        builder.AppendLine("if ($vestigoTerm) { $vestigoNonTerm = $vestigoAdded -gt 1 } else { $vestigoNonTerm = $vestigoAdded -gt 0 }");
        builder.AppendLine("$vestigoNative = $null");
        builder.AppendLine("if ($null -ne $LASTEXITCODE) { $vestigoNative = [int]$LASTEXITCODE }");
        builder.Append("$VestigoBegin = '").Append(begin).AppendLine("'");
        builder.Append("$VestigoEnd = '").Append(end).AppendLine("'");
        builder.AppendLine("try {");
        builder.AppendLine("    $vestigoErrors = New-Object System.Collections.Generic.List[object]");
        builder.AppendLine("    $vestigoTake = [Math]::Min(32, $vestigoAdded)");
        builder.AppendLine("    for ($vestigoIndex = $vestigoTake - 1; $vestigoIndex -ge 0; $vestigoIndex--) {");
        builder.AppendLine("        $vestigoRecord = $Error[$vestigoIndex]");
        builder.AppendLine("        $vestigoMessage = $null");
        builder.AppendLine("        if ($null -ne $vestigoRecord.Exception) { $vestigoMessage = [string]$vestigoRecord.Exception.Message }");
        builder.AppendLine("        $vestigoErrors.Add([ordered]@{");
        builder.AppendLine("            fullyQualifiedErrorId = Limit-VestigoText ([string]$vestigoRecord.FullyQualifiedErrorId)");
        builder.AppendLine("            categoryInfo = Limit-VestigoText ([string]$vestigoRecord.CategoryInfo)");
        builder.AppendLine("            message = Limit-VestigoText $vestigoMessage");
        builder.AppendLine("            scriptStackTrace = Limit-VestigoText ([string]$vestigoRecord.ScriptStackTrace)");
        builder.AppendLine("        })");
        builder.AppendLine("    }");
        builder.AppendLine("    $vestigoMeta = [ordered]@{");
        builder.AppendLine("        version = $PSVersionTable.PSVersion.ToString()");
        builder.AppendLine("        edition = [string]$PSVersionTable.PSEdition");
        builder.AppendLine("        hadTerminatingError = [bool]$vestigoTerm");
        builder.AppendLine("        hadNonTerminatingErrors = [bool]$vestigoNonTerm");
        builder.AppendLine("        nativeExitCode = $vestigoNative");
        builder.AppendLine("        errors = $vestigoErrors.ToArray()");
        builder.AppendLine("        data = $null");
        builder.AppendLine("    }");
        builder.AppendLine("    $vestigoDepth = $VestigoJsonDepth + 2");
        if (mode == OutputJson)
        {
            builder.AppendLine("    if ($vestigoCollected.Count -eq 1) { $vestigoMeta.data = $vestigoCollected[0] }");
            builder.AppendLine("    elseif ($vestigoCollected.Count -gt 1) { $vestigoMeta.data = $vestigoCollected.ToArray(); $vestigoDepth = $VestigoJsonDepth + 3 }");
        }

        builder.AppendLine("    $vestigoJson = ConvertTo-Json -InputObject $vestigoMeta -Depth $vestigoDepth -Compress");
        builder.AppendLine("    [Console]::Error.WriteLine('')");
        builder.AppendLine("    [Console]::Error.WriteLine($VestigoBegin)");
        builder.AppendLine("    [Console]::Error.WriteLine($vestigoJson)");
        builder.AppendLine("    [Console]::Error.WriteLine($VestigoEnd)");
        builder.AppendLine("} catch {");
        builder.AppendLine("    [Console]::Error.WriteLine('')");
        builder.AppendLine("    [Console]::Error.WriteLine($VestigoBegin)");
        builder.AppendLine("    [Console]::Error.WriteLine('{\"version\":null,\"edition\":null,\"hadTerminatingError\":true,\"hadNonTerminatingErrors\":false,\"nativeExitCode\":null,\"errors\":[{\"fullyQualifiedErrorId\":\"VestigoMetadataFailed\",\"categoryInfo\":\"\",\"message\":\"Could not serialize the PowerShell metadata trailer.\",\"scriptStackTrace\":\"\"}],\"data\":null}')");
        builder.AppendLine("    [Console]::Error.WriteLine($VestigoEnd)");
        builder.AppendLine("    exit 1");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("if ($vestigoTerm) { exit 1 }");
        builder.AppendLine("exit 0");
        return builder.ToString();
    }
}

/// <summary>
///     Probes Program Files, then PATH, for <c>pwsh.exe</c>, and <c>%SystemRoot%\System32</c> for Windows PowerShell 5.1.
/// </summary>
public sealed class PowerShellRuntimeResolver(IPowerShellRuntimeProbe probe) : IPowerShellRuntimeResolver
{
    public static PowerShellRuntimeResolver CreateDefault(ExecutableResolver resolver) =>
        new(new FileSystemPowerShellProbe(resolver.FindOnPath));

    public OperationResult<ResolvedPowerShellRuntime> Resolve(string runtime)
    {
        string mode = (runtime ?? string.Empty).Trim();
        if (mode.Length == 0)
        {
            mode = PowerShellLaunchPlanner.RuntimeAuto;
        }

        if (!mode.Equals(PowerShellLaunchPlanner.RuntimeAuto, StringComparison.OrdinalIgnoreCase)
            && !mode.Equals(PowerShellLaunchPlanner.RuntimePwsh, StringComparison.OrdinalIgnoreCase)
            && !mode.Equals(PowerShellLaunchPlanner.RuntimeWindowsPowerShell, StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult<ResolvedPowerShellRuntime>.Fail(
                "invalid_request",
                "runtime must be 'auto', 'pwsh', or 'windowsPowerShell'.");
        }

        string? pwsh = FindPwsh();
        string? windows = WindowsPowerShellPath();
        bool windowsOk = windows is not null && probe.Exists(windows);
        if (mode.Equals(PowerShellLaunchPlanner.RuntimePwsh, StringComparison.OrdinalIgnoreCase))
        {
            return pwsh is null
                ? OperationResult<ResolvedPowerShellRuntime>.Fail("powershell_not_found", "pwsh.exe was not found under Program Files or on PATH.")
                : OperationResult<ResolvedPowerShellRuntime>.Ok(new ResolvedPowerShellRuntime(PowerShellLaunchPlanner.RuntimePwsh, pwsh));
        }

        if (mode.Equals(PowerShellLaunchPlanner.RuntimeWindowsPowerShell, StringComparison.OrdinalIgnoreCase))
        {
            return windowsOk
                ? OperationResult<ResolvedPowerShellRuntime>.Ok(new ResolvedPowerShellRuntime(PowerShellLaunchPlanner.RuntimeWindowsPowerShell, windows!))
                : OperationResult<ResolvedPowerShellRuntime>.Fail("powershell_not_found", "Windows PowerShell 5.1 (powershell.exe) was not found.");
        }

        if (pwsh is not null)
        {
            return OperationResult<ResolvedPowerShellRuntime>.Ok(new ResolvedPowerShellRuntime(PowerShellLaunchPlanner.RuntimePwsh, pwsh));
        }

        return windowsOk
            ? OperationResult<ResolvedPowerShellRuntime>.Ok(new ResolvedPowerShellRuntime(PowerShellLaunchPlanner.RuntimeWindowsPowerShell, windows!))
            : OperationResult<ResolvedPowerShellRuntime>.Fail(
                "powershell_not_found",
                "Neither pwsh.exe nor Windows PowerShell 5.1 was found.");
    }

    private string? FindPwsh()
    {
        foreach (string candidate in PwshCandidates())
        {
            if (probe.Exists(candidate))
            {
                return candidate;
            }
        }

        return probe.FindOnPath("pwsh.exe");
    }

    private IEnumerable<string> PwshCandidates()
    {
        if (!string.IsNullOrEmpty(probe.ProgramFiles))
        {
            yield return Path.Combine(probe.ProgramFiles, "PowerShell", "7", "pwsh.exe");
        }

        if (!string.IsNullOrEmpty(probe.ProgramFilesX86))
        {
            yield return Path.Combine(probe.ProgramFilesX86, "PowerShell", "7", "pwsh.exe");
        }
    }

    private string? WindowsPowerShellPath()
    {
        if (string.IsNullOrEmpty(probe.SystemRoot))
        {
            return null;
        }

        return Path.Combine(probe.SystemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    }
}

/// <summary>Production probe. <paramref name="findOnPath" /> searches absolute PATH entries and skips the current directory.</summary>
public sealed class FileSystemPowerShellProbe(Func<string, string?> findOnPath) : IPowerShellRuntimeProbe
{
    public bool Exists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public string? FindOnPath(string fileName) => findOnPath(fileName);

    public string? ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    public string? ProgramFilesX86 => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

    public string? SystemRoot =>
        Environment.GetEnvironmentVariable("SystemRoot") ?? Environment.GetEnvironmentVariable("SYSTEMROOT");
}

/// <summary>
///     Removes only the sentinel block that belongs to this invocation. A different sentinel in user output is left in place.
/// </summary>
public static class PowerShellResultParser
{
    public static PowerShellMetadata Parse(string stdout, string stderr, string sentinel)
    {
        string begin = sentinel + "_BEGIN";
        string end = sentinel + "_END";
        bool stderrBegan = ContainsWholeLine(stderr, begin);
        if (TryTakeLastBlock(stderr, begin, end, out string json, out string cleanedStderr))
        {
            return Finish(stdout, cleanedStderr, json);
        }

        if (stderrBegan)
        {
            return Incomplete(stdout, stderr);
        }

        if (TryTakeLastBlock(stdout, begin, end, out json, out string cleanedStdout))
        {
            return Finish(cleanedStdout, stderr, json);
        }

        if (ContainsWholeLine(stdout, begin))
        {
            return Incomplete(stdout, stderr);
        }

        return new PowerShellMetadata(stdout, stderr, null, null, false, false, null, null, [], false);
    }

    private static PowerShellMetadata Finish(string stdout, string stderr, string json)
    {
        if (!TryReadTrailer(json, out PowerShellMetadata? parsed))
        {
            return Incomplete(stdout, stderr);
        }

        return parsed! with { Stdout = stdout, Stderr = stderr, TrailerIncomplete = false };
    }

    private static PowerShellMetadata Incomplete(string stdout, string stderr) =>
        new(stdout, stderr, null, null, false, false, null, null, [], true);

    private static bool TryReadTrailer(string json, out PowerShellMetadata? metadata)
    {
        metadata = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            JsonElement root = document.RootElement;
            JsonElement? data = null;
            if (root.TryGetProperty("data", out JsonElement dataElement) && dataElement.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            {
                data = dataElement.Clone();
            }

            metadata = new PowerShellMetadata(
                string.Empty,
                string.Empty,
                Text(root, "edition"),
                Text(root, "version"),
                Bool(root, "hadTerminatingError"),
                Bool(root, "hadNonTerminatingErrors"),
                NativeExit(root),
                data,
                ReadErrors(root),
                false);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static List<PowerShellErrorRecord> ReadErrors(JsonElement root)
    {
        List<PowerShellErrorRecord> errors = [];
        if (!root.TryGetProperty("errors", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return errors;
        }

        foreach (JsonElement item in array.EnumerateArray())
        {
            if (errors.Count >= PowerShellLaunchPlanner.MaxErrorRecords)
            {
                break;
            }

            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            errors.Add(new PowerShellErrorRecord(
                Bound(Text(item, "fullyQualifiedErrorId")),
                Bound(Text(item, "categoryInfo")),
                Bound(Text(item, "message")),
                Bound(Text(item, "scriptStackTrace"))));
        }

        return errors;
    }

    private static string? Bound(string? value)
    {
        if (value is null || value.Length <= PowerShellLaunchPlanner.MaxErrorFieldChars)
        {
            return value;
        }

        return value[..PowerShellLaunchPlanner.MaxErrorFieldChars];
    }

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.GetRawText()
        };
    }

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value)
        && value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => false
        };

    private static int? NativeExit(JsonElement element)
    {
        if (!element.TryGetProperty("nativeExitCode", out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
        {
            return number;
        }

        return null;
    }

    private static bool TryTakeLastBlock(string text, string beginLine, string endLine, out string json, out string cleaned)
    {
        json = string.Empty;
        cleaned = text;
        int searchEnd = text.Length;
        while (searchEnd > 0)
        {
            int end = LastWholeLine(text, endLine, 0, searchEnd);
            if (end < 0)
            {
                return false;
            }

            int begin = LastWholeLine(text, beginLine, 0, end);
            if (begin >= 0)
            {
                int jsonStart = SkipLineBreak(text, begin + beginLine.Length);
                json = text[jsonStart..end].Trim();
                cleaned = RemoveBlock(text, begin, end, endLine.Length);
                return true;
            }

            if (end == 0)
            {
                return false;
            }

            searchEnd = end;
        }

        return false;
    }

    private static string RemoveBlock(string text, int begin, int end, int endLineLength)
    {
        int start = begin;
        if (begin > 0 && text[begin - 1] == '\n')
        {
            int previousBreak = begin - 1;
            if (previousBreak > 0 && text[previousBreak - 1] == '\r')
            {
                previousBreak--;
            }

            int previousLineStart = previousBreak == 0
                ? 0
                : text.LastIndexOf('\n', previousBreak - 1) + 1;
            string previousLine = text[previousLineStart..previousBreak].Trim('\r');
            if (previousLine.Length == 0)
            {
                start = previousLineStart;
            }
        }

        int stop = SkipLineBreak(text, end + endLineLength);
        return text.Remove(start, stop - start);
    }

    private static int SkipLineBreak(string text, int index)
    {
        if (index < text.Length && text[index] == '\r')
        {
            index++;
        }

        if (index < text.Length && text[index] == '\n')
        {
            index++;
        }

        return index;
    }

    private static bool ContainsWholeLine(string text, string line) => LastWholeLine(text, line, 0, text.Length) >= 0;

    private static int LastWholeLine(string text, string line, int start, int endExclusive)
    {
        int found = -1;
        int index = start;
        while (index < endExclusive)
        {
            int count = endExclusive - index;
            int at = text.IndexOf(line, index, count, StringComparison.Ordinal);
            if (at < 0)
            {
                break;
            }

            if (IsWholeLine(text, at, line.Length))
            {
                found = at;
            }

            int next = at + line.Length;
            if (next <= index)
            {
                break;
            }

            index = next;
        }

        return found;
    }

    private static bool IsWholeLine(string text, int at, int length)
    {
        bool startOk = at == 0 || text[at - 1] == '\n';
        int after = at + length;
        bool endOk = after >= text.Length || text[after] == '\n' || text[after] == '\r';
        return startOk && endOk;
    }
}
