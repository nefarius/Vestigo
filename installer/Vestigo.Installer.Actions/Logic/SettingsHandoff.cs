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
        public const string TunnelUiProfile = "profile";
        public const string TunnelProfileHasTokenProperty = TunnelSettings.Profile + "_HAS_TOKEN";
        public const string TunnelProfileSnapshotProperty = TunnelSettings.Profile + "_SNAPSHOT";
        public const string PortArgumentProperty = "VESTIGO_PORT_ARGUMENT";
        public const string AuthModeExplicitProperty = "VESTIGO_AUTH_MODE_EXPLICIT";
        public const string TunnelAuthUiModeProperty = "VESTIGO_TUNNEL_AUTH_UI_MODE";
        public const string TunnelTokenProperty = "VESTIGO_TUNNEL_API_TOKEN";
        public const string ValidateTunnelDetails = "details";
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
        internal const string DataAuthModeExplicit = "AuthModeExplicit";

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
                new[] { DataTunnelWizardFiles, DataAuthModeExplicit, TunnelProfileSnapshotProperty }));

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

            bool firstLoad = session.Get(LoadInitializedProperty) != "1";
            if (firstLoad)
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

                TunnelSettings.ProfilePath(session.Get);
                session.Set(PortArgumentProperty, portArgument != null ? session.Get(PortProperty) : string.Empty);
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
            if (firstLoad) session.Set(AuthModeExplicitProperty, IsBlank(authMode) ? "0" : "1");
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
                session.Set(TunnelUiModeProperty, !IsBlank(session.Get(TunnelSettings.Profile)) ? TunnelUiProfile :
                    mode == TunnelSettings.Off || mode == TunnelSettings.Keep ? mode :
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
                if (session.Get(ValidateTunnelProperty) == ValidateTunnelDetails)
                {
                    if (selectedTunnel)
                    {
                        // The tunnel page comes first; validate it independently of later pages.
                        TunnelProfile profile = ReadProfileSnapshot(session.Get(TunnelProfileSnapshotProperty),
                            session.Get(TunnelSettings.Profile));
                        session.Set(TunnelProfileHasTokenProperty, profile.ApiToken != null ? "1" : "0");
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
                    // The profile route skips access and TLS. Keep those drafts untouched if the operator backs out.
                    TunnelProfile profile = ReadProfileSnapshot(session.Get(TunnelProfileSnapshotProperty),
                        session.Get(TunnelSettings.Profile));
                    if (profile.ApiToken != null) return;
                    suggestion = TunnelTokenIsSuggestion(session, protectedUi);
                    token = !validateToken || (protectedUi && suggestion)
                        ? string.Empty : session.Get(TunnelTokenProperty);
                    if (protectedUi && !suggestion && validateToken && IsBlank(token))
                        throw new ArgumentException("Enter an API token or choose to keep the existing one.");
                    ResolvedSettings tunnelAccess = ListenSettings.Resolve(ListenSettings.ListenLocalhost,
                        ListenSettings.AuthToken, null, token, validateToken ? existing : null, suggestion,
                        isUpgrade || isInstalled);
                    if (validateToken && !protectedUi && IsBlank(token))
                        session.Set(TunnelTokenProperty, tunnelAccess.Token);
                    return;
                }

                if (protectedUi)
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

                bool listenExplicit = session.Get(ListenModeExplicitProperty) == "1";
                bool portExplicit = session.Get(PortExplicitProperty) == "1";
                ResolvedSettings resolved = ListenSettings.Resolve(
                    listenExplicit ? BlankToNull(session.Get(ListenModeProperty)) : null,
                    authMode,
                    portExplicit ? BlankToNull(session.Get(PortProperty)) : null,
                    token,
                    existing,
                    suggestion,
                    isUpgrade || isInstalled);
                if (session.Get(ValidateTunnelProperty) == "1")
                {
                    bool savedSettingsUnavailable = protectedUi || settingsProtected;
                    ValidateTunnel(session, settingsJson, savedSettingsUnavailable, isUpgrade || isInstalled, resolved,
                        deferSavedListen: savedSettingsUnavailable && !listenExplicit,
                        deferSavedAuth: savedSettingsUnavailable && IsBlank(authMode));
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
            if (selectedTunnel) portExplicit = !IsBlank(session.Get(PortArgumentProperty));
            data[DataPort] = !portExplicit ? string.Empty :
                session.Get(selectedTunnel ? PortArgumentProperty : PortProperty);
            data[DataPortExplicit] = portExplicit ? "1" : "0";
            bool profileToken = selectedTunnel && session.Get(TunnelProfileHasTokenProperty) == "1";
            data[DataAuthModeExplicit] = session.Get(LoadInitializedProperty) == "1"
                ? session.Get(AuthModeExplicitProperty) : IsBlank(session.Get(AuthModeProperty)) ? "0" : "1";
            if (selectedTunnel)
            {
                bool suggestion = profileToken || TunnelTokenIsSuggestion(session, protectedUi);
                data[DataToken] = profileToken || (protectedUi && suggestion) ? string.Empty : session.Get(TunnelTokenProperty);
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

            data[DataReplaceApiTokens] = protectedUi && !profileToken &&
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
            if (selectedTunnel)
            {
                // Local TLS stays off on a fresh install and untouched on upgrade or repair.
                foreach (string key in new[] { DataTlsMode, DataTlsCertPath, DataTlsKeyPath, DataTlsCertPassword,
                             DataTlsCertPasswordFile, DataTlsStoreThumbprint, DataTlsStoreLocation, DataTlsSans })
                    data[key] = string.Empty;
                data[DataTlsKeep] = "0";
            }
            foreach (string property in TunnelSettings.Properties)
                data[property] = TunnelInput(session, property);
            bool wizard = session.Get(TunnelUiAppliedProperty) == "1";
            data[DataTunnelWizardFiles] = wizard ? "1" : "0";
            data[TunnelProfileSnapshotProperty] = selectedTunnel ? session.Get(TunnelProfileSnapshotProperty) : string.Empty;
            return data;
        }

        /// <summary>Stores a validated profile for the elevated write and tells the wizard whether to skip authentication.</summary>
        public static void StoreProfileSnapshot(IInstallerProperties session, TunnelProfile? profile)
        {
            session.Set(TunnelProfileSnapshotProperty, profile == null ? string.Empty : Convert.ToBase64String(profile.ToUtf8Json()));
            session.Set(TunnelProfileHasTokenProperty, profile?.ApiToken != null ? "1" : "0");
        }

        /// <summary>Wizard installs consume only the captured snapshot; silent installs read a protected file.</summary>
        public static TunnelProfile? ReadProfileWrite(IDictionary<string, string> data, Func<string, byte[]> readProtectedFile)
        {
            if (Value(data, DataTunnelWizardFiles) == "1")
            {
                string path = Value(data, TunnelSettings.Profile);
                string snapshot = Value(data, TunnelProfileSnapshotProperty);
                if (IsBlank(path) && IsBlank(snapshot)) return null;
                if (TunnelSettings.HasLegacyInput(name => Value(data, name)))
                    throw new ArgumentException(TunnelSettings.Profile + " cannot be combined with other VESTIGO_TUNNEL_* properties.");
                return ReadProfileSnapshot(snapshot, path);
            }

            string? file = TunnelSettings.ProfilePath(name => Value(data, name));
            return file == null ? null : TunnelProfile.Parse(readProtectedFile(file));
        }

        private static TunnelProfile ReadProfileSnapshot(string snapshot, string path)
        {
            if (IsBlank(path)) throw new ArgumentException("Choose a tunnel profile (.json) file.");
            const string reselect = "Select the tunnel profile again before continuing.";
            int limit = TunnelProfile.MaxBytes;
            if (snapshot.Length == 0 || snapshot.Length > ((limit + 2) / 3) * 4) throw new ArgumentException(reselect);
            byte[] bytes;
            try { bytes = Convert.FromBase64String(snapshot); }
            catch (FormatException) { throw new ArgumentException(reselect); }
            if (bytes.Length == 0 || bytes.Length > limit) throw new ArgumentException(reselect);
            return TunnelProfile.Parse(bytes);
        }

        /// <summary>A profile always selects loopback and token authentication. Silent conflicts are refused.</summary>
        public static ResolvedSettings ResolveProfileWrite(IDictionary<string, string> data, ExistingSettings? existing,
            TunnelProfile profile)
        {
            bool silent = Value(data, DataTunnelWizardFiles) != "1";
            bool preserveMissing = Value(data, DataIsUpgrade) == "1" || Value(data, DataIsInstalled) == "1";
            string? port = Value(data, DataPortExplicit) == "1" ? BlankToNull(Value(data, DataPort)) : null;
            string? token = BlankToNull(Value(data, DataToken));
            bool suggestion = Value(data, DataTokenIsSuggestion) == "1";
            bool replace = Value(data, DataReplaceApiTokens) == "1";
            if (silent)
            {
                if (Value(data, DataListenModeExplicit) == "1" && !IsBlank(Value(data, DataListenMode)) &&
                    ListenSettings.Resolve(Value(data, DataListenMode), ListenSettings.AuthNone, null, null, null).BindsAny)
                    throw Conflict(ListenModeProperty);
                if (Value(data, DataAuthModeExplicit) == "1" &&
                    ListenSettings.Resolve(null, Value(data, DataAuthMode), null, null, null).AuthMode != ListenSettings.AuthToken)
                    throw Conflict(AuthModeProperty);
                if (profile.ListenPort.HasValue && port != null && ListenSettings.ParsePort(port) != profile.ListenPort.Value)
                    throw Conflict(PortProperty);
                if (profile.ApiToken != null && token != null && !suggestion &&
                    !string.Equals(token, profile.ApiToken, StringComparison.Ordinal))
                    throw Conflict(TokenProperty);
            }

            if (profile.ListenPort.HasValue) port = profile.ListenPort.Value.ToString(CultureInfo.InvariantCulture);
            if (profile.ApiToken != null)
            {
                token = profile.ApiToken;
                suggestion = false;
                replace = false;
            }

            return ListenSettings.Resolve(ListenSettings.ListenLocalhost, ListenSettings.AuthToken, port, token,
                existing, suggestion, preserveMissing, replace);
        }

        public static System.Text.Json.Nodes.JsonObject ResolveProfileTunnelWrite(TunnelProfile profile,
            ResolvedSettings listen, Func<byte[], string> storeRelayCa) =>
            TunnelSettings.ResolveProfile(profile, listen, storeRelayCa);

        private static ArgumentException Conflict(string property) =>
            new ArgumentException(property + " conflicts with the tunnel profile supplied in " + TunnelSettings.Profile + ".");

        public static System.Text.Json.Nodes.JsonObject ResolveTunnelWrite(
            IDictionary<string, string> data, System.Text.Json.Nodes.JsonObject? existing, ResolvedSettings listen,
            Func<string, string>? readPairingFile = null) =>
            TunnelSettings.Resolve(name => Value(data, name), existing,
                Value(data, DataIsUpgrade) == "1" || Value(data, DataIsInstalled) == "1", listen, readPairingFile);

        internal static bool TunnelRequiresAccess(IInstallerProperties session) =>
            session.Get(TunnelUiAppliedProperty) == "1" && session.Get(TunnelUiModeProperty) == TunnelUiProfile;

        private static bool TunnelTokenIsSuggestion(IInstallerProperties session, bool protectedUi) =>
            protectedUi ? session.Get(TunnelAuthUiModeProperty) != ListenSettings.UiAuthReplace :
                string.Equals(session.Get(TunnelTokenProperty), session.Get(SuggestedProperty), StringComparison.Ordinal);

        private static void ValidateTunnel(IInstallerProperties session, string? json, bool savedSettingsUnavailable,
            bool preserveMissing, ResolvedSettings access, bool deferSavedListen = false, bool deferSavedAuth = false)
        {
            if (TunnelSettings.ProfilePath(name => TunnelInput(session, name)) != null) return;
            TunnelSettings.Resolve(name => TunnelInput(session, name),
                savedSettingsUnavailable ? null : TunnelSettings.ReadExisting(json),
                preserveMissing, access, deferSavedValidation: savedSettingsUnavailable,
                preview: true, deferSavedListen: deferSavedListen, deferSavedAuth: deferSavedAuth);
        }

        internal static string TunnelInput(IInstallerProperties session, string property)
        {
            if (session.Get(TunnelUiAppliedProperty) != "1") return session.Get(property);
            string mode = session.Get(TunnelUiModeProperty);
            if (mode == TunnelUiProfile) return property == TunnelSettings.Profile ? session.Get(property) : string.Empty;
            if (mode != TunnelSettings.Off && mode != TunnelSettings.Keep)
                throw new ArgumentException("Choose Off, a tunnel profile, or Keep existing tunnel settings.");
            return property == TunnelSettings.Mode ? mode : string.Empty;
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
            string port = selectedTunnel ? "(profile)" : session.Get(PortExplicitProperty) == "1"
                ? Display(session.Get(PortProperty))
                : "(keep)";
            string tls = selectedTunnel ? "(default)" : session.Get(ProtectedProperty) == "1" &&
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
