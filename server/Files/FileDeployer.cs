using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Vestigo.Files;

/// <summary>
///     Schedules file operations that Windows performs at the next reboot (<c>MoveFileEx</c> with
///     <c>MOVEFILE_DELAY_UNTIL_REBOOT</c>). Behind an interface so tests do not touch the registry.
/// </summary>
public interface IRebootScheduler
{
    /// <summary>Deletes <paramref name="path" /> at reboot. Returns 0 or a Win32 error code.</summary>
    int ScheduleDelete(string path);

    /// <summary>Moves <paramref name="source" /> over <paramref name="destination" /> at reboot. Returns 0 or a Win32 error code.</summary>
    int ScheduleReplace(string source, string destination);
}

/// <summary>What to store and how to treat an existing target.</summary>
public sealed record DeployRequest(
    string TargetPath,
    bool Overwrite = false,
    bool DeferToReboot = false,
    long MaxBytes = long.MaxValue,
    string? ExpectedSha256 = null,
    bool RejectIfPresent = false);

/// <summary>Which file is at the target after a failed commit. Callers use this to restore permissions without reopening a locked file.</summary>
public enum DeployCommitDisposition
{
    /// <summary>The pre-replace file instance is still at the target path.</summary>
    OriginalRemains,

    /// <summary>The staged bytes were moved onto the target even though the commit returned failure.</summary>
    SnapshotPublished,

    /// <summary>The target is missing or is a different file, and the staged bytes were not published there.</summary>
    OriginalMissing
}

/// <summary>
///     Failed-commit record. <see cref="Instance" /> is the file observed at the target when that identity could be read.
///     A null instance with <see cref="DeployCommitDisposition.OriginalRemains" /> means the path could not be opened,
///     which is what an exclusive lock looks like.
/// </summary>
public readonly record struct DeployCommitReport(
    DeployCommitDisposition Disposition,
    FileInstanceIdentity? Instance,
    string? Location = null);

/// <summary>Outcome of a deployment. AsideFile is the renamed previous file when the target was locked; AsideCleanup is scheduled_on_reboot or failed.</summary>
public sealed record DeployResult(
    string FullPath,
    long Size,
    string Sha256,
    bool ReplacedExisting,
    bool RebootRequired,
    string? AsideFile = null,
    string? AsideCleanup = null,
    FileInstanceIdentity? PublishedInstance = null);

/// <summary>
///     Streams content to a temporary file next to the target, verifies size and hash, then commits with an
///     atomic replace. A locked target is renamed aside (running images can be renamed but not overwritten)
///     or, on request, replaced at the next reboot.
/// </summary>
public sealed partial class FileDeployer(IRebootScheduler scheduler, ILogger<FileDeployer>? logger = null)
{
    /// <summary>Atomic replace step. Tests substitute a failing one to exercise the rename-aside fallback.</summary>
    internal Action<string, string> ReplaceFile { get; init; } =
        (source, target) => File.Replace(source, target, null, ignoreMetadataErrors: true);

    /// <summary>Runs after staging and before the target is replaced. Tests use it to fail a prepared restore.</summary>
    internal Action? BeforeReplaceAttempt { get; init; }

    /// <summary>Runs after preparation and before the commit chooses a new file or a replacement.</summary>
    internal Action? BeforeCommit { get; init; }

    /// <summary>Runs after the original was renamed aside and before the staged file takes its place.</summary>
    internal Action? BeforeStagedMove { get; init; }

    private const string TempPrefix = ".vestigo-upload-";

