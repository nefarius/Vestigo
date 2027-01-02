#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Vestigo.Installer.Actions.Logic
{
    /// <summary>MSI property bag shared by the wizard, the immediate custom actions, and the tests.</summary>
    public interface IInstallerProperties
    {
        string Get(string name);

        void Set(string name, string value);
    }

    /// <summary>Property bag for handoff tests and the packaged custom-action smoke check.</summary>
    public sealed class DictionaryInstallerProperties : IInstallerProperties
    {
        public DictionaryInstallerProperties()
            : this(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))
        {
        }

        public DictionaryInstallerProperties(IDictionary<string, string> values)
        {
            Values = values ?? throw new ArgumentNullException(nameof(values));
        }

        public IDictionary<string, string> Values { get; }

        public string Get(string name)
        {
            string? value;
            return Values.TryGetValue(name, out value) ? value ?? string.Empty : string.Empty;
        }

        public void Set(string name, string value)
        {
            Values[name] = value ?? string.Empty;
        }
    }

    /// <summary>
    ///     Carries listen address and port intent from the unelevated wizard to the elevated settings write.
    ///     Blank, non-explicit fields are resolved from the settings file after elevation. Authentication and volume-root
    ///     behavior stay on their existing properties.
    /// </summary>
    public static class SettingsHandoff
    {
        public const string ListenModeProperty = "VESTIGO_LISTEN_MODE";
        public const string ListenModeExplicitProperty = "VESTIGO_LISTEN_MODE_EXPLICIT";
        public const string ListenUiModeProperty = "VESTIGO_LISTEN_UI_MODE";
        public const string ListenModePrefillProperty = "VESTIGO_LISTEN_MODE_PREFILL";
        public const string AuthModeProperty = "VESTIGO_AUTH_MODE";
        public const string PortProperty = "VESTIGO_PORT";
        public const string PortExplicitProperty = "VESTIGO_PORT_EXPLICIT";
        public const string PortPrefillProperty = "VESTIGO_PORT_PREFILL";
        public const string TokenProperty = "VESTIGO_API_TOKEN";
        public const string RootsModeProperty = "VESTIGO_ROOTS_MODE";
        public const string RootsAccessProperty = "VESTIGO_ROOTS_ACCESS";
        public const string RootsAccessPrefillProperty = "VESTIGO_ROOTS_ACCESS_PREFILL";
        public const string RootsAccessExplicitProperty = "VESTIGO_ROOTS_ACCESS_EXPLICIT";
        public const string ErrorProperty = "VESTIGO_INPUT_ERROR";
        public const string SuggestedProperty = "VESTIGO_TOKEN_SUGGESTED";
        public const string ProtectedProperty = "VESTIGO_SETTINGS_PROTECTED";
        public const string AuthUiModeProperty = "VESTIGO_AUTH_UI_MODE";
        public const string ValidateTokenProperty = "VESTIGO_VALIDATE_TOKEN";
        public const string ValidateTlsProperty = "VESTIGO_VALIDATE_TLS";
        public const string ValidateTunnelProperty = "VESTIGO_VALIDATE_TUNNEL";
        public const string TunnelUiModeProperty = "VESTIGO_TUNNEL_UI_MODE";
        public const string TunnelUiAppliedProperty = "VESTIGO_TUNNEL_UI_APPLIED";
        public const string TunnelUiPair = "pair";
        public const string TunnelAuthUiModeProperty = "VESTIGO_TUNNEL_AUTH_UI_MODE";
        public const string TunnelTokenProperty = "VESTIGO_TUNNEL_API_TOKEN";
        public const string ValidateTunnelDetails = "details";
        public const string PrefillTunnelDetails = "prefill";
        public const string LoadInitializedProperty = "VESTIGO_LOAD_INITIALIZED";
        public const string TlsModeProperty = "VESTIGO_TLS_MODE";
        public const string TlsUiModeProperty = "VESTIGO_TLS_UI_MODE";
        public const string TlsModeExplicitProperty = "VESTIGO_TLS_MODE_EXPLICIT";
        public const string TlsModePrefillProperty = "VESTIGO_TLS_MODE_PREFILL";
        public const string TlsCertPathProperty = "VESTIGO_TLS_CERT_PATH";
        public const string TlsKeyPathProperty = "VESTIGO_TLS_KEY_PATH";
        public const string TlsCertPasswordProperty = "VESTIGO_TLS_CERT_PASSWORD";
        public const string TlsCertPasswordFileProperty = "VESTIGO_TLS_CERT_PASSWORD_FILE";
        public const string TlsStoreThumbprintProperty = "VESTIGO_TLS_STORE_THUMBPRINT";
        public const string TlsStoreLocationProperty = "VESTIGO_TLS_STORE_LOCATION";
        public const string TlsSansProperty = "VESTIGO_TLS_SANS";

        public const string DataListenMode = "ListenMode";
        public const string DataListenModeExplicit = "ListenModeExplicit";
        public const string DataAuthMode = "AuthMode";
        public const string DataPort = "Port";
        public const string DataPortExplicit = "PortExplicit";
        public const string DataToken = "Token";
        public const string DataTokenIsSuggestion = "TokenIsSuggestion";
        public const string DataReplaceApiTokens = "ReplaceApiTokens";
        public const string DataRootsMode = "RootsMode";
        public const string DataRootsAccess = "RootsAccess";
        public const string DataRootsAccessExplicit = "RootsAccessExplicit";
        public const string DataModules = "Modules";
        public const string DataIsUpgrade = "IsUpgrade";
        public const string DataIsInstalled = "IsInstalled";
        public const string DataTlsMode = "TlsMode";
        public const string DataTlsKeep = "TlsKeep";
        public const string DataTlsCertPath = "TlsCertPath";
        public const string DataTlsKeyPath = "TlsKeyPath";
        public const string DataTlsCertPassword = "TlsCertPassword";
        public const string DataTlsCertPasswordFile = "TlsCertPasswordFile";
        public const string DataTlsStoreThumbprint = "TlsStoreThumbprint";
        public const string DataTlsStoreLocation = "TlsStoreLocation";
        public const string DataTlsSans = "TlsSans";
        internal const string DataTunnelWizardFiles = "TunnelWizardFiles";
        internal static readonly string[] TunnelFileInputs =
            { TunnelSettings.PairingCodeFile, TunnelSettings.SecretFile, TunnelSettings.RelayCaCertPath };
        internal static string FileSnapshotProperty(string property) => property + "_SNAPSHOT";

        private static readonly string[] BaseWriteDataKeys =
        {
            DataListenMode,
            DataListenModeExplicit,
            DataAuthMode,
            DataPort,
            DataPortExplicit,
            DataToken,
            DataTokenIsSuggestion,
            DataReplaceApiTokens,
            DataRootsMode,
            DataRootsAccess,
            DataRootsAccessExplicit,
            DataModules,
            DataIsUpgrade,
            DataIsInstalled,
            DataTlsMode,
            DataTlsKeep,
            DataTlsCertPath,
            DataTlsKeyPath,
            DataTlsCertPassword,
            DataTlsCertPasswordFile,
            DataTlsStoreThumbprint,
            DataTlsStoreLocation,
            DataTlsSans
        };

        public static readonly string[] WriteDataKeys = System.Linq.Enumerable.ToArray(
            System.Linq.Enumerable.Concat(
                System.Linq.Enumerable.Concat(BaseWriteDataKeys, TunnelSettings.Properties),
                System.Linq.Enumerable.Concat(new[] { DataTunnelWizardFiles },
                    System.Linq.Enumerable.Select(TunnelFileInputs, FileSnapshotProperty))));

        public static void Load(
            IInstallerProperties session,
            string? settingsJson,
            bool settingsProtected,
            bool isUpgrade,
            bool isInstalled,
            Action<string>? log)
        {
            if (settingsProtected)
            {
                session.Set(ProtectedProperty, "1");
            }

            if (session.Get(LoadInitializedProperty) != "1")
            {
                string? listenArgument = BlankToNull(session.Get(ListenModeProperty));
                string? portArgument = BlankToNull(session.Get(PortProperty));
                if (listenArgument != null || portArgument != null)
                {
                    ResolvedSettings checkedValues = ListenSettings.Resolve(
                        listenArgument,
                        ListenSettings.AuthNone,
                        portArgument,
                        null,
                        null);
                    if (listenArgument != null)
                    {
                        session.Set(ListenModeProperty, checkedValues.ListenMode);
                    }

                    if (portArgument != null)
                    {
                        session.Set(PortProperty, checkedValues.Port.ToString(CultureInfo.InvariantCulture));
                    }
                }

                session.Set(ListenModeExplicitProperty, listenArgument != null ? "1" : "0");
                session.Set(PortExplicitProperty, portArgument != null ? "1" : "0");
                string? tlsArgument = BlankToNull(session.Get(TlsModeProperty));
                session.Set(
                    TlsModeExplicitProperty,
                    tlsArgument != null || HasTlsMaterial(session) ? "1" : "0");
                session.Set(LoadInitializedProperty, "1");
            }

            ExistingSettings? existing = settingsProtected ? null : ListenSettings.ReadExisting(settingsJson);
            string requestedToken = session.Get(TokenProperty);
            bool hadToken = !IsBlank(requestedToken) || (existing != null && existing.Tokens.Count > 0);
            bool tokenIsSuggestion = !IsBlank(session.Get(SuggestedProperty)) &&
                                      string.Equals(requestedToken, session.Get(SuggestedProperty), StringComparison.Ordinal);
            string authMode = session.Get(AuthModeProperty);
            bool preserveMissing = isUpgrade || isInstalled;

            if (settingsProtected)
            {
                ApplyProtectedAuthLoad(session, ref requestedToken, ref authMode, ref tokenIsSuggestion, isUpgrade);
                if (IsBlank(session.Get(ListenUiModeProperty)))
                {
                    session.Set(
                        ListenUiModeProperty,
                        ListenSettings.ResolveProtectedUiListenMode(
                            session.Get(ListenModeExplicitProperty) == "1" ? session.Get(ListenModeProperty) : null,
                            session.Get(ListenModeExplicitProperty) == "1"));
                }
            }

            bool listenExplicit = session.Get(ListenModeExplicitProperty) == "1";
            bool portExplicit = session.Get(PortExplicitProperty) == "1";
            ResolvedSettings resolved = ListenSettings.Resolve(
                listenExplicit ? BlankToNull(session.Get(ListenModeProperty)) : null,
                authMode,
                portExplicit ? BlankToNull(session.Get(PortProperty)) : null,
                requestedToken,
                existing,
                tokenIsSuggestion,
                preserveMissing);
            session.Set(AuthModeProperty, resolved.AuthMode);
            session.Set(TokenProperty, resolved.Token);
            if (settingsProtected)
            {
                session.Set(ListenModeProperty, listenExplicit ? resolved.ListenMode : string.Empty);
                session.Set(PortProperty, portExplicit ? resolved.Port.ToString(CultureInfo.InvariantCulture) : string.Empty);
            }
            else
            {
                if (!listenExplicit)
                {
                    session.Set(ListenModeProperty, resolved.ListenMode);
                    if (IsBlank(session.Get(ListenModePrefillProperty)))
                    {
                        session.Set(ListenModePrefillProperty, resolved.ListenMode);
                    }
                }

                if (!portExplicit)
                {
                    string port = resolved.Port.ToString(CultureInfo.InvariantCulture);
                    session.Set(PortProperty, port);
                    if (IsBlank(session.Get(PortPrefillProperty)))
                    {
                        session.Set(PortPrefillProperty, port);
                    }
                }
            }

            if (!settingsProtected && !hadToken && resolved.AuthMode == ListenSettings.AuthToken)
            {
                session.Set(SuggestedProperty, resolved.Token);
            }

            LoadTls(session, settingsJson, settingsProtected, preserveMissing);
            if (IsBlank(session.Get(TunnelUiModeProperty)))
            {
                string mode = session.Get(TunnelSettings.Mode).Trim().ToLowerInvariant();
                session.Set(TunnelUiModeProperty, !IsBlank(mode) ? mode :
                    TunnelSettings.HasPairing(session.Get) ? TunnelUiPair :
                    preserveMissing ? TunnelSettings.Keep : TunnelSettings.Off);
            }

            if (log != null)
            {
                log(Describe(session));
            }
        }

        public static void Apply(
            IInstallerProperties session,
            string? settingsJson,
            bool settingsProtected,
            bool isUpgrade,
            bool isInstalled)
        {
            session.Set(ErrorProperty, string.Empty);
            try
            {
                // Load chooses the access page. A later unreadable file must not switch that page's controls.
                bool protectedUi = session.Get(ProtectedProperty) == "1";
                ExistingSettings? existing = protectedUi || settingsProtected ? null : ListenSettings.ReadExisting(settingsJson);
                bool selectedTunnel = TunnelRequiresAccess(session);
                if (session.Get(ValidateTunnelProperty) == PrefillTunnelDetails)
                {
                    if (selectedTunnel && session.Get(TunnelUiModeProperty) != TunnelUiPair)
                    {
                        var saved = protectedUi || settingsProtected ? null : TunnelSettings.ReadExisting(settingsJson);
                        foreach (var field in TunnelSettings.ManualPrefills)
                        {
                            string marker = TunnelSettings.PrefillProperty(field.Property);
                            if (!IsBlank(session.Get(field.Property)) || !IsBlank(session.Get(marker))) continue;
                            string? value = TunnelSettings.ReadPrefill(saved, field.Setting) ?? field.Default;
                            if (IsBlank(value)) continue;
                            session.Set(field.Property, value!);
                            session.Set(marker, value!);
                        }
                    }
                    return;
                }
                if (session.Get(ValidateTunnelProperty) == ValidateTunnelDetails)
                {
                    if (selectedTunnel)
                    {
                        // The tunnel page comes first; validate it independently of later pages.
                        ResolvedSettings requiredAccess = ListenSettings.Resolve(
                            ListenSettings.ListenLocalhost, ListenSettings.AuthToken, null, null, null);
                        ValidateTunnel(session, settingsJson, protectedUi || settingsProtected,
                            isUpgrade || isInstalled, requiredAccess);
                        if (IsBlank(session.Get(TunnelAuthUiModeProperty)))
                        {
                            bool replace = protectedUi && session.Get(AuthUiModeProperty) == ListenSettings.UiAuthReplace;
                            session.Set(TunnelAuthUiModeProperty, replace ? ListenSettings.UiAuthReplace : ListenSettings.UiAuthKeep);
                            string normalToken = session.Get(TokenProperty);
                            session.Set(TunnelTokenProperty, protectedUi && !replace ? string.Empty :
                                IsBlank(normalToken) ? ListenSettings.GenerateToken() : normalToken);
                        }
                    }

                    return;
                }

                string token = session.Get(TokenProperty);
                bool suggestion = !IsBlank(token) &&
                                  string.Equals(token, session.Get(SuggestedProperty), StringComparison.Ordinal);
                string authMode = session.Get(AuthModeProperty);
                bool validateToken = session.Get(ValidateTokenProperty) == "1";
                if (selectedTunnel)
                {
                    // Keep the normal radio choices and token draft untouched if the operator backs out.
                    NotePort(session, protectedUi);
                    authMode = ListenSettings.AuthToken;
                    suggestion = TunnelTokenIsSuggestion(session, protectedUi);
                    token = !validateToken || (protectedUi && suggestion)
                        ? string.Empty : session.Get(TunnelTokenProperty);
                    if (protectedUi && !suggestion && validateToken && IsBlank(token))
                        throw new ArgumentException("Enter an API token or choose to keep the existing one.");
                }
                else if (protectedUi)
                {
                    ApplyProtectedListen(session);
                    ApplyProtectedAuthChoice(session, ref token, ref authMode, ref suggestion);
                }
                else
                {
                    NoteEditableListen(session);
                    if (!IsBlank(token))
                    {
                        token = token.Trim();
                        session.Set(TokenProperty, token);
                        string? tokenError = ListenSettings.ValidateToken(token);
                        if (authMode.Trim().Equals(ListenSettings.AuthToken, StringComparison.OrdinalIgnoreCase) && tokenError != null)
                        {
                            throw new ArgumentException(tokenError);
                        }
                    }
                }

                ApplyTlsChoice(session, settingsProtected);
                if (session.Get(ProtectedProperty) != "1")
                {
                    NoteEditableTls(session);
                }

                if (session.Get(ValidateTlsProperty) != "0")
                {
                    bool tlsExplicit = session.Get(TlsModeExplicitProperty) == "1";
                    ExistingTlsSettings? existingTls = protectedUi || settingsProtected ? null : TlsSettings.ReadExisting(settingsJson);
                    TlsSettings.Resolve(
                        tlsExplicit ? BlankToNull(session.Get(TlsModeProperty)) : null,
                        BlankToNull(session.Get(TlsCertPathProperty)),
                        BlankToNull(session.Get(TlsKeyPathProperty)),
                        TlsSettings.PasswordOrNull(session.Get(TlsCertPasswordProperty)),
                        BlankToNull(session.Get(TlsCertPasswordFileProperty)),
                        BlankToNull(session.Get(TlsStoreThumbprintProperty)),
                        BlankToNull(session.Get(TlsStoreLocationProperty)),
                        BlankToNull(session.Get(TlsSansProperty)),
                        existingTls,
                        isUpgrade || isInstalled);
                }

                bool listenExplicit = selectedTunnel || session.Get(ListenModeExplicitProperty) == "1";
                bool portExplicit = session.Get(PortExplicitProperty) == "1";
                ResolvedSettings resolved = ListenSettings.Resolve(
                    selectedTunnel ? ListenSettings.ListenLocalhost :
                        listenExplicit ? BlankToNull(session.Get(ListenModeProperty)) : null,
                    authMode,
                    portExplicit ? BlankToNull(session.Get(PortProperty)) : null,
                    token,
                    selectedTunnel && !validateToken ? null : existing,
                    suggestion,
                    isUpgrade || isInstalled);
                if (session.Get(ValidateTunnelProperty) == "1")
                {
                    bool savedSettingsUnavailable = protectedUi || settingsProtected;
                    ValidateTunnel(session, settingsJson, savedSettingsUnavailable, isUpgrade || isInstalled, resolved,
                        deferSavedListen: savedSettingsUnavailable && !listenExplicit,
                        deferSavedAuth: savedSettingsUnavailable && IsBlank(authMode));
                }
                if (selectedTunnel)
                {
                    if (validateToken && !protectedUi && IsBlank(token))
                    {
                        session.Set(TunnelTokenProperty, resolved.Token);
                    }

                    return;
                }

                session.Set(AuthModeProperty, resolved.AuthMode);
                session.Set(TokenProperty, resolved.Token);
                if (protectedUi)
                {
                    session.Set(ListenModeProperty, listenExplicit ? resolved.ListenMode : string.Empty);
                    session.Set(PortProperty, portExplicit ? resolved.Port.ToString(CultureInfo.InvariantCulture) : string.Empty);
                }
                else
                {
                    string listenMode = resolved.ListenMode;
                    string port = resolved.Port.ToString(CultureInfo.InvariantCulture);
                    session.Set(ListenModeProperty, listenMode);
                    session.Set(PortProperty, port);
                    if (!listenExplicit)
                    {
                        session.Set(ListenModePrefillProperty, listenMode);
                    }

                    if (!portExplicit)
                    {
                        session.Set(PortPrefillProperty, port);
                    }
                }
            }
            catch (ArgumentException ex)
            {
                session.Set(ErrorProperty, ex.Message);
            }
        }

        public static Dictionary<string, string> Prepare(
            IInstallerProperties session,
            bool isUpgrade,
            bool isInstalled,
            string? modulesSerialized)
        {
            Dictionary<string, string> data = new Dictionary<string, string>(StringComparer.Ordinal);
            bool selectedTunnel = TunnelRequiresAccess(session);
            bool protectedUi = session.Get(ProtectedProperty) == "1";
            bool listenExplicit = selectedTunnel || session.Get(ListenModeExplicitProperty) == "1";
            bool portExplicit = session.Get(PortExplicitProperty) == "1";
            data[DataListenMode] = selectedTunnel ? ListenSettings.ListenLocalhost :
                listenExplicit ? session.Get(ListenModeProperty) : string.Empty;
            data[DataListenModeExplicit] = listenExplicit ? "1" : "0";
            data[DataAuthMode] = selectedTunnel ? ListenSettings.AuthToken : session.Get(AuthModeProperty);
            data[DataPort] = portExplicit ? session.Get(PortProperty) : string.Empty;
            data[DataPortExplicit] = portExplicit ? "1" : "0";
            if (selectedTunnel)
            {
                bool suggestion = TunnelTokenIsSuggestion(session, protectedUi);
                data[DataToken] = protectedUi && suggestion ? string.Empty : session.Get(TunnelTokenProperty);
                data[DataTokenIsSuggestion] = suggestion ? "1" : "0";
            }
            else if (string.Equals(data[DataAuthMode], ListenSettings.AuthNone, StringComparison.OrdinalIgnoreCase))
            {
                data[DataToken] = string.Empty;
                data[DataTokenIsSuggestion] = "0";
            }
            else
            {
                data[DataToken] = session.Get(TokenProperty);
                bool suggestion = !IsBlank(session.Get(SuggestedProperty)) &&
                                  string.Equals(session.Get(TokenProperty), session.Get(SuggestedProperty), StringComparison.Ordinal);
                data[DataTokenIsSuggestion] = suggestion ? "1" : "0";
            }

            data[DataReplaceApiTokens] = protectedUi &&
                string.Equals(session.Get(selectedTunnel ? TunnelAuthUiModeProperty : AuthUiModeProperty),
                    ListenSettings.UiAuthReplace, StringComparison.OrdinalIgnoreCase)
                ? "1"
                : "0";
            data[DataRootsMode] = session.Get(RootsModeProperty);
            data[DataRootsAccess] = session.Get(RootsAccessProperty);
            data[DataRootsAccessExplicit] = AccessIsExplicit(session) ? "1" : "0";
            data[DataModules] = modulesSerialized ?? string.Empty;
            data[DataIsUpgrade] = isUpgrade ? "1" : "0";
            data[DataIsInstalled] = isInstalled ? "1" : "0";
            bool tlsKeep = !HasTlsMaterial(session) &&
                           (session.Get(ProtectedProperty) == "1"
                               ? string.Equals(session.Get(TlsUiModeProperty), TlsSettings.UiKeep, StringComparison.OrdinalIgnoreCase)
                               : session.Get(TlsModeExplicitProperty) != "1" && (isUpgrade || isInstalled));
            data[DataTlsKeep] = tlsKeep ? "1" : "0";
            data[DataTlsMode] = tlsKeep || session.Get(TlsModeExplicitProperty) != "1"
                ? string.Empty
                : session.Get(TlsModeProperty);
            data[DataTlsCertPath] = session.Get(TlsCertPathProperty);
            data[DataTlsKeyPath] = session.Get(TlsKeyPathProperty);
            data[DataTlsCertPassword] = session.Get(TlsCertPasswordProperty);
            data[DataTlsCertPasswordFile] = session.Get(TlsCertPasswordFileProperty);
            data[DataTlsStoreThumbprint] = session.Get(TlsStoreThumbprintProperty);
            data[DataTlsStoreLocation] = session.Get(TlsStoreLocationProperty);
            data[DataTlsSans] = session.Get(TlsSansProperty);
            foreach (string property in TunnelSettings.Properties)
                data[property] = TunnelInput(session, property);
            bool wizardFiles = session.Get(TunnelUiAppliedProperty) == "1";
            data[DataTunnelWizardFiles] = wizardFiles ? "1" : "0";
            foreach (string property in TunnelFileInputs)
            {
                string snapshot = FileSnapshotProperty(property);
                data[snapshot] = wizardFiles && !IsBlank(data[property]) && data[property].Trim() != "-"
                    ? session.Get(snapshot) : string.Empty;
            }
            return data;
        }

        public static System.Text.Json.Nodes.JsonObject ResolveTunnelWrite(
            IDictionary<string, string> data, System.Text.Json.Nodes.JsonObject? existing, ResolvedSettings listen,
            Func<string, string>? readPairingFile = null) =>
            TunnelSettings.Resolve(name => Value(data, name), existing,
                Value(data, DataIsUpgrade) == "1" || Value(data, DataIsInstalled) == "1", listen, readPairingFile);

        internal static void ImportWizardTunnelFiles(System.Text.Json.Nodes.JsonObject patch,
            Func<string, string> import)
        {
            if (patch["Mode"].StringValue() == "Off") return;
            foreach (var field in TunnelSettings.ManualPrefills)
            {
                if ((field.Property == TunnelSettings.SecretFile || field.Property == TunnelSettings.RelayCaCertPath) &&
                    !IsBlank(patch[field.Setting].StringValue()))
                    patch[field.Setting] = import(field.Property);
            }
        }

        private static bool TunnelRequiresAccess(IInstallerProperties session)
        {
            if (session.Get(TunnelUiAppliedProperty) != "1") return false;
            string mode = session.Get(TunnelUiModeProperty);
            return mode == TunnelUiPair || mode == TunnelSettings.EndToEnd || mode == TunnelSettings.Direct;
        }

        private static bool TunnelTokenIsSuggestion(IInstallerProperties session, bool protectedUi) =>
            protectedUi ? session.Get(TunnelAuthUiModeProperty) != ListenSettings.UiAuthReplace :
                string.Equals(session.Get(TunnelTokenProperty), session.Get(SuggestedProperty), StringComparison.Ordinal);

        private static void ValidateTunnel(IInstallerProperties session, string? json, bool savedSettingsUnavailable,
            bool preserveMissing, ResolvedSettings access, bool deferSavedListen = false, bool deferSavedAuth = false)
        {
            if (session.Get(TunnelUiAppliedProperty) == "1" &&
                session.Get(TunnelUiModeProperty) == TunnelUiPair && !TunnelSettings.HasPairing(session.Get))
                throw new ArgumentException("Enter a tunnel pairing code or choose a saved pairing-code file.");

            TunnelSettings.Resolve(name => TunnelInput(session, name),
                savedSettingsUnavailable ? null : TunnelSettings.ReadExisting(json),
                preserveMissing, access, deferSavedValidation: savedSettingsUnavailable,
                preview: true, deferSavedListen: deferSavedListen, deferSavedAuth: deferSavedAuth);
        }

        internal static string TunnelInput(IInstallerProperties session, string property)
        {
            if (session.Get(TunnelUiAppliedProperty) != "1") return session.Get(property);
            string mode = session.Get(TunnelUiModeProperty);
            if (property == TunnelSettings.Mode) return mode == TunnelUiPair ? string.Empty : mode;
            if (mode == TunnelSettings.Keep || mode == TunnelSettings.Off) return string.Empty;
            if (property == TunnelSettings.PublicOrigin && mode != TunnelSettings.Direct) return string.Empty;
            bool pairing = property == TunnelSettings.PairingCode || property == TunnelSettings.PairingCodeFile;
            string value = session.Get(property);
            return (mode == TunnelUiPair) == pairing &&
                !string.Equals(value, session.Get(TunnelSettings.PrefillProperty(property)), StringComparison.Ordinal)
                ? value : string.Empty;
        }

        public static ResolvedSettings ResolveWrite(IDictionary<string, string> data, ExistingSettings? existing)
        {
            bool listenExplicit = Value(data, DataListenModeExplicit) == "1";
            bool portExplicit = Value(data, DataPortExplicit) == "1";
            bool preserveMissing = Value(data, DataIsUpgrade) == "1" || Value(data, DataIsInstalled) == "1";
            return ListenSettings.Resolve(
                listenExplicit ? BlankToNull(Value(data, DataListenMode)) : null,
                Value(data, DataAuthMode),
                portExplicit ? BlankToNull(Value(data, DataPort)) : null,
                Value(data, DataToken),
                existing,
                Value(data, DataTokenIsSuggestion) == "1",
                preserveMissing,
                Value(data, DataReplaceApiTokens) == "1");
        }

        public static ResolvedTlsSettings ResolveTlsWrite(IDictionary<string, string> data, ExistingTlsSettings? existing)
        {
            bool preserveMissing = Value(data, DataIsUpgrade) == "1" || Value(data, DataIsInstalled) == "1";
            if (Value(data, DataTlsKeep) == "1")
            {
                return ResolvedTlsSettings.KeepExisting;
            }

            return TlsSettings.Resolve(
                BlankToNull(Value(data, DataTlsMode)),
                BlankToNull(Value(data, DataTlsCertPath)),
                BlankToNull(Value(data, DataTlsKeyPath)),
                TlsSettings.PasswordOrNull(Value(data, DataTlsCertPassword)),
                BlankToNull(Value(data, DataTlsCertPasswordFile)),
                BlankToNull(Value(data, DataTlsStoreThumbprint)),
                BlankToNull(Value(data, DataTlsStoreLocation)),
                BlankToNull(Value(data, DataTlsSans)),
                existing,
                preserveMissing);
        }

        public static bool AccessIsExplicit(IInstallerProperties session)
        {
            if (session.Get(RootsAccessExplicitProperty) == "1")
            {
                return true;
            }

            string current = session.Get(RootsAccessProperty);
            string prefill = session.Get(RootsAccessPrefillProperty);
            return !IsBlank(prefill) && !string.Equals(current, prefill, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Installer log line. It names modes and ports and never includes the API token.</summary>
        public static string Describe(IInstallerProperties session)
        {
            bool selectedTunnel = TunnelRequiresAccess(session);
            string listen = selectedTunnel ? ListenSettings.ListenLocalhost :
                session.Get(ListenModeExplicitProperty) == "1" ? Display(session.Get(ListenModeProperty)) : "(keep)";
            string port = session.Get(PortExplicitProperty) == "1"
                ? Display(session.Get(PortProperty))
                : "(keep)";
            string tls = session.Get(ProtectedProperty) == "1" &&
                         string.Equals(session.Get(TlsUiModeProperty), TlsSettings.UiKeep, StringComparison.OrdinalIgnoreCase)
                ? "(keep)"
                : Display(session.Get(TlsModeProperty));
            return "Vestigo settings: listen=" + listen +
                   ", auth=" + (selectedTunnel ? ListenSettings.AuthToken : session.Get(AuthModeProperty)) +
                   ", port=" + port +
                   ", tls=" + tls +
                   ", roots=" + session.Get(RootsModeProperty) +
                   ", access=" + session.Get(RootsAccessProperty) +
                   ", protected=" + (session.Get(ProtectedProperty) == "1" ? "1" : "0");
        }

        private static bool HasTlsMaterial(IInstallerProperties session)
        {
            return TlsSettings.HasCertificateInputs(
                session.Get(TlsCertPathProperty),
                session.Get(TlsKeyPathProperty),
                session.Get(TlsCertPasswordProperty),
                session.Get(TlsCertPasswordFileProperty),
                session.Get(TlsStoreThumbprintProperty),
                session.Get(TlsSansProperty),
                session.Get(TlsStoreLocationProperty));
        }

        private static void LoadTls(
            IInstallerProperties session,
            string? settingsJson,
            bool settingsProtected,
            bool preserveMissing)
        {
            if (settingsProtected)
            {
                if (IsBlank(session.Get(TlsUiModeProperty)))
                {
                    session.Set(
                        TlsUiModeProperty,
                        TlsSettings.ResolveProtectedUiMode(
                            session.Get(TlsModeExplicitProperty) == "1" ? session.Get(TlsModeProperty) : null,
                            session.Get(TlsModeExplicitProperty) == "1"));
                }

                return;
            }

            if (session.Get(TlsModeExplicitProperty) == "1")
            {
                return;
            }

            ExistingTlsSettings? existing = TlsSettings.ReadExisting(settingsJson);
            ResolvedTlsSettings resolved = TlsSettings.Resolve(
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                existing,
                preserveMissing);
            if (resolved.Keep)
            {
                session.Set(TlsModeProperty, existing == null ? TlsSettings.ModeOff : TlsSettings.MapExistingMode(existing));
            }
            else
            {
                session.Set(TlsModeProperty, resolved.Mode);
            }

            if (IsBlank(session.Get(TlsModePrefillProperty)))
            {
                session.Set(TlsModePrefillProperty, session.Get(TlsModeProperty));
            }
        }

        private static void ApplyTlsChoice(IInstallerProperties session, bool settingsProtected)
        {
            bool protectedUi = session.Get(ProtectedProperty) == "1" || settingsProtected;
            if (protectedUi)
            {
                ProtectedUiTlsChoice choice = TlsSettings.MapProtectedUi(session.Get(TlsUiModeProperty));
                if (choice.IsExplicit)
                {
                    session.Set(TlsModeProperty, choice.Mode);
                    session.Set(TlsModeExplicitProperty, "1");
                }
                else
                {
                    session.Set(TlsModeProperty, string.Empty);
                    session.Set(TlsModeExplicitProperty, "0");
                }

                return;
            }
        }

        private static void NoteEditableTls(IInstallerProperties session)
        {
            if (session.Get(TlsModeExplicitProperty) == "1")
            {
                return;
            }

            string current = session.Get(TlsModeProperty).Trim();
            string prefill = session.Get(TlsModePrefillProperty).Trim();
            if (current.Length > 0 && prefill.Length > 0 &&
                !string.Equals(current, prefill, StringComparison.OrdinalIgnoreCase))
            {
                session.Set(TlsModeExplicitProperty, "1");
            }
        }

        private static void ApplyProtectedListen(IInstallerProperties session)
        {
            ProtectedUiListenChoice choice = ListenSettings.MapProtectedUiListen(session.Get(ListenUiModeProperty));
            if (choice.IsExplicit)
            {
                session.Set(ListenModeProperty, choice.ListenMode);
                session.Set(ListenModeExplicitProperty, "1");
            }
            else
            {
                session.Set(ListenModeProperty, string.Empty);
                session.Set(ListenModeExplicitProperty, "0");
            }

            NotePort(session, protectedUi: true);
        }

        private static void NoteEditableListen(IInstallerProperties session)
        {
            if (session.Get(ListenModeExplicitProperty) != "1")
            {
                string current = session.Get(ListenModeProperty).Trim();
                string prefill = session.Get(ListenModePrefillProperty).Trim();
                if (current.Length > 0 && prefill.Length > 0 &&
                    !string.Equals(current, prefill, StringComparison.OrdinalIgnoreCase))
                {
                    session.Set(ListenModeExplicitProperty, "1");
                }
            }

            NotePort(session, protectedUi: false);
        }

        private static void NotePort(IInstallerProperties session, bool protectedUi)
        {
            string port = session.Get(PortProperty);
            if (protectedUi)
            {
                session.Set(PortProperty, IsBlank(port) ? string.Empty :
                    ListenSettings.ParsePort(port).ToString(CultureInfo.InvariantCulture));
                session.Set(PortExplicitProperty, IsBlank(port) ? "0" : "1");
                return;
            }

            if (session.Get(PortExplicitProperty) == "1")
            {
                if (!IsBlank(session.Get(PortProperty)))
                {
                    session.Set(PortProperty, ListenSettings.ParsePort(session.Get(PortProperty)).ToString(CultureInfo.InvariantCulture));
                }

                return;
            }

            if (IsBlank(session.Get(PortProperty)))
            {
                return;
            }

            string parsed = ListenSettings.ParsePort(session.Get(PortProperty)).ToString(CultureInfo.InvariantCulture);
            string portPrefill = session.Get(PortPrefillProperty).Trim();
            session.Set(PortProperty, parsed);
            if (portPrefill.Length > 0 && !string.Equals(parsed, portPrefill, StringComparison.Ordinal))
            {
                session.Set(PortExplicitProperty, "1");
            }
        }

        private static void ApplyProtectedAuthLoad(
            IInstallerProperties session,
            ref string requestedToken,
            ref string authMode,
            ref bool tokenIsSuggestion,
            bool isUpgrade)
        {
            if (IsBlank(session.Get(AuthUiModeProperty)))
            {
                session.Set(
                    AuthUiModeProperty,
                    ListenSettings.ResolveProtectedUiAuthMode(authMode, requestedToken, tokenIsSuggestion, isUpgrade));
            }

            ProtectedUiAuthChoice choice = ListenSettings.MapProtectedUiAuth(session.Get(AuthUiModeProperty));
            authMode = choice.AuthMode;
            tokenIsSuggestion = choice.TokenIsSuggestion;
            if (IsBlank(requestedToken))
            {
                requestedToken = ListenSettings.GenerateToken();
            }

            if (choice.TokenIsSuggestion)
            {
                requestedToken = ListenSettings.SuggestedKeepToken(requestedToken);
                session.Set(SuggestedProperty, requestedToken);
            }
            else
            {
                session.Set(SuggestedProperty, string.Empty);
            }
        }

        private static void ApplyProtectedAuthChoice(
            IInstallerProperties session,
            ref string token,
            ref string authMode,
            ref bool suggestion)
        {
            ProtectedUiAuthChoice choice = ListenSettings.MapProtectedUiAuth(session.Get(AuthUiModeProperty));
            authMode = choice.AuthMode;
            session.Set(AuthModeProperty, authMode);
            if (choice.TokenIsSuggestion)
            {
                token = ListenSettings.SuggestedKeepToken(token);
                session.Set(SuggestedProperty, token);
                session.Set(TokenProperty, token);
                suggestion = true;
                return;
            }

            session.Set(SuggestedProperty, string.Empty);
            suggestion = false;
            if (!choice.RequireTokenValidation)
            {
                return;
            }

            bool enforceToken = session.Get(ValidateTokenProperty) == "1";
            if (IsBlank(token))
            {
                if (enforceToken)
                {
                    throw new ArgumentException("Enter an API token or choose to keep the existing one.");
                }

                token = ListenSettings.GenerateToken();
                session.Set(TokenProperty, token);
                return;
            }

            token = token.Trim();
            session.Set(TokenProperty, token);
            string? tokenError = ListenSettings.ValidateToken(token);
            if (tokenError != null)
            {
                throw new ArgumentException(tokenError);
            }
        }

        private static string Value(IDictionary<string, string> data, string key)
        {
            string? value;
            return data != null && data.TryGetValue(key, out value) ? value ?? string.Empty : string.Empty;
        }

        private static string Display(string value)
        {
            return IsBlank(value) ? "(keep)" : value.Trim();
        }

        private static bool IsBlank(string? value)
        {
            return string.IsNullOrWhiteSpace(value);
        }

        private static string? BlankToNull(string? value)
        {
            return IsBlank(value) ? null : value!.Trim();
        }
    }
}
