using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Vestigo.Configuration;
using Vestigo.Desktop;
using Vestigo.EventLogs;
using Vestigo.Files;
using Vestigo.Jobs;
using Vestigo.Modules;
using Vestigo.Processes;
using Vestigo.Security;
using Vestigo.Services;
using Vestigo.Software;
using Vestigo.SystemInfo;

namespace Vestigo.Diagnostics;

/// <summary>Reads one event channel for an evidence bundle. Tests substitute a fake.</summary>
public interface IDiagnosticEventSource
{
    OperationResult<EventQueryResult> Query(DiagnosticEventLogSpec spec, CancellationToken cancellationToken);
}

/// <summary>Returns PNG bytes for an evidence bundle. Tests substitute a fake.</summary>
public interface IDiagnosticScreenshotSource
{
    Task<OperationResult<byte[]>> CaptureAsync(
        string? display,
        string? windowHandle,
        DirectoryInfo stagingDirectory,
        CancellationToken cancellationToken);
}

/// <summary>Builds a gated diagnostic zip as a job. Collectors that were not requested are omitted.</summary>
public sealed class DiagnosticBundleService
{
    private const int ManifestSchemaVersion = 1;
    private static readonly Regex NamedRoot = new(
        @"^(?<name>[A-Za-z][A-Za-z0-9_-]+):(?<rest>.*)$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromMilliseconds(250));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // ZIP JSON is archived text. Relaxed escaping keeps &, +, and ' literal so caller literals match.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly VestigoOptions _options;
    private readonly RootPolicy _roots;
    private readonly IVolumeSpace _volumes;
    private readonly JobManager _jobs;
    private readonly FileLinkIssuer? _links;
    private readonly HostCapabilitiesService? _capabilities;
    private readonly ISystemPlatform? _platform;
    private readonly ISoftwareInventory? _software;
    private readonly IServiceControl? _services;
    private readonly IDiagnosticEventSource? _events;
    private readonly IDiagnosticScreenshotSource? _screenshots;
    private readonly ILogger<DiagnosticBundleService>? _logger;

    public DiagnosticBundleService(
        VestigoOptions options,
        RootPolicy roots,
        IVolumeSpace volumes,
        JobManager jobs,
        FileLinkIssuer? links = null,
        HostCapabilitiesService? capabilities = null,
        ISystemPlatform? platform = null,
        ISoftwareInventory? software = null,
        IServiceControl? services = null,
        EventLogService? eventLogs = null,
        IDiagnosticEventSource? events = null,
        DesktopInventory? desktop = null,
        IDiagnosticScreenshotSource? screenshots = null,
        ILogger<DiagnosticBundleService>? logger = null)
    {
        _options = options;
        _roots = roots;
        _volumes = volumes;
        _jobs = jobs;
        _links = links;
        _capabilities = capabilities;
        _platform = platform;
        _software = software;
        _services = services;
        _events = events ?? (eventLogs is null ? null : new EventLogDiagnosticSource(eventLogs));
        _screenshots = screenshots ?? (desktop is null ? null : new DesktopScreenshotSource(desktop, options));
        _logger = logger;
    }

    /// <summary>Set by tests so cancellation can be observed after the temporary file exists.</summary>
    internal Func<CancellationToken, Task>? BeforeArchive { get; set; }

    public async Task<OperationResult<CollectDiagnosticBundleResult>> CollectAsync(
        DiagnosticBundleRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!_options.Diagnostics.AllowEvidenceBundles)
        {
            return Fail("evidence_bundles_disabled", "Evidence bundles are disabled. Set Vestigo:Diagnostics:AllowEvidenceBundles to true.");
        }

        if (!HasCollector(request))
        {
            return Fail("invalid_request", "Select at least one collector. Nothing is included unless it is requested.");
        }

        string? invalid = InvalidLists(request);
        if (invalid is not null)
        {
            return Fail("invalid_request", invalid);
        }

        if (string.IsNullOrWhiteSpace(request.OutputPath) || !request.OutputPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("invalid_request", "outputPath must be a .zip file in a root with Write access.");
        }

        PathCheck located = Guard(request.OutputPath, RootAccess.Write);
        if (!located.Success)
        {
            return Fail(located.ErrorCode!, located.Error!);
        }

        string full = located.FullPath!;
        string? directory = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return Fail("invalid_path", "The output directory does not exist.");
        }

        if (Directory.Exists(full))
        {
            return Fail("invalid_path", "outputPath must be a .zip file, not a directory.");
        }

        if (File.Exists(full) && !request.Overwrite)
        {
            return Fail("already_exists", "The output file already exists. Pass overwrite true to replace it.");
        }

        string? space = SpaceProblem(directory);
        if (space is not null)
        {
            return Fail(space, space == "disk_space_unknown"
                ? "Free space on the output volume could not be read."
                : "The output volume does not have enough free space for an evidence bundle.");
        }

