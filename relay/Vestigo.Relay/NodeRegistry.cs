using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Vestigo.Tunnel;

namespace Vestigo.Relay;

internal sealed class RegistryLockTimeoutException(IOException inner)
    : TimeoutException("The relay registry is busy. Retry the command shortly.", inner);

internal sealed class NodeRegistry(RelayOptions options)
{
    // CLI and server processes share the same lock file. Readers see either the old
    // or the new file; they never need to hold the writer lock.
    private readonly string _path = options.RegistryPath;
    private readonly string _directory = Path.GetDirectoryName(options.RegistryPath)!;

    public RegistryState Read()
    {
        try
        {
            using FileStream input = new(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            RegistryState? state = JsonSerializer.Deserialize(input, RelayJson.Default.RegistryState);
            return state is { Nodes: not null, Invites: not null } &&
                state.Nodes.All(x => TunnelPairingCode.IsNodeId(x.Key) &&
                    x.Value is { ClientHashes: { } clients } node &&
                    IsHash(node.AgentHash) && clients.All(IsHash)) &&
                state.Invites.All(x => IsHash(x.Key) && x.Value is { } invite &&
                    TunnelPairingCode.IsNodeId(invite.NodeId) && invite.ExpiresAt != default)
                ? state : throw new InvalidDataException("Invalid relay registry.");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException)
        {
            // A not-yet-created parent is valid. A file in the parent path is not.
            for (string? parent = _directory; parent is not null; parent = Path.GetDirectoryName(parent))
            {
                try
                {
                    if ((File.GetAttributes(parent) & FileAttributes.Directory) == 0)
                        throw new InvalidDataException("Invalid relay registry directory.");
                    break;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            }
            return new();
        }
    }

    public static bool IsReadFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    /// <param name="beforeCommit">Runs under the registry lock. Throwing leaves the registry unchanged.</param>
    public IssuedNode Add(string id, bool direct, string origin, Action<IssuedNode>? beforeCommit = null)
    {
        ValidateId(id);
        return Update(state => Prepared(Issue(state, id, direct, origin, rotate: false), beforeCommit));
    }

    public IssuedNode Rotate(string id, string origin, Action<IssuedNode>? beforeCommit = null)
    {
        ValidateId(id);
        return Update(state => Prepared(
            Issue(state, id, GetNode(state, id).AllowDirectHttp, origin, rotate: true), beforeCommit));
    }

    private static IssuedNode Prepared(IssuedNode node, Action<IssuedNode>? beforeCommit)
    {
        beforeCommit?.Invoke(node);
        return node;
    }

    public void Revoke(string id)
    {
        ValidateId(id);
        Update(state =>
        {
            bool removed = state.Nodes.Remove(id);
            string[] pending = state.Invites.Where(x => x.Value.NodeId == id).Select(x => x.Key).ToArray();
            if (!removed && pending.Length == 0)
                throw new RelayCommandException("Node or invite not found.");
            foreach (string key in pending)
                state.Invites.Remove(key);
            return true;
        });
    }

    public IssuedInvite CreateInvite(string id, bool direct, string origin, TimeSpan lifetime)
    {
        ValidateId(id);
        string token = NewSecret();
        return Update(state =>
        {
            if (state.Nodes.ContainsKey(id) || state.Invites.Values.Any(invite => invite.NodeId == id))
                throw new RelayCommandException("The node ID is already registered or reserved by an unexpired invite.");
            if (state.Invites.Count >= options.MaxNodes)
                throw new RelayCommandException("The registry has reached its invitation limit.");
            DateTimeOffset expiresAt = DateTimeOffset.UtcNow.Add(lifetime);
            state.Invites.Add(Hash(token), new InviteRecord(id, direct, expiresAt));
            return new IssuedInvite(origin + "/api/v1/enroll", token, expiresAt);
        });
    }

    public async Task<IssuedNode?> EnrollAsync(string token, string origin, CancellationToken cancellationToken)
    {
        string hash = Hash(token);
        if (!Read().Invites.TryGetValue(hash, out InviteRecord? candidate) || candidate.ExpiresAt <= DateTimeOffset.UtcNow)
            return null;
        using FileStream transaction = await OpenWriterLockAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return UpdateLocked(state =>
        {
            if (!state.Invites.TryGetValue(hash, out InviteRecord? invite))
                return null;
            IssuedNode result = Issue(state, invite.NodeId, invite.AllowDirectHttp, origin, rotate: false, enrolling: true);
            state.Invites.Remove(hash);
            return result;
        }, static result => result is not null);
    }

    public static bool Matches(string? secret, string hash) => secret is not null &&
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(secret)), Convert.FromHexString(hash));

