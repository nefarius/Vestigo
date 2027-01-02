using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vestigo.Tunnel;

public sealed record TunnelPairingCode(
    string RelayUrl, string NodeId, string AgentSecret, string Mode, string? RelaySpkiPin = null)
{
    private const string Prefix = "vestigo-tunnel://v1#";

    public override string ToString() => "Vestigo tunnel pairing code (redacted)";

    public string Encode()
    {
        Validate();
        return Prefix + Base64Url.EncodeToString(
            JsonSerializer.SerializeToUtf8Bytes(this, PairingJson.Default.TunnelPairingCode));
    }

    public static TunnelPairingCode Parse(string code)
    {
        if (code.Length > 8192 || !code.StartsWith(Prefix, StringComparison.Ordinal))
            throw Invalid();
        try
        {
            TunnelPairingCode result = JsonSerializer.Deserialize(
                Base64Url.DecodeFromChars(code.AsSpan(Prefix.Length)), PairingJson.Default.TunnelPairingCode)
                ?? throw Invalid();
            result.Validate();
            return result;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            throw Invalid();
        }
    }

    public static bool IsNodeId(string? id) =>
        id is { Length: >= 3 and <= 64 } && IsLower(id[0]) && IsAlphanumeric(id[^1]) &&
        id.All(c => IsAlphanumeric(c) || c == '-');

    public static bool IsRelayUrl(string? url) =>
        url is { Length: <= 2048 } &&
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == "https" && uri.Host.Length > 0 &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    public static bool IsPin(string? pin)
    {
        if (pin is not { Length: 51 } || !pin.StartsWith("sha256:", StringComparison.Ordinal))
            return false;
        Span<byte> digest = stackalloc byte[32];
        return Convert.TryFromBase64Chars(pin.AsSpan(7), digest, out int length) && length == digest.Length;
    }

    public static bool IsSecret(string? secret) =>
        secret is { Length: >= 32 and <= 256 } &&
        secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool IsLower(char c) => c is >= 'a' and <= 'z';
    private static bool IsAlphanumeric(char c) => IsLower(c) || char.IsAsciiDigit(c);

    private void Validate()
    {
        if (!IsRelayUrl(RelayUrl) || !IsNodeId(NodeId) || !IsSecret(AgentSecret) ||
            Mode is not ("e2ee" or "direct") || (RelaySpkiPin is not null && !IsPin(RelaySpkiPin)))
            throw Invalid();
    }

    private static FormatException Invalid() => new("Invalid Vestigo tunnel pairing code.");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TunnelPairingCode))]
internal sealed partial class PairingJson : JsonSerializerContext;
