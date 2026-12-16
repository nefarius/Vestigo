namespace Vestigo.SystemInfo;

/// <summary>Registry values under <c>HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System</c>.</summary>
public sealed record UacSettings(
    bool? EnableLua,
    int? ConsentPromptBehaviorAdmin,
    int? ConsentPromptBehaviorUser,
    int? PromptOnSecureDesktop);

/// <summary>
///     Host OS and boot-security probes. Tests replace the Windows implementation.
/// </summary>
public interface ISystemPlatform
{
    string MachineName { get; }

    /// <summary>Physical NetBIOS name. Defaults to <see cref="MachineName" /> so test doubles stay source-compatible.</summary>
    string? NetBiosName => MachineName;

    /// <summary>Physical DNS host name, or null when the platform does not supply one.</summary>
    string? DnsHostName => null;

    /// <summary>Physical DNS domain (primary DNS suffix). Null when no suffix is configured or available, or when the platform does not supply one.</summary>
    string? DnsDomain => null;

    /// <summary>Physical DNS fully qualified name, or null when the platform does not supply one. The Windows implementation falls back to <see cref="DnsHostName" /> when no suffix is available.</summary>
    string? Fqdn => null;

    string Name { get; }

    string Edition { get; }

    string DisplayVersion { get; }

    string VersionString { get; }

    int MajorVersion { get; }

    int MinorVersion { get; }

    int? BuildVersion { get; }

    int RevisionVersion { get; }

    bool IsWindows11 { get; }

    bool IsWindowsServer { get; }

    bool IsGrandfathered { get; }

    bool IsUacDisabled { get; }

    string OsBits { get; }

    string ProcessorBits { get; }

    bool IsArm64 { get; }

    bool IsRunningInUefiMode { get; }

    bool? IsSecureBootEnabled { get; }

    bool TestSigningConfigured { get; }

    bool TestSigningActive { get; }

    bool WhqlDeveloperTestMode { get; }

    void SetTestSigning(bool enabled);

    void SetWhqlDeveloperTestMode(bool enabled);

    UacSettings ReadUac();

    void WriteUac(UacSettings settings);
}
