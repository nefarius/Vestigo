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

    /// <summary>
    ///     Creates a new staging file with a protected creator-only discretionary ACL so bytes copied out of
    ///     the spool are never exposed through an ancestor directory's inherited permissions before commit.
    /// </summary>
    FileStream CreateProtectedStageFile(string fullPath)
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(fullPath, options);
    }

    /// <summary>
    ///     Restricts an existing file to the same protected creator-only discretionary ACL used for staging
    ///     (for example before replacing a file whose live ACL was widened, or before cleaning up a locked stage).
    /// </summary>
    bool TryApplyPrivateProtection(string fullPath) => true;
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

    public FileStream CreateProtectedStageFile(string fullPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FileStream(
                fullPath,
                new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 81920,
                    Options = FileOptions.Asynchronous,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
        }

        return CreateProtectedStageWindows(fullPath);
    }

    public bool TryApplyPrivateProtection(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !OperatingSystem.IsWindows())
        {
            return true;
        }

        return TryApplyPrivateProtectionWindows(fullPath);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateProtectedStageWindows(string fullPath)
    {
        FileSecurity security = BuildPrivateFileSecurity();
        return FileSystemAclExtensions.Create(
            new FileInfo(fullPath),
            FileMode.CreateNew,
            FileSystemRights.Write
            | FileSystemRights.ReadAttributes
            | FileSystemRights.WriteAttributes
            | FileSystemRights.ReadPermissions
            | FileSystemRights.ChangePermissions
            | FileSystemRights.Delete,
            FileShare.None,
            81920,
            FileOptions.Asynchronous,
            security);
    }

    [SupportedOSPlatform("windows")]
    private static bool TryApplyPrivateProtectionWindows(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath))
            {
                return false;
            }

            new FileInfo(fullPath).SetAccessControl(BuildPrivateFileSecurity());
            return true;
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity BuildPrivateFileSecurity()
    {
        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        SecurityIdentifier system = new(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
        try
        {
            using WindowsIdentity current = WindowsIdentity.GetCurrent();
            if (current.User is { } user && user != system && user != admins)
            {
                security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            }
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            // SYSTEM and Administrators remain granted.
        }

        return security;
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
