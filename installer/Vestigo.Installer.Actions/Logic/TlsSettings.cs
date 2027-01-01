#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Vestigo.Installer.Actions.Logic
{
    /// <summary>Existing Vestigo:Tls settings read from the machine appsettings.json.</summary>
    public sealed class ExistingTlsSettings
    {
        public ExistingTlsSettings(
            string? mode,
            string? certificatePath,
            string? privateKeyPath,
            string? certificatePassword,
            string? certificatePasswordFile,
            string? storeThumbprint,
            string? storeLocation,
            IReadOnlyList<string> sans)
        {
            Mode = mode;
            CertificatePath = certificatePath;
            PrivateKeyPath = privateKeyPath;
            CertificatePassword = certificatePassword;
            CertificatePasswordFile = certificatePasswordFile;
            StoreThumbprint = storeThumbprint;
            StoreLocation = storeLocation;
            Sans = sans;
        }

        public string? Mode { get; }

        public string? CertificatePath { get; }

        public string? PrivateKeyPath { get; }

        public string? CertificatePassword { get; }

        public string? CertificatePasswordFile { get; }

        public string? StoreThumbprint { get; }

        public string? StoreLocation { get; }

        public IReadOnlyList<string> Sans { get; }
    }

    /// <summary>Validated installer TLS choices, ready to be written to appsettings.json.</summary>
    public sealed class ResolvedTlsSettings
    {
        public ResolvedTlsSettings(
            bool keep,
            string mode,
            string? certificatePath,
            string? privateKeyPath,
            string? certificatePassword,
            string? certificatePasswordFile,
            string? storeThumbprint,
            string? storeLocation,
            IReadOnlyList<string> sans)
        {
            Keep = keep;
            Mode = mode;
            CertificatePath = certificatePath;
            PrivateKeyPath = privateKeyPath;
            CertificatePassword = certificatePassword;
            CertificatePasswordFile = certificatePasswordFile;
            StoreThumbprint = storeThumbprint;
            StoreLocation = storeLocation;
            Sans = sans;
        }

        public static ResolvedTlsSettings KeepExisting { get; } =
            new ResolvedTlsSettings(true, TlsSettings.ModeKeep, null, null, null, null, null, null, new string[0]);

        public bool Keep { get; }

        /// <summary><see cref="TlsSettings.ModeOff" />, <see cref="TlsSettings.ModeAuto" />, <see cref="TlsSettings.ModeCertificate" />, or <see cref="TlsSettings.ModeKeep" />.</summary>
        public string Mode { get; }

        public string? CertificatePath { get; }

        public string? PrivateKeyPath { get; }

        public string? CertificatePassword { get; }

        public string? CertificatePasswordFile { get; }

        public string? StoreThumbprint { get; }

        public string? StoreLocation { get; }

        public IReadOnlyList<string> Sans { get; }

        public string ServerMode
        {
            get
            {
                if (Mode == TlsSettings.ModeAuto)
                {
                    return TlsSettings.ServerAuto;
                }

                if (Mode == TlsSettings.ModeCertificate)
                {
                    return TlsSettings.ServerCertificate;
                }

                return TlsSettings.ServerOff;
            }
        }
    }

    /// <summary>Maps a protected-settings TLS radio choice onto write-time resolve flags.</summary>
    public sealed class ProtectedUiTlsChoice
    {
        public ProtectedUiTlsChoice(string mode, bool isExplicit)
        {
            Mode = mode;
            IsExplicit = isExplicit;
        }

        public string Mode { get; }

        public bool IsExplicit { get; }
    }

    /// <summary>
    ///     Pure installer logic for Vestigo:Tls. Fresh installs default to Off. Upgrade and repair keep the saved
    ///     section unless the operator changes it. Certificate passwords are never described in installer logs.
    /// </summary>
    public static class TlsSettings
    {
        public const string ModeOff = "off";
        public const string ModeAuto = "auto";
        public const string ModeCertificate = "certificate";
        public const string ModeKeep = "keep";

        public const string UiKeep = "keep";
        public const string UiOff = "off";
        public const string UiAuto = "auto";
        public const string UiCertificate = "certificate";

        public const string ServerOff = "Off";
        public const string ServerAuto = "AutoSelfSigned";
        public const string ServerCertificate = "Certificate";
        public const string ServerLocalMachine = "LocalMachine";
        public const string ServerCurrentUser = "CurrentUser";

        /// <summary>Installer password value that removes a saved PFX password instead of keeping it.</summary>
        public const string ClearPasswordSentinel = "-";

        public static ExistingTlsSettings? ReadExisting(string? json)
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
                !rootObject.TryGetIgnoreCase(ListenSettings.SectionName, out JsonNode? section) ||
                !(section is JsonObject vestigo) ||
                !vestigo.TryGetIgnoreCase("Tls", out JsonNode? tlsNode) ||
                !(tlsNode is JsonObject tls))
            {
                return null;
            }

            List<string> sans = new List<string>();
            if (tls.TryGetIgnoreCase("AdditionalSubjectAlternativeNames", out JsonNode? names) && names is JsonArray list)
            {
                foreach (JsonNode? item in list)
                {
                    if (item.StringValue() is string text && text.Trim().Length > 0)
                    {
                        sans.Add(text.Trim());
                    }
                }
            }

            return new ExistingTlsSettings(
                tls.TryGetIgnoreCase("Mode", out JsonNode? mode) ? mode.StringValue() : null,
                tls.TryGetIgnoreCase("CertificatePath", out JsonNode? path) ? path.StringValue() : null,
                tls.TryGetIgnoreCase("PrivateKeyPath", out JsonNode? key) ? key.StringValue() : null,
                tls.TryGetIgnoreCase("CertificatePassword", out JsonNode? password) ? password.StringValue() : null,
                tls.TryGetIgnoreCase("CertificatePasswordFile", out JsonNode? passwordFile) ? passwordFile.StringValue() : null,
                tls.TryGetIgnoreCase("StoreThumbprint", out JsonNode? thumbprint) ? thumbprint.StringValue() : null,
                tls.TryGetIgnoreCase("StoreLocation", out JsonNode? location) ? location.StringValue() : null,
                sans);
        }

        public static string MapExistingMode(ExistingTlsSettings? existing)
        {
            string? mode = existing?.Mode;
            if (string.Equals(mode, ServerAuto, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, ModeAuto, StringComparison.OrdinalIgnoreCase))
            {
                return ModeAuto;
            }

            if (string.Equals(mode, ServerCertificate, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, ModeCertificate, StringComparison.OrdinalIgnoreCase))
            {
                return ModeCertificate;
            }

            return ModeOff;
        }

        public static string ResolveProtectedUiMode(string? mode, bool modeIsExplicit)
        {
            if (!modeIsExplicit || string.IsNullOrWhiteSpace(mode))
            {
                return UiKeep;
            }

            return Normalize(mode, "VESTIGO_TLS_MODE", UiKeep, ModeOff, ModeAuto, ModeCertificate);
        }

        public static ProtectedUiTlsChoice MapProtectedUi(string? uiMode)
        {
            string mode = Normalize(uiMode, "VESTIGO_TLS_UI_MODE", UiKeep, UiKeep, UiOff, UiAuto, UiCertificate);
            if (mode == UiKeep)
            {
                return new ProtectedUiTlsChoice(string.Empty, false);
            }

            return new ProtectedUiTlsChoice(mode, true);
        }

        public static ResolvedTlsSettings Resolve(
            string? mode,
            string? certificatePath,
            string? privateKeyPath,
            string? certificatePassword,
            string? certificatePasswordFile,
            string? storeThumbprint,
            string? storeLocation,
            string? sansText,
            ExistingTlsSettings? existing,
            bool isUpgrade = false)
        {
            if (string.IsNullOrWhiteSpace(mode))
            {
                if (HasCertificateInputs(
                        certificatePath,
                        privateKeyPath,
                        certificatePassword,
                        certificatePasswordFile,
                        storeThumbprint,
                        sansText,
                        storeLocation))
                {
                    mode = InferMode(
                        certificatePath,
                        privateKeyPath,
                        certificatePassword,
                        certificatePasswordFile,
                        storeThumbprint,
                        sansText);
                }
                else if (existing != null || isUpgrade)
                {
                    return ResolvedTlsSettings.KeepExisting;
                }
                else
                {
                    return Off();
                }
            }

            string chosen = Normalize(mode, "VESTIGO_TLS_MODE", ModeOff, ModeOff, ModeAuto, ModeCertificate, ModeKeep);
            if (chosen == ModeKeep)
            {
                return ResolvedTlsSettings.KeepExisting;
            }

            IReadOnlyList<string> sans = ParseSans(sansText);
            if (chosen == ModeOff)
            {
                RejectMaterial("off", certificatePath, privateKeyPath, certificatePassword, certificatePasswordFile, storeThumbprint, sans);
                return Off();
            }

            if (chosen == ModeAuto)
            {
                RejectMaterial("auto", certificatePath, privateKeyPath, certificatePassword, certificatePasswordFile, storeThumbprint, new string[0]);
                foreach (string name in sans)
                {
                    if (!IsValidSan(name))
                    {
                        throw new ArgumentException("VESTIGO_TLS_SANS entries must be DNS names or IP addresses without wildcards.");
                    }
                }

                return new ResolvedTlsSettings(false, ModeAuto, null, null, null, null, null, null, sans);
            }

            bool hasPath = !string.IsNullOrWhiteSpace(certificatePath);
            bool hasStore = !string.IsNullOrWhiteSpace(storeThumbprint);
            if (hasPath == hasStore)
            {
                throw new ArgumentException("VESTIGO_TLS_MODE=certificate requires VESTIGO_TLS_CERT_PATH or VESTIGO_TLS_STORE_THUMBPRINT, not both.");
            }

            if (hasPath)
            {
                RequireAbsolute("VESTIGO_TLS_CERT_PATH", certificatePath);
                if (IsClearPassword(certificatePassword))
                {
                    if (!string.IsNullOrWhiteSpace(certificatePasswordFile))
                    {
                        throw new ArgumentException("VESTIGO_TLS_CERT_PASSWORD and VESTIGO_TLS_CERT_PASSWORD_FILE cannot both be set.");
                    }

                    certificatePassword = null;
                    certificatePasswordFile = null;
                }
                else if (string.IsNullOrEmpty(certificatePassword) &&
                    string.IsNullOrWhiteSpace(certificatePasswordFile) &&
                    SameCertificatePath(certificatePath, existing?.CertificatePath))
                {
                    certificatePassword = existing!.CertificatePassword;
                    certificatePasswordFile = existing.CertificatePasswordFile;
                }
            }

            if (!string.IsNullOrWhiteSpace(privateKeyPath))
            {
                if (hasStore)
                {
                    throw new ArgumentException("VESTIGO_TLS_STORE_THUMBPRINT cannot be combined with a certificate file or password.");
                }

                RequireAbsolute("VESTIGO_TLS_KEY_PATH", privateKeyPath);
            }

            if (!string.IsNullOrEmpty(certificatePassword) && !string.IsNullOrWhiteSpace(certificatePasswordFile))
            {
                throw new ArgumentException("VESTIGO_TLS_CERT_PASSWORD and VESTIGO_TLS_CERT_PASSWORD_FILE cannot both be set.");
            }

            if (!string.IsNullOrWhiteSpace(certificatePasswordFile))
            {
                RequireAbsolute("VESTIGO_TLS_CERT_PASSWORD_FILE", certificatePasswordFile);
            }

            string? location = null;
            if (hasStore)
            {
                if (!string.IsNullOrWhiteSpace(privateKeyPath) ||
                    !string.IsNullOrEmpty(certificatePassword) ||
                    !string.IsNullOrWhiteSpace(certificatePasswordFile))
                {
                    throw new ArgumentException("VESTIGO_TLS_STORE_THUMBPRINT cannot be combined with a certificate file or password.");
                }

                if (NormalizeThumbprint(storeThumbprint) is null)
                {
                    throw new ArgumentException("VESTIGO_TLS_STORE_THUMBPRINT must be a hexadecimal SHA-1 thumbprint.");
                }

                location = string.IsNullOrWhiteSpace(storeLocation)
                    ? ServerLocalMachine
                    : NormalizeStoreLocation(storeLocation!);
            }

            if (sans.Count > 0)
            {
                throw new ArgumentException("VESTIGO_TLS_SANS is only used with VESTIGO_TLS_MODE=auto.");
            }

            return new ResolvedTlsSettings(
                false,
                ModeCertificate,
                BlankToNull(certificatePath),
                BlankToNull(privateKeyPath),
                PasswordOrNull(certificatePassword),
                BlankToNull(certificatePasswordFile),
                BlankToNull(storeThumbprint),
                location,
                new string[0]);
        }

        public static void Apply(JsonObject vestigo, ResolvedTlsSettings settings)
        {
            if (settings.Keep)
            {
                return;
            }

            JsonObject tls;
            if (vestigo.TryGetIgnoreCase("Tls", out JsonNode? existing) && existing is JsonObject existingTls)
            {
                tls = existingTls;
            }
            else
            {
                tls = new JsonObject();
                vestigo.SetIgnoreCase("Tls", tls);
            }

            tls.SetIgnoreCase("Mode", settings.ServerMode);
            if (settings.Mode == ModeOff)
            {
                Remove(tls, "CertificatePath");
                Remove(tls, "PrivateKeyPath");
                Remove(tls, "CertificatePassword");
                Remove(tls, "CertificatePasswordFile");
                Remove(tls, "StoreThumbprint");
                Remove(tls, "StoreLocation");
                Remove(tls, "AdditionalSubjectAlternativeNames");
                return;
            }

            if (settings.Mode == ModeAuto)
            {
                Remove(tls, "CertificatePath");
                Remove(tls, "PrivateKeyPath");
                Remove(tls, "CertificatePassword");
                Remove(tls, "CertificatePasswordFile");
                Remove(tls, "StoreThumbprint");
                Remove(tls, "StoreLocation");
                if (settings.Sans.Count == 0)
                {
                    Remove(tls, "AdditionalSubjectAlternativeNames");
                }
                else
                {
                    JsonArray names = new JsonArray();
                    foreach (string name in settings.Sans)
                    {
                        names.Add(name);
                    }

                    tls.SetIgnoreCase("AdditionalSubjectAlternativeNames", names);
                }

                return;
            }

            SetOrRemove(tls, "CertificatePath", settings.CertificatePath);
            SetOrRemove(tls, "PrivateKeyPath", settings.PrivateKeyPath);
            if (string.IsNullOrEmpty(settings.CertificatePassword))
            {
                Remove(tls, "CertificatePassword");
            }
            else
            {
                tls.SetIgnoreCase("CertificatePassword", settings.CertificatePassword);
            }

            SetOrRemove(tls, "CertificatePasswordFile", settings.CertificatePasswordFile);
            SetOrRemove(tls, "StoreThumbprint", settings.StoreThumbprint);
            SetOrRemove(tls, "StoreLocation", settings.StoreLocation);
            Remove(tls, "AdditionalSubjectAlternativeNames");
        }

        public static IReadOnlyList<string> ParseSans(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return new string[0];
            }

            List<string> names = new List<string>();
            foreach (string part in text!.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim();
                if (trimmed.Length > 0)
                {
                    names.Add(trimmed);
                }
            }

            return names;
        }

        public static string JoinSans(IReadOnlyList<string>? names)
        {
            if (names == null || names.Count == 0)
            {
                return string.Empty;
            }

            return string.Join(",", names);
        }

        internal static string? NormalizeThumbprint(string? thumbprint)
        {
            if (string.IsNullOrWhiteSpace(thumbprint))
            {
                return null;
            }

            string hex = thumbprint!.Replace(" ", "").Replace(":", "").Trim();
            if (hex.Length < 32 || hex.Length > 64)
            {
                return null;
            }

            foreach (char character in hex)
            {
                if (!IsHex(character))
                {
                    return null;
                }
            }

            return hex.ToUpperInvariant();
        }

        internal static bool IsValidSan(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            string name = value!.Trim();
            if (name.Length > 253 || name.IndexOf('*') >= 0 || name.IndexOf(' ') >= 0 || name.IndexOf("..", StringComparison.Ordinal) >= 0)
            {
                return false;
            }

            System.Net.IPAddress? ip;
            if (System.Net.IPAddress.TryParse(name, out ip))
            {
                return true;
            }

            if (name.Length == 0)
            {
                return false;
            }

            char first = name[0];
            char last = name[name.Length - 1];
            if (!IsDnsEdge(first) || !IsDnsEdge(last))
            {
                return false;
            }

            foreach (char character in name)
            {
                if (!IsDnsEdge(character) && character != '.' && character != '-')
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsDnsEdge(char character) =>
            character == '_' || (character <= 127 && char.IsLetterOrDigit(character));

        private static bool IsHex(char character) =>
            (character >= '0' && character <= '9') ||
            (character >= 'A' && character <= 'F') ||
            (character >= 'a' && character <= 'f');

        private static string NormalizeStoreLocation(string value)
        {
            if (string.Equals(value.Trim(), ServerCurrentUser, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value.Trim(), "currentuser", StringComparison.OrdinalIgnoreCase))
            {
                return ServerCurrentUser;
            }

            if (string.Equals(value.Trim(), ServerLocalMachine, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value.Trim(), "localmachine", StringComparison.OrdinalIgnoreCase))
            {
                return ServerLocalMachine;
            }

            throw new ArgumentException("VESTIGO_TLS_STORE_LOCATION must be LocalMachine or CurrentUser.");
        }

        private static ResolvedTlsSettings Off() =>
            new ResolvedTlsSettings(false, ModeOff, null, null, null, null, null, null, new string[0]);

        private static void RejectMaterial(
            string mode,
            string? certificatePath,
            string? privateKeyPath,
            string? certificatePassword,
            string? certificatePasswordFile,
            string? storeThumbprint,
            IReadOnlyList<string> sans)
        {
            if (!string.IsNullOrWhiteSpace(certificatePath) ||
                !string.IsNullOrWhiteSpace(privateKeyPath) ||
                !string.IsNullOrEmpty(certificatePassword) ||
                !string.IsNullOrWhiteSpace(certificatePasswordFile) ||
                !string.IsNullOrWhiteSpace(storeThumbprint) ||
                (sans != null && sans.Count > 0 && mode == ModeOff))
            {
                throw new ArgumentException("VESTIGO_TLS_MODE=" + mode + " cannot set a certificate path, password, store thumbprint, or (for off) extra names.");
            }
        }

        private static void RequireAbsolute(string property, string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !IsAbsoluteWindowsPath(path!))
            {
                throw new ArgumentException(property + " must be an absolute path.");
            }
        }

        private static bool IsAbsoluteWindowsPath(string path)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            {
                return true;
            }

            return path.Length >= 3 &&
                   char.IsLetter(path[0]) &&
                   path[1] == ':' &&
                   (path[2] == '\\' || path[2] == '/');
        }

        private static void SetOrRemove(JsonObject tls, string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                Remove(tls, name);
                return;
            }

            tls.SetIgnoreCase(name, value);
        }

        private static void Remove(JsonObject tls, string name)
        {
            string? found = null;
            foreach (KeyValuePair<string, JsonNode?> member in tls)
            {
                if (string.Equals(member.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    found = member.Key;
                    break;
                }
            }

            if (found != null)
            {
                tls.Remove(found);
            }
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

            throw new ArgumentException(propertyName + " must be one of: " + string.Join(", ", allowed) + ".");
        }

        public static bool HasCertificateInputs(
            string? certificatePath,
            string? privateKeyPath,
            string? certificatePassword,
            string? certificatePasswordFile,
            string? storeThumbprint,
            string? sansText,
            string? storeLocation = null)
        {
            return !string.IsNullOrWhiteSpace(certificatePath) ||
                   !string.IsNullOrWhiteSpace(privateKeyPath) ||
                   !string.IsNullOrEmpty(certificatePassword) ||
                   !string.IsNullOrWhiteSpace(certificatePasswordFile) ||
                   !string.IsNullOrWhiteSpace(storeThumbprint) ||
                   !string.IsNullOrWhiteSpace(sansText) ||
                   !string.IsNullOrWhiteSpace(storeLocation);
        }

        private static string InferMode(
            string? certificatePath,
            string? privateKeyPath,
            string? certificatePassword,
            string? certificatePasswordFile,
            string? storeThumbprint,
            string? sansText)
        {
            bool hasFileOrStore = !string.IsNullOrWhiteSpace(certificatePath) ||
                                  !string.IsNullOrWhiteSpace(privateKeyPath) ||
                                  !string.IsNullOrEmpty(certificatePassword) ||
                                  !string.IsNullOrWhiteSpace(certificatePasswordFile) ||
                                  !string.IsNullOrWhiteSpace(storeThumbprint);
            bool hasSans = !string.IsNullOrWhiteSpace(sansText);
            if (hasSans && !hasFileOrStore)
            {
                return ModeAuto;
            }

            if (hasFileOrStore && !hasSans)
            {
                return ModeCertificate;
            }

            throw new ArgumentException("VESTIGO_TLS_MODE is required when certificate material is supplied without a mode.");
        }

        private static string? BlankToNull(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
        }

        public static string? PasswordOrNull(string? value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }

        private static bool IsClearPassword(string? value)
        {
            return string.Equals(value, ClearPasswordSentinel, StringComparison.Ordinal);
        }

        private static bool SameCertificatePath(string? left, string? right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return false;
            }

            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
