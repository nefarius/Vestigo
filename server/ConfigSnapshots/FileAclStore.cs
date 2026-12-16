using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Vestigo.ConfigSnapshots;

/// <summary>Reads and restores a file's discretionary ACL as SDDL. Callers must not log the returned string.</summary>
public interface IFileAclStore
{
    /// <summary>Security descriptor for the file, or null when it cannot be read.</summary>
    string? ReadSddl(string fullPath);

    /// <summary>Replaces the file's discretionary ACL. Returns false without throwing when the platform cannot apply it.</summary>
    bool TryApplySddl(string fullPath, string sddl, out string? error);
}

/// <summary>
///     Windows ACL adapter. Non-Windows hosts return null and false so tests can run without
///     <see cref="PlatformNotSupportedException" />.
/// </summary>
public sealed class WindowsFileAclStore : IFileAclStore
{
    public string? ReadSddl(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !OperatingSystem.IsWindows())
        {
            return null;
        }

        return ReadWindows(fullPath);
    }

    public bool TryApplySddl(string fullPath, string sddl, out string? error)
    {
        if (!OperatingSystem.IsWindows())
        {
            error = "Security descriptors are only applied on Windows.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(sddl))
        {
            error = "A file path and security descriptor are required.";
            return false;
        }

        return TryApplyWindows(fullPath, sddl, out error);
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadWindows(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath))
            {
                return null;
            }

            return new FileInfo(fullPath).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryApplyWindows(string fullPath, string sddl, out string? error)
    {
        try
        {
            FileSecurity security = new();
            security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            new FileInfo(fullPath).SetAccessControl(security);
            error = null;
            return true;
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            error = "Security descriptor could not be restored.";
            return false;
        }
    }

    private static bool IsAclFailure(Exception ex) =>
        ex is UnauthorizedAccessException
            or PlatformNotSupportedException
            or IOException
            or InvalidOperationException
            or ArgumentException
            or NotSupportedException
            or System.Security.SecurityException
            or IdentityNotMappedException
            or PrivilegeNotHeldException;
}
