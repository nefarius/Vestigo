#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vestigo.Installer.Actions.Logic
{
    /// <summary>Existing Vestigo listen settings read from the machine appsettings.json.</summary>
    public sealed class ExistingSettings
    {
        public ExistingSettings(string? address, int? port, IReadOnlyList<string> tokens)
        {
            Address = address;
            Port = port;
            Tokens = tokens;
        }

        public string? Address { get; }

        public int? Port { get; }

        public IReadOnlyList<string> Tokens { get; }
    }

    /// <summary>Validated installer choices, ready to be written to appsettings.json.</summary>
    public sealed class ResolvedSettings
    {
        public ResolvedSettings(
            string listenMode,
            string authMode,
            int port,
            string token,
            string? existingAddress,
            bool replaceApiTokens = false)
        {
            ListenMode = listenMode;
            AuthMode = authMode;
            Port = port;
            Token = token;
            ExistingAddress = existingAddress;
            ReplaceApiTokens = replaceApiTokens;
        }

        /// <summary><see cref="ListenSettings.ListenLocalhost" /> or <see cref="ListenSettings.ListenAny" />.</summary>
        public string ListenMode { get; }

        /// <summary><see cref="ListenSettings.AuthNone" /> or <see cref="ListenSettings.AuthToken" />.</summary>
        public string AuthMode { get; }

        public int Port { get; }

        /// <summary>Empty unless <see cref="AuthMode" /> is token.</summary>
        public string Token { get; }

        /// <summary>Address already in the file; kept when it still matches <see cref="ListenMode" />.</summary>
        public string? ExistingAddress { get; }

        /// <summary>
        ///     True when <c>ApiTokens</c> must become a singleton of <see cref="Token" />, even if that value is
        ///     already in the existing list.
        /// </summary>
        public bool ReplaceApiTokens { get; }

        public bool BindsAny => ListenMode == ListenSettings.ListenAny;
    }

    /// <summary>Maps a protected-settings authentication radio choice onto write-time resolve flags.</summary>
    public sealed class ProtectedUiAuthChoice
    {
        public ProtectedUiAuthChoice(string authMode, bool tokenIsSuggestion, bool requireTokenValidation)
        {
            AuthMode = authMode;
            TokenIsSuggestion = tokenIsSuggestion;
            RequireTokenValidation = requireTokenValidation;
        }

        /// <summary><see cref="ListenSettings.AuthNone" /> or <see cref="ListenSettings.AuthToken" />.</summary>
        public string AuthMode { get; }

        /// <summary>True when an auto-generated placeholder must not replace an existing token.</summary>
        public bool TokenIsSuggestion { get; }

        /// <summary>True when the token box must contain a valid token before Next.</summary>
        public bool RequireTokenValidation { get; }
    }

    /// <summary>Maps a protected-settings listen radio choice onto the listen-mode override forwarded to the elevated write.</summary>
    public sealed class ProtectedUiListenChoice
    {
        public ProtectedUiListenChoice(string listenMode, bool isExplicit)
        {
            ListenMode = listenMode;
            IsExplicit = isExplicit;
        }

        /// <summary><see cref="ListenSettings.ListenAny" />, <see cref="ListenSettings.ListenLocalhost" />, or empty when the saved address is kept.</summary>
        public string ListenMode { get; }

        /// <summary>True when the operator chose an address mode and the saved address must not win.</summary>
        public bool IsExplicit { get; }
    }

    /// <summary>
    ///     Pure installer logic: mode mapping, validation, token generation, and the appsettings.json merge. It is compiled
    ///     into the net48 custom action assembly and into the test project.
    /// </summary>
    public static class ListenSettings
    {
        public const string ListenLocalhost = "localhost";
        public const string ListenAny = "any";
        public const string AuthNone = "none";
        public const string AuthToken = "token";
        public const string UiAuthKeep = "keep";
        public const string UiAuthReplace = "replace";
        public const string UiAuthNone = "none";
        public const string UiListenKeep = "keep";
        public const string UiListenAny = "any";
        public const string UiListenLocalhost = "localhost";
        public const int DefaultPort = 5098;
        public const int MinimumTokenLength = 16;
        public const string LoopbackAddress = "127.0.0.1";
        public const string AnyAddress = "::";
        public const string SectionName = "Vestigo";

        /// <summary>32 random bytes as unpadded base64url (43 characters).</summary>
        public static string GenerateToken()
        {
            byte[] bytes = new byte[32];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static bool IsLoopbackAddress(string? address)
        {
            return address != null && IPAddress.TryParse(address, out IPAddress? ip) &&
                IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
        }

        /// <summary>Maps an existing address and token presence onto listen and auth modes.</summary>
        public static void MapExisting(ExistingSettings existing, out string listenMode, out string authMode)
        {
            bool parsed = existing.Address != null && IPAddress.TryParse(existing.Address, out _);
            listenMode = !parsed || IsLoopbackAddress(existing.Address) ? ListenLocalhost : ListenAny;
            authMode = existing.Tokens.Count > 0 ? AuthToken : AuthNone;
        }

        /// <summary>Reads the Vestigo listen keys. Returns null when the text is missing or not parseable JSON.</summary>
        public static ExistingSettings? ReadExisting(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            JsonNode? root;
            try
            {
                root = SettingsJson.Parse(json!);
            }
            catch (FormatException)
            {
                return null;
            }

            if (!(root is JsonObject rootObject) ||
                !rootObject.TryGetIgnoreCase(SectionName, out JsonNode? section) ||
                !(section is JsonObject vestigo))
            {
                return null;
            }

            string? address = vestigo.TryGetIgnoreCase("ListenAddress", out JsonNode? a) ? a.StringValue() : null;
            int? port = null;
            if (vestigo.TryGetIgnoreCase("ListenPort", out JsonNode? p) && p?.GetValueKind() == JsonValueKind.Number &&
                int.TryParse(p.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort))
            {
                port = parsedPort;
            }

            List<string> tokens = new List<string>();
            if (vestigo.TryGetIgnoreCase("ApiTokens", out JsonNode? t) && t is JsonArray list)
            {
                foreach (JsonNode? item in list)
                {
                    if (item.StringValue() is string text && text.Trim().Length > 0)
                    {
                        tokens.Add(text);
                    }
                }
            }

            return new ExistingSettings(address, port, tokens);
        }

        /// <summary>
        ///     Combines explicit MSI property values with the existing file and defaults. Blank inputs fall back to the
        ///     existing value, then to the default (any address, token, port 5098; on an upgrade with no readable settings, localhost without a token so an existing loopback setup is never widened). A missing token in token mode keeps the
        ///     existing token or generates a new one. When <paramref name="tokenIsSuggestion" /> is true the token is only an
        ///     auto-suggested value the user never edited, so an existing token wins. Throws <see cref="ArgumentException" /> for invalid values.
        /// </summary>
        public static ResolvedSettings Resolve(
            string? listenMode,
            string? authMode,
            string? portText,
            string? token,
            ExistingSettings? existing,
            bool tokenIsSuggestion = false,
            bool isUpgrade = false,
            bool replaceApiTokens = false)
        {
            string? mappedListen = null;
            string? mappedAuth = null;
            if (existing != null)
            {
                MapExisting(existing, out string l, out string a);
                mappedListen = l;
                mappedAuth = a;
            }

            string listen = Normalize(listenMode, "VESTIGO_LISTEN_MODE", mappedListen ?? (isUpgrade ? ListenLocalhost : ListenAny), ListenLocalhost, ListenAny);
            string auth = Normalize(authMode, "VESTIGO_AUTH_MODE", mappedAuth ?? (isUpgrade ? AuthNone : AuthToken), AuthNone, AuthToken);

            int port = existing?.Port is int existingPort && IsValidPort(existingPort) ? existingPort : DefaultPort;
            if (!string.IsNullOrWhiteSpace(portText))
            {
                port = ParsePort(portText!);
            }

            string resolvedToken = string.Empty;
            if (auth == AuthToken)
            {
                string requested = (token ?? string.Empty).Trim();
                if (requested.Length == 0)
                {
                    requested = existing != null && existing.Tokens.Count > 0 ? existing.Tokens[0] : GenerateToken();
                }
                else if (tokenIsSuggestion && existing != null && existing.Tokens.Count > 0)
                {
                    requested = existing.Tokens[0];
                }

                string? tokenError = ValidateToken(requested);
                if (tokenError != null)
                {
                    throw new ArgumentException(tokenError);
                }

                resolvedToken = requested;
            }

            return new ResolvedSettings(listen, auth, port, resolvedToken, existing?.Address, replaceApiTokens);
        }

        /// <summary>
        ///     Initial authentication radio for an unelevated wizard that cannot read the protected settings file.
        ///     An explicit, non-suggested token means replace; an explicit <see cref="AuthNone" /> means no token;
        ///     otherwise keep, including on upgrade so existing tokens are not cleared by clicking Next.
        /// </summary>
        public static string ResolveProtectedUiAuthMode(
            string? authMode,
            string? token,
            bool tokenIsSuggestion,
            bool isUpgrade)
        {
            string? explicitAuth = authMode?.Trim();
            if (!string.IsNullOrEmpty(explicitAuth) &&
                string.Equals(explicitAuth, AuthNone, StringComparison.OrdinalIgnoreCase))
            {
                return UiAuthNone;
            }

            string requested = (token ?? string.Empty).Trim();
            if (requested.Length > 0 && !tokenIsSuggestion)
            {
                return UiAuthReplace;
            }

            string auth = Normalize(
                authMode,
                "VESTIGO_AUTH_MODE",
                AuthToken,
                AuthNone,
                AuthToken);
            return auth == AuthNone ? UiAuthNone : UiAuthKeep;
        }

        /// <summary>
        ///     Maps <see cref="UiAuthKeep" />, <see cref="UiAuthReplace" />, or <see cref="UiAuthNone" /> onto
        ///     <c>VESTIGO_AUTH_MODE</c> and the write-time suggestion/validation flags.
        /// </summary>
        public static ProtectedUiAuthChoice MapProtectedUiAuth(string? uiMode)
        {
            string mode = Normalize(uiMode, "VESTIGO_AUTH_UI_MODE", UiAuthKeep, UiAuthKeep, UiAuthReplace, UiAuthNone);
            if (mode == UiAuthKeep)
            {
                return new ProtectedUiAuthChoice(AuthToken, true, false);
            }

            if (mode == UiAuthReplace)
            {
                return new ProtectedUiAuthChoice(AuthToken, false, true);
            }

            return new ProtectedUiAuthChoice(AuthNone, false, false);
        }

        /// <summary>
        ///     Initial listen radio for an unelevated wizard that cannot read the protected settings file.
        ///     An explicit <see cref="ListenAny" /> or <see cref="ListenLocalhost" /> is kept; otherwise the saved address is kept.
        /// </summary>
        public static string ResolveProtectedUiListenMode(string? listenMode, bool listenModeIsExplicit)
        {
            if (!listenModeIsExplicit || string.IsNullOrWhiteSpace(listenMode))
            {
                return UiListenKeep;
            }

            string mode = Normalize(listenMode, "VESTIGO_LISTEN_MODE", UiListenKeep, ListenLocalhost, ListenAny);
            return mode == ListenLocalhost ? UiListenLocalhost : UiListenAny;
        }

        /// <summary>
        ///     Maps <see cref="UiListenKeep" />, <see cref="UiListenAny" />, or <see cref="UiListenLocalhost" /> onto the
        ///     listen mode forwarded to the elevated write. Keep forwards no mode so the saved address wins.
        /// </summary>
        public static ProtectedUiListenChoice MapProtectedUiListen(string? uiMode)
        {
            string mode = Normalize(uiMode, "VESTIGO_LISTEN_UI_MODE", UiListenKeep, UiListenKeep, UiListenAny, UiListenLocalhost);
            if (mode == UiListenKeep)
            {
                return new ProtectedUiListenChoice(string.Empty, false);
            }

            if (mode == UiListenAny)
            {
                return new ProtectedUiListenChoice(ListenAny, true);
            }

            return new ProtectedUiListenChoice(ListenLocalhost, true);
        }

        public static int ParsePort(string text)
        {
            if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) || !IsValidPort(port))
            {
                throw new ArgumentException("The port must be a number between 1 and 65535.");
            }

            return port;
        }

        public static bool IsValidPort(int port)
        {
            return port >= 1 && port <= 65535;
        }

        /// <summary>Returns an error message, or null when the token is acceptable.</summary>
        public static string? ValidateToken(string token)
        {
            if (token.Length < MinimumTokenLength)
            {
                return "The API token must be at least " + MinimumTokenLength.ToString(CultureInfo.InvariantCulture) + " characters long.";
            }

            foreach (char c in token)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c))
                {
                    return "The API token cannot contain spaces or control characters.";
                }
            }

            return null;
        }

        /// <summary>
        ///     Keep-mode placeholder that can pass <see cref="ValidateToken" /> when existing tokens are unreadable.
        ///     Invalid leftover replace input is discarded; callers must keep <c>tokenIsSuggestion</c> so elevated
        ///     resolve still prefers the existing token.
        /// </summary>
        public static string SuggestedKeepToken(string? token)
        {
            string requested = (token ?? string.Empty).Trim();
            return requested.Length > 0 && ValidateToken(requested) is null ? requested : GenerateToken();
        }

        /// <summary>
        ///     Writes <c>Vestigo:ListenAddress</c>, <c>ListenPort</c>, and <c>ApiTokens</c> into the settings JSON and keeps
        ///     everything else. Existing tokens are kept untouched when the chosen token is already among them,
        ///     unless <see cref="ResolvedSettings.ReplaceApiTokens" /> is set.
        ///     Optional <paramref name="modules" /> and <paramref name="roots" /> write those installer-owned keys too.
        /// </summary>
        /// <param name="existingJson">Current file contents, or null/blank for a new file. Throws <see cref="FormatException" /> when unparseable.</param>
        public static string Merge(
            string? existingJson,
            ResolvedSettings settings,
            IDictionary<string, bool>? modules = null,
            ResolvedRootSettings? roots = null,
            ResolvedTlsSettings? tls = null,
            JsonObject? tunnel = null)
        {
            JsonObject root;
            if (string.IsNullOrWhiteSpace(existingJson))
            {
                root = new JsonObject();
            }
            else
            {
                root = SettingsJson.Parse(existingJson!) as JsonObject
                    ?? throw new FormatException("The settings file does not contain a JSON object.");
            }

            JsonObject vestigo;
            if (root.TryGetIgnoreCase(SectionName, out JsonNode? section) && section is JsonObject existingSection)
            {
                vestigo = existingSection;
            }
            else
            {
                vestigo = new JsonObject();
                root.SetIgnoreCase(SectionName, vestigo);
            }

            string address = ChooseAddress(settings);
            vestigo.SetIgnoreCase("ListenAddress", address);
            vestigo.SetIgnoreCase("ListenPort", settings.Port);

            if (settings.AuthMode == AuthToken)
            {
                bool keep = !settings.ReplaceApiTokens &&
                            vestigo.TryGetIgnoreCase("ApiTokens", out JsonNode? current) && current is JsonArray list &&
                            list.Any(item => item.StringValue() is string text && string.Equals(text, settings.Token, StringComparison.Ordinal));
                if (!keep)
                {
                    vestigo.SetIgnoreCase("ApiTokens", new JsonArray(settings.Token));
                }
            }
            else
            {
                vestigo.SetIgnoreCase("ApiTokens", new JsonArray());
            }

            if (modules != null)
            {
                ModuleSelection.Apply(vestigo, modules);
            }

            if (roots != null)
            {
                RootSettings.Apply(vestigo, roots);
            }

            if (tls != null)
            {
                TlsSettings.Apply(vestigo, tls);
            }

            if (tunnel != null)
            {
                TunnelSettings.Apply(vestigo, tunnel);
            }

            return SettingsJson.Write(root);
        }

        private static string ChooseAddress(ResolvedSettings settings)
        {
            bool existingParsed = settings.ExistingAddress != null && IPAddress.TryParse(settings.ExistingAddress, out _);
            if (settings.BindsAny)
            {
                return existingParsed && !IsLoopbackAddress(settings.ExistingAddress) ? settings.ExistingAddress! : AnyAddress;
            }

            return existingParsed && IsLoopbackAddress(settings.ExistingAddress) ? settings.ExistingAddress! : LoopbackAddress;
        }

        private static string Normalize(string? value, string propertyName, string fallback, params string[] allowed)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            string trimmed = value!.Trim();
            foreach (string candidate in allowed)
            {
                if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            if (allowed.Length == 2)
            {
                throw new ArgumentException(propertyName + " must be '" + allowed[0] + "' or '" + allowed[1] + "'.");
            }

            throw new ArgumentException(propertyName + " must be one of: " + string.Join(", ", allowed) + ".");
        }
    }
}
