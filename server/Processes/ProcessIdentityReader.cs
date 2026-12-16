using System.Security.Principal;

using Microsoft.Win32.SafeHandles;

using Vestigo.SystemInfo;

using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace Vestigo.Processes;

/// <summary>User, elevation, and integrity facts read from a Windows token.</summary>
internal sealed record ProcessTokenIdentity(
    string? UserName,
    string? UserSid,
    bool Elevated,
    string ElevationType,
    string IntegrityLevel)
{
    public static ProcessTokenIdentity Unknown { get; } = new(null, null, false, "unknown", "unknown");
}

/// <summary>Reads the account and integrity of a process token. Non-Windows calls return a safe fallback.</summary>
internal static class ProcessIdentityReader
{
    public static ProcessTokenIdentity ReadFromToken(SafeFileHandle token)
    {
        if (!OperatingSystem.IsWindows() || token.IsInvalid || token.IsClosed)
        {
            return ProcessTokenIdentity.Unknown;
        }

        return new ProcessTokenIdentity(
            TryUserName(token),
            ReadUserSid(token),
            ReadElevated(token),
            ReadElevationType(token),
            ReadIntegrityLevel(token));
    }

    public static ProcessTokenIdentity ReadCurrentProcess()
    {
        (string? Name, string? Sid) managed = TryCurrentIdentity();
        if (!OperatingSystem.IsWindows())
        {
            return new ProcessTokenIdentity(managed.Name, managed.Sid, false, "unknown", "unknown");
        }

        using SafeFileHandle process = new(PInvoke.GetCurrentProcess(), ownsHandle: false);
        if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_QUERY, out SafeFileHandle token))
        {
            token.Dispose();
            return new ProcessTokenIdentity(managed.Name, managed.Sid, false, "unknown", "unknown");
        }

        using (token)
        {
            ProcessTokenIdentity read = ReadFromToken(token);
            return read with
            {
                UserName = read.UserName ?? managed.Name,
                UserSid = read.UserSid ?? managed.Sid
            };
        }
    }

    private static (string? Name, string? Sid) TryCurrentIdentity()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            string? name = string.IsNullOrWhiteSpace(identity.Name) ? null : identity.Name;
            return (name, identity.User?.Value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, null);
        }
    }

    private static string? TryUserName(SafeFileHandle token)
    {
        try
        {
            using WindowsIdentity identity = new(token.DangerousGetHandle());
            return string.IsNullOrWhiteSpace(identity.Name) ? null : identity.Name;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static unsafe string? ReadUserSid(SafeFileHandle token)
    {
        uint size = 0;
        PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenUser, null, 0, out size);
        if (size is 0 or > 1024)
        {
            return null;
        }

        byte* buffer = stackalloc byte[(int)size];
        if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenUser, buffer, size, out _))
        {
            return null;
        }

        TOKEN_USER* user = (TOKEN_USER*)buffer;
        PWSTR text = default;
        if (!PInvoke.ConvertSidToStringSid(user->User.Sid, &text) || text.Value is null)
        {
            return null;
        }

        try
        {
            string value = text.ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        finally
        {
            PInvoke.LocalFree((HLOCAL)(nint)text.Value);
        }
    }

    private static unsafe bool ReadElevated(SafeFileHandle token)
    {
        TOKEN_ELEVATION value = default;
        if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevation, &value, (uint)sizeof(TOKEN_ELEVATION), out _))
        {
            return false;
        }

        return value.TokenIsElevated != 0;
    }

    private static unsafe string ReadElevationType(SafeFileHandle token)
    {
        int type = 0;
        if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenElevationType, &type, sizeof(int), out _))
        {
            return "unknown";
        }

        return SessionMaps.Elevation(type) ?? "unknown";
    }

    private static unsafe string ReadIntegrityLevel(SafeFileHandle token)
    {
        uint needed = 0;
        PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, null, 0, out needed);
        if (needed is 0 or > 512)
        {
            return "unknown";
        }

        byte* buffer = stackalloc byte[(int)needed];
        if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, buffer, needed, out needed))
        {
            return "unknown";
        }

        TOKEN_MANDATORY_LABEL* label = (TOKEN_MANDATORY_LABEL*)buffer;
        PSID integrity = label->Label.Sid;
        byte* countPointer = PInvoke.GetSidSubAuthorityCount(integrity);
        if (countPointer == null || *countPointer == 0)
        {
            return "unknown";
        }

        uint* ridPointer = PInvoke.GetSidSubAuthority(integrity, (uint)(*countPointer - 1));
        if (ridPointer == null)
        {
            return "unknown";
        }

        return ClassifyIntegrity(*ridPointer);
    }

    /// <summary>
    ///     Maps a mandatory-label RID onto the Windows integrity scale.
    ///     Medium UIAccess (<c>0x2010</c>) stays in the medium band.
    /// </summary>
    internal static string ClassifyIntegrity(uint rid) => rid switch
    {
        < 0x1000 => "untrusted",
        < 0x2000 => "low",
        < 0x2100 => "medium",
        < 0x3000 => "mediumPlus",
        < 0x4000 => "high",
        < 0x5000 => "system",
        _ => "protected"
    };
}
