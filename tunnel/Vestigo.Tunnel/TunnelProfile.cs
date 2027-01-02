using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vestigo.Tunnel;

/// <summary>Optional transport tuning in a tunnel profile. Omitted values use the host defaults.</summary>
public sealed record TunnelProfileTransport(
    TimeSpan? ReconnectMinDelay = null,
    TimeSpan? ReconnectMaxDelay = null,
    TimeSpan? HeartbeatInterval = null,
    int? MaxConcurrentStreams = null,
    TimeSpan? ConnectTimeout = null);

/// <summary>A validated <c>vestigo-tunnel-profile</c> v1 document. Instances contain secrets.</summary>
public sealed class TunnelProfile
{
    public const string Schema = TunnelProfileFields.Schema;
    public const int Version = TunnelProfileFields.Version;
    public const string EndToEndTls = TunnelProfileFields.EndToEnd;
    public const string DirectHttps = TunnelProfileFields.Direct;
    public const int MaxBytes = TunnelProfileFields.MaxBytes;
    public const int MaxCaCertChars = TunnelProfileFields.MaxCaChars;

    private static readonly TunnelProfileJson Writer = new(new JsonSerializerOptions(TunnelProfileJson.Default.Options)
    {
        // Keep '+' in pins and base64 readable. The output is a file and is never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    private readonly byte[]? _relayCaDer;

    public TunnelProfile(
        string mode,
        string relayUrl,
        string nodeId,
        string agentSecret,
        string? relaySpkiPin = null,
        string? relayCaCertPem = null,
        string? publicOrigin = null,
        string? apiToken = null,
        int? listenPort = null,
        TunnelProfileTransport? transport = null)
        : this(Validated(new TunnelProfileFields
        {
            Mode = mode,
            RelayUrl = relayUrl,
            NodeId = nodeId,
            AgentSecret = agentSecret,
            RelaySpkiPin = relaySpkiPin,
            RelayCaCertPem = relayCaCertPem,
            PublicOrigin = publicOrigin,
            ApiToken = apiToken,
            ListenPort = listenPort,
            HasTransport = transport is not null,
            ReconnectMinDelay = transport?.ReconnectMinDelay,
            ReconnectMaxDelay = transport?.ReconnectMaxDelay,
            HeartbeatInterval = transport?.HeartbeatInterval,
            MaxConcurrentStreams = transport?.MaxConcurrentStreams,
            ConnectTimeout = transport?.ConnectTimeout
        }))
    {
    }

    private TunnelProfile(TunnelProfileFields fields)
    {
        Mode = fields.Mode;
        RelayUrl = fields.RelayUrl;
        NodeId = fields.NodeId;
        AgentSecret = fields.AgentSecret;
        RelaySpkiPin = fields.RelaySpkiPin;
        PublicOrigin = fields.PublicOrigin;
        ApiToken = fields.ApiToken;
        ListenPort = fields.ListenPort;
        if (fields.HasTransport)
            Transport = new TunnelProfileTransport(fields.ReconnectMinDelay, fields.ReconnectMaxDelay,
                fields.HeartbeatInterval, fields.MaxConcurrentStreams, fields.ConnectTimeout);
        if (fields.RelayCaDer is { } der)
        {
            _relayCaDer = NormalizeCertificate(der);
            RelayCaCertPem = TunnelProfileFields.EncodePem(_relayCaDer);
        }
    }

    public string Mode { get; }
    public string RelayUrl { get; }
    public string NodeId { get; }
    public string AgentSecret { get; }
    public string? RelaySpkiPin { get; }
    public string? RelayCaCertPem { get; }
    public string? PublicOrigin { get; }
    public string? ApiToken { get; }
    public int? ListenPort { get; }
    public TunnelProfileTransport? Transport { get; }

    public override string ToString() => "Vestigo tunnel profile (redacted)";

    public static TunnelProfile Parse(string json) => new(TunnelProfileFields.Read(json));

    public static TunnelProfile Parse(ReadOnlySpan<byte> utf8) =>
        utf8.Length > MaxBytes
            ? throw new FormatException("Invalid tunnel profile: the file is larger than 1.25 MiB.")
            : new(TunnelProfileFields.Read(utf8.ToArray()));

    public static TunnelProfile FromPairingCode(
        TunnelPairingCode code,
        string? relayCaCertPem = null,
        string? publicOrigin = null,
        string? apiToken = null,
        int? listenPort = null,
        TunnelProfileTransport? transport = null) =>
        new(ModeFromPairing(code.Mode), code.RelayUrl, code.NodeId, code.AgentSecret, code.RelaySpkiPin,
            relayCaCertPem, publicOrigin, apiToken, listenPort, transport);

    /// <summary>Maps the pairing-code mode names <c>e2ee</c> and <c>direct</c> to profile modes.</summary>
    public static string ModeFromPairing(string? mode) => mode switch
    {
        "e2ee" => EndToEndTls,
        "direct" => DirectHttps,
        _ => throw new FormatException("Invalid tunnel profile: mode must be EndToEndTls or DirectHttps.")
    };

    /// <summary>Converts one PEM or DER encoded public certificate to the PEM form stored in a profile.</summary>
    public static string CertificateToPem(ReadOnlySpan<byte> content)
    {
        if (content.Length == 0 || content.Length > MaxCaCertChars)
            throw TunnelProfileFields.InvalidCa();
        byte[] der;
        if (content[0] == 0x30)
        {
            der = TunnelProfileFields.DecodePem(TunnelProfileFields.EncodePem(content.ToArray()));
        }
        else
        {
            ReadOnlySpan<byte> text = content.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? content[3..] : content;
            if (text.ContainsAnyExceptInRange((byte)0, (byte)0x7F))
                throw TunnelProfileFields.InvalidCa();
            der = TunnelProfileFields.DecodePem(System.Text.Encoding.ASCII.GetString(text));
        }
        return TunnelProfileFields.EncodePem(NormalizeCertificate(der));
    }

    public static string GenerateApiToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public byte[]? DecodeRelayCaDer() => (byte[]?)_relayCaDer?.Clone();

    public string ToJson() => JsonSerializer.Serialize(ToDocument(), Writer.TunnelProfileDocument);

    public byte[] ToUtf8Json() => JsonSerializer.SerializeToUtf8Bytes(ToDocument(), Writer.TunnelProfileDocument);

    private TunnelProfileDocument ToDocument() => new(
        Schema, Version, Mode, RelayUrl, NodeId, AgentSecret, RelaySpkiPin, RelayCaCertPem, PublicOrigin,
        ApiToken, ListenPort, Transport);

    private static TunnelProfileFields Validated(TunnelProfileFields fields)
    {
        fields.Validate();
        return fields;
    }

    private static byte[] NormalizeCertificate(byte[] der)
    {
        try
        {
            if (X509Certificate2.GetCertContentType(der) != X509ContentType.Cert)
                throw TunnelProfileFields.InvalidCa();
            using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(der);
            return certificate.RawData;
        }
        catch (CryptographicException)
        {
            throw TunnelProfileFields.InvalidCa();
        }
    }
}

internal sealed record TunnelProfileDocument(
    string Schema, int Version, string Mode, string RelayUrl, string NodeId, string AgentSecret,
    string? RelaySpkiPin, string? RelayCaCertPem, string? PublicOrigin, string? ApiToken, int? ListenPort,
    TunnelProfileTransport? Transport)
{
    public override string ToString() => "Vestigo tunnel profile (redacted)";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(TunnelProfileDocument))]
internal sealed partial class TunnelProfileJson : JsonSerializerContext;
