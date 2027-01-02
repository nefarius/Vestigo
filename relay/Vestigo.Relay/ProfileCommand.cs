using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Vestigo.Tunnel;

namespace Vestigo.Relay;

/// <summary>Optional profile fields shared by node issuance and the offline profile commands.</summary>
internal sealed class ProfileOptions
{
    private string? _caPem;
    private string? _apiToken;
    private int? _port;
    private string? _publicOrigin;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public bool Any => _seen.Count > 0;

    /// <summary>Consumes one shared option. Returns false when the flag is not a profile option.</summary>
    public bool TryParse(string[] args, ref int index)
    {
        string flag = args[index];
        if (flag is not ("--ca-cert" or "--api-token" or "--api-token-file" or "--generate-api-token" or "--port" or "--public-origin"))
            return false;
        if (!_seen.Add(flag)) throw InvalidOptions();
        switch (flag)
        {
            case "--ca-cert":
                byte[] ca = ProfileCommand.ReadBounded(Value(args, ref index), TunnelProfile.MaxCaCertChars, "CA certificate");
                _caPem = ProfileCommand.Validate(() => TunnelProfile.CertificateToPem(ca));
                break;
            case "--api-token" when _apiToken is null:
                _apiToken = Value(args, ref index);
                break;
            case "--api-token-file" when _apiToken is null:
                _apiToken = ProfileCommand.ReadCredential(Value(args, ref index), "API token");
                break;
            case "--generate-api-token" when _apiToken is null:
                _apiToken = TunnelProfile.GenerateApiToken();
                break;
            case "--port":
                if (!int.TryParse(Value(args, ref index), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
                    port is < 1 or > 65535)
                    throw new RelayCommandException("--port must be a number between 1 and 65535.");
                _port = port;
                break;
            case "--public-origin":
                _publicOrigin = Value(args, ref index);
                break;
            default:
                throw new RelayCommandException("Use only one of --api-token, --api-token-file and --generate-api-token.");
        }
        return true;
    }

    public TunnelProfile Build(string mode, string relayUrl, string nodeId, string secret, string? pin) =>
        ProfileCommand.Validate(() => new TunnelProfile(ProfileCommand.Validate(() => TunnelProfile.ModeFromPairing(mode)),
            relayUrl, nodeId, secret, pin, _caPem, _publicOrigin, _apiToken, _port));

    public TunnelProfile Build(TunnelPairingCode code) =>
        ProfileCommand.Validate(() => TunnelProfile.FromPairingCode(code, _caPem, _publicOrigin, _apiToken, _port));

    public static string Value(string[] args, ref int index) =>
        index + 1 < args.Length && args[index + 1].Length > 0 ? args[++index] : throw InvalidOptions();

    public static RelayCommandException InvalidOptions() =>
        new("Invalid command options. Run vestigo-relay --help for usage.");
}

/// <summary>Offline commands that build tunnel profiles without a registry.</summary>
internal static class ProfileCommand
{
    private const string PairingPrefix = "vestigo-tunnel://";

    public static int Run(string[] args)
    {
        try
        {
            ProfileOptions options = new();
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            bool create = args is ["profile", "create", ..];
            if (!create && args is not ["profile", "from-pairing", _, ..])
                throw new RelayCommandException("Unknown command. Run vestigo-relay --help for usage.");

            for (int i = create ? 2 : 3; i < args.Length; i++)
            {
                if (options.TryParse(args, ref i)) continue;
                string flag = args[i];
                bool known = flag == "--out" ||
                    (create && flag is "--relay-url" or "--node" or "--secret" or "--secret-file" or "--mode" or "--relay-pin");
                if (!known || !values.TryAdd(flag, ProfileOptions.Value(args, ref i)))
                    throw ProfileOptions.InvalidOptions();
            }

            string Required(string flag) =>
                values.GetValueOrDefault(flag) ?? throw new RelayCommandException($"{flag} is required.");

            string mode = values.GetValueOrDefault("--mode", "e2ee");
            if (mode is not ("e2ee" or "direct"))
                throw new RelayCommandException("--mode must be e2ee or direct.");
            string Secret()
            {
                if (!values.TryGetValue("--secret-file", out string? file))
                    return values.GetValueOrDefault("--secret") ??
                        throw new RelayCommandException("--secret-file or --secret is required.");
                if (values.ContainsKey("--secret"))
                    throw new RelayCommandException("Use either --secret-file or --secret.");
                return ReadCredential(file, "agent secret");
            }

            TunnelProfile profile = create
                ? options.Build(mode, Required("--relay-url"), Required("--node"), Secret(),
                    values.GetValueOrDefault("--relay-pin"))
                : options.Build(ReadPairing(args[2]));

            if (values.TryGetValue("--out", out string? path))
            {
                using ProfileOutput output = ProfileOutput.Prepare(path);
                output.Stage(profile);
                output.Commit();
            }
            else
            {
                using Stream stdout = Console.OpenStandardOutput();
                stdout.Write(ProfileOutput.Encode(profile));
            }
            return 0;
        }
        catch (RelayCommandException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    public static T Validate<T>(Func<T> build)
    {
        try { return build(); }
        catch (FormatException ex) { throw new RelayCommandException(ex.Message); }
    }

    public static byte[] ReadBounded(string path, int limit, string what)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadBounded(stream, limit, what);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new RelayCommandException($"Cannot read the {what} file.");
        }
    }

