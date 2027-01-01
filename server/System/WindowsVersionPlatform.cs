using System.Globalization;
using System.Net;

using Microsoft.Win32;

using Nefarius.Utilities.WindowsVersion.Exceptions;
using Nefarius.Utilities.WindowsVersion.Util;

using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.SystemInformation;

namespace Vestigo.SystemInfo;

/// <summary>Reads and writes host state through <c>Nefarius.Utilities.WindowsVersion</c>.</summary>
public sealed class WindowsVersionPlatform : ISystemPlatform
{
    public string MachineName => Environment.MachineName;

    public string? NetBiosName => OperatingSystem.IsWindows()
        ? ReadPhysicalName(COMPUTER_NAME_FORMAT.ComputerNamePhysicalNetBIOS) ?? Environment.MachineName
        : Environment.MachineName;

    public string? DnsHostName => OperatingSystem.IsWindows()
        ? ReadPhysicalName(COMPUTER_NAME_FORMAT.ComputerNamePhysicalDnsHostname) ?? SafeHostName()
        : SafeHostName();

    public string? DnsDomain => OperatingSystem.IsWindows()
        ? NormalizeDnsDomain(ReadPhysicalName(COMPUTER_NAME_FORMAT.ComputerNamePhysicalDnsDomain))
        : null;

    public string? Fqdn => ComposeFqdn(
        OperatingSystem.IsWindows()
            ? ReadPhysicalName(COMPUTER_NAME_FORMAT.ComputerNamePhysicalDnsFullyQualified)
            : null,
        DnsHostName,
        DnsDomain);

    public string Name => OsVersionInfo.Name;

    public string Edition => OsVersionInfo.Edition;

    public string DisplayVersion => OsVersionInfo.DisplayVersion ?? string.Empty;

    public string VersionString => OsVersionInfo.VersionString;

    public int MajorVersion => OsVersionInfo.MajorVersion;

    public int MinorVersion => OsVersionInfo.MinorVersion;

    public int? BuildVersion => OsVersionInfo.BuildVersion;

    public int RevisionVersion => OsVersionInfo.RevisionVersion;

    public bool IsWindows11 => OsVersionInfo.IsWindows11;

    public bool IsWindowsServer => OsVersionInfo.IsWindowsServer;

    public bool IsGrandfathered => OsUpgradeDetection.IsGrandfathered;

    public bool IsUacDisabled => OsVersionInfo.IsUacDisabled;

    public string OsBits => FormatSoftwareArchitecture(ArchitectureInfo.OsBits);

    public string ProcessorBits => FormatProcessorArchitecture(ArchitectureInfo.ProcessorBits);

    public bool IsArm64 => ArchitectureInfo.IsArm64;

    public bool IsRunningInUefiMode => UefiHelper.IsRunningInUefiMode;

