using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vestigo.Configuration;
using Vestigo.Security;
using Vestigo.Tunnel;

namespace Vestigo.Hosting;

/// <summary>A relay CA certificate from an imported profile. It reaches disk only when settings are saved.</summary>
internal sealed record PendingRelayCa(string Path, byte[] Der);

/// <summary>Applies a tunnel profile to pending editor values and owns the managed relay CA files.</summary>
internal static class TunnelProfileImport
{
    private const string Prefix = "relay-ca-";
    private const string Extension = ".cer";
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string Directory => Path.Combine(VestigoPaths.SettingsDirectory, "tunnel");

    /// <summary>Replaces every tunnel setting. Returns the certificate to persist on save, if any.</summary>
    internal static PendingRelayCa? Apply(JsonObject values, TunnelProfile profile)
    {
        if (values[nameof(VestigoOptions.Tunnel)] is not JsonObject tunnel)
            throw new InvalidOperationException("The Tunnel settings section is missing.");

        PendingRelayCa? pending = profile.DecodeRelayCaDer() is { } der
            ? new(Path.Combine(Directory, $"{Prefix}{Guid.NewGuid():N}{Extension}"), der)
            : null;
        TunnelOptions options = new()
        {
            Mode = Enum.Parse<TunnelMode>(profile.Mode),
            RelayUrl = profile.RelayUrl,
            NodeId = profile.NodeId,
            AgentSecret = profile.AgentSecret,
            RelaySpkiPin = profile.RelaySpkiPin,
            RelayCaCertPath = pending?.Path,
            PublicOrigin = profile.PublicOrigin
        };
        if (profile.Transport is { } transport)
        {
            options.ReconnectMinDelay = transport.ReconnectMinDelay ?? options.ReconnectMinDelay;
            options.ReconnectMaxDelay = transport.ReconnectMaxDelay ?? options.ReconnectMaxDelay;
            options.HeartbeatInterval = transport.HeartbeatInterval ?? options.HeartbeatInterval;
            options.MaxConcurrentStreams = transport.MaxConcurrentStreams ?? options.MaxConcurrentStreams;
            options.ConnectTimeout = transport.ConnectTimeout ?? options.ConnectTimeout;
        }
        foreach ((string key, JsonNode? value) in JsonSerializer.SerializeToNode(options, ConfigurationEditor.JsonOptions)!.AsObject())
            tunnel[key] = value?.DeepClone();

        string? address = values[nameof(VestigoOptions.ListenAddress)] is JsonValue current &&
            current.TryGetValue(out string? text) ? text : null;
        if (!IPAddress.TryParse(address, out IPAddress? ip) ||
            !IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip))
            values[nameof(VestigoOptions.ListenAddress)] = "127.0.0.1";
        if (profile.ListenPort is { } port)
            values[nameof(VestigoOptions.ListenPort)] = port;
        // Same merge rule as setup: a token that is already configured leaves the list unchanged.
        if (profile.ApiToken is { } token && !Tokens(values).Contains(token, StringComparer.Ordinal))
            values[nameof(VestigoOptions.ApiTokens)] = new JsonArray(token);
        return pending;
    }

    internal static IEnumerable<string> Tokens(JsonObject values) =>
        values[nameof(VestigoOptions.ApiTokens)] is JsonArray tokens
            ? tokens.OfType<JsonValue>().Select(item => item.TryGetValue(out string? text) ? text : null).OfType<string>()
            : [];

    internal static void Write(PendingRelayCa pending)
    {
        if (!IsManaged(pending.Path))
            throw new InvalidOperationException("The relay CA certificate path is not managed by Vestigo.");
        StateDirectories.EnsureSubdirectory(Directory);
        string temporary = Path.Combine(Directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(pending.Der);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, pending.Path);
        }
        finally { TryDelete(temporary); }
    }

    /// <summary>
    /// Removes managed certificates that neither the saved settings nor the running host use.
    /// The running tunnel reloads its certificate on every reconnect, so that file waits for a later save.
    /// </summary>
    internal static void RemoveUnused(string? saved, string? running)
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory) || StateDirectories.FindReparsePoint(Directory) is not null)
                return;
            foreach (string file in System.IO.Directory.EnumerateFiles(Directory, Prefix + "*" + Extension))
                if (IsManaged(file) && !SamePath(file, saved) && !SamePath(file, running))
                    TryDelete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsManaged(string path)
    {
        string name = Path.GetFileName(path);
        return SamePath(Path.GetDirectoryName(path), Directory) &&
            name.Length == Prefix.Length + 32 + Extension.Length &&
            name.StartsWith(Prefix, PathComparison) && name.EndsWith(Extension, PathComparison) &&
            Guid.TryParseExact(name.AsSpan(Prefix.Length, 32), "N", out _);
    }

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
    }
}
