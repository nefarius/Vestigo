#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vestigo.Installer.Actions.Logic
{
    public static class TunnelSettings
    {
        public const string Prefix = "VESTIGO_TUNNEL_";
        public const string Profile = Prefix + "PROFILE";
        public const string Mode = Prefix + "MODE";
        public const string PairingCode = Prefix + "PAIRING_CODE";
        public const string PairingCodeFile = Prefix + "PAIRING_CODE_FILE";
        public const string Secret = Prefix + "SECRET";
        public const string SecretFile = Prefix + "SECRET_FILE";
        public const string RelayUrl = Prefix + "RELAY_URL";
        public const string NodeId = Prefix + "NODE_ID";
        public const string RelayPin = Prefix + "RELAY_PIN";
        public const string RelayCaCertPath = Prefix + "RELAY_CA_CERT_PATH";
        public const string PublicOrigin = Prefix + "PUBLIC_ORIGIN";
        public const string ReconnectMinDelay = Prefix + "RECONNECT_MIN_DELAY";
        public const string ReconnectMaxDelay = Prefix + "RECONNECT_MAX_DELAY";
        public const string HeartbeatInterval = Prefix + "HEARTBEAT_INTERVAL";
        public const string MaxConcurrentStreams = Prefix + "MAX_CONCURRENT_STREAMS";
        public const string ConnectTimeout = Prefix + "CONNECT_TIMEOUT";
        public const string Off = "off";
        public const string Keep = "keep";
        public const string EndToEnd = "e2ee";
        public const string Direct = "direct";

        private static readonly (string Property, string Setting)[] Fields =
        {
            (RelayUrl, "RelayUrl"),
            (NodeId, "NodeId"),
            (Secret, "AgentSecret"),
            (SecretFile, "AgentSecretFile"),
            (RelayPin, "RelaySpkiPin"),
            (RelayCaCertPath, "RelayCaCertPath"),
            (PublicOrigin, "PublicOrigin"),
            (ReconnectMinDelay, "ReconnectMinDelay"),
            (ReconnectMaxDelay, "ReconnectMaxDelay"),
            (HeartbeatInterval, "HeartbeatInterval"),
            (MaxConcurrentStreams, "MaxConcurrentStreams"),
            (ConnectTimeout, "ConnectTimeout")
        };

        public static IEnumerable<string> Properties => new[] { Profile }.Concat(LegacyProperties);

        private static IEnumerable<string> LegacyProperties =>
            new[] { Mode, PairingCode, PairingCodeFile }.Concat(Fields.Select(entry => entry.Property));

        /// <summary>True when a per-field or pairing-code property is set; these are for silent installs only.</summary>
        public static bool HasLegacyInput(Func<string, string> read) => LegacyProperties.Any(name => Present(read(name)));

        internal static string? ReadSaved(JsonObject? saved, string setting) =>
            saved != null && saved.TryGetIgnoreCase(setting, out JsonNode? value) ? value.StringValue() : null;

        /// <summary>Validates the profile path and its exclusivity. Returns null when no profile was supplied.</summary>
        public static string? ProfilePath(Func<string, string> read)
        {
            string path = read(Profile).Trim();
            if (!Present(path)) return null;
            if (HasLegacyInput(read))
                throw new ArgumentException(Profile + " cannot be combined with other VESTIGO_TUNNEL_* properties.");
            RequireAbsolute(Profile, path);
            return path;
        }

        public static JsonObject ResolveProfile(TunnelProfile profile, ResolvedSettings listen, Func<byte[], string> storeRelayCa)
        {
            ValidateAccess(listen, false, false);
            byte[]? der = profile.DecodeRelayCaDer();
            return profile.ToSettingsPatch(der == null ? null : storeRelayCa(der));
        }

        public static JsonObject? ReadExisting(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                if (SettingsJson.Parse(json!) is JsonObject root &&
                    root.TryGetIgnoreCase(ListenSettings.SectionName, out JsonNode? child) && child is JsonObject vestigo)
                    return ReadSection(vestigo);
            }
            catch (FormatException) { }
            return null;
        }

        /// <summary>Returns only owned keys to change; an empty patch keeps the saved section untouched.</summary>
        public static JsonObject Resolve(Func<string, string> read, JsonObject? saved, bool preserve,
            ResolvedSettings listen, Func<string, string>? readPairingFile = null,
            bool deferSavedValidation = false, bool preview = false,
            bool deferSavedListen = false, bool deferSavedAuth = false)
        {
            if (Present(read(Profile)))
                throw new ArgumentException(Profile + " must be read by elevated setup.");
            string requestedMode = read(Mode).Trim().ToLowerInvariant();
            string code = read(PairingCode).Trim();
            string file = read(PairingCodeFile).Trim();
            JsonObject changes = new JsonObject();
            if (Present(code) || Present(file))
            {
                if ((Present(code) && Present(file)) || Present(requestedMode) ||
                    Fields.Any(field => Present(read(field.Property))))
                    throw new ArgumentException("Supply exactly one tunnel pairing source or explicit tunnel settings, not both.");
                if (Present(file))
                {
                    RequireAbsolute(PairingCodeFile, file);
                    if (readPairingFile == null)
                    {
                        if (preview)
                        {
                            // Every pairing code enables a tunnel, even when only elevated setup can read it.
                            ValidateAccess(listen, deferSavedListen, deferSavedAuth);
                            return changes;
                        }
                        throw new ArgumentException("The tunnel pairing-code file must be read by elevated setup.");
                    }
                    code = readPairingFile(file);
                }

                ReadPairingCode(code, changes, out requestedMode);
            }
            else
            {
                foreach ((string property, string setting) in Fields)
                {
                    string input = read(property).Trim();
                    if (!Present(input)) continue;
                    if (input == "-" && IsClearable(property))
                    {
                        changes[setting] = null;
                    }
                    else if (IsTiming(property))
                    {
                        if (!TimeSpan.TryParseExact(input, "c", CultureInfo.InvariantCulture, out TimeSpan duration))
                            throw new ArgumentException(property + " must be a duration in [d.]hh:mm:ss format.");
                        changes[setting] = duration.ToString("c", CultureInfo.InvariantCulture);
                    }
                    else if (property == MaxConcurrentStreams)
                    {
                        if (!int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out int limit))
                            throw new ArgumentException(property + " must be a non-negative integer.");
                        changes[setting] = limit;
                    }
                    else
                    {
                        changes[setting] = input;
                    }
                }

                if (Present(read(Secret)) && read(Secret).Trim() != "-" &&
                    Present(read(SecretFile)) && read(SecretFile).Trim() != "-")
                    throw new ArgumentException("Choose only one tunnel agent secret source.");
                if (changes["AgentSecret"] != null) changes["AgentSecretFile"] = null;
                if (changes["AgentSecretFile"] != null) changes["AgentSecret"] = null;
            }

            if (!Present(requestedMode))
                requestedMode = changes.Count == 0 ? (preserve ? Keep : Off) : SavedMode(saved);

            switch (requestedMode)
            {
                case Keep:
                    if (changes.Count != 0)
                        throw new ArgumentException("Keep existing tunnel settings cannot be combined with tunnel overrides.");
                    break;
                case Off: changes["Mode"] = "Off"; break;
                case EndToEnd:
                    changes["Mode"] = "EndToEndTls";
                    if (!changes.ContainsKey("PublicOrigin")) changes["PublicOrigin"] = null;
                    break;
                case Direct: changes["Mode"] = "DirectHttps"; break;
                default: throw new ArgumentException("VESTIGO_TUNNEL_MODE must be off, e2ee, direct, or keep.");
            }

            string mode = requestedMode == Keep ? SavedMode(saved) : requestedMode;
            if (mode != Off) ValidateAccess(listen, deferSavedListen, deferSavedAuth);
            Validate(changes, saved, mode, deferSavedValidation);
            return changes;
        }

        public static void Apply(JsonObject vestigo, JsonObject patch)
        {
            if (patch.Count == 0) return;
            JsonObject? tunnel = ReadSection(vestigo);
            if (tunnel == null)
            {
                tunnel = new JsonObject();
                vestigo.SetIgnoreCase("Tunnel", tunnel);
            }
            // Write explicit nulls for cleared fields so they also shadow running
            // values when the configuration editor overlays the machine file.
            foreach (KeyValuePair<string, JsonNode?> change in patch)
                tunnel.SetIgnoreCase(change.Key, change.Value?.DeepClone());
        }

        private static void ValidateAccess(ResolvedSettings listen, bool deferSavedListen, bool deferSavedAuth)
        {
            if ((!deferSavedListen && listen.BindsAny) ||
                (!deferSavedAuth && (listen.AuthMode != ListenSettings.AuthToken || !Present(listen.Token))))
                throw new ArgumentException("A remote tunnel requires Localhost only and bearer API token authentication.");
        }

        private static void Validate(JsonObject changes, JsonObject? saved, string mode, bool deferred)
        {
            JsonNode? Get(string name) => changes.TryGetIgnoreCase(name, out JsonNode? value) ? value :
                saved != null && saved.TryGetIgnoreCase(name, out value) ? value : null;
            string? Text(string name) => Get(name).StringValue();

            if (changes.Count == 0 || mode == Off) return;
            string? url = Text("RelayUrl"), node = Text("NodeId"), secret = Text("AgentSecret"),
                secretFile = Text("AgentSecretFile"), pin = Text("RelaySpkiPin"), ca = Text("RelayCaCertPath"),
                origin = Text("PublicOrigin");

            if ((Present(url) || (mode != Off && !deferred)) && !ValidHttps(url, 2048))
                throw new ArgumentException("The tunnel relay URL must be an absolute HTTPS URL without user info, query or fragment.");
            if ((Present(node) || (mode != Off && !deferred)) && !ValidNodeId(node))
                throw new ArgumentException("The tunnel node ID must be 3 to 64 lowercase letters, digits or hyphens, starting with a letter and ending with a letter or digit.");
            if (Present(secret) && !ValidSecret(secret))
                throw new ArgumentException("The tunnel agent secret must contain 32 to 256 base64url characters.");
            if ((Present(secret) && Present(secretFile)) || (!deferred && mode != Off && !Present(secret) && !Present(secretFile)))
                throw new ArgumentException("An enabled tunnel requires exactly one agent secret source.");
            if (Present(secretFile)) RequireAbsolute(SecretFile, secretFile!);
            if (Present(ca)) RequireAbsolute(RelayCaCertPath, ca!);
            if (Present(pin) && !ValidPin(pin!))
                throw new ArgumentException("The relay pin must use sha256: followed by a base64-encoded SHA-256 digest.");
            if (Present(origin) && (mode != Direct || !ValidPublicOrigin(origin!)))
                throw new ArgumentException("The tunnel public origin is only used in Direct HTTPS and must be an HTTPS origin without a path, user info, query or fragment.");

            // Timing defaults must match the host; validate merged values after elevation.
            TimeSpan Duration(string name, int seconds, TimeSpan maximum)
            {
                string? value = Text(name);
                if (value == null) return TimeSpan.FromSeconds(seconds);
                if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out TimeSpan result) &&
                    result > TimeSpan.Zero && result <= maximum)
                    return result;
                throw new ArgumentException("Tunnel " + name + " must be a positive duration of at most " + maximum + ".");
            }
            TimeSpan min = Duration("ReconnectMinDelay", 2, TimeSpan.FromHours(1));
            TimeSpan max = Duration("ReconnectMaxDelay", 60, TimeSpan.FromHours(1));
            if ((!deferred || (changes.ContainsKey("ReconnectMinDelay") && changes.ContainsKey("ReconnectMaxDelay"))) && min > max)
                throw new ArgumentException("Tunnel ReconnectMinDelay cannot exceed ReconnectMaxDelay.");
            if (Text("HeartbeatInterval") is string heartbeat &&
                (!TimeSpan.TryParse(heartbeat, CultureInfo.InvariantCulture, out TimeSpan interval) ||
                 interval < TimeSpan.FromSeconds(1) || interval > TimeSpan.FromMinutes(5)))
                throw new ArgumentException("Tunnel HeartbeatInterval must be between one second and five minutes.");
            Duration("ConnectTimeout", 15, TimeSpan.FromMinutes(10));
            if (Get("MaxConcurrentStreams") is JsonNode count &&
                (!int.TryParse(count.StringValue() ?? count.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ||
                 number < 1 || number > 256))
                throw new ArgumentException("Tunnel MaxConcurrentStreams must be between 1 and 256.");
        }

        // net48 cannot reference the host's .NET 10 pairing codec. Keep its v1 wire checks in sync;
        // parity tests feed this reader a code emitted by Vestigo.Tunnel.
        private static void ReadPairingCode(string code, JsonObject changes, out string mode)
        {
            const string prefix = "vestigo-tunnel://v1#";
            try
            {
                if (!code.StartsWith(prefix, StringComparison.Ordinal) || code.Length > 8192)
                    throw new FormatException();
                string payload = code.Substring(prefix.Length);
                if (!payload.All(IsBase64Url)) throw new FormatException();
                string padded = payload.Replace('-', '+').Replace('_', '/') + new string('=', (4 - payload.Length % 4) % 4);
                using (JsonDocument doc = JsonDocument.Parse(Convert.FromBase64String(padded)))
                {
                    JsonElement root = doc.RootElement;
                    foreach (JsonProperty property in root.EnumerateObject())
                        if (property.Name != "relayUrl" && property.Name != "nodeId" && property.Name != "agentSecret" &&
                            property.Name != "mode" && property.Name != "relaySpkiPin")
                            throw new FormatException();
                    string? url = root.GetProperty("relayUrl").GetString();
                    string? node = root.GetProperty("nodeId").GetString();
                    string? secret = root.GetProperty("agentSecret").GetString();
                    string? pin = root.TryGetProperty("relaySpkiPin", out JsonElement value) ? value.GetString() : null;
                    mode = root.GetProperty("mode").GetString() ?? string.Empty;
                    if (!ValidHttps(url, 2048) || !ValidNodeId(node) || !ValidSecret(secret) ||
                        (pin != null && !ValidPin(pin)) || (mode != EndToEnd && mode != Direct))
                        throw new FormatException();
                    changes["RelayUrl"] = url;
                    changes["NodeId"] = node;
                    changes["AgentSecret"] = secret;
                    changes["AgentSecretFile"] = null;
                    changes["RelaySpkiPin"] = pin;
                }
            }
            catch (Exception ex) when (ex is JsonException || ex is FormatException ||
                ex is InvalidOperationException || ex is KeyNotFoundException || ex is ArgumentException)
            {
                throw new ArgumentException("Invalid Vestigo tunnel pairing code.");
            }
        }

        private static JsonObject? ReadSection(JsonObject vestigo) =>
            vestigo.TryGetIgnoreCase("Tunnel", out JsonNode? result) ? result as JsonObject : null;
        private static string SavedMode(JsonObject? saved) =>
            saved != null && saved.TryGetIgnoreCase("Mode", out JsonNode? value)
                ? (value.StringValue()?.ToLowerInvariant() switch { "endtoendtls" => EndToEnd, "directhttps" => Direct, _ => Off })
                : Off;
        private static bool ValidHttps(string? value, int maxLength) =>
            value != null && value.Length <= maxLength && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
            uri.Scheme == "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0;
        private static bool ValidPublicOrigin(string value) =>
            ValidHttps(value, 2048) && value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or ',' or '%' or '@' or '?' or '#') &&
            !value.Substring("https://".Length).TrimEnd('/').Contains("/") && !value.EndsWith("//", StringComparison.Ordinal) &&
            new Uri(value).HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;
        private static bool ValidNodeId(string? value) => value != null && Regex.IsMatch(value, @"\A[a-z][a-z0-9-]{1,62}[a-z0-9]\z");
        private static bool ValidSecret(string? value) => value != null && value.Length >= 32 && value.Length <= 256 && value.All(IsBase64Url);
        private static bool ValidPin(string value)
        {
            if (value.Length != 51 || !value.StartsWith("sha256:", StringComparison.Ordinal)) return false;
            try { return Convert.FromBase64String(value.Substring(7)).Length == 32; }
            catch (FormatException) { return false; }
        }
        private static bool IsBase64Url(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_';
        private static bool Present(string? value) => !string.IsNullOrWhiteSpace(value);
        private static bool IsClearable(string property) => !IsTiming(property) && property != MaxConcurrentStreams;
        private static bool IsTiming(string property) =>
            property == ReconnectMinDelay || property == ReconnectMaxDelay || property == HeartbeatInterval || property == ConnectTimeout;
        private static void RequireAbsolute(string property, string value)
        {
            if (!Regex.IsMatch(value, @"\A[a-zA-Z]:[\\/]") && !value.StartsWith(@"\\", StringComparison.Ordinal))
                throw new ArgumentException(property + " must be an absolute path.");
        }
    }
}