    public bool? IsSecureBootEnabled
    {
        get
        {
            object? value = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecureBoot\State",
                "UEFISecureBootEnabled",
                null);
            return ReadSecureBoot(value, UefiHelper.IsRunningInUefiMode);
        }
    }

    /// <summary>
    ///     Secure Boot is unknown on legacy firmware or when the firmware state value is missing.
    ///     The library's <c>UefiHelper.IsSecureBootEnabled</c> treats a missing value as <c>false</c>.
    /// </summary>
    internal static bool? ReadSecureBoot(object? registryValue, bool uefi)
    {
        if (!uefi || registryValue is null)
        {
            return null;
        }

        return Convert.ToInt32(registryValue, CultureInfo.InvariantCulture) > 0;
    }

    public bool TestSigningConfigured => BcdHelper.AllowPrereleaseSignatures;

    public bool TestSigningActive => CodeIntegrityHelper.IsTestSignEnabled;

    public bool WhqlDeveloperTestMode => CodeIntegrityPolicyHelper.WhqlDeveloperTestMode;

    public void SetTestSigning(bool enabled)
    {
        try
        {
            BcdHelper.AllowPrereleaseSignatures = enabled;
        }
        catch (BcdAlterAllowPrereleaseSignaturesFailedException exception)
        {
            throw new BcdWriteFailedException(exception.Message, exception);
        }
    }

    public void SetWhqlDeveloperTestMode(bool enabled) =>
        CodeIntegrityPolicyHelper.WhqlDeveloperTestMode = enabled;

    public UacSettings ReadUac()
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
        if (key is null)
        {
            return new UacSettings(null, null, null, null);
        }

        return new UacSettings(
            ReadEnableLua(key.GetValue("EnableLUA")),
            ReadDword(key.GetValue("ConsentPromptBehaviorAdmin")),
            ReadDword(key.GetValue("ConsentPromptBehaviorUser")),
            ReadDword(key.GetValue("PromptOnSecureDesktop")));
    }

    public void WriteUac(UacSettings settings)
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System",
            writable: true);
        if (key is null)
        {
            throw new InvalidOperationException("The UAC policy registry key could not be opened.");
        }

        WriteDword(key, "EnableLUA", settings.EnableLua is { } lua ? lua ? 1 : 0 : null);
        WriteDword(key, "ConsentPromptBehaviorAdmin", settings.ConsentPromptBehaviorAdmin);
        WriteDword(key, "ConsentPromptBehaviorUser", settings.ConsentPromptBehaviorUser);
        WriteDword(key, "PromptOnSecureDesktop", settings.PromptOnSecureDesktop);
    }

    internal static bool? ReadEnableLua(object? value)
    {
        int? dword = ReadDword(value);
        return dword is { } flag ? flag != 0 : null;
    }

    internal static int? ReadDword(object? value)
    {
        if (value is null)
        {
            return null;
        }

        try
        {
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteDword(RegistryKey key, string name, int? value)
    {
        if (value is { } dword)
        {
            key.SetValue(name, dword, RegistryValueKind.DWord);
        }
    }

    /// <summary>Empty and whitespace primary DNS suffixes stay null.</summary>
    internal static string? NormalizeDnsDomain(string? domain) =>
        string.IsNullOrWhiteSpace(domain) ? null : domain.Trim();

    /// <summary>
    ///     Uses the reported FQDN. Otherwise joins a non-empty domain, or returns the host name alone.
    /// </summary>
    internal static string? ComposeFqdn(string? reported, string? hostName, string? domain)
    {
        if (!string.IsNullOrWhiteSpace(reported))
        {
            return reported.Trim();
        }

        if (string.IsNullOrWhiteSpace(hostName))
        {
            return null;
        }

        string host = hostName.Trim();
        string? dnsDomain = NormalizeDnsDomain(domain);
        return dnsDomain is null ? host : host + "." + dnsDomain;
    }

    private static string? SafeHostName()
    {
        try
        {
            string name = Dns.GetHostName();
            return string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Environment.MachineName;
        }
    }

    /// <summary>
    ///     <c>GetComputerNameEx</c> physical name. The size query includes the terminating null;
    ///     a successful copy does not. Empty results are null so callers can fall back.
    /// </summary>
    private static unsafe string? ReadPhysicalName(COMPUTER_NAME_FORMAT format)
    {
        uint size = 0;
        _ = PInvoke.GetComputerNameEx(format, default, &size);
        if (size is 0 or > 256)
        {
            return null;
        }

        char* buffer = stackalloc char[(int)size];
        if (!PInvoke.GetComputerNameEx(format, new PWSTR(buffer), &size) || size is 0 or > 256)
        {
            return null;
        }

        string value = new(buffer, 0, (int)size);
        int nul = value.IndexOf('\0');
        if (nul >= 0)
        {
            value = value[..nul];
        }

        value = value.Trim();
        return value.Length == 0 ? null : value;
    }

    internal static string FormatSoftwareArchitecture(SoftwareArchitecture bits) => bits switch
    {
        SoftwareArchitecture.Bit32 => "32",
        SoftwareArchitecture.Bit64 => "64",
        _ => "unknown"
    };

    internal static string FormatProcessorArchitecture(ProcessorArchitecture bits) => bits switch
    {
        ProcessorArchitecture.Bit32 => "32",
        ProcessorArchitecture.Bit64 => "64",
        ProcessorArchitecture.Itanium64 => "itanium64",
        ProcessorArchitecture.Arm64 => "arm64",
        _ => "unknown"
    };
}
