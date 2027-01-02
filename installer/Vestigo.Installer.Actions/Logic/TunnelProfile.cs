#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vestigo.Installer.Actions.Logic
{
    /// <summary>
    ///     net48 counterpart of Vestigo.Tunnel.TunnelProfile. Both compile the same strict
    ///     TunnelProfileReader, so setup and the host accept the same documents.
    /// </summary>
    public sealed class TunnelProfile
    {
        public const int MaxBytes = TunnelProfileFields.MaxBytes;
        private readonly TunnelProfileFields _fields;
        private readonly byte[]? _relayCaDer;

        private TunnelProfile(TunnelProfileFields fields)
        {
            if (fields.ApiToken != null && ListenSettings.ValidateToken(fields.ApiToken) is string tokenError)
                throw new ArgumentException(tokenError);
            _fields = fields;
            if (fields.RelayCaDer != null)
            {
                _relayCaDer = NormalizeCertificate(fields.RelayCaDer);
                _fields.RelayCaCertPem = TunnelProfileFields.EncodePem(_relayCaDer);
            }
        }

        public string Mode => _fields.Mode;
        public string RelayUrl => _fields.RelayUrl;
        public string NodeId => _fields.NodeId;
        public string AgentSecret => _fields.AgentSecret;
        public string? RelaySpkiPin => _fields.RelaySpkiPin;
        public string? RelayCaCertPem => _fields.RelayCaCertPem;
        public string? PublicOrigin => _fields.PublicOrigin;
        public string? ApiToken => _fields.ApiToken;
        public int? ListenPort => _fields.ListenPort;

        public override string ToString() => "Vestigo tunnel profile (redacted)";

        /// <summary>Throws <see cref="ArgumentException" /> with a message that never contains supplied values.</summary>
        public static TunnelProfile Parse(byte[] utf8)
        {
            try { return new TunnelProfile(TunnelProfileFields.Read(utf8)); }
            catch (FormatException ex) { throw new ArgumentException(ex.Message); }
        }

        public static TunnelProfile ParseText(string json)
        {
            try { return new TunnelProfile(TunnelProfileFields.Read(json)); }
            catch (FormatException ex) { throw new ArgumentException(ex.Message); }
        }

        public byte[]? DecodeRelayCaDer() => (byte[]?)_relayCaDer?.Clone();

        /// <summary>A complete patch: every owned key is written, so nothing from an earlier relay survives.</summary>
        public JsonObject ToSettingsPatch(string? relayCaCertPath = null)
        {
            if (_relayCaDer != null && string.IsNullOrWhiteSpace(relayCaCertPath))
                throw new ArgumentException("The tunnel profile's relay CA certificate was not stored.");
            return new JsonObject
            {
                ["Mode"] = _fields.Mode,
                ["RelayUrl"] = _fields.RelayUrl,
                ["NodeId"] = _fields.NodeId,
                ["AgentSecret"] = _fields.AgentSecret,
                ["AgentSecretFile"] = null,
                ["RelaySpkiPin"] = _fields.RelaySpkiPin,
                ["RelayCaCertPath"] = _relayCaDer == null ? null : relayCaCertPath,
                ["PublicOrigin"] = _fields.PublicOrigin,
                ["ReconnectMinDelay"] = Duration(_fields.ReconnectMinDelay ?? TunnelProfileFields.DefaultReconnectMinDelay),
                ["ReconnectMaxDelay"] = Duration(_fields.ReconnectMaxDelay ?? TunnelProfileFields.DefaultReconnectMaxDelay),
                ["HeartbeatInterval"] = Duration(_fields.HeartbeatInterval ?? TunnelProfileFields.DefaultHeartbeatInterval),
                ["MaxConcurrentStreams"] = _fields.MaxConcurrentStreams ?? TunnelProfileFields.DefaultMaxConcurrentStreams,
                ["ConnectTimeout"] = Duration(_fields.ConnectTimeout ?? TunnelProfileFields.DefaultConnectTimeout)
            };
        }

        /// <summary>Normalized UTF-8 JSON for the hidden wizard snapshot.</summary>
        public byte[] ToUtf8Json()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                using (Utf8JsonWriter writer = new Utf8JsonWriter(stream,
                    new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("schema", TunnelProfileFields.Schema);
                    writer.WriteNumber("version", TunnelProfileFields.Version);
                    writer.WriteString("mode", _fields.Mode);
                    writer.WriteString("relayUrl", _fields.RelayUrl);
                    writer.WriteString("nodeId", _fields.NodeId);
                    writer.WriteString("agentSecret", _fields.AgentSecret);
                    Optional(writer, "relaySpkiPin", _fields.RelaySpkiPin);
                    Optional(writer, "relayCaCertPem", _fields.RelayCaCertPem);
                    Optional(writer, "publicOrigin", _fields.PublicOrigin);
                    Optional(writer, "apiToken", _fields.ApiToken);
                    if (_fields.ListenPort.HasValue) writer.WriteNumber("listenPort", _fields.ListenPort.Value);
                    if (_fields.HasTransport)
                    {
                        writer.WriteStartObject("transport");
                        Optional(writer, "reconnectMinDelay", _fields.ReconnectMinDelay);
                        Optional(writer, "reconnectMaxDelay", _fields.ReconnectMaxDelay);
                        Optional(writer, "heartbeatInterval", _fields.HeartbeatInterval);
                        if (_fields.MaxConcurrentStreams.HasValue)
                            writer.WriteNumber("maxConcurrentStreams", _fields.MaxConcurrentStreams.Value);
                        Optional(writer, "connectTimeout", _fields.ConnectTimeout);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }
                return stream.ToArray();
            }
        }

        private static void Optional(Utf8JsonWriter writer, string name, string? value)
        {
            if (value != null) writer.WriteString(name, value);
        }

        private static void Optional(Utf8JsonWriter writer, string name, TimeSpan? value) =>
            Optional(writer, name, value.HasValue ? Duration(value.Value) : null);

        private static string Duration(TimeSpan value) => TunnelProfileFields.FormatDuration(value);

        private static byte[] NormalizeCertificate(byte[] der)
        {
            try
            {
                // Restrict input to a public certificate before constructing X509Certificate2:
                // the net48 constructor also accepts containers that may carry private keys.
                if (X509Certificate2.GetCertContentType(der) != X509ContentType.Cert)
                    throw TunnelProfileFields.InvalidCa();
#if NETFRAMEWORK
                using (X509Certificate2 certificate = new X509Certificate2(der))
#else
                using (X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(der))
#endif
                    return certificate.RawData;
            }
            catch (CryptographicException)
            {
                throw TunnelProfileFields.InvalidCa();
            }
        }
    }
}