    private IssuedNode Issue(RegistryState state, string id, bool direct, string origin, bool rotate, bool enrolling = false)
    {
        if (!rotate && (state.Nodes.ContainsKey(id) ||
            (!enrolling && state.Invites.Values.Any(invite => invite.NodeId == id))))
            throw new RelayCommandException("The node ID is already registered or reserved by an unexpired invite.");
        if (!rotate && state.Nodes.Count >= options.MaxNodes)
            throw new RelayCommandException("The relay has reached its node limit.");

        string agent = NewSecret();
        string client = NewSecret();
        string pairingCode = new TunnelPairingCode(origin, id, agent, direct ? "direct" : "e2ee", options.RelaySpkiPin)
            .Encode();
        state.Nodes[id] = new NodeRecord(Hash(agent), [Hash(client)], direct,
            rotate ? state.Nodes[id].Metadata : null);
        string snippet = direct
            ? !options.EnablePathRouting && options.WildcardDomain is { } domain
                ? $"https://{id}.{domain}/mcp" : $"{options.PublicOrigin ?? origin}/n/{id}/mcp"
            : $"vestigo-connect --url 'https://<vestigo-host>:5098/mcp' --pin 'sha256:<host-spki>'"
              + $" --token-file '<vestigo-token-file>' --relay {Quote(origin)} --node {id}"
              + $" --relay-token-file '<relay-client-token-file>'"
              + (options.RelaySpkiPin is { } pin ? $" --relay-pin {Quote(pin)}" : "");
        return new IssuedNode(id, pairingCode, direct ? null : client, snippet);
    }

    private T Update<T>(Func<RegistryState, T> operation, Func<T, bool>? shouldWrite = null)
    {
        using FileStream transaction = OpenWriterLockAsync(CancellationToken.None).GetAwaiter().GetResult();
        return UpdateLocked(operation, shouldWrite);
    }

    private T UpdateLocked<T>(Func<RegistryState, T> operation, Func<T, bool>? shouldWrite)
    {
        RegistryState state = Read();
        foreach (string key in state.Invites.Where(x => x.Value.ExpiresAt <= DateTimeOffset.UtcNow)
                     .Select(x => x.Key).ToArray())
            state.Invites.Remove(key);
        T value = operation(state);
        if (shouldWrite?.Invoke(value) != false)
            Write(state);
        return value;
    }

    private async Task<FileStream> OpenWriterLockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_directory);
        long start = Stopwatch.GetTimestamp();
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        int delayMs = 25;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (IsLockContention(ex))
            {
                TimeSpan remaining = timeout - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero)
                    throw new RegistryLockTimeoutException(ex);
                TimeSpan delay = TimeSpan.FromMilliseconds(delayMs);
                await Task.Delay(delay < remaining ? delay : remaining, cancellationToken).ConfigureAwait(false);
                delayMs = Math.Min(250, delayMs * 2);
            }
        }
    }

    private static bool IsLockContention(IOException error) =>
        OperatingSystem.IsWindows()
            ? error.HResult == unchecked((int)0x80070020) // ERROR_SHARING_VIOLATION
            : error.HResult is 11 or 35; // EWOULDBLOCK on Linux or macOS/FreeBSD.

    private void Write(RegistryState state)
    {
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        FileStreamOptions file = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        try
        {
            using (FileStream output = new(temp, file))
            {
                JsonSerializer.Serialize(output, state, RelayJson.Default.RegistryState);
                output.Flush(flushToDisk: true);
            }
            if (OperatingSystem.IsLinux())
                RegistryDirectorySync.Replace(temp, _path, _directory);
            else
                File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static NodeRecord GetNode(RegistryState state, string id) =>
        state.Nodes.TryGetValue(id, out NodeRecord? node) ? node : throw new RelayCommandException("Node not found.");

    private static void ValidateId(string id)
    {
        if (!TunnelPairingCode.IsNodeId(id))
            throw new RelayCommandException("Invalid node ID (3–64 lowercase letters, digits or hyphens; start with a letter, end with a letter or digit).");
    }

    private static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}

internal sealed class RegistryState
{
    [JsonRequired]
    public Dictionary<string, NodeRecord> Nodes { get; set; } = new(StringComparer.Ordinal);
    [JsonRequired]
    public Dictionary<string, InviteRecord> Invites { get; set; } = new(StringComparer.Ordinal);
}

internal sealed record NodeRecord(string AgentHash, string[] ClientHashes, bool AllowDirectHttp,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? Metadata = null)
{
    public bool MatchesClient(string? secret)
    {
        bool matches = false;
        foreach (string hash in ClientHashes)
            matches |= NodeRegistry.Matches(secret, hash);
        return matches;
    }
}

internal sealed record InviteRecord(string NodeId, bool AllowDirectHttp, DateTimeOffset ExpiresAt);
internal sealed record IssuedNode(string NodeId, string PairingCode, string? ClientSecret, string ConnectSnippet);
internal sealed record IssuedInvite(string EnrollmentUrl, string InviteToken, DateTimeOffset ExpiresAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RegistryState))]
[JsonSerializable(typeof(IssuedNode))]
[JsonSerializable(typeof(IssuedInvite))]
internal sealed partial class RelayJson : JsonSerializerContext;
