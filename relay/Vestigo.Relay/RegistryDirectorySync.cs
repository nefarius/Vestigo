using System.Runtime.InteropServices;

namespace Vestigo.Relay;

internal static partial class RegistryDirectorySync
{
    public static void Replace(string temporaryPath, string path, string directory)
    {
        // Open before rename: failure to open the directory must leave the registry unchanged.
        nint handle = OpenDirectory(directory);
        if (handle == 0)
            throw new IOException("Unable to open the relay registry directory for synchronization.");
        try
        {
            int fd = GetDirectoryDescriptor(handle);
            if (fd < 0)
                throw new IOException("Unable to get the relay registry directory descriptor.");
            File.Move(temporaryPath, path, overwrite: true);
            const int interrupted = 4; // Linux EINTR
            while (Sync(fd) != 0)
            {
                if (Marshal.GetLastPInvokeError() != interrupted)
                    throw new IOException("Registry replaced, but directory synchronization failed.");
            }
        }
        finally
        {
            _ = CloseDirectory(handle);
        }
    }

    [LibraryImport("libc", EntryPoint = "opendir", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint OpenDirectory(string path);

    [LibraryImport("libc", EntryPoint = "dirfd")]
    private static partial int GetDirectoryDescriptor(nint directory);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Sync(int fd);

    [LibraryImport("libc", EntryPoint = "closedir")]
    private static partial int CloseDirectory(nint directory);
}
