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

        if (!FileInstanceIdentity.TryGetLinkCount(fullPath, out int links) || links != 1)
        {
            return false;
        }

        return TryApplyPrivateProtection(fullPath);
    }

    /// <summary>
    ///     Applies the private ACL and reports the descriptor supplied to that write.
    ///     A later check compares the live ACL with <paramref name="appliedSddl" />. A read after the write is not the baseline.
    /// </summary>
    bool TryApplyPrivateProtectionToInstance(string fullPath, FileInstanceIdentity expected, out string? appliedSddl)
    {
        appliedSddl = null;
        if (!TryApplyPrivateProtectionToInstance(fullPath, expected))
        {
            return false;
        }

        appliedSddl = ReadSddl(fullPath);
        return true;
    }

    /// <summary>
    ///     Applies the private ACL only when the file still has <paramref name="expectedSddl" />.
    ///     The descriptor returned is the one supplied to the write.
    /// </summary>
    bool TryApplyPrivateProtectionToInstance(
        string fullPath,
        FileInstanceIdentity expected,
        string expectedSddl,
        out string? appliedSddl)
    {
        appliedSddl = null;
        if (string.IsNullOrWhiteSpace(expectedSddl) || !SameDiscretionaryAcl(expectedSddl, ReadSddl(fullPath)))
        {
            return false;
        }

        return TryApplyPrivateProtectionToInstance(fullPath, expected, out appliedSddl);
    }

    /// <summary>
    ///     Compares discretionary ACLs as text. Windows canonicalizes the two forms.
    /// </summary>
    bool SameDiscretionaryAcl(string? left, string? right) =>
        string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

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

        if (!FileInstanceIdentity.TryGetLinkCount(fullPath, out int links) || links != 1)
        {
            error = "The existing file has another name, so its permissions were not changed.";
            return false;
        }

        return TryApplySddl(fullPath, sddl, out error);
    }

    /// <summary>
    ///     Writes <paramref name="sddl" /> only when the file is still <paramref name="expected" /> and,
    ///     when <paramref name="onlyIfCurrentSddl" /> is set, still has that discretionary ACL.
    /// </summary>
    bool TryApplySddlToInstance(
        string fullPath,
        string sddl,
        FileInstanceIdentity expected,
        string? onlyIfCurrentSddl,
        out string? error)
    {
        if (onlyIfCurrentSddl is not null && !SameDiscretionaryAcl(onlyIfCurrentSddl, ReadSddl(fullPath)))
        {
            error = "The file's permissions are no longer the temporary restriction.";
            return false;
        }

        return TryApplySddlToInstance(fullPath, sddl, expected, out error);
    }

    /// <summary>
    ///     Proves <paramref name="sddl" /> can be set on an empty file this method creates, then deletes that same file.
    ///     The default applies and deletes only while the path is still the created instance.
    /// </summary>
    bool TryProveCapturedSddl(string directory, string sddl, out string? error)
    {
        error = "Captured permissions could not be restored.";
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        string probe = Path.Combine(directory, ".vestigo-acl-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
        FileInstanceIdentity? created = null;
        try
        {
            using (FileStream stream = CreateProtectedStageFile(probe))
            {
                if (FileInstanceIdentity.TryRead(probe, out FileInstanceIdentity id))
                {
                    created = id;
                }
            }

            if (created is not { } expected)
            {
                return false;
            }

            return TryApplySddlToInstance(probe, sddl, expected, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (created is { } expected
                && FileInstanceIdentity.TryRead(probe, out FileInstanceIdentity now)
                && now == expected)
            {
                try
                {
                    TryApplyPrivateProtection(probe);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The matching probe is deleted next.
                }

                try
                {
                    if (File.Exists(probe))
                    {
                        File.Delete(probe);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A leftover empty probe is removed on a later cleanup.
                }
            }
        }
    }
}

/// <summary>
///     Windows ACL adapter. Non-Windows hosts return null and false so tests can run without
///     <see cref="PlatformNotSupportedException" />.
/// </summary>
public sealed partial class WindowsFileAclStore : IFileAclStore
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

        return TryApplyPrivateProtectionToInstanceWindows(
            fullPath,
            expected,
            expectedSddl: null,
            afterWrite: null,
            out _);
    }

    public bool TryApplyPrivateProtectionToInstance(string fullPath, FileInstanceIdentity expected, out string? appliedSddl)
    {
        appliedSddl = null;
        if (string.IsNullOrWhiteSpace(fullPath) || !OperatingSystem.IsWindows())
        {
            return true;
        }

        return TryApplyPrivateProtectionToInstanceWindows(
            fullPath,
            expected,
            expectedSddl: null,
            AfterPrivateDaclWrite,
            out appliedSddl);
    }

    public bool TryApplyPrivateProtectionToInstance(
        string fullPath,
        FileInstanceIdentity expected,
        string expectedSddl,
        out string? appliedSddl)
    {
        appliedSddl = null;
        if (string.IsNullOrWhiteSpace(fullPath)
            || string.IsNullOrWhiteSpace(expectedSddl)
            || !OperatingSystem.IsWindows())
        {
            return false;
        }

        return TryApplyPrivateProtectionToInstanceWindows(
            fullPath,
            expected,
            expectedSddl,
            AfterPrivateDaclWrite,
            out appliedSddl);
    }

    /// <summary>
    ///     Compares discretionary ACLs. Windows parses both forms so equivalent descriptors match
    ///     even when their SDDL text differs.
    /// </summary>
    public bool SameDiscretionaryAcl(string? left, string? right) => DaclTextMatches(left, right);

    private static bool DaclTextMatches(string? left, string? right)
    {
        left = WithoutAutoInherit(left);
        right = WithoutAutoInherit(right);
        if (string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows()
            || string.IsNullOrWhiteSpace(left)
            || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        string? canonicalLeft = WithoutAutoInherit(CanonicalDaclSddl(left));
        string? canonicalRight = WithoutAutoInherit(CanonicalDaclSddl(right));
        return canonicalLeft is not null
            && canonicalRight is not null
            && string.Equals(canonicalLeft, canonicalRight, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Drops <c>SE_DACL_AUTO_INHERITED</c> and <c>SE_DACL_AUTO_INHERIT_REQ</c> from the DACL control flags.
    ///     A protected write can leave those flags set on an inherited file. ACE entries and the protection flag stay.
    /// </summary>
    private static string? WithoutAutoInherit(string? sddl)
    {
        if (string.IsNullOrWhiteSpace(sddl))
        {
            return sddl;
        }

        int marker = sddl.IndexOf("D:", StringComparison.Ordinal);
        if (marker < 0)
        {
            return sddl;
        }

        int flags = marker + 2;
        int open = sddl.IndexOf('(', flags);
        if (open < 0)
        {
            return sddl;
        }

        string control = StripAutoInheritFlags(sddl[flags..open]);
        return string.Concat(sddl.AsSpan(0, flags), control, sddl.AsSpan(open));
    }

    private static string StripAutoInheritFlags(string flags)
    {
        System.Text.StringBuilder kept = new(flags.Length);
        for (int i = 0; i < flags.Length; i++)
        {
            if (i + 1 < flags.Length
                && flags[i] == 'A'
                && (flags[i + 1] == 'I' || flags[i + 1] == 'R'))
            {
                i++;
                continue;
            }

            kept.Append(flags[i]);
        }

        return kept.ToString();
    }

    /// <summary>
    ///     Test hook that runs after the private DACL is written and before the written descriptor is returned.
    /// </summary>
    internal Action<SafeFileHandle>? AfterPrivateDaclWrite { get; set; }

    public bool TryApplySddlToInstance(string fullPath, string sddl, FileInstanceIdentity expected, out string? error)
    {
        if (!OperatingSystem.IsWindows())
        {
            error = "Security descriptors are only applied on Windows.";
            return false;
        }

        return TryApplySddlToInstanceWindows(fullPath, sddl, expected, onlyIfCurrentSddl: null, out error);
    }

    public bool TryApplySddlToInstance(
        string fullPath,
        string sddl,
        FileInstanceIdentity expected,
        string? onlyIfCurrentSddl,
        out string? error)
    {
        if (!OperatingSystem.IsWindows())
        {
            error = "Security descriptors are only applied on Windows.";
            return false;
        }

        return TryApplySddlToInstanceWindows(fullPath, sddl, expected, onlyIfCurrentSddl, out error);
    }

    public bool TryProveCapturedSddl(string directory, string sddl, out string? error)
    {
        if (!OperatingSystem.IsWindows())
        {
            error = "Security descriptors are only applied on Windows.";
            return false;
        }

        return TryProveCapturedSddlWindows(directory, sddl, out error);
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
    private static bool TryApplyPrivateProtectionToInstanceWindows(
        string fullPath,
        FileInstanceIdentity expected,
        string? expectedSddl,
        Action<SafeFileHandle>? afterWrite,
        out string? appliedSddl)
    {
        appliedSddl = null;
        using SafeFileHandle handle = OpenForAttributes(fullPath, writeDacl: true);
        if (handle.IsInvalid
            || !FileInstanceIdentity.TryRead(handle, out FileInstanceIdentity id)
            || id != expected
            || !FileInstanceIdentity.TryGetLinkCount(handle, out int links)
            || links != 1)
        {
            return false;
        }

        // A policy change after the earlier path read must not be replaced by the temporary ACL.
        if (expectedSddl is not null && !DaclTextMatches(expectedSddl, ReadSddl(handle)))
        {
            return false;
        }

        FileSecurity security = BuildPrivateFileSecurity();
        string? written;
        try
        {
            written = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(written) || !TryWriteDacl(handle, security))
        {
            return false;
        }

        // The baseline is the descriptor supplied to the write. A change made after this
        // point, including one that lands before a later read, is not the baseline.
        afterWrite?.Invoke(handle);
        appliedSddl = written;
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static string? CanonicalDaclSddl(string sddl)
    {
        try
        {
            FileSecurity security = new();
            security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            return security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool TryApplySddlToInstanceWindows(
        string fullPath,
        string sddl,
        FileInstanceIdentity expected,
        string? onlyIfCurrentSddl,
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

            if (!FileInstanceIdentity.TryGetLinkCount(handle, out int links) || links != 1)
            {
                error = "The existing file has another name, so its permissions were not changed.";
                return false;
            }

            if (onlyIfCurrentSddl is not null && !DaclTextMatches(onlyIfCurrentSddl, ReadSddl(handle)))
            {
                error = "The file's permissions are no longer the temporary restriction.";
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

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool TryProveCapturedSddlWindows(string directory, string sddl, out string? error)
    {
        error = "Captured permissions could not be restored.";
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(sddl))
        {
            return false;
        }

        string probe = Path.Combine(directory, ".vestigo-acl-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
        FileStream? stream = null;
        try
        {
            stream = CreateProtectedStageWindows(probe);
            SafeFileHandle handle = stream.SafeFileHandle;
            if (handle.IsInvalid || !FileInstanceIdentity.TryRead(handle, out _))
            {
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
            return false;
        }
        finally
        {
            if (stream is not null)
            {
                // Delete this handle's file. A path delete could remove a different directory entry.
                TryDeleteOpenFile(stream.SafeFileHandle);
                stream.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static void TryDeleteOpenFile(SafeFileHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed)
        {
            return;
        }

        try
        {
            FILE_DISPOSITION_INFO disposition = new() { DeleteFile = true };
            Span<byte> buffer = stackalloc byte[Marshal.SizeOf<FILE_DISPOSITION_INFO>()];
            MemoryMarshal.Write(buffer, in disposition);
            PInvoke.SetFileInformationByHandle(handle, FILE_INFO_BY_HANDLE_CLASS.FileDispositionInfo, buffer);
        }
        catch (Exception ex) when (IsAclFailure(ex))
        {
            // Leave the empty probe in place rather than deleting a different name.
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
        fixed (byte* pointer = binary)
        {
            PSECURITY_DESCRIPTOR descriptor = new(pointer);
            BOOL present = false;
            BOOL defaulted = false;
            ACL* dacl = null;
            if (!PInvoke.GetSecurityDescriptorDacl(descriptor, &present, &dacl, &defaulted))
            {
                return false;
            }

            // DACL_SECURITY_INFORMATION alone leaves the protected/inheritance bit unchanged.
            // CsWin32's SetSecurityInfo projects PACL as ACL?, the 8-byte header, so the ACEs
            // that follow it would be dropped. Call the pointer-shaped entry point directly.
            OBJECT_SECURITY_INFORMATION information = OBJECT_SECURITY_INFORMATION.DACL_SECURITY_INFORMATION
                | (security.AreAccessRulesProtected
                    ? OBJECT_SECURITY_INFORMATION.PROTECTED_DACL_SECURITY_INFORMATION
                    : OBJECT_SECURITY_INFORMATION.UNPROTECTED_DACL_SECURITY_INFORMATION);
            bool added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                uint error = SetFileSecurityInfo(
                    handle.DangerousGetHandle(),
                    (uint)SE_OBJECT_TYPE.SE_FILE_OBJECT,
                    (uint)information,
                    owner: null,
                    group: null,
                    present ? dacl : null,
                    sacl: null);
                return error == 0;
            }
            finally
            {
                if (added)
                {
                    handle.DangerousRelease();
                }
            }
        }
    }

    // advapi32!SetSecurityInfo. CsWin32 0.3.371 projects the optional PACL arguments as ACL?,
    // which is only the ACL header and cannot carry the variable-length ACE list.
    [LibraryImport("ADVAPI32.dll", EntryPoint = "SetSecurityInfo")]
    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe partial uint SetFileSecurityInfo(
        IntPtr handle,
        uint objectType,
        uint securityInfo,
        void* owner,
        void* group,
        void* dacl,
        void* sacl);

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
