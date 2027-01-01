using System.ComponentModel;

using ModelContextProtocol.Server;

namespace Vestigo.Diagnostics;

/// <summary>Gated diagnostic zip. Each collector is off unless the caller asks for it.</summary>
[McpServerToolType]
public sealed class DiagnosticBundleTools(DiagnosticBundleService bundles)
{
    [McpServerTool(Name = "collect_diagnostic_bundle", Destructive = true, UseStructuredContent = true)]
    [Description(
        "Writes a zip of selected diagnostic evidence into a root with Write access. "
        + "Requires Vestigo:Diagnostics:AllowEvidenceBundles. Nothing is collected unless that collector is requested, and at least one collector is required. "
        + "outputPath must be a .zip file. An existing file is kept unless overwrite is true. "
        + "The output volume must have Vestigo:Diagnostics:MinBundleFreeBytes free. "
        + "Uncompressed bytes, including the manifest, stop at Vestigo:Diagnostics:MaxBundleBytes. "
        + "Text is redacted by default. PNG screenshots and other binary entries are stored unchanged. "
        + "Files, Software, Services, Processes, EventLog, Desktop, and System collectors are skipped when that module or gate is off. "
        + "download is returned only when the bundle finishes within wait. It is omitted when wait is 0 or the wait times out, and a later finish does not add a link to that result. "
        + "When the output root also has Read access, that download URL is included. When no API tokens are configured, the URL has no ticket query parameter. "
        + "wait is seconds from 0 to 300.")]
    public Task<OperationResult<CollectDiagnosticBundleResult>> CollectDiagnosticBundle(
        [Description("New or replaced .zip path in a root with Write access.")] string outputPath,
        [Description("Include host identity and capabilities when the System module is enabled. Tokens and secrets are not copied. Default false.")] bool includeSystemInfo = false,
        [Description("Include installed software when the Software module is enabled. Default false.")] bool includeSoftware = false,
        [Description("Include services when the Services module is enabled. Default false.")] bool includeServices = false,
        [Description("Include processes when the Processes module is enabled. Default false.")] bool includeProcesses = false,
        [Description("Job ids to export, at most 20. Each contributes jobs/<id>/info.json and output.txt.")] string[]? jobIds = null,
        [Description("Files inside a root with Read access, at most 50, when the Files module is enabled. Each file is capped by maxFileBytes.")] string[]? files = null,
        [Description("Event channels, at most 10. Each needs the EventLog module.")] DiagnosticEventLogSpec[]? eventLogs = null,
        [Description("Include a PNG screenshot. Requires the Desktop module and Vestigo:Desktop:AllowScreenshots. Default false.")] bool includeScreenshot = false,
        [Description("GDI display name or primary, used only when includeScreenshot is true.")] string? display = null,
        [Description("Window handle from list_windows, used only when includeScreenshot is true.")] string? windowHandle = null,
        [Description("Redact text entries. Default true. Binary entries are never redacted.")] bool redact = true,
        [Description("Extra case-sensitive literals to redact, at most 32, each at most 256 characters.")] string[]? redactPatterns = null,
        [Description("Record SHA-256 for each archived entry. Default true. The zip hash is always returned.")] bool includeHashes = true,
        [Description("Maximum bytes read from one requested file. Default 4194304.")] int maxFileBytes = DiagnosticBundleLimits.DefaultMaxFileBytes,
        [Description("Replace an existing zip. Default false.")] bool overwrite = false,
        [Description("Seconds to wait (0 to 300) before returning. 0 returns the job immediately. Default 60.")] int wait = 60,
        CancellationToken cancellationToken = default)
    {
        DiagnosticBundleRequest request = new()
        {
            OutputPath = outputPath,
            IncludeSystemInfo = includeSystemInfo,
            IncludeSoftware = includeSoftware,
            IncludeServices = includeServices,
            IncludeProcesses = includeProcesses,
            JobIds = jobIds,
            Files = files,
            EventLogs = eventLogs,
            IncludeScreenshot = includeScreenshot,
            Display = display,
            WindowHandle = windowHandle,
            Redact = redact,
            RedactPatterns = redactPatterns,
            IncludeHashes = includeHashes,
            MaxFileBytes = maxFileBytes,
            Overwrite = overwrite,
            WaitSeconds = wait
        };
        return bundles.CollectAsync(request, cancellationToken);
    }
}
