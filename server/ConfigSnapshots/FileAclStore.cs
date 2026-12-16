using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

using Microsoft.Win32.SafeHandles;

using Vestigo.Files;

using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Security.Authorization;
using Windows.Win32.Storage.FileSystem;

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

    /// <summary>
    ///     Reads the discretionary ACL and the file identity together. The default reads them by path.
    ///     Windows opens the file once so a replacement between the two reads cannot pair the old ACL with a new file.
    /// </summary>
    bool TryReadSddlAndIdentity(string fullPath, out string? sddl, out FileInstanceIdentity? identity)
    {
        sddl = ReadSddl(fullPath);
        identity = FileInstanceIdentity.TryRead(fullPath, out FileInstanceIdentity id) ? id : null;
        return sddl is not null || identity is not null;
    }

    /// <summary>
    ///     Applies the private ACL only when <paramref name="fullPath" /> is still <paramref name="expected" />.
    /// </summary>
    bool TryApplyPrivateProtectionToInstance(string fullPath, FileInstanceIdentity expected)
    {
        if (!FileInstanceIdentity.TryRead(fullPath, out FileInstanceIdentity now) || now != expected)
        {
            return false;
        }

        return TryApplyPrivateProtection(fullPath);
    }

    /// <summary>
    ///     Writes <paramref name="sddl" /> only when <paramref name="fullPath" /> is still <paramref name="expected" />.
    ///     The default checks the identity and then writes by path. Windows writes through the handle that confirmed it.
    /// </summary>
    bool TryApplySddlToInstance(string fullPath, string sddl, FileInstanceIdentity expected, out string? error)
    {
        // An unreadable path is not proof that the saved file is still there, so this does not
        // fall back to a path write.
        if (!FileInstanceIdentity.TryRead(fullPath, out FileInstanceIdentity now) || now != expected)
        {
            error = "The file at the path is a different file.";
            return false;
        }

        return TryApplySddl(fullPath, sddl, out error);
    }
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

    public bool TryReadSddlAndIdentity(string fullPath, out string? sddl, out FileInstanceIdentity? identity)
    {
        sddl = null;
        identity = null;
        if (string.IsNullOrWhiteSpace(fullPath) || !OperatingSystem.IsWindows())
        {
            return false;
        }

        return TryReadSddlAndIdentityWindows(fullPath, out sddl, out identity);
    }

    public bool TryApplyPrivateProtectionToInstance(string fullPath, FileInstanceIdentity expected)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !OperatingSystem.IsWindows())
        {
            return true;
        }

        return TryApplyPrivateProtectionToInstanceWindows(fullPath, expected);
    }

    public bool TryApplySddlToInstance(string fullPath, string sddl, FileInstanceIdentity expected, out string? error)
    {
        if (!OperatingSystem.IsWindows())
        {
            error = "Security descriptors are only applied on Windows.";
            return false;
        }

        return TryApplySddlToInstanceWindows(fullPath, sddl, expected, out error);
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

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool TryReadSddlAndIdentityWindows(
        string fullPath,
        out string? sddl,
        out FileInstanceIdentity? identity)
    {
        sddl = null;
        identity = null;
        using SafeFileHandle handle = OpenForAttributes(fullPath, writeDacl: false);
        if (handle.IsInvalid || !FileInstanceIdentity.TryRead(handle, out FileInstanceIdentity id))
        {
            return false;
        }

        identity = id;
        sddl = ReadSddl(handle);
        return true;
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool TryApplyPrivateProtectionToInstanceWindows(string fullPath, FileInstanceIdentity expected)
    {
        using SafeFileHandle handle = OpenForAttributes(fullPath, writeDacl: true);
        if (handle.IsInvalid || !FileInstanceIdentity.TryRead(handle, out FileInstanceIdentity id) || id != expected)
        {
            return false;
        }

        return TryWriteDacl(handle, BuildPrivateFileSecurity());
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool TryApplySddlToInstanceWindows(
        string fullPath,
        string sddl,
        FileInstanceIdentity expected,
        out string? error)
    {
        try
        {
            using SafeFileHandle handle = OpenForAttributes(fullPath, writeDacl: true);
            if (handle.IsInvalid || !FileInstanceIdentity.TryRead(handle, out FileInstanceIdentity id) || id != expected)
            {
                error = "The file at the path is a different file.";
                return false;
            }

            FileSecurity security = new();
            security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            if (!TryWriteDacl(handle, security))
            {
                error = "Security descriptor could not be restored.";
                return false;
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            error = "Security descriptor could not be restored.";
            return false;
        }
    }

    [SupportedOSPlatform("windows5.1.2600")]
    private static SafeFileHandle OpenForAttributes(string fullPath, bool writeDacl)
    {
        FILE_ACCESS_RIGHTS access = FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES | FILE_ACCESS_RIGHTS.READ_CONTROL;
        if (writeDacl)
        {
            access |= FILE_ACCESS_RIGHTS.WRITE_DAC;
        }

        return PInvoke.CreateFile(
            fullPath,
            (uint)access,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
            hTemplateFile: null);
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe string? ReadSddl(SafeFileHandle handle)
    {
        WIN32_ERROR error = PInvoke.GetSecurityInfo(
            handle,
            SE_OBJECT_TYPE.SE_FILE_OBJECT,
            OBJECT_SECURITY_INFORMATION.DACL_SECURITY_INFORMATION,
            out _,
            out _,
            out _,
            out _,
            out PSECURITY_DESCRIPTOR descriptor);
        if (error != WIN32_ERROR.ERROR_SUCCESS || descriptor.Value == null)
        {
            return null;
        }

        try
        {
            uint length = PInvoke.GetSecurityDescriptorLength(descriptor);
            if (length == 0 || length > 1024 * 1024)
            {
                return null;
            }

            byte[] binary = new byte[length];
            Marshal.Copy((IntPtr)descriptor.Value, binary, 0, (int)length);
            FileSecurity security = new();
            security.SetSecurityDescriptorBinaryForm(binary);
            return security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            return null;
        }
        finally
        {
            PInvoke.LocalFree(new HLOCAL(descriptor.Value));
        }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe bool TryWriteDacl(SafeFileHandle handle, FileSecurity security)
    {
        byte[] binary = security.GetSecurityDescriptorBinaryForm();
        fixed (byte* sd = binary)
        {
            return PInvoke.SetKernelObjectSecurity(
                handle,
                OBJECT_SECURITY_INFORMATION.DACL_SECURITY_INFORMATION,
                new PSECURITY_DESCRIPTOR(sd));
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