    /// <summary>Reads one credential from a UTF-8 file, ignoring a BOM and one final line break.</summary>
    public static string ReadCredential(string path, string what)
    {
        ReadOnlySpan<byte> bytes = ReadBounded(path, 4096, what);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new RelayCommandException($"The {what} file must be UTF-8 text."); }
        if (text.EndsWith("\r\n", StringComparison.Ordinal)) text = text[..^2];
        else if (text.EndsWith('\n')) text = text[..^1];
        return text.Length > 0 ? text : throw new RelayCommandException($"The {what} file is empty.");
    }

    private static byte[] ReadBounded(Stream stream, int limit, string what)
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = stream.Read(chunk)) > 0)
        {
            if (buffer.Length + read > limit)
                throw new RelayCommandException($"The {what} file is too large.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Accepts a pairing code, a file or stdin ("-") holding one, or saved <c>node add</c> output.</summary>
    private static TunnelPairingCode ReadPairing(string source)
    {
        if (source.StartsWith(PairingPrefix, StringComparison.Ordinal))
            return Validate(() => TunnelPairingCode.Parse(source.Trim()));

        byte[] bytes;
        if (source == "-")
        {
            using Stream stdin = Console.OpenStandardInput();
            bytes = ReadBounded(stdin, 64 * 1024, "pairing");
        }
        else bytes = ReadBounded(source, 64 * 1024, "pairing");
        string text = Encoding.UTF8.GetString(bytes).Trim().TrimStart('\uFEFF').Trim();
        if (text.StartsWith('{'))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                if (document.RootElement.TryGetProperty("pairingCode", out JsonElement code) &&
                    code.ValueKind == JsonValueKind.String)
                    text = code.GetString()!;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new RelayCommandException("Invalid Vestigo tunnel pairing code.");
            }
        }
        return Validate(() => TunnelPairingCode.Parse(text));
    }
}

/// <summary>Writes a profile through a private temporary file, so it appears complete and owner-only.</summary>
internal sealed class ProfileOutput : IDisposable
{
    private const string Failure = "Cannot write the tunnel profile. Check that the directory exists and is writable.";
    private readonly string _path;
    private readonly string _temporary;
    private readonly bool _replace;
    private FileStream? _stream;

    private ProfileOutput(string path, bool replace)
    {
        _path = path;
        _replace = replace;
        _temporary = Path.Combine(Path.GetDirectoryName(path)!, $".vestigo-profile-{Guid.NewGuid():N}.tmp");
        _stream = OperatingSystem.IsWindows()
            ? CreatePrivate(_temporary)
            : new FileStream(_temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
    }

    /// <summary>Applies the access list at creation, so the file never inherits broader access.</summary>
    [SupportedOSPlatform("windows")]
    private static FileStream CreatePrivate(string path)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = identity.User ?? throw new UnauthorizedAccessException();
        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (SecurityIdentifier sid in new[]
        {
            user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        }.Distinct())
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096,
            FileOptions.None, security);
    }

    public static byte[] Encode(TunnelProfile profile) => [.. profile.ToUtf8Json(), (byte)'\n'];

    /// <summary>Reserves the output before any credential is issued. Only an existing profile may be replaced.</summary>
    public static ProfileOutput Prepare(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            if (Path.GetFileName(full).Length == 0 || Directory.Exists(full))
                throw new RelayCommandException("The profile output must be a file path.");
            FileInfo existing = new(full);
            bool replace = existing.Exists || existing.LinkTarget is not null;
            if (replace && !IsProfile(existing))
                throw new RelayCommandException("The profile output already exists and is not a tunnel profile. Choose another path.");
            return new ProfileOutput(full, replace);
        }
        catch (Exception ex) when (IsFileError(ex)) { throw new RelayCommandException(Failure); }
    }

    public void Stage(TunnelProfile profile)
    {
        try
        {
            _stream!.Write(Encode(profile));
            _stream.Flush(flushToDisk: true);
            _stream.Dispose();
            _stream = null;
        }
        catch (Exception ex) when (IsFileError(ex)) { throw new RelayCommandException(Failure); }
    }

    public void Commit()
    {
        try { File.Move(_temporary, _path, _replace); }
        catch (Exception ex) when (IsFileError(ex)) { throw new RelayCommandException(Failure); }
    }

    public void Dispose()
    {
        try
        {
            _stream?.Dispose();
            File.Delete(_temporary);
        }
        catch (Exception ex) when (IsFileError(ex)) { }
    }

    private static bool IsProfile(FileInfo file)
    {
        if (file.LinkTarget is not null || file.Length > TunnelProfile.MaxBytes) return false;
        try
        {
            TunnelProfile.Parse(File.ReadAllBytes(file.FullName));
            return true;
        }
        catch (FormatException) { return false; }
    }

    private static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