        BundleOutcome outcome = new();
        int wait = Math.Clamp(request.WaitSeconds, 0, 300);
        OperationResult<JobInfo> started = _jobs.Start(
            "evidence-bundle",
            request.OutputPath,
            (job, token) => RunAsync(request, full, directory, outcome, job, token));
        if (!started.Success)
        {
            return Fail(started.ErrorCode!, started.Error!);
        }

        _logger?.LogInformation("collect_diagnostic_bundle job {JobId}", started.Value!.Id);
        if (wait == 0)
        {
            return OperationResult<CollectDiagnosticBundleResult>.Ok(Pending(started.Value!, request.OutputPath, stillRunning: true, timedOut: false));
        }

        OperationResult<JobInfo> waited;
        try
        {
            waited = await _jobs.WaitAsync(started.Value!.Id, TimeSpan.FromSeconds(wait), cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                _jobs.Cancel(started.Value!.Id);
                throw new OperationCanceledException(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            _jobs.Cancel(started.Value!.Id);
            throw;
        }

        JobInfo info = waited.Value!;
        if (info.State == JobState.Running)
        {
            return OperationResult<CollectDiagnosticBundleResult>.Ok(Pending(info, request.OutputPath, stillRunning: true, timedOut: true));
        }

        if (info.State != JobState.Succeeded || !outcome.Published)
        {
            return OperationResult<CollectDiagnosticBundleResult>.Ok(Pending(info, request.OutputPath, stillRunning: false, timedOut: false));
        }

        FileLink? download = null;
        if (Guard(request.OutputPath, RootAccess.Read).Success)
        {
            try
            {
                download = _links?.TryCreateDownload(full);
            }
            catch (InvalidOperationException)
            {
                download = null;
            }
        }

        return OperationResult<CollectDiagnosticBundleResult>.Ok(new CollectDiagnosticBundleResult(
            info,
            request.OutputPath,
            outcome.Bytes,
            outcome.Sha256,
            outcome.Counts,
            outcome.Redactions,
            download,
            StillRunning: false,
            TimedOut: false));
    }

    private async Task<int> RunAsync(
        DiagnosticBundleRequest request,
        string destination,
        string directory,
        BundleOutcome outcome,
        JobContext output,
        CancellationToken cancellationToken)
    {
        string temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        bool published = false;
        try
        {
            string? space = SpaceProblem(directory);
            if (space is not null)
            {
                output.WriteLine(space);
                return 1;
            }

            await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (BeforeArchive is not null)
                {
                    await BeforeArchive(cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                using ZipArchive archive = new(stream, ZipArchiveMode.Create, leaveOpen: true);
                List<DiagnosticBundleItem> items = [];
                long budget = _options.Diagnostics.MaxBundleBytes;
                long reserve = budget <= 4096 ? Math.Max(256, budget / 2) : Math.Min(65536, Math.Max(2048, budget / 8));
                if (reserve >= budget)
                {
                    reserve = budget / 2;
                }

                long contentLimit = budget - reserve;
                long used = 0;
                bool redact = request.Redact;
                IReadOnlyList<string>? patterns = request.RedactPatterns;
                bool hashes = request.IncludeHashes;

                if (request.IncludeSystemInfo)
                {
                    CollectSystem(archive, items, ref used, contentLimit, redact, patterns, hashes);
                }

                if (request.IncludeSoftware)
                {
                    CollectSoftware(archive, items, ref used, contentLimit, redact, patterns, hashes);
                }

                if (request.IncludeServices)
                {
                    CollectServices(archive, items, ref used, contentLimit, redact, patterns, hashes);
                }

                if (request.IncludeProcesses)
                {
                    CollectProcesses(archive, items, ref used, contentLimit, redact, patterns, hashes);
                }

                if (request.JobIds is { Count: > 0 })
                {
                    for (int index = 0; index < request.JobIds.Count; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        CollectJob(archive, items, ref used, contentLimit, index, request.JobIds[index], redact, patterns, hashes);
                    }
                }

                if (request.Files is { Count: > 0 })
                {
                    for (int index = 0; index < request.Files.Count; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        CollectFile(archive, items, ref used, contentLimit, index, request.Files[index], request.MaxFileBytes, redact, patterns, hashes);
                    }
                }

                if (request.EventLogs is { Count: > 0 })
                {
                    for (int index = 0; index < request.EventLogs.Count; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        CollectEvent(archive, items, ref used, contentLimit, index, request.EventLogs[index], redact, patterns, hashes, cancellationToken);
                    }
                }

                if (request.IncludeScreenshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await CollectScreenshotAsync(archive, items, used, contentLimit, request, directory, hashes, cancellationToken).ConfigureAwait(false);
                    used = items.Where(item => item.Status is "collected" or "truncated").Sum(item => item.Bytes);
                }

                Dictionary<string, int> counts = Count(items);
                int redactions = items.Sum(item => item.RedactionsApplied);
                byte[] manifest = Json(new ManifestDocument(
                    ManifestSchemaVersion,
                    DateTimeOffset.UtcNow,
                    Environment.MachineName,
                    Version(),
                    redact,
                    redactions,
                    counts,
                    items));
                if (used + manifest.LongLength > budget)
                {
                    output.WriteLine("bundle_too_large");
                    return 1;
                }

                WriteEntry(archive, "manifest.json", manifest);
                used += manifest.LongLength;
                outcome.Counts = counts;
                outcome.Redactions = redactions;
            }

            cancellationToken.ThrowIfCancellationRequested();
            string hash = HashFile(temporary);
            long bundleBytes = new FileInfo(temporary).Length;
            cancellationToken.ThrowIfCancellationRequested();
            Publish(temporary, destination, request.Overwrite);
            published = true;
            outcome.Published = true;
            outcome.Bytes = bundleBytes;
            outcome.Sha256 = hash;
            output.WriteLine("bytes " + outcome.Bytes);
            output.WriteLine("sha256 " + hash);
            output.WriteLine("redactions " + outcome.Redactions);
            return 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            output.WriteLine("bundle_failed");
            _logger?.LogWarning("Evidence bundle {JobId} failed: {Type}", output.JobId, ex.GetType().Name);
            return 1;
        }
        finally
        {
            if (!published)
            {
                TryDelete(temporary);
            }
        }
    }

    private void CollectSystem(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        ref long used,
        long contentLimit,
        bool redact,
        IReadOnlyList<string>? patterns,
        bool hashes)
    {
        const string path = "system/host-capabilities.json";
        if (!ModuleEnabled("System"))
        {
            items.Add(Item(path, "system", "skipped", 0, null, 0, "module_disabled"));
            return;
        }

        object? payload = null;
        if (_capabilities is not null)
        {
            OperationResult<HostCapabilitiesResult> capabilities = _capabilities.GetHostCapabilities();
            if (!capabilities.Success)
            {
                items.Add(Item(path, "system", "failed", 0, null, 0, capabilities.ErrorCode ?? "collector_failed"));
                return;
            }

            payload = capabilities.Value;
        }
        else if (_platform is not null)
        {
            payload = new HostIdentityExport(
                _platform.MachineName,
                _platform.NetBiosName,
                _platform.DnsHostName,
                _platform.DnsDomain,
                _platform.Fqdn,
                _platform.Name,
                _platform.Edition,
                _platform.DisplayVersion,
                _platform.VersionString,
                _platform.BuildVersion);
        }

        if (payload is null)
        {
            items.Add(Item(path, "system", "skipped", 0, null, 0, "collector_unavailable"));
            return;
        }

        StoreText(archive, items, ref used, contentLimit, path, "system", Json(payload), redact, patterns, hashes, truncate: false, priorReason: null);
    }

    private void CollectSoftware(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        ref long used,
        long contentLimit,
        bool redact,
        IReadOnlyList<string>? patterns,
        bool hashes)
    {
        const string path = "system/software.json";
        if (!ModuleEnabled("Software"))
        {
            items.Add(Item(path, "software", "skipped", 0, null, 0, "module_disabled"));
            return;
        }

        if (_software is null)
        {
            items.Add(Item(path, "software", "failed", 0, null, 0, "collector_unavailable"));
            return;
        }

        try
        {
            IReadOnlyList<InstalledSoftware> all = _software.List();
            bool truncated = all.Count > DiagnosticBundleLimits.MaxSoftware;
            IReadOnlyList<InstalledSoftware> page = truncated ? all.Take(DiagnosticBundleLimits.MaxSoftware).ToArray() : all;
            StoreText(archive, items, ref used, contentLimit, path, "software", Json(new BoundedExport<InstalledSoftware>(all.Count, page.Count, truncated, page)), redact, patterns, hashes, truncate: false, priorReason: truncated ? "result_limit" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            items.Add(Item(path, "software", "failed", 0, null, 0, "collector_failed"));
            _logger?.LogWarning("Evidence bundle software collector failed: {Type}", ex.GetType().Name);
        }
    }

    private void CollectServices(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        ref long used,
        long contentLimit,
        bool redact,
        IReadOnlyList<string>? patterns,
        bool hashes)
    {
        const string path = "system/services.json";
        if (!ModuleEnabled("Services"))
        {
            items.Add(Item(path, "services", "skipped", 0, null, 0, "module_disabled"));
            return;
        }

        if (_services is null)
        {
            items.Add(Item(path, "services", "failed", 0, null, 0, "collector_unavailable"));
            return;
        }

        try
        {
            IReadOnlyList<ServiceInfo> all = _services.List(ServiceKind.All);
            bool truncated = all.Count > DiagnosticBundleLimits.MaxServices;
            IReadOnlyList<ServiceInfo> page = truncated ? all.Take(DiagnosticBundleLimits.MaxServices).ToArray() : all;
            StoreText(archive, items, ref used, contentLimit, path, "services", Json(new BoundedExport<ServiceInfo>(all.Count, page.Count, truncated, page)), redact, patterns, hashes, truncate: false, priorReason: truncated ? "result_limit" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            items.Add(Item(path, "services", "failed", 0, null, 0, "collector_failed"));
            _logger?.LogWarning("Evidence bundle service collector failed: {Type}", ex.GetType().Name);
        }
    }

    private void CollectProcesses(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        ref long used,
        long contentLimit,
        bool redact,
        IReadOnlyList<string>? patterns,
        bool hashes)
    {
        const string path = "system/processes.json";
        if (!ModuleEnabled("Processes"))
        {
            items.Add(Item(path, "processes", "skipped", 0, null, 0, "module_disabled"));
            return;
        }

        try
        {
            IReadOnlyList<ProcessSummary> listed = ProcessControl.List(null, null, null, DiagnosticBundleLimits.MaxProcesses);
            bool truncated = listed.Count >= DiagnosticBundleLimits.MaxProcesses;
            StoreText(archive, items, ref used, contentLimit, path, "processes", Json(listed), redact, patterns, hashes, truncate: false, priorReason: truncated ? "result_limit" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            items.Add(Item(path, "processes", "failed", 0, null, 0, "collector_failed"));
            _logger?.LogWarning("Evidence bundle process collector failed: {Type}", ex.GetType().Name);
        }
    }

    private void CollectJob(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        ref long used,
        long contentLimit,
        int index,
        string id,
        bool redact,
        IReadOnlyList<string>? patterns,
        bool hashes)
    {
        string safe = SafeToken(id);
        string prefix = "jobs/" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + "-" + safe;
        string infoPath = prefix + "/info.json";
        OperationResult<JobInfo> info = _jobs.Get(id);
        if (!info.Success)
        {
            items.Add(Item(infoPath, "job", "skipped", 0, null, 0, "job_not_found"));
            return;
        }

        StoreText(archive, items, ref used, contentLimit, infoPath, "job", Json(info.Value), redact, patterns, hashes, truncate: false, priorReason: null);
        string outputPath = prefix + "/output.txt";
        long readBytes = 0;
        bool hasMore = false;
        bool pageTruncated = false;
        bool reachedCap = false;
        StringBuilder text = new();
        while (readBytes < DiagnosticBundleLimits.MaxJobOutputBytes)
        {
            int room = (int)(DiagnosticBundleLimits.MaxJobOutputBytes - readBytes);
            int take = Math.Min(16 * 1024, Math.Max(room, 4));
            OperationResult<JobOutputPage> page;
            try
            {
                page = _jobs.ReadOutput(id, readBytes, take);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                items.Add(Item(outputPath, "job", "failed", 0, null, 0, "job_output_expired"));
                return;
            }

            if (!page.Success)
            {
                string reason = string.IsNullOrWhiteSpace(page.ErrorCode) || page.ErrorCode == "job_not_found"
                    ? "job_output_expired"
                    : page.ErrorCode;
                items.Add(Item(outputPath, "job", "failed", 0, null, 0, reason));
                return;
            }

            if (page.Value is null || page.Value.Text.Length == 0)
            {
                break;
            }

            JobOutputPage output = page.Value;
            int returnedBytes = Encoding.UTF8.GetByteCount(output.Text);
            string chunk = output.Text;
            bool trimmed = false;
            if (returnedBytes > room)
            {
                chunk = TakeUtf8Prefix(output.Text, room);
                trimmed = true;
            }

            if (chunk.Length == 0)
            {
                hasMore = true;
                pageTruncated = true;
                reachedCap = true;
                break;
            }

            text.Append(chunk);
            if (trimmed)
            {
                hasMore = true;
                pageTruncated = true;
                reachedCap = true;
                break;
            }

            if (output.NextOffset <= readBytes)
            {
                break;
            }

            readBytes = output.NextOffset;
            if (readBytes >= DiagnosticBundleLimits.MaxJobOutputBytes)
            {
                hasMore = !output.Completed;
                reachedCap = !output.Completed;
                break;
            }

            if (output.Completed)
            {
                break;
            }
        }

        bool truncated = hasMore || pageTruncated || reachedCap;
        StoreText(archive, items, ref used, contentLimit, outputPath, "job", Encoding.UTF8.GetBytes(text.ToString()), redact, patterns, hashes, truncate: true, priorReason: truncated ? "max_job_output" : null);
    }

    private void CollectFile(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        ref long used,
        long contentLimit,
        int index,
        string requested,
        int maxFileBytes,
        bool redact,
        IReadOnlyList<string>? patterns,
        bool hashes)
    {
        string archivePath = "files/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + SafeToken(FileLeaf(requested));
        if (!ModuleEnabled("Files"))
        {
            items.Add(Item(archivePath, "file", "skipped", 0, null, 0, "module_disabled"));
            return;
        }

        PathCheck located = Guard(requested, RootAccess.Read);
        if (!located.Success)
        {
            items.Add(Item(archivePath, "file", "failed", 0, null, 0, located.ErrorCode ?? "invalid_path"));
            return;
        }

        string full = located.FullPath!;
        if (Directory.Exists(full) || !File.Exists(full))
        {
            items.Add(Item(archivePath, "file", "failed", 0, null, 0, Directory.Exists(full) ? "not_a_file" : "not_found"));
            return;
        }

        try
        {
            using FileStream stream = new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            long remaining = contentLimit - used;
            if (remaining <= 0)
            {
                items.Add(Item(archivePath, "file", "skipped", 0, null, 0, "bundle_budget"));
                return;
            }

            long cap = Math.Min(maxFileBytes, remaining);
            int granted = (int)Math.Min(cap, length);
            byte[] buffer = new byte[granted];
            int read = 0;
            while (read < granted)
            {
                int n = stream.Read(buffer, read, granted - read);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            if (read < buffer.Length)
            {
                buffer = buffer[..read];
            }

            string? reason = length > buffer.Length
                ? buffer.Length >= maxFileBytes ? "max_file_bytes" : "bundle_budget"
                : null;
            StoreText(archive, items, ref used, contentLimit, archivePath, "file", buffer, redact, patterns, hashes, truncate: true, priorReason: reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            items.Add(Item(archivePath, "file", "failed", 0, null, 0, "io_error"));
        }
    }

    private void CollectEvent(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        ref long used,
        long contentLimit,
        int index,
        DiagnosticEventLogSpec spec,
        bool redact,
        IReadOnlyList<string>? patterns,
        bool hashes,
        CancellationToken cancellationToken)
    {
        if (!ModuleEnabled("EventLog"))
        {
            items.Add(Item(EventArchivePath(index, spec.Channel), "event", "skipped", 0, null, 0, "module_disabled"));
            return;
        }

        if (string.IsNullOrWhiteSpace(spec.Channel))
        {
            items.Add(Item(EventArchivePath(index, spec.Channel), "event", "failed", 0, null, 0, "invalid_channel"));
            return;
        }

        // Trim once. EventLogService.Query trims again, so a trailing space must not skip this guard.
        string channel = spec.Channel.Trim();
        string archivePath = EventArchivePath(index, channel);
        if (channel.EndsWith(".evtx", StringComparison.OrdinalIgnoreCase))
        {
            PathCheck located = _roots.ResolveExisting(channel, RootAccess.Read);
            if (!located.Success)
            {
                items.Add(Item(archivePath, "event", "failed", 0, null, 0, located.ErrorCode ?? "invalid_path"));
                return;
            }

            if (IsProtected(located.FullPath!))
            {
                items.Add(Item(archivePath, "event", "failed", 0, null, 0, "access_denied"));
                return;
            }
        }

        if (_events is null)
        {
            items.Add(Item(archivePath, "event", "failed", 0, null, 0, "collector_unavailable"));
            return;
        }

        OperationResult<EventQueryResult> queried = _events.Query(spec with { Channel = channel }, cancellationToken);
        if (!queried.Success)
        {
            items.Add(Item(archivePath, "event", "failed", 0, null, 0, queried.ErrorCode ?? "collector_failed"));
            return;
        }

        string? limitReason = null;
        if (queried.Value!.Truncated || queried.Value.ScanLimitReached)
        {
            limitReason = queried.Value.Truncated && queried.Value.ScanLimitReached
                ? "result_limit_and_scan_limit"
                : queried.Value.Truncated
                    ? "result_limit"
                    : "scan_limit_reached";
        }

        StoreText(archive, items, ref used, contentLimit, archivePath, "event", Json(queried.Value), redact, patterns, hashes, truncate: false, priorReason: limitReason);
    }

    private async Task CollectScreenshotAsync(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        long used,
        long contentLimit,
        DiagnosticBundleRequest request,
        string directory,
        bool hashes,
        CancellationToken cancellationToken)
    {
        const string path = "desktop/screenshot.png";
        if (!ModuleEnabled("Desktop"))
        {
            items.Add(Item(path, "screenshot", "skipped", 0, null, 0, "module_disabled"));
            return;
        }

        if (!_options.Desktop.AllowScreenshots)
        {
            items.Add(Item(path, "screenshot", "skipped", 0, null, 0, "screenshots_disabled"));
            return;
        }

        if (_screenshots is null)
        {
            items.Add(Item(path, "screenshot", "failed", 0, null, 0, "collector_unavailable"));
            return;
        }

        OperationResult<byte[]> captured = await _screenshots.CaptureAsync(
            request.Display,
            request.WindowHandle,
            new DirectoryInfo(directory),
            cancellationToken).ConfigureAwait(false);
        if (!captured.Success || captured.Value is not { Length: > 0 })
        {
            items.Add(Item(path, "screenshot", "failed", 0, null, 0, captured.ErrorCode ?? "screenshot_failed"));
            return;
        }

        long localUsed = used;
        StoreText(archive, items, ref localUsed, contentLimit, path, "screenshot", captured.Value, redact: false, patterns: null, hashes, truncate: false, priorReason: null);
    }

    private void StoreText(
        ZipArchive archive,
        List<DiagnosticBundleItem> items,
        ref long used,
        long contentLimit,
        string archivePath,
        string category,
        byte[] payload,
        bool redact,
        IReadOnlyList<string>? patterns,
        bool hashes,
        bool truncate,
        string? priorReason)
    {
        long remaining = contentLimit - used;
        if (remaining <= 0)
        {
            items.Add(Item(archivePath, category, "skipped", 0, null, 0, "bundle_budget"));
            return;
        }

        byte[] slice = payload;
        string? reason = priorReason;
        if (slice.LongLength > remaining)
        {
            if (!truncate)
            {
                items.Add(Item(archivePath, category, "skipped", 0, null, 0, "bundle_budget"));
                return;
            }

            slice = TrimUtf8(slice, (int)remaining);
            reason = "bundle_budget";
        }

        if (!EvidenceRedactor.TryRedactContent(slice, redact, patterns, out byte[] stored, out int redactions, out string? redactionFailure, out bool isStructuredJson))
        {
            items.Add(Item(archivePath, category, "failed", 0, null, 0, redactionFailure ?? "redaction_timeout"));
            return;
        }

        if (stored.LongLength > contentLimit - used)
        {
            if (isStructuredJson || !truncate)
            {
                items.Add(Item(archivePath, category, "skipped", 0, null, 0, "bundle_budget"));
                return;
            }

            stored = TrimUtf8(stored, (int)(contentLimit - used));
            reason = "bundle_budget";
        }

        if (stored.Length == 0 && payload.Length > 0)
        {
            items.Add(Item(archivePath, category, "skipped", 0, null, 0, "bundle_budget"));
            return;
        }

        WriteEntry(archive, archivePath, stored);
        used += stored.LongLength;
        string status = reason is null ? "collected" : "truncated";
        items.Add(Item(archivePath, category, status, stored.LongLength, hashes ? Hash(stored) : null, redactions, reason));
    }

    private PathCheck Guard(string requested, RootAccess access)
    {
        PathCheck located = _roots.Resolve(requested, access);
        if (!located.Success)
        {
            return located;
        }

        PathCheck stream = FileAccessGuard.Validate(located);
        if (!stream.Success)
        {
            return stream;
        }

        string full = stream.FullPath!;
        if (HasReparse(requested, full))
        {
            return PathCheck.Fail("invalid_path", "Reparse points are not allowed.");
        }

        if (IsProtected(full))
        {
            return PathCheck.Fail("access_denied", "Plugin deployments and the settings file cannot be included in an evidence bundle.");
        }

        return stream;
    }

    private bool HasReparse(string requested, string resolved)
    {
        if (StateDirectories.FindReparsePoint(resolved) is not null)
        {
            return true;
        }

        if (TryUnfollowed(requested, out string unfollowed) && StateDirectories.FindReparsePoint(unfollowed) is not null)
        {
            return true;
        }

        return Path.IsPathFullyQualified(requested) && StateDirectories.FindReparsePoint(requested) is not null;
    }

    private bool TryUnfollowed(string requested, out string combined)
    {
        combined = string.Empty;
        Match match = NamedRoot.Match(requested);
        if (!match.Success)
        {
            return false;
        }

        string name = match.Groups["name"].Value;
        RootDefinition? root = _roots.Roots.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        if (root is null)
        {
            return false;
        }

        string relative = match.Groups["rest"].Value.TrimStart('\\', '/');
        try
        {
            combined = Path.Combine(root.Path, relative);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private bool IsProtected(string fullPath)
    {
        foreach (string protectedPath in new[] { VestigoPaths.PluginDirectory, _options.Plugins.EffectiveRoot, VestigoPaths.SettingsFilePath })
        {
            if (!PathPolicy.TryCanonicalize(protectedPath, out string canonical))
            {
                continue;
            }

            if (PathPolicy.IsInsideRoot(fullPath, canonical) || PathPolicy.IsInsideRoot(canonical, fullPath))
            {
                return true;
            }
        }

        return false;
    }

    private string? SpaceProblem(string directory)
    {
        long? free = _volumes.FreeBytes(directory);
        if (free is null)
        {
            return "disk_space_unknown";
        }

        return free.Value >= _options.Diagnostics.MinBundleFreeBytes ? null : "insufficient_disk_space";
    }

    private bool ModuleEnabled(string name)
    {
        VestigoModule? module = ModuleRegistry.All.FirstOrDefault(candidate => candidate.Name == name);
        return module?.IsEnabled(_options) == true;
    }

    private static bool HasCollector(DiagnosticBundleRequest request) =>
        request.IncludeSystemInfo
        || request.IncludeSoftware
        || request.IncludeServices
        || request.IncludeProcesses
        || request.JobIds is { Count: > 0 }
        || request.Files is { Count: > 0 }
        || request.EventLogs is { Count: > 0 }
        || request.IncludeScreenshot;

    private static string? InvalidLists(DiagnosticBundleRequest request)
    {
        if (request.MaxFileBytes < 1)
        {
            return "maxFileBytes must be positive.";
        }

        if (request.JobIds is { Count: > DiagnosticBundleLimits.MaxJobIds })
        {
            return "jobIds accepts at most 20 ids.";
        }

        if (request.JobIds is not null)
        {
            foreach (string id in request.JobIds)
            {
                if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || id.Contains('\\') || id.Contains("..", StringComparison.Ordinal))
                {
                    return "jobIds entries must be job ids, not paths.";
                }
            }
        }

        if (request.Files is { Count: > DiagnosticBundleLimits.MaxFiles })
        {
            return "files accepts at most 50 paths.";
        }

        if (request.Files is not null && request.Files.Any(path => string.IsNullOrWhiteSpace(path)))
        {
            return "files entries must be paths.";
        }

        if (request.EventLogs is { Count: > DiagnosticBundleLimits.MaxEventLogs })
        {
            return "eventLogs accepts at most 10 channels.";
        }

        if (request.EventLogs is not null && request.EventLogs.Any(spec => spec is null || string.IsNullOrWhiteSpace(spec.Channel)))
        {
            return "eventLogs entries must include a channel.";
        }

        if (request.RedactPatterns is { Count: > DiagnosticBundleLimits.MaxRedactPatterns })
        {
            return "redactPatterns accepts at most 32 literals.";
        }

        if (request.RedactPatterns is not null && request.RedactPatterns.Any(pattern => string.IsNullOrWhiteSpace(pattern)))
        {
            return "redactPatterns entries must be literals.";
        }

        if (request.RedactPatterns is not null && request.RedactPatterns.Any(pattern => pattern.Length > DiagnosticBundleLimits.MaxRedactPatternLength))
        {
            return "Each redactPatterns literal must be at most 256 characters.";
        }

        return null;
    }

    private static void WriteEntry(ZipArchive archive, string path, byte[] bytes)
    {
        ZipArchiveEntry entry = archive.CreateEntry(path.Replace('\\', '/'), CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        stream.Write(bytes);
    }

    private static byte[] Json<T>(T value) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string HashFile(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void Publish(string temporary, string destination, bool overwrite)
    {
        if (File.Exists(destination))
        {
            if (!overwrite)
            {
                throw new IOException("The output file already exists.");
            }

            File.Replace(temporary, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
            return;
        }

        File.Move(temporary, destination);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The job result reports failure. A later retry uses a new temporary name.
        }
    }

    private static byte[] TrimUtf8(byte[] bytes, int length)
    {
        if (length >= bytes.Length)
        {
            return bytes;
        }

        if (length <= 0)
        {
            return [];
        }

        int cut = length;
        int index = length;
        while (index > 0 && (bytes[index - 1] & 0xC0) == 0x80)
        {
            index--;
        }

        if (index > 0)
        {
            byte lead = bytes[index - 1];
            int expected = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
            int have = length - (index - 1);
            if (have < expected)
            {
                cut = index - 1;
            }
        }

        return cut <= 0 ? [] : bytes[..cut];
    }

    private static string TakeUtf8Prefix(string text, int maxBytes)
    {
        if (maxBytes <= 0 || text.Length == 0)
        {
            return string.Empty;
        }

        int bytes = 0;
        int chars = 0;
        while (chars < text.Length)
        {
            int width = text[chars] <= 0x7F
                ? 1
                : char.IsHighSurrogate(text[chars])
                    ? 4
                    : text[chars] <= 0x7FF
                        ? 2
                        : 3;
            if (width == 4 && chars + 1 >= text.Length)
            {
                break;
            }

            if (bytes + width > maxBytes)
            {
                break;
            }

            bytes += width;
            chars += width == 4 ? 2 : 1;
        }

        return text[..chars];
    }

    private static string EventArchivePath(int index, string? channel) =>
        "events/"
        + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)
        + "-"
        + SafeToken(channel ?? string.Empty)
        + ".json";

    private static string FileLeaf(string requested)
    {
        string normalized = requested.Replace('\\', '/');
        int slash = normalized.LastIndexOf('/');
        if (slash >= 0 && slash < normalized.Length - 1)
        {
            return normalized[(slash + 1)..];
        }

        int colon = normalized.IndexOf(':');
        if (colon >= 0 && colon < normalized.Length - 1)
        {
            return normalized[(colon + 1)..];
        }

        return normalized;
    }

    private static string SafeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "item";
        }

        StringBuilder builder = new(Math.Min(value.Length, 80));
        foreach (char character in value)
        {
            if (builder.Length == 80)
            {
                break;
            }

            builder.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' ? character : '_');
        }

        string safe = builder.ToString().Trim('.');
        return safe.Length == 0 ? "item" : safe;
    }

    private static string Version()
    {
        string? informational = typeof(DiagnosticBundleService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational))
        {
            return typeof(DiagnosticBundleService).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
        }

        int plus = informational.IndexOf('+', StringComparison.Ordinal);
        return (plus >= 0 ? informational[..plus] : informational).Trim();
    }

    private static Dictionary<string, int> Count(IReadOnlyList<DiagnosticBundleItem> items)
    {
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        foreach (DiagnosticBundleItem item in items)
        {
            counts[item.Status] = counts.GetValueOrDefault(item.Status) + 1;
        }

        return counts;
    }

    private static DiagnosticBundleItem Item(string path, string category, string status, long bytes, string? sha256, int redactions, string? reason) =>
        new(path, category, status, bytes, sha256, redactions, reason);

    private static CollectDiagnosticBundleResult Pending(JobInfo job, string path, bool stillRunning, bool timedOut) =>
        new(job, path, null, null, null, null, null, stillRunning, timedOut);

    private static OperationResult<CollectDiagnosticBundleResult> Fail(string code, string error) =>
        OperationResult<CollectDiagnosticBundleResult>.Fail(code, error);

    private sealed class BundleOutcome
    {
        public bool Published { get; set; }

        public long Bytes { get; set; }

        public string? Sha256 { get; set; }

        public Dictionary<string, int>? Counts { get; set; }

        public int Redactions { get; set; }
    }

    private sealed record ManifestDocument(
        int SchemaVersion,
        DateTimeOffset CreatedAtUtc,
        string HostName,
        string VestigoVersion,
        bool Redacted,
        int TotalRedactions,
        IReadOnlyDictionary<string, int> ItemCounts,
        IReadOnlyList<DiagnosticBundleItem> Items);

    private sealed record HostIdentityExport(
        string? MachineName,
        string? NetBiosName,
        string? DnsHostName,
        string? DnsDomain,
        string? Fqdn,
        string? OsName,
        string? Edition,
        string? DisplayVersion,
        string? Version,
        int? Build);

    private sealed record BoundedExport<T>(int Total, int Returned, bool Truncated, IReadOnlyList<T> Items);

    private sealed class EventLogDiagnosticSource(EventLogService events) : IDiagnosticEventSource
    {
        public OperationResult<EventQueryResult> Query(DiagnosticEventLogSpec spec, CancellationToken cancellationToken)
        {
            int limit = Math.Clamp(spec.MaxEvents <= 0 ? DiagnosticBundleLimits.DefaultEventCount : spec.MaxEvents, 1, DiagnosticBundleLimits.MaxEventCount);
            EventLogFilter filter = new(Levels: spec.Levels, Since: spec.SinceUtc);
            return events.Query(spec.Channel, filter, xpath: null, messageContains: null, limit, newestFirst: true, includeXml: false, cancellationToken);
        }
    }

    private sealed class DesktopScreenshotSource(DesktopInventory inventory, VestigoOptions options) : IDiagnosticScreenshotSource
    {
        public async Task<OperationResult<byte[]>> CaptureAsync(
            string? display,
            string? windowHandle,
            DirectoryInfo stagingDirectory,
            CancellationToken cancellationToken)
        {
            string target = !string.IsNullOrWhiteSpace(windowHandle)
                ? ScreenCaptureTarget.Window
                : !string.IsNullOrWhiteSpace(display) ? ScreenCaptureTarget.Display : ScreenCaptureTarget.Desktop;
            string fileName = ".vestigo-bundle-" + Guid.NewGuid().ToString("N") + ".png";
            string pngPath = Path.Join(stagingDirectory.FullName, fileName);
            try
            {
                ScreenCaptureRequest request = new(
                    target,
                    string.IsNullOrWhiteSpace(display) ? null : display.Trim(),
                    string.IsNullOrWhiteSpace(windowHandle) ? null : windowHandle.Trim(),
                    [],
                    [],
                    null,
                    null,
                    false,
                    0,
                    true,
                    options.Desktop.MaxScreenshotBytes);
                OperationResult<CapturedScreenshot> captured = await inventory.CaptureAsync(
                    request,
                    pngPath,
                    overwrite: true,
                    elevated: false,
                    cancellationToken).ConfigureAwait(false);
                if (!captured.Success)
                {
                    return captured.FailAs<byte[]>();
                }

                if (!File.Exists(pngPath))
                {
                    return OperationResult<byte[]>.Fail("screenshot_failed", "The screenshot file was not written.");
                }

                byte[] bytes = await File.ReadAllBytesAsync(pngPath, cancellationToken).ConfigureAwait(false);
                return bytes.Length == 0
                    ? OperationResult<byte[]>.Fail("screenshot_failed", "The screenshot file was empty.")
                    : OperationResult<byte[]>.Ok(bytes);
            }
            finally
            {
                TryDelete(pngPath);
            }
        }
    }
}
