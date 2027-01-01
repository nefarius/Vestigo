using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Registry;

namespace Vestigo.RegistryProbe;

/// <summary>
///     Registry writes through CsWin32. Each path segment is opened with <c>REG_OPTION_OPEN_LINK</c> and a
///     <c>REG_LINK</c> is refused. The final key is opened with <c>KEY_SET_VALUE</c> in the requested view.
///     Value bytes and strings are not logged.
/// </summary>
public sealed class WindowsRegistryWriter : IRegistryWriter
{
    /// <inheritdoc />
    public OperationResult<bool> SetValue(
        RegistryViewKind view,
        RegistryHiveKind hive,
        string subKey,
        string valueName,
        string valueType,
        byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!TryType(valueType, out REG_VALUE_TYPE type))
        {
            return Fail("invalid_request", "Registry value type cannot be restored.");
        }

        OperationResult<SafeRegistryHandle> opened = OpenForWrite(view, hive, subKey);
        if (!opened.Success || opened.Value is null)
        {
            return opened.FailAs<bool>();
        }

        using SafeRegistryHandle handle = opened.Value;
        WIN32_ERROR error = Set(handle, NormalizeName(valueName), type, data);
        return error == WIN32_ERROR.ERROR_SUCCESS
            ? OperationResult<bool>.Ok(true)
            : MapWrite(error);
    }

    /// <inheritdoc />
    public OperationResult<bool> DeleteValue(
        RegistryViewKind view,
        RegistryHiveKind hive,
        string subKey,
        string valueName)
    {
        OperationResult<SafeRegistryHandle> opened = OpenForWrite(view, hive, subKey);
        if (!opened.Success || opened.Value is null)
        {
            return opened.FailAs<bool>();
        }

        using SafeRegistryHandle handle = opened.Value;
        WIN32_ERROR error = Delete(handle, NormalizeName(valueName));
        if (error is WIN32_ERROR.ERROR_SUCCESS or WIN32_ERROR.ERROR_FILE_NOT_FOUND)
        {
            return OperationResult<bool>.Ok(true);
        }

        return MapWrite(error);
    }

    private static OperationResult<SafeRegistryHandle> OpenForWrite(
        RegistryViewKind view,
        RegistryHiveKind hive,
        string subKey)
    {
        RegistryKey? root = null;
        SafeRegistryHandle? owned = null;
        try
        {
            root = RegistryKey.OpenBaseKey(ToHive(hive), ToView(view));
            HKEY current = new(root.Handle.DangerousGetHandle());
            string[] segments = subKey.Length == 0 ? [] : subKey.Split('\\');
            if (segments.Length == 0)
            {
                if (!TryOpen(current, null, view, final: true, out SafeRegistryHandle? self, out string? code, out string? error))
                {
                    return Fail<SafeRegistryHandle>(code!, error!);
                }

                OperationResult<bool> rootLink = EnsureNotLink(new HKEY(self!.DangerousGetHandle()));
                if (!rootLink.Success)
                {
                    self.Dispose();
                    return rootLink.FailAs<SafeRegistryHandle>();
                }

                return OperationResult<SafeRegistryHandle>.Ok(self);
            }

            for (int index = 0; index < segments.Length; index++)
            {
                bool final = index == segments.Length - 1;
                if (!TryOpen(current, segments[index], view, final, out SafeRegistryHandle? child, out string? code, out string? error))
                {
                    return Fail<SafeRegistryHandle>(code!, error!);
                }

                OperationResult<bool> link = EnsureNotLink(new HKEY(child!.DangerousGetHandle()));
                if (!link.Success)
                {
                    child.Dispose();
                    return link.FailAs<SafeRegistryHandle>();
                }

                owned?.Dispose();
                owned = child;
                current = new HKEY(child.DangerousGetHandle());
            }

            SafeRegistryHandle result = owned!;
            owned = null;
            return OperationResult<SafeRegistryHandle>.Ok(result);
        }
        catch (PlatformNotSupportedException)
        {
            return Fail<SafeRegistryHandle>("io_error", "Registry writes require Windows.");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Fail<SafeRegistryHandle>("access_denied", "Windows denied access to the registry key.");
        }
        catch (IOException)
        {
            return Fail<SafeRegistryHandle>("io_error", "Opening the registry key failed.");
        }
        finally
        {
            owned?.Dispose();
            root?.Dispose();
        }
    }

    private static bool TryOpen(
        HKEY parent,
        string? subKey,
        RegistryViewKind view,
        bool final,
        out SafeRegistryHandle? opened,
        out string? code,
        out string? error)
    {
        opened = null;
        REG_SAM_FLAGS access = REG_SAM_FLAGS.KEY_QUERY_VALUE
            | (final ? REG_SAM_FLAGS.KEY_SET_VALUE : 0)
            | (view == RegistryViewKind.Registry32 ? REG_SAM_FLAGS.KEY_WOW64_32KEY : REG_SAM_FLAGS.KEY_WOW64_64KEY);
        unsafe
        {
            fixed (char* name = subKey)
            {
                HKEY raw;
                WIN32_ERROR result = PInvoke.RegOpenKeyEx(
                    parent,
                    subKey is null ? default : name,
                    (uint)REG_OPEN_CREATE_OPTIONS.REG_OPTION_OPEN_LINK,
                    access,
                    &raw);
                if (result == WIN32_ERROR.ERROR_SUCCESS)
                {
                    opened = new SafeRegistryHandle((IntPtr)raw.Value, ownsHandle: true);
                    code = null;
                    error = null;
                    return true;
                }

                if (result == WIN32_ERROR.ERROR_FILE_NOT_FOUND)
                {
                    code = "key_not_found";
                    error = "Registry key was not found.";
                    return false;
                }

                if (result == WIN32_ERROR.ERROR_ACCESS_DENIED)
                {
                    code = "access_denied";
                    error = "Windows denied access to the registry key.";
                    return false;
                }

                code = "io_error";
                error = $"Opening the registry key failed with Win32 error {(int)result}.";
                return false;
            }
        }
    }

    /// <summary>Refuses a key whose <c>SymbolicLinkValue</c> is <c>REG_LINK</c> without reading the target bytes.</summary>
    private static OperationResult<bool> EnsureNotLink(HKEY key)
    {
        REG_VALUE_TYPE type = default;
        uint size = 0;
        WIN32_ERROR error = QueryValue(key, "SymbolicLinkValue", null, ref type, ref size);
        if (type == REG_VALUE_TYPE.REG_LINK
            && error is WIN32_ERROR.ERROR_SUCCESS or WIN32_ERROR.ERROR_MORE_DATA)
        {
            return Fail("symlink_refused", "Registry symbolic links are refused for snapshot restore.");
        }

        if (error is WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_SUCCESS)
        {
            return OperationResult<bool>.Ok(true);
        }

        return error == WIN32_ERROR.ERROR_ACCESS_DENIED
            ? Fail("access_denied", "Windows denied access to the registry key.")
            : Fail("io_error", $"Reading the registry key failed with Win32 error {(int)error}.");
    }

    private static unsafe WIN32_ERROR Set(SafeRegistryHandle handle, string? name, REG_VALUE_TYPE type, byte[] data)
    {
        HKEY key = new(handle.DangerousGetHandle());
        if (data.Length == 0)
        {
            return SetCore(key, name, type, null, 0);
        }

        fixed (byte* pointer = data)
        {
            return SetCore(key, name, type, pointer, (uint)data.Length);
        }
    }

    private static unsafe WIN32_ERROR SetCore(HKEY key, string? name, REG_VALUE_TYPE type, byte* data, uint length)
    {
        fixed (char* valueName = name)
        {
            return PInvoke.RegSetValueEx(
                key,
                name is null ? default : valueName,
                0,
                type,
                data,
                length);
        }
    }

    private static unsafe WIN32_ERROR Delete(SafeRegistryHandle handle, string? name)
    {
        HKEY key = new(handle.DangerousGetHandle());
        fixed (char* valueName = name)
        {
            return PInvoke.RegDeleteValue(key, name is null ? default : valueName);
        }
    }

    private static unsafe WIN32_ERROR QueryValue(HKEY key, string? name, byte[]? data, ref REG_VALUE_TYPE type, ref uint size)
    {
        REG_VALUE_TYPE localType = type;
        uint localSize = size;
        fixed (byte* pointer = data)
        {
            fixed (char* valueName = name)
            {
                WIN32_ERROR error = PInvoke.RegQueryValueEx(
                    key,
                    name is null ? default : valueName,
                    null,
                    &localType,
                    data is null ? null : pointer,
                    &localSize);
                type = localType;
                size = localSize;
                return error;
            }
        }
    }

    private static bool TryType(string? valueType, out REG_VALUE_TYPE type)
    {
        switch (valueType?.Trim().ToUpperInvariant())
        {
            case "REG_SZ":
                type = REG_VALUE_TYPE.REG_SZ;
                return true;
            case "REG_EXPAND_SZ":
                type = REG_VALUE_TYPE.REG_EXPAND_SZ;
                return true;
            case "REG_MULTI_SZ":
                type = REG_VALUE_TYPE.REG_MULTI_SZ;
                return true;
            case "REG_DWORD":
                type = REG_VALUE_TYPE.REG_DWORD;
                return true;
            case "REG_QWORD":
                type = REG_VALUE_TYPE.REG_QWORD;
                return true;
            case "REG_BINARY":
                type = REG_VALUE_TYPE.REG_BINARY;
                return true;
            case "REG_NONE":
                type = REG_VALUE_TYPE.REG_NONE;
                return true;
            default:
                type = default;
                return false;
        }
    }

    private static string? NormalizeName(string? valueName) =>
        string.IsNullOrEmpty(valueName) ? null : valueName;

    private static OperationResult<bool> MapWrite(WIN32_ERROR error) =>
        error == WIN32_ERROR.ERROR_ACCESS_DENIED
            ? Fail("access_denied", "Windows denied access to the registry value.")
            : error == WIN32_ERROR.ERROR_FILE_NOT_FOUND
                ? Fail("key_not_found", "Registry key was not found.")
                : Fail("io_error", $"Writing the registry value failed with Win32 error {(int)error}.");

    private static RegistryHive ToHive(RegistryHiveKind hive) =>
        hive == RegistryHiveKind.Users ? RegistryHive.Users : RegistryHive.LocalMachine;

    private static RegistryView ToView(RegistryViewKind view) =>
        view == RegistryViewKind.Registry32 ? RegistryView.Registry32 : RegistryView.Registry64;

    private static OperationResult<T> Fail<T>(string code, string error) => OperationResult<T>.Fail(code, error);

    private static OperationResult<bool> Fail(string code, string error) => OperationResult<bool>.Fail(code, error);
}
