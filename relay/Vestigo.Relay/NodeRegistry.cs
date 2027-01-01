using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Vestigo.Tunnel;

namespace Vestigo.Relay;

internal sealed class NodeRegistry(RelayOptions options)
{
    // CLI and server processes share the same lock file. Readers see either the old
    // or the new file; they never need to hold the writer lock.
    private readonly string _path = options.RegistryPath;

    public RegistryState Read()
    {
        try
        {
            using FileStream input = new(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            RegistryState? state = JsonSerializer.Deserialize(input, RelayJson.Default.RegistryState);
            return state is { Nodes: not null, Invites: not null }
                ? state : throw new InvalidDataException("Invalid relay registry.");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public IssuedNode Add(string id, bool direct, string origin)
    {
        ValidateId(id);
        return Update(state => Issue(state, id, direct, origin, rotate: false));
    }

    public IssuedNode Rotate(string id, string origin)
    {
        ValidateId(id);
        return Update(state => Issue(state, id, GetNode(state, id).AllowDirectHttp, origin, rotate: true));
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

    public IssuedNode? Enroll(string token, string origin)
    {
        string hash = Hash(token);
        if (!Read().Invites.TryGetValue(hash, out InviteRecord? candidate) || candidate.ExpiresAt <= DateTimeOffset.UtcNow)
            return null;
        return Update(state =>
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
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using FileStream transaction = OpenWriterLock();
        RegistryState state = Read();
        foreach (string key in state.Invites.Where(x => x.Value.ExpiresAt <= DateTimeOffset.UtcNow)
                     .Select(x => x.Key).ToArray())
            state.Invites.Remove(key);
        T value = operation(state);
        if (shouldWrite?.Invoke(value) != false)
            Write(state);
        return value;
    }

    private FileStream OpenWriterLock()
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 20) { Thread.Sleep(25); }
        }
    }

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
    public Dictionary<string, NodeRecord> Nodes { get; set; } = new(StringComparer.Ordinal);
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

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(RegistryState))]
[JsonSerializable(typeof(IssuedNode))]
[JsonSerializable(typeof(IssuedInvite))]
internal sealed partial class RelayJson : JsonSerializerContext;