    public async Task<OperationResult<DeployResult>> DeployAsync(
        Stream content,
        DeployRequest request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<string?>>? confirmBeforeCommit = null,
        Func<string, FileStream>? createStagedFile = null,
        Func<string, CancellationToken, Task<string?>>? prepareStagedBeforeCommit = null,
        Action<string, FileInstanceIdentity?>? beforeCleanupStagedFile = null,
        Action<DeployCommitReport>? reportCommitFailure = null,
        Func<string?>? confirmPreparedTarget = null)
    {
        string? expected = null;
        if (request.ExpectedSha256 is not null)
        {
            expected = request.ExpectedSha256.Trim();
            if (!Sha256Pattern().IsMatch(expected))
            {
                return Fail("invalid_hash", "Expected SHA-256 must be 64 hexadecimal characters.");
            }

            expected = expected.ToUpperInvariant();
        }

        string target = Path.GetFullPath(request.TargetPath);
        string? directory = Path.GetDirectoryName(target);
        if (directory is null)
        {
            return Fail("invalid_path", "Target needs a file name.");
        }

        if (Directory.Exists(target))
        {
            return Fail("is_directory", $"Target is a directory: '{target}'.");
        }

        bool existed = File.Exists(target);
        if (existed && !request.Overwrite)
        {
            return Fail("already_exists", $"File already exists: '{target}'. Pass overwrite=true to replace it.");
        }

        string temp = Path.Combine(directory, TempPrefix + Guid.NewGuid().ToString("N") + ".tmp");
        bool keepTemp = false;
        FileInstanceIdentity? identityBeforeReplace = null;
        FileInstanceIdentity? stagedIdentity = null;
        bool replacementAttempted = false;
        try
        {
            Directory.CreateDirectory(directory);

            long size;
            string hash;
            using (IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using FileStream output = createStagedFile is not null
                    ? createStagedFile(temp)
                    : new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                byte[] buffer = new byte[81920];
                size = 0;
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > request.MaxBytes)
                    {
                        return Fail("too_large", $"Content exceeds the {request.MaxBytes} byte limit.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                hash = Convert.ToHexString(hasher.GetHashAndReset());
                stagedIdentity = ReadIdentity(output);
            }

            if (expected is not null && !string.Equals(expected, hash, StringComparison.Ordinal))
            {
                return Fail("hash_mismatch", $"SHA-256 mismatch: expected {expected}, received {hash}. Nothing was written.");
            }

            OperationResult<DeployResult>? rejected = await RejectIfChangedAsync().ConfigureAwait(false);
            if (rejected is not null)
            {
                return rejected;
            }

            if (prepareStagedBeforeCommit is not null)
            {
                string? prepareFailure = await prepareStagedBeforeCommit(temp, cancellationToken).ConfigureAwait(false);
                if (prepareFailure is not null)
                {
                    return Fail("stage_prepare_failed", prepareFailure);
                }
            }

            // Preparation can change the gap after the first check. Compare the live token again
            // before any replacement.
            rejected = await RejectIfChangedAsync().ConfigureAwait(false);
            if (rejected is not null)
            {
                return rejected;
            }

            BeforeCommit?.Invoke();
            existed = File.Exists(target);
            if (request.RejectIfPresent && existed)
            {
                return Fail("conflict", "The target appeared after confirmation and was left unchanged.");
            }

            if (!existed)
            {
                // A prepared file that is no longer at this path must not be treated as a fresh create.
                // Publishing here would report success while the restricted original remains elsewhere.
                if (confirmPreparedTarget is not null)
                {
                    string? preparedDenial = confirmPreparedTarget();
                    if (preparedDenial is not null)
                    {
                        return Fail("conflict", preparedDenial);
                    }
                }

                try
                {
                    File.Move(temp, target, overwrite: false);
                    return Ok(new DeployResult(target, size, hash, false, false, PublishedInstance: stagedIdentity));
                }
                catch (IOException) when (File.Exists(target))
                {
                    if (!request.Overwrite || request.RejectIfPresent)
                    {
                        return Fail(
                            request.RejectIfPresent ? "conflict" : "already_exists",
                            request.RejectIfPresent
                                ? "The target appeared after confirmation and was left unchanged."
                                : $"File already exists: '{target}'. Pass overwrite=true to replace it.");
                    }

                    existed = true;
                }
            }

            if (request.DeferToReboot)
            {
                int error = scheduler.ScheduleReplace(temp, target);
                if (error != 0)
                {
                    return Fail("reboot_schedule_failed", $"Could not schedule the replacement for reboot: {ErrorText(error)}");
                }

                keepTemp = true;
                return Ok(new DeployResult(target, size, hash, true, true));
            }

            (long Length, DateTime LastWriteUtc)? beforeReplace = TryReadReplaceStamp(target);
            identityBeforeReplace = ReadIdentity(target);
            BeforeReplaceAttempt?.Invoke();
            if (confirmPreparedTarget is not null)
            {
                string? preparedDenial = confirmPreparedTarget();
                if (preparedDenial is not null)
                {
                    return Fail("conflict", preparedDenial);
                }
            }

            replacementAttempted = true;
            try
            {
                ReplaceFile(temp, target);
                return Ok(new DeployResult(target, size, hash, true, false, PublishedInstance: stagedIdentity));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogInformation(ex, "Replace of {Target} failed; renaming the old file aside", target);
                if (!ReplaceLeftTargetUntouched(target, beforeReplace))
                {
                    // Replace already removed or changed the target. Do not ask the live-file
                    // guard again: it would see the altered file and report conflict.
                    return FailAfterPartialReplace(temp, target, ex, identityBeforeReplace);
                }
            }

            return MoveAside(temp, target, size, hash, stagedIdentity, identityBeforeReplace, reportCommitFailure);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Staging, hashing, and preparation run before any replacement. Those failures leave the
            // original file in place. SnapshotPublished is reported only after the staged file is moved.
            reportCommitFailure?.Invoke(replacementAttempted
                ? ClassifyUnexpectedCommitFailure(target, identityBeforeReplace)
                : ClassifyBeforeReplacement(target));
            return Fail("io_error", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (!keepTemp && !TryDelete(temp) && beforeCleanupStagedFile is not null && File.Exists(temp))
            {
                try
                {
                    beforeCleanupStagedFile(temp, stagedIdentity);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort permission relaxation before retrying temp cleanup.
                }

                TryDelete(temp);
            }
        }

        async Task<OperationResult<DeployResult>?> RejectIfChangedAsync()
        {
            if (confirmBeforeCommit is null)
            {
                return null;
            }

            string? denial = await confirmBeforeCommit(cancellationToken).ConfigureAwait(false);
            return denial is null ? null : Fail("conflict", denial);
        }

        OperationResult<DeployResult> FailAfterPartialReplace(
            string staged,
            string destination,
            Exception failure,
            FileInstanceIdentity? identityBeforeReplace)
        {
            if (!File.Exists(destination) && File.Exists(staged))
            {
                // A same-volume move keeps this id. Reading the path now would name whatever file
                // a later writer had put at the stage name. The id was taken from the open handle.
                try
                {
                    File.Move(staged, destination);
                    reportCommitFailure?.Invoke(new DeployCommitReport(
                        DeployCommitDisposition.SnapshotPublished,
                        stagedIdentity));
                }
                catch (Exception move) when (move is IOException or UnauthorizedAccessException)
                {
                    keepTemp = true;
                    reportCommitFailure?.Invoke(new DeployCommitReport(DeployCommitDisposition.OriginalMissing, null));
                    return Fail(
                        "io_error",
                        $"Replace removed '{destination}' ({failure.GetType().Name}: {failure.Message}). The replacement remains at '{staged}'.");
                }

                return Fail("io_error", $"{failure.GetType().Name}: {failure.Message}");
            }

            keepTemp = true;
            // Length and last-write time do not identify the file. An in-place edit keeps the same
            // instance and is still the original; a different file at this path is not. A failed
            // re-read does not mean the original was replaced.
            reportCommitFailure?.Invoke(ClassifyExistingTarget(identityBeforeReplace, ReadIdentity(destination)));
            return Fail(
                "io_error",
                $"{failure.GetType().Name}: {failure.Message} The replacement remains at '{staged}'.");
        }
    }

    private static (long Length, DateTime LastWriteUtc)? TryReadReplaceStamp(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            FileInfo info = new(path);
            return (info.Length, info.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool ReplaceLeftTargetUntouched(string path, (long Length, DateTime LastWriteUtc)? before)
    {
        try
        {
            if (before is null)
            {
                return !File.Exists(path);
            }

            if (!File.Exists(path))
            {
                return false;
            }

            FileInfo info = new(path);
            return info.Length == before.Value.Length && info.LastWriteTimeUtc == before.Value.LastWriteUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static DeployCommitReport ClassifyUnexpectedCommitFailure(
        string target,
        FileInstanceIdentity? identityBeforeReplace)
    {
        bool targetExists = false;
        try
        {
            targetExists = File.Exists(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DeployCommitReport(DeployCommitDisposition.OriginalMissing, null);
        }

        if (targetExists)
        {
            return ClassifyExistingTarget(identityBeforeReplace, ReadIdentity(target));
        }

        return new DeployCommitReport(DeployCommitDisposition.OriginalMissing, null);
    }

    private static DeployCommitReport ClassifyBeforeReplacement(string target)
    {
        bool exists = false;
        try
        {
            exists = File.Exists(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DeployCommitReport(DeployCommitDisposition.OriginalMissing, null);
        }

        return exists
            ? new DeployCommitReport(DeployCommitDisposition.OriginalRemains, ReadIdentity(target))
            : new DeployCommitReport(DeployCommitDisposition.OriginalMissing, null);
    }

    private static DeployCommitReport ClassifyExistingTarget(
        FileInstanceIdentity? before,
        FileInstanceIdentity? now)
    {
        if (before is { } prior && now is { } observed && observed != prior)
        {
            return new DeployCommitReport(DeployCommitDisposition.OriginalMissing, null);
        }

        if (before is null && now is not null)
        {
            return new DeployCommitReport(DeployCommitDisposition.OriginalMissing, null);
        }

        return new DeployCommitReport(DeployCommitDisposition.OriginalRemains, now ?? before);
    }

    private static FileInstanceIdentity? ReadIdentity(string path) =>
        FileInstanceIdentity.TryRead(path, out FileInstanceIdentity identity) ? identity : null;

    private static FileInstanceIdentity? ReadIdentity(FileStream stream)
    {
        try
        {
            return FileInstanceIdentity.TryRead(stream.SafeFileHandle, out FileInstanceIdentity identity)
                ? identity
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private OperationResult<DeployResult> MoveAside(
        string temp,
        string target,
        long size,
        string hash,
        FileInstanceIdentity? stagedIdentity,
        FileInstanceIdentity? identityBeforeReplace,
        Action<DeployCommitReport>? reportCommitFailure)
    {
        string aside = $"{target}.vestigo-old-{Guid.NewGuid():N}";
        FileInstanceIdentity? beforeMove = ReadIdentity(target);
        if (identityBeforeReplace is { } prepared
            && beforeMove is { } current
            && current != prepared)
        {
            // A readable identity that differs is a different file. An identity that cannot be
            // read is not that proof: a locked file can still be renamed aside.
            reportCommitFailure?.Invoke(new DeployCommitReport(DeployCommitDisposition.OriginalMissing, null));
            return Fail(
                "conflict",
                "The existing file changed after it was confirmed, so it was left unchanged.");
        }

        try
        {
            File.Move(target, aside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reportCommitFailure?.Invoke(ClassifyExistingTarget(beforeMove ?? identityBeforeReplace, ReadIdentity(target)));
            return Fail(
                "file_locked",
                $"'{target}' is locked and cannot be renamed ({ex.Message}). Retry with deferToReboot=true to replace it at the next reboot.");
        }

        BeforeStagedMove?.Invoke();
        try
        {
            File.Move(temp, target, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool restored = false;
            try
            {
                File.Move(aside, target);
                restored = true;
            }
            catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
            {
                logger?.LogError(restore, "Could not restore {Target} from {Aside}", target, aside);
            }

            reportCommitFailure?.Invoke(restored
                ? new DeployCommitReport(DeployCommitDisposition.OriginalRemains, ReadIdentity(target) ?? beforeMove)
                : new DeployCommitReport(DeployCommitDisposition.OriginalRemains, beforeMove, aside));
            return Fail("io_error", $"Could not move the new file into place: {ex.Message}");
        }

        string cleanup;
        if (TryDelete(aside))
        {
            cleanup = "deleted";
            aside = string.Empty;
        }
        else if (scheduler.ScheduleDelete(aside) == 0)
        {
            cleanup = "scheduled_on_reboot";
        }
        else
        {
            cleanup = "failed";
        }

        return Ok(new DeployResult(
            target,
            size,
            hash,
            true,
            false,
            aside.Length == 0 ? null : aside,
            aside.Length == 0 ? null : cleanup,
            stagedIdentity));
    }

    internal static string ErrorText(int error) => $"{System.Runtime.InteropServices.Marshal.GetPInvokeErrorMessage(error)} (Win32 {error})";

    private static OperationResult<DeployResult> Ok(DeployResult value) => OperationResult<DeployResult>.Ok(value);

    private static OperationResult<DeployResult> Fail(string code, string message) =>
        OperationResult<DeployResult>.Fail(code, message);

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();
}
