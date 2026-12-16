namespace Vestigo.ConfigSnapshots;

/// <summary>
///     Limits for named file snapshots, bound from <c>Vestigo:ConfigSnapshots</c>.
/// </summary>
public sealed class ConfigSnapshotsOptions
{
    public const string SectionName = "ConfigSnapshots";

    /// <summary>Most snapshots kept after expired ones are removed.</summary>
    public int MaxSnapshots { get; set; } = 32;

    /// <summary>Most files stored in one snapshot, including files that were absent.</summary>
    public int MaxFilesPerSnapshot { get; set; } = 64;

    /// <summary>Largest total of file bytes copied into one snapshot. The manifest is not counted.</summary>
    public long MaxSnapshotBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>Lifetime used when a snapshot does not specify one.</summary>
    public TimeSpan DefaultTtl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Longest lifetime a snapshot may request.</summary>
    public TimeSpan MaxTtl { get; set; } = TimeSpan.FromDays(7);

    public void Validate()
    {
        if (MaxSnapshots is < 1 or > 512)
        {
            throw new InvalidOperationException("Vestigo:ConfigSnapshots:MaxSnapshots must be between 1 and 512.");
        }

        if (MaxFilesPerSnapshot is < 1 or > 512)
        {
            throw new InvalidOperationException("Vestigo:ConfigSnapshots:MaxFilesPerSnapshot must be between 1 and 512.");
        }

        if (MaxSnapshotBytes is < 1024 or > 1024L * 1024 * 1024)
        {
            throw new InvalidOperationException("Vestigo:ConfigSnapshots:MaxSnapshotBytes must be between 1024 and 1073741824.");
        }

        if (DefaultTtl < TimeSpan.FromMinutes(1) || DefaultTtl > TimeSpan.FromDays(7))
        {
            throw new InvalidOperationException("Vestigo:ConfigSnapshots:DefaultTtl must be between 1 minute and 7 days.");
        }

        if (MaxTtl < DefaultTtl || MaxTtl > TimeSpan.FromDays(30))
        {
            throw new InvalidOperationException("Vestigo:ConfigSnapshots:MaxTtl must be at least DefaultTtl and at most 30 days.");
        }
    }
}
