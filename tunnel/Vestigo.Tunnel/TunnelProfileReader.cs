#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// This strict reader is compiled into both Vestigo.Tunnel and the net48 installer actions,
// so the relay, the host and setup accept exactly the same profile documents.
#if VESTIGO_INSTALLER_LOGIC
namespace Vestigo.Installer.Actions.Logic
#else
namespace Vestigo.Tunnel
#endif
{
    /// <summary>Validated fields of a vestigo-tunnel-profile v1 document. Messages never echo supplied values.</summary>
    internal sealed class TunnelProfileFields
    {
        public const string Schema = "vestigo-tunnel-profile";
        public const int Version = 1;
        public const string EndToEnd = "EndToEndTls";
        public const string Direct = "DirectHttps";
        public const int MaxBytes = 1280 * 1024;
        public const int MaxCaChars = 1024 * 1024;

        public static readonly TimeSpan DefaultReconnectMinDelay = TimeSpan.FromSeconds(2);
        public static readonly TimeSpan DefaultReconnectMaxDelay = TimeSpan.FromSeconds(60);
        public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(20);
        public const int DefaultMaxConcurrentStreams = 32;
        public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);

        private const string PemBegin = "-----BEGIN CERTIFICATE-----";
        private const string PemEnd = "-----END CERTIFICATE-----";

        private static readonly string[] RootKeys =
        {
            "schema", "version", "mode", "relayUrl", "nodeId", "agentSecret", "relaySpkiPin",
            "relayCaCertPem", "publicOrigin", "apiToken", "listenPort", "transport"
        };

        private static readonly string[] TransportKeys =
        {
            "reconnectMinDelay", "reconnectMaxDelay", "heartbeatInterval", "maxConcurrentStreams", "connectTimeout"
        };

        public string Mode = string.Empty;
        public string RelayUrl = string.Empty;
        public string NodeId = string.Empty;
        public string AgentSecret = string.Empty;
        public string? RelaySpkiPin;
        public string? RelayCaCertPem;
        public byte[]? RelayCaDer;
        public string? PublicOrigin;
        public string? ApiToken;
        public int? ListenPort;
        public bool HasTransport;
        public TimeSpan? ReconnectMinDelay;
        public TimeSpan? ReconnectMaxDelay;
        public TimeSpan? HeartbeatInterval;
        public int? MaxConcurrentStreams;
        public TimeSpan? ConnectTimeout;

        public static TunnelProfileFields Read(byte[] utf8)
        {
            if (utf8 == null || utf8.Length == 0) throw Invalid("the file is empty.");
            if (utf8.Length > MaxBytes) throw Invalid("the file is larger than 1.25 MiB.");
            int start = utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF ? 3 : 0;
            string text;
            try { text = new UTF8Encoding(false, true).GetString(utf8, start, utf8.Length - start); }
            catch (DecoderFallbackException) { throw Invalid("the file must be UTF-8 text."); }
            return ReadText(text);
        }

        public static TunnelProfileFields Read(string json)
        {
            if (string.IsNullOrEmpty(json)) throw Invalid("the file is empty.");
            if (json.Length > MaxBytes) throw Invalid("the file is larger than 1.25 MiB.");
            byte[] utf8;
            try { utf8 = new UTF8Encoding(false, true).GetBytes(json); }
            catch (EncoderFallbackException) { throw Invalid("the file must be UTF-8 text."); }
            return Read(utf8);
        }

        private static TunnelProfileFields ReadText(string json)
        {
            try
            {
                using (JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 }))
                {
                    Dictionary<string, JsonElement> root = Members(document.RootElement, RootKeys, "the profile");
                    if (Text(root, "schema", true) != Schema)
                        throw Invalid("this is not a vestigo-tunnel-profile file.");
                    if (Integer(root, "version", true) != Version)
                        throw Invalid("this profile version is not supported.");

                    TunnelProfileFields fields = new TunnelProfileFields
                    {
                        Mode = Text(root, "mode", true)!,
                        RelayUrl = Text(root, "relayUrl", true)!,
                        NodeId = Text(root, "nodeId", true)!,
                        AgentSecret = Text(root, "agentSecret", true)!,
                        RelaySpkiPin = Text(root, "relaySpkiPin", false),
                        RelayCaCertPem = Text(root, "relayCaCertPem", false),
                        PublicOrigin = Text(root, "publicOrigin", false),
                        ApiToken = Text(root, "apiToken", false),
                        ListenPort = Integer(root, "listenPort", false)
                    };
                    if (root.TryGetValue("transport", out JsonElement value))
                    {
                        Dictionary<string, JsonElement> transport = Members(value, TransportKeys, "transport");
                        fields.HasTransport = true;
                        fields.ReconnectMinDelay = Duration(transport, "reconnectMinDelay");
                        fields.ReconnectMaxDelay = Duration(transport, "reconnectMaxDelay");
                        fields.HeartbeatInterval = Duration(transport, "heartbeatInterval");
                        fields.MaxConcurrentStreams = Integer(transport, "maxConcurrentStreams", false);
                        fields.ConnectTimeout = Duration(transport, "connectTimeout");
                    }

                    fields.Validate();
                    return fields;
                }
            }
            catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException || ex is ArgumentException)
            {
                throw Invalid("the file is not valid JSON.");
            }
        }

        public void Validate()
        {
            if (Mode != EndToEnd && Mode != Direct) throw Invalid("mode must be EndToEndTls or DirectHttps.");
            if (!IsRelayUrl(RelayUrl))
                throw Invalid("relayUrl must be an HTTPS URL without credentials, query or fragment.");
            if (!IsNodeId(NodeId))
                throw Invalid("nodeId must be 3-64 lowercase letters, digits or hyphens, starting with a letter.");
            if (!IsSecret(AgentSecret)) throw Invalid("agentSecret must be 32-256 base64url characters.");
            if (RelaySpkiPin != null && !IsPin(RelaySpkiPin))
                throw Invalid("relaySpkiPin must be sha256: followed by a base64 SHA-256 digest.");
            if (PublicOrigin != null && (Mode != Direct || !IsPublicOrigin(PublicOrigin)))
                throw Invalid("publicOrigin needs DirectHttps and an HTTPS origin without a path.");
            if (ApiToken != null && !IsApiToken(ApiToken))
                throw Invalid("apiToken must be 16-200 characters without spaces.");
            if (ListenPort.HasValue && (ListenPort < 1 || ListenPort > 65535))
                throw Invalid("listenPort must be between 1 and 65535.");

            TimeSpan min = ReconnectMinDelay ?? DefaultReconnectMinDelay;
            TimeSpan max = ReconnectMaxDelay ?? DefaultReconnectMaxDelay;
            if (min <= TimeSpan.Zero || max <= TimeSpan.Zero || max > TimeSpan.FromHours(1) || min > max)
                throw Invalid("reconnect delays must be positive, ordered and at most one hour.");
            if (HeartbeatInterval.HasValue &&
                (HeartbeatInterval < TimeSpan.FromSeconds(1) || HeartbeatInterval > TimeSpan.FromMinutes(5)))
                throw Invalid("heartbeatInterval must be between 1 second and 5 minutes.");
            if (MaxConcurrentStreams.HasValue && (MaxConcurrentStreams < 1 || MaxConcurrentStreams > 256))
                throw Invalid("maxConcurrentStreams must be between 1 and 256.");
            if (ConnectTimeout.HasValue && (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > TimeSpan.FromMinutes(10)))
                throw Invalid("connectTimeout must be positive and at most 10 minutes.");

            RelayCaDer = RelayCaCertPem == null ? null : DecodePem(RelayCaCertPem);
        }

        public static bool IsRelayUrl(string? value)
        {
            if (value == null || value.Length > 2048 || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                value.Any(c => c <= ' ' || c >= 0x7F || "\\@?#\"<>`{}|^".IndexOf(c) >= 0))
                return false;
            string authority = value.Substring(8);
            int slash = authority.IndexOf('/');
            if (slash >= 0) authority = authority.Substring(0, slash);
            if (!Regex.IsMatch(authority, @"\A(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?)(:[0-9]{1,5})?\z"))
                return false;
            return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme == "https" && uri.Host.Length > 0 &&
                uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.Port > 0;
        }

        public static bool IsPublicOrigin(string? value) =>
            IsRelayUrl(value) && value!.IndexOfAny(new[] { ',', '%' }) < 0 &&
            value.Substring(8).TrimEnd('/').IndexOf('/') < 0 && !value.EndsWith("//", StringComparison.Ordinal) &&
            new Uri(value).HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

        public static bool IsNodeId(string? value) =>
            value != null && Regex.IsMatch(value, @"\A[a-z][a-z0-9-]{1,62}[a-z0-9]\z");

        public static bool IsSecret(string? value) =>
            value != null && value.Length >= 32 && value.Length <= 256 &&
            value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');

        public static bool IsPin(string? value) =>
            value != null && Regex.IsMatch(value, @"\Asha256:[A-Za-z0-9+/]{42}[AEIMQUYcgkosw048]=\z");

        public static bool IsApiToken(string? value) =>
            value != null && value.Length >= 16 && value.Length <= 200 &&
            !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || char.IsSurrogate(c) || c == '\uFEFF');

        public static string FormatDuration(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

        public static string EncodePem(byte[] der)
        {
            string body = Convert.ToBase64String(der);
            StringBuilder pem = new StringBuilder(PemBegin).Append('\n');
            for (int i = 0; i < body.Length; i += 64)
                pem.Append(body, i, Math.Min(64, body.Length - i)).Append('\n');
            return pem.Append(PemEnd).Append('\n').ToString();
        }

        /// <summary>Accepts exactly one CERTIFICATE block, so private keys and containers are never embedded.</summary>
        public static byte[] DecodePem(string pem)
        {
            if (pem.Length > MaxCaChars) throw InvalidCa();
            string text = pem.Trim(' ', '\t', '\r', '\n');
            if (text.Length <= PemBegin.Length + PemEnd.Length ||
                !text.StartsWith(PemBegin, StringComparison.Ordinal) || !text.EndsWith(PemEnd, StringComparison.Ordinal))
                throw InvalidCa();
            StringBuilder body = new StringBuilder(text.Length);
            for (int i = PemBegin.Length; i < text.Length - PemEnd.Length; i++)
            {
                char c = text[i];
                if (c is ' ' or '\t' or '\r' or '\n') continue;
                if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '+' or '/' or '='))
                    throw InvalidCa();
                body.Append(c);
            }
            if (body.Length == 0 || body.Length % 4 != 0) throw InvalidCa();
            byte[] der;
            try { der = Convert.FromBase64String(body.ToString()); }
            catch (FormatException) { throw InvalidCa(); }
            // Also bound the normalized form, so a validated profile can always be read again.
            if (!IsSingleDerSequence(der) || EncodePem(der).Length > MaxCaChars) throw InvalidCa();
            return der;
        }

        public static FormatException InvalidCa() =>
            Invalid("relayCaCertPem must contain exactly one PEM X.509 certificate.");

        private static bool IsSingleDerSequence(byte[] der)
        {
            if (der.Length < 4 || der[0] != 0x30) return false;
            int header = 2;
            int length = der[1];
            if (length >= 0x80)
            {
                int count = length & 0x7F;
                if (count < 1 || count > 3 || der.Length < 2 + count) return false;
                length = 0;
                for (int i = 0; i < count; i++) length = (length << 8) | der[2 + i];
                header += count;
            }
            return length > 0 && header + length == der.Length && der[header] == 0x30;
        }

        private static Dictionary<string, JsonElement> Members(JsonElement element, string[] allowed, string owner)
        {
            if (element.ValueKind != JsonValueKind.Object) throw Invalid(owner + " must be a JSON object.");
            Dictionary<string, JsonElement> members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                string name = property.Name;
                if (Array.IndexOf(allowed, name) < 0) throw Invalid(owner + " contains an unknown field.");
                if (members.ContainsKey(name)) throw Invalid(name + " appears more than once.");
                members[name] = property.Value;
            }
            return members;
        }

        private static bool TryGet(Dictionary<string, JsonElement> members, string name, bool required, out JsonElement value)
        {
            if (members.TryGetValue(name, out value)) return true;
            if (required) throw Invalid(name + " is required.");
            return false;
        }

        private static string? Text(Dictionary<string, JsonElement> members, string name, bool required)
        {
            if (!TryGet(members, name, required, out JsonElement value)) return null;
            if (value.ValueKind != JsonValueKind.String) throw Invalid(name + " must be a string.");
            return value.GetString();
        }

        private static int? Integer(Dictionary<string, JsonElement> members, string name, bool required)
        {
            if (!TryGet(members, name, required, out JsonElement value)) return null;
            if (value.ValueKind != JsonValueKind.Number ||
                !int.TryParse(value.GetRawText(), NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                throw Invalid(name + " must be a whole number.");
            return number;
        }

        private static TimeSpan? Duration(Dictionary<string, JsonElement> members, string name)
        {
            string? text = Text(members, name, false);
            if (text == null) return null;
            if (!Regex.IsMatch(text, @"\A([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9](\.[0-9]{1,7})?\z") ||
                !TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out TimeSpan value))
                throw Invalid(name + " must use the hh:mm:ss format.");
            return value;
        }

        private static FormatException Invalid(string reason) => new FormatException("Invalid tunnel profile: " + reason);
    }
}
