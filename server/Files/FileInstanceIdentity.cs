using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Microsoft.Win32.SafeHandles;

using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace Vestigo.Files;

/// <summary>
///     Identity of one file instance. A rewrite that keeps the same instance still matches; a new file at the same
///     path does not. Windows uses <c>GetFileInformationByHandleEx(FileIdInfo)</c>. Linux has no public .NET inode
///     API, so the fallback is <c>statx</c> (device and inode).
/// </summary>
public readonly partial record struct FileInstanceIdentity(ulong Volume, ulong IdHigh, ulong IdLow)
{
    public static bool TryRead(string path, out FileInstanceIdentity identity)
    {
        identity = default;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return TryReadWindows(path, out identity);
            }

            if (OperatingSystem.IsLinux())
            {
                return TryReadLinux(path, out identity);
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads the id of an already-open file. The handle needs attribute access only.</summary>
    [SupportedOSPlatform("windows6.0.6000")]
    public static bool TryRead(SafeFileHandle handle, out FileInstanceIdentity identity)
    {
        identity = default;
        try
        {
            return handle is { IsInvalid: false, IsClosed: false } && TryReadHandle(handle, out identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool TryReadWindows(string path, out FileInstanceIdentity identity)
    {
        identity = default;
        // FileAccess.Read fails when another handle omits FILE_SHARE_READ or the DACL denies read-data.
        // Attribute access is not subject to that share check and still supports FileIdInfo.
        using SafeFileHandle handle = PInvoke.CreateFile(
            path,
            (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
            hTemplateFile: null);
        return TryRead(handle, out identity);
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool TryReadHandle(SafeFileHandle handle, out FileInstanceIdentity identity)
    {
        identity = default;
        Span<byte> buffer = stackalloc byte[Unsafe.SizeOf<FILE_ID_INFO>()];
        if (!PInvoke.GetFileInformationByHandleEx(handle, FILE_INFO_BY_HANDLE_CLASS.FileIdInfo, buffer))
        {
            return false;
        }

        FILE_ID_INFO info = MemoryMarshal.Read<FILE_ID_INFO>(buffer);
        ReadOnlySpan<byte> fileId = info.FileId.Identifier.AsReadOnlySpan();
        ulong low = BinaryPrimitives.ReadUInt64LittleEndian(fileId);
        ulong high = BinaryPrimitives.ReadUInt64LittleEndian(fileId[8..]);
        identity = new FileInstanceIdentity(info.VolumeSerialNumber, high, low);
        return true;
    }

    // libc statx is the Linux inode API. CsWin32 does not generate it. The layout below is the
    // Linux uapi statx prefix: stx_mask at 0, stx_ino at 32, stx_dev_major/minor at 136/140.
    private const int AtFdcwd = -100;

    private const int AtSymlinkNoFollow = 0x100;

    private const uint StatxBasicStats = 0x7ff;

    private const uint StatxIno = 0x100;

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static unsafe partial int Statx(int dirFd, byte* path, int flags, uint mask, byte* buffer);

    private static unsafe bool TryReadLinux(string path, out FileInstanceIdentity identity)
    {
        identity = default;
        byte[] encoded = System.Text.Encoding.UTF8.GetBytes(path + '\0');
        Span<byte> buffer = stackalloc byte[256];
        int result;
        fixed (byte* pathPointer = encoded)
        fixed (byte* bufferPointer = buffer)
        {
            result = Statx(AtFdcwd, pathPointer, AtSymlinkNoFollow, StatxBasicStats, bufferPointer);
        }

        if (result != 0)
        {
            return false;
        }

        uint mask = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        if ((mask & StatxIno) == 0)
        {
            return false;
        }

        ulong inode = BinaryPrimitives.ReadUInt64LittleEndian(buffer[32..]);
        uint major = BinaryPrimitives.ReadUInt32LittleEndian(buffer[136..]);
        uint minor = BinaryPrimitives.ReadUInt32LittleEndian(buffer[140..]);
        if (inode == 0 && major == 0 && minor == 0)
        {
            return false;
        }

        identity = new FileInstanceIdentity(((ulong)major << 32) | minor, 0, inode);
        return true;
    }
}
