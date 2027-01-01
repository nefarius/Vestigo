using Vestigo.Files;
using Vestigo.Jobs;

namespace Vestigo.Diagnostics;

/// <summary>One Windows event channel to include in an evidence bundle.</summary>
public sealed record DiagnosticEventLogSpec(
    string Channel,
    DateTimeOffset? SinceUtc = null,
    int MaxEvents = DiagnosticBundleLimits.DefaultEventCount,
    IReadOnlyList<string>? Levels = null);

/// <summary>Bounds for <c>collect_diagnostic_bundle</c> inputs and archived text.</summary>
public static class DiagnosticBundleLimits
{
    public const int MaxJobIds = 20;
    public const int MaxFiles = 50;
    public const int MaxEventLogs = 10;
    public const int MaxRedactPatterns = EvidenceRedactor.MaxPatterns;
    public const int MaxRedactPatternLength = EvidenceRedactor.MaxPatternLength;
    public const int DefaultMaxFileBytes = 4 * 1024 * 1024;
    public const int MaxEventCount = 2000;
    public const int DefaultEventCount = 200;
    public const int MaxJobOutputBytes = 256 * 1024;
    public const int MaxProcesses = 500;
    public const int MaxServices = 2000;
    public const int MaxSoftware = 2000;
}

/// <summary>Explicit collector selection for one evidence bundle. Unset collectors contribute nothing.</summary>
public sealed record DiagnosticBundleRequest
{
    public required string OutputPath { get; init; }

    public bool IncludeSystemInfo { get; init; }

    public bool IncludeSoftware { get; init; }

    public bool IncludeServices { get; init; }

    public bool IncludeProcesses { get; init; }

    public IReadOnlyList<string>? JobIds { get; init; }

    public IReadOnlyList<string>? Files { get; init; }

    public IReadOnlyList<DiagnosticEventLogSpec>? EventLogs { get; init; }

    public bool IncludeScreenshot { get; init; }

    public string? Display { get; init; }

    public string? WindowHandle { get; init; }

    public bool Redact { get; init; } = true;

    public IReadOnlyList<string>? RedactPatterns { get; init; }

    public bool IncludeHashes { get; init; } = true;

    public int MaxFileBytes { get; init; } = DiagnosticBundleLimits.DefaultMaxFileBytes;

    public bool Overwrite { get; init; }

    public int WaitSeconds { get; init; } = 60;
}

/// <summary>One manifest row. <see cref="Status"/> is <c>collected</c>, <c>skipped</c>, <c>failed</c>, or <c>truncated</c>.</summary>
public sealed record DiagnosticBundleItem(
    string ArchivePath,
    string Category,
    string Status,
    long Bytes,
    string? Sha256,
    int RedactionsApplied,
    string? Reason = null);

/// <summary>Finished <c>collect_diagnostic_bundle</c> job. Fields after <see cref="Job"/> are set once the zip is published.</summary>
public sealed record CollectDiagnosticBundleResult(
    JobInfo Job,
    string? BundlePath,
    long? BundleBytes,
    string? BundleSha256,
    IReadOnlyDictionary<string, int>? ItemCounts,
    int? RedactionsApplied,
    FileLink? Download,
    bool StillRunning,
    bool TimedOut);
