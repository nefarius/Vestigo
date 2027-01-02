using System.Xml.Linq;

using Vestigo.Installer.Actions.Logic;

namespace Vestigo.Installer;

/// <summary>
///     Adds the access, authentication, and file-system roots pages, their managed custom actions, and the secure
///     properties to the MSI. The inbound firewall rule is reconciled after elevation from the saved listen address
///     and port. The pages are native WiX dialogs; only the token generator, existing-settings reader, firewall
///     update, and the elevated settings merge run as managed (net48 DTF) custom actions.
/// </summary>
static class ListenPage
{
    const string WixNamespace = "http://wixtoolset.org/schemas/v4/wxs";
    internal const string BinaryId = "VestigoActionsBin";
    const string AccessDialogId = "VestigoAccessDlg";
    const string AuthDialogId = "VestigoAuthDlg";
    const string TlsDialogId = "VestigoTlsDlg";
    const string TlsCertDialogId = "VestigoTlsCertDlg";
    const string TunnelDialogId = "VestigoTunnelDlg";
    const string TunnelPairDialogId = "VestigoTunnelPairDlg";
    const string TunnelManualDialogId = "VestigoTunnelManualDlg";
    const string RootsDialogId = "VestigoRootsDlg";
    const string RootsAccessDialogId = "VestigoRootsAccessDlg";
    const string ErrorDialogId = "VestigoInputErrorDlg";
    const string NotRemoving = "NOT (REMOVE~=\"ALL\")";
    const string NotUpgrading = "NOT UPGRADINGPRODUCTCODE";
    const string RemovingProduct = "NOT UPGRADINGPRODUCTCODE AND REMOVE~=\"ALL\"";

    static readonly XNamespace Wix = WixNamespace;

    public static void Generate(XDocument document, string actionsPackagePath, string updaterFeature)
    {
        XElement package = document.Root!.Element(Wix + "Package")
            ?? throw new InvalidOperationException("The generated WiX source has no Package element.");

        package.Add(
            new XElement(Wix + "Binary", new XAttribute("Id", BinaryId), new XAttribute("SourceFile", actionsPackagePath)),
            ImmediateAction("VestigoLoadSettings"),
            ImmediateAction("VestigoApplyUiChoice"),
            ImmediateAction("VestigoBrowseFile"),
            ImmediateAction("VestigoCaptureTunnelFiles"),
            ImmediateAction("VestigoPrepareWriteSettings"),
            new XElement(
                Wix + "CustomAction",
                new XAttribute("Id", "VestigoWriteSettings"),
                new XAttribute("BinaryRef", BinaryId),
                new XAttribute("DllEntry", "VestigoWriteSettings"),
                new XAttribute("Execute", "deferred"),
                new XAttribute("HideTarget", "yes"),
                new XAttribute("Impersonate", "no"),
                new XAttribute("Return", "check")),
            DeferredElevatedAction("VestigoRemoveFirewallRule"),
            ElevatedScriptAction("VestigoRollbackFirewallRule", "rollback"),
            ElevatedScriptAction("VestigoCommitFirewallRule", "commit"),
            ImmediateAction("VestigoPrepareCredentialProvider"),
            DeferredElevatedAction("VestigoDeployCredentialProvider"),
            DeferredElevatedAction("VestigoRemoveCredentialProvider"));

        // Public, secure properties so silent installs (and the UI-to-server hand-off) can carry the choices.
        // Hidden keeps the token out of the MSI log by adding it to MsiHiddenProperties.
        package.Add(
            SecureProperty("VESTIGO_LISTEN_MODE", null),
            SecureProperty("VESTIGO_AUTH_MODE", null),
            SecureProperty("VESTIGO_PORT", null),
            SecureProperty("VESTIGO_ROOTS_MODE", null),
            SecureProperty("VESTIGO_ROOTS_ACCESS", null),
            SecureProperty("VESTIGO_SETTINGS_PROTECTED", null),
            SecureProperty("VESTIGO_AUTH_UI_MODE", null),
            SecureProperty("VESTIGO_VALIDATE_TOKEN", null),
            SecureProperty(SettingsHandoff.ValidateTlsProperty, null),
            SecureProperty(SettingsHandoff.ValidateTunnelProperty, null),
            SecureProperty(SettingsHandoff.TunnelUiModeProperty, null),
            SecureProperty(SettingsHandoff.TunnelUiAppliedProperty, null),
            SecureProperty(SettingsHandoff.TunnelAuthUiModeProperty, null),
            SecureProperty("VESTIGO_LISTEN_UI_MODE", null),
            SecureProperty("VESTIGO_LISTEN_MODE_EXPLICIT", null),
            SecureProperty("VESTIGO_PORT_EXPLICIT", null),
            SecureProperty("VESTIGO_LISTEN_MODE_PREFILL", null),
            SecureProperty("VESTIGO_PORT_PREFILL", null),
            SecureProperty("VESTIGO_ROOTS_ACCESS_EXPLICIT", null),
            SecureProperty("VESTIGO_ROOTS_ACCESS_PREFILL", null),
            SecureProperty("VESTIGO_LOAD_INITIALIZED", null),
            SecureProperty("VESTIGO_TLS_MODE", null),
            SecureProperty("VESTIGO_TLS_UI_MODE", null),
            SecureProperty("VESTIGO_TLS_MODE_EXPLICIT", null),
            SecureProperty("VESTIGO_TLS_MODE_PREFILL", null),
            SecureProperty("VESTIGO_TLS_CERT_PATH", null),
            SecureProperty("VESTIGO_TLS_KEY_PATH", null),
            SecureProperty("VESTIGO_TLS_CERT_PASSWORD_FILE", null),
            SecureProperty("VESTIGO_TLS_STORE_THUMBPRINT", null),
            SecureProperty("VESTIGO_TLS_STORE_LOCATION", null),
            SecureProperty("VESTIGO_TLS_SANS", null));
        foreach (string name in ModuleSelection.All.Select(m => m.PropertyName))
        {
            package.Add(SecureProperty(name, null));
        }

        string[] hiddenTunnelProperties = [TunnelSettings.Secret, TunnelSettings.PairingCode];
        foreach (string name in TunnelSettings.Properties.Except(hiddenTunnelProperties))
        {
            package.Add(SecureProperty(name, null));
        }
        foreach (var field in TunnelSettings.ManualPrefills)
            package.Add(SecureProperty(TunnelSettings.PrefillProperty(field.Property), null));

        foreach (string name in new[] { "VESTIGO_API_TOKEN", "VESTIGO_TOKEN_SUGGESTED", "VESTIGO_TLS_CERT_PASSWORD",
                     SettingsHandoff.TunnelTokenProperty }.Concat(hiddenTunnelProperties)
                     .Concat(SettingsHandoff.TunnelFileInputs.Select(SettingsHandoff.FileSnapshotProperty)))
        {
            package.Add(new XElement(
                Wix + "Property",
                new XAttribute("Id", name),
                new XAttribute("Secure", "yes"),
                new XAttribute("Hidden", "yes")));
        }

        // CustomActionData of the deferred action carries the token.
        package.Add(new XElement(Wix + "Property", new XAttribute("Id", "VestigoWriteSettings"), new XAttribute("Hidden", "yes")));
        package.Add(new XElement(Wix + "Property", new XAttribute("Id", "VestigoDeployCredentialProvider"), new XAttribute("Hidden", "yes")));
        package.Add(new XElement(Wix + "Property", new XAttribute("Id", "VestigoRemoveCredentialProvider"), new XAttribute("Hidden", "yes")));

        const string installingInteractive = "&SystemInteractiveLogon=3";
        const string removingInteractive =
            "NOT UPGRADINGPRODUCTCODE AND (REMOVE~=\"ALL\" OR (!SystemInteractiveLogon=3 AND &SystemInteractiveLogon=2))";

        package.Add(new XElement(
            Wix + "InstallExecuteSequence",
            Sequence("VestigoLoadSettings", "After", "AppSearch", NotRemoving),
            Sequence("VestigoPrepareWriteSettings", "Before", "VestigoWriteSettings", NotRemoving),
            Sequence("VestigoWriteSettings", "Before", "StartServices", NotRemoving),
            Sequence("VestigoRollbackFirewallRule", "Before", "VestigoRemoveFirewallRule", NotUpgrading),
            Sequence("VestigoCommitFirewallRule", "Before", "VestigoRemoveFirewallRule", NotUpgrading),
            Sequence("VestigoRemoveFirewallRule", "Before", "RemoveFiles", RemovingProduct),
            Sequence("VestigoPrepareCredentialProvider", "After", "InstallInitialize", installingInteractive + " OR (" + removingInteractive + ")"),
            Sequence("VestigoRemoveCredentialProvider", "Before", "RemoveFiles", removingInteractive),
            Sequence("VestigoDeployCredentialProvider", "After", "InstallFiles", installingInteractive)));
        package.Add(new XElement(
            Wix + "InstallUISequence",
            Sequence("VestigoLoadSettings", "After", "AppSearch", NotRemoving)));

        ConfigureFeatures(package, updaterFeature);
        package.Add(BuildUi());
    }

    static XElement ImmediateAction(string name) =>
        new(
            Wix + "CustomAction",
            new XAttribute("Id", name),
            new XAttribute("BinaryRef", BinaryId),
            new XAttribute("DllEntry", name),
            new XAttribute("Execute", "immediate"),
            new XAttribute("Return", "check"));

    static XElement DeferredElevatedAction(string name) =>
        new(
            Wix + "CustomAction",
            new XAttribute("Id", name),
            new XAttribute("BinaryRef", BinaryId),
            new XAttribute("DllEntry", name),
            new XAttribute("Execute", "deferred"),
            new XAttribute("Impersonate", "no"),
            new XAttribute("Return", "check"));

    static XElement ElevatedScriptAction(string name, string execute) =>
        new(
            Wix + "CustomAction",
            new XAttribute("Id", name),
            new XAttribute("BinaryRef", BinaryId),
            new XAttribute("DllEntry", name),
            new XAttribute("Execute", execute),
            new XAttribute("Impersonate", "no"),
            new XAttribute("Return", "check"));

    static XElement Sequence(string action, string placement, string anchor, string condition) =>
        new(
            Wix + "Custom",
            new XAttribute("Action", action),
            new XAttribute(placement, anchor),
            new XAttribute("Condition", condition));

    /// <summary>
    ///     Titles, descriptions, install levels, and the existing-settings conditions of the optional updater and
    ///     module features. The updater is level 1 (selected). Default-off modules sit at level 1000 (unchecked but
    ///     selectable). VESTIGO_MOD_* ("1" or "0", set from the existing settings or on the command line) override the
    ///     default module level.
    /// </summary>
    static void ConfigureFeatures(XElement package, string updaterFeature)
    {
        XElement server = package.Elements(Wix + "Feature")
            .First(f => (string?)f.Attribute("Id") == ModuleSelection.ServerFeature);
        server.SetAttributeValue("Title", "Vestigo MCP Server");
        server.SetAttributeValue("AllowAbsent", "no");
        server.SetAttributeValue("Display", "expand");

        XElement? updater = server.Descendants(Wix + "Feature")
            .FirstOrDefault(f => (string?)f.Attribute("Id") == updaterFeature);
        if (updater is null)
        {
            throw new InvalidOperationException($"The generated WiX source has no feature '{updaterFeature}'.");
        }

        updater.SetAttributeValue("Title", "Automatic updates");
        updater.SetAttributeValue(
            "Description",
            "Installs the Vestigo updater and registers it for the installing user. Uncheck to skip automatic updates.");
        updater.SetAttributeValue("Level", "1");
        updater.SetAttributeValue("Display", "collapse");

        foreach (ModuleDefinition module in ModuleSelection.All)
        {
            XElement? feature = server.Descendants(Wix + "Feature")
                .FirstOrDefault(f => (string?)f.Attribute("Id") == module.Name);
            if (feature is null)
            {
                throw new InvalidOperationException($"The generated WiX source has no feature '{module.Name}'.");
            }

            feature.SetAttributeValue("Title", module.Title);
            feature.SetAttributeValue("Description", module.Description);
            feature.SetAttributeValue("Level", module.DefaultOn ? "1" : "1000");
            // WixSharp marks every feature expanded; only features that have children should be.
            feature.SetAttributeValue("Display", ModuleSelection.All.Any(m => m.Parent == module.Name) ? "expand" : "collapse");

            feature.Add(
                new XElement(
                    Wix + "Level",
                    new XAttribute("Value", "1"),
                    new XAttribute("Condition", $"{module.PropertyName}=\"1\"")),
                new XElement(
                    Wix + "Level",
                    new XAttribute("Value", "1000"),
                    new XAttribute("Condition", $"{module.PropertyName}=\"0\"")));
        }
    }

    internal static XElement BuildUi()
    {
        string pair = TunnelModeIs(SettingsHandoff.TunnelUiPair);
        string manual = ManualTunnelCondition();
        string tunnel = $"({pair} OR {manual})";
        string noTunnelChoice = $"NOT {tunnel}";
        const string noToken = "VESTIGO_AUTH_MODE=\"" + ListenSettings.AuthNone + "\"";
        const string listenAny = "VESTIGO_LISTEN_MODE=\"" + ListenSettings.ListenAny + "\"";
        const string listenLocalhost = "VESTIGO_LISTEN_MODE=\"" + ListenSettings.ListenLocalhost + "\"";
        const string settingsProtected = "VESTIGO_SETTINGS_PROTECTED=\"1\"";
        const string notProtected = "NOT (" + settingsProtected + ")";
        const string uiKeep = "VESTIGO_AUTH_UI_MODE=\"" + ListenSettings.UiAuthKeep + "\"";
        const string uiReplace = "VESTIGO_AUTH_UI_MODE=\"" + ListenSettings.UiAuthReplace + "\"";
        const string uiNone = "VESTIGO_AUTH_UI_MODE=\"" + ListenSettings.UiAuthNone + "\"";
        const string normalToken = "(" + notProtected + " AND NOT (" + noToken + ")) OR (" + settingsProtected + " AND " + uiReplace + ")";
        const string tunnelReplace = SettingsHandoff.TunnelAuthUiModeProperty + "=\"" + ListenSettings.UiAuthReplace + "\"";
        string showTunnelToken = tunnel + " AND (" + notProtected + " OR " + tunnelReplace + ")";
        const string showTokenNote = notProtected + " AND NOT (" + noToken + ")";
        const string showKeepNote = settingsProtected + " AND " + uiKeep;
        const string showReplaceNote = settingsProtected + " AND " + uiReplace;
        const string showingNone = "((" + notProtected + " AND " + noToken + ") OR (" + settingsProtected + " AND " + uiNone + "))";
        const string uiListenKeep = "VESTIGO_LISTEN_UI_MODE=\"" + ListenSettings.UiListenKeep + "\"";
        const string uiListenAny = "VESTIGO_LISTEN_UI_MODE=\"" + ListenSettings.UiListenAny + "\"";
        const string uiListenLocalhost = "VESTIGO_LISTEN_UI_MODE=\"" + ListenSettings.UiListenLocalhost + "\"";
        const string protectedKeepListen = settingsProtected + " AND " + uiListenKeep;
        const string openBeyondLoopback = "(" + showingNone + " AND " + listenAny + ") OR (" + showingNone + " AND " + protectedKeepListen + ")";

        XElement accessDialog = WizardDialog(
            AccessDialogId,
            "Server access",
            "Choose where the Vestigo MCP server listens.",
            WithShow(ListenRadioGroup(), notProtected + " AND " + noTunnelChoice),
            WithShow(ProtectedListenRadioGroup(), settingsProtected + " AND " + noTunnelChoice),
            WithShow(Control("TunnelLocalNote", "Text", 20, 58, 330, 40,
                "The tunnel requires Localhost only. Vestigo accepts local connections on the port below and adds no inbound firewall rule.",
                ("Transparent", "yes"), ("NoPrefix", "yes")), tunnel),
            WithShow(
                Control("PortLabel", "Text", 20, 110, 40, 12, "Port:", ("Transparent", "yes"), ("NoPrefix", "yes")),
                notProtected),
            WithShow(
                Control("PortEdit", "Edit", 62, 107, 50, 15, null, ("Property", "VESTIGO_PORT"), ("Text", "{5}")),
                notProtected),
            WithShow(
                Control("ProtectedPortLabel", "Text", 20, 122, 40, 12, "Port:", ("Transparent", "yes"), ("NoPrefix", "yes")),
                settingsProtected),
            WithShow(
                Control("ProtectedPortEdit", "Edit", 62, 119, 50, 15, null, ("Property", "VESTIGO_PORT"), ("Text", "{5}")),
                settingsProtected),
            WithShow(
                Control(
                    "AnyNote",
                    "Text",
                    20,
                    136,
                    330,
                    36,
                    "Any network address adds an inbound Windows Firewall rule for this port. The rule is removed on uninstall.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                notProtected + " AND " + listenAny + " AND " + noTunnelChoice),
            WithShow(
                Control(
                    "LocalNote",
                    "Text",
                    20,
                    136,
                    330,
                    24,
                    "The server will only accept connections from this PC. No firewall rule is added.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                notProtected + " AND " + listenLocalhost + " AND " + noTunnelChoice),
            WithShow(
                Control(
                    "ProtectedKeepNote",
                    "Text",
                    20,
                    145,
                    330,
                    70,
                    "Machine settings are protected until elevation. The existing listen address is kept. Leave the port blank to keep the existing port.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                settingsProtected + " AND " + uiListenKeep + " AND " + noTunnelChoice),
            WithShow(
                Control(
                    "ProtectedAnyNote",
                    "Text",
                    20,
                    145,
                    330,
                    70,
                    "Any network address adds an inbound Windows Firewall rule for the port above. Leave the port blank to keep the existing port.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                settingsProtected + " AND " + uiListenAny + " AND " + noTunnelChoice),
            WithShow(
                Control(
                    "ProtectedLocalNote",
                    "Text",
                    20,
                    145,
                    330,
                    70,
                    "The server will only accept connections from this PC. No firewall rule is added. Leave the port blank to keep the existing port.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                settingsProtected + " AND " + uiListenLocalhost + " AND " + noTunnelChoice),
            WithShow(Control("TunnelKeepPortNote", "Text", 20, 145, 330, 28,
                "Leave the port blank to keep the existing port.", ("Transparent", "yes"), ("NoPrefix", "yes")),
                settingsProtected + " AND " + tunnel));
        WireNavigation(accessDialog, TunnelDialogId, AuthDialogId, validateToken: false, validateTls: false,
            backCondition: noTunnelChoice);
        DialogControl(accessDialog, "Back").Add(
            Publish("NewDialog", TunnelPairDialogId, 2, pair),
            Publish("NewDialog", TunnelManualDialogId, 3, manual));

        XElement authDialog = WizardDialog(
            AuthDialogId,
            "Authentication",
            "Choose whether the server requires an API token.",
            WithShow(AuthRadioGroup(), notProtected + " AND " + noTunnelChoice),
            WithShow(ProtectedAuthRadioGroup(), settingsProtected + " AND " + noTunnelChoice),
            WithShow(Control("TunnelAuthNote", "Text", 20, 55, 330, 24,
                "A bearer API token is required when using a remote tunnel.", ("Transparent", "yes"), ("NoPrefix", "yes")),
                tunnel),
            WithShow(ProtectedTunnelAuthRadioGroup(), settingsProtected + " AND " + tunnel),
            WithShow(
                Control("TokenLabel", "Text", 20, 122, 40, 12, "Token:", ("Transparent", "yes"), ("NoPrefix", "yes")),
                "(" + normalToken + ") AND " + noTunnelChoice + " OR (" + showTunnelToken + ")"),
            WithShow(
                Control("TokenEdit", "Edit", 62, 119, 288, 15, null, ("Property", "VESTIGO_API_TOKEN"), ("Text", "{200}")),
                "(" + normalToken + ") AND " + noTunnelChoice),
            WithShow(
                Control("TunnelTokenEdit", "Edit", 62, 119, 288, 15, null,
                    ("Property", SettingsHandoff.TunnelTokenProperty), ("Text", "{200}")),
                showTunnelToken),
            WithShow(
                Control(
                    "TokenNote",
                    "Text",
                    20,
                    145,
                    330,
                    70,
                    "A suggested token is filled in; you can replace it. Stored in clear text under %ProgramData%, readable only by SYSTEM and Administrators.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                notProtected + " AND (" + tunnel + " OR (" + showTokenNote + "))"),
            WithShow(
                Control(
                    "ProtectedKeepNote",
                    "Text",
                    20,
                    122,
                    330,
                    70,
                    "Machine settings are protected until elevation. The existing API token is kept; a new one is generated only if none exists.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                "(" + showKeepNote + " AND " + noTunnelChoice + ") OR (" + settingsProtected + " AND " + tunnel + " AND NOT (" + tunnelReplace + "))"),
            WithShow(
                Control(
                    "ReplaceTokenNote",
                    "Text",
                    20,
                    145,
                    330,
                    70,
                    "This token replaces any existing API token. Stored in clear text under %ProgramData%, readable only by SYSTEM and Administrators.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                settingsProtected + " AND ((" + showReplaceNote + " AND " + noTunnelChoice + ") OR (" + tunnel + " AND " + tunnelReplace + "))"),
            WithShow(
                Control(
                    "OpenWarning",
                    "Text",
                    20,
                    122,
                    330,
                    70,
                    "No token: anyone who can reach this PC on the network can use the server and every module you enable next.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                "(" + openBeyondLoopback + ") AND " + noTunnelChoice),
            WithShow(
                Control(
                    "LocalOpenNote",
                    "Text",
                    20,
                    122,
                    330,
                    70,
                    "No token: any program on this PC can use every module you enable next.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                showingNone + " AND " + listenLocalhost + " AND " + noTunnelChoice));
        WireNavigation(authDialog, AccessDialogId, TlsDialogId, validateTls: false);

        const string tlsOff = "VESTIGO_TLS_MODE=\"" + TlsSettings.ModeOff + "\"";
        const string tlsAuto = "VESTIGO_TLS_MODE=\"" + TlsSettings.ModeAuto + "\"";
        const string tlsCertificate = "VESTIGO_TLS_MODE=\"" + TlsSettings.ModeCertificate + "\"";
        const string tlsUiKeep = "VESTIGO_TLS_UI_MODE=\"" + TlsSettings.UiKeep + "\"";
        const string tlsUiOff = "VESTIGO_TLS_UI_MODE=\"" + TlsSettings.UiOff + "\"";
        const string tlsUiAuto = "VESTIGO_TLS_UI_MODE=\"" + TlsSettings.UiAuto + "\"";
        const string tlsUiCertificate = "VESTIGO_TLS_UI_MODE=\"" + TlsSettings.UiCertificate + "\"";
        const string certificateSelected =
            "(" + notProtected + " AND " + tlsCertificate + ") OR (" + settingsProtected + " AND " + tlsUiCertificate + ")";
        const string showAutoFields =
            "(" + notProtected + " AND " + tlsAuto + ") OR (" + settingsProtected + " AND " + tlsUiAuto + ")";
        const string showOffNote =
            "(" + notProtected + " AND " + tlsOff + ") OR (" + settingsProtected + " AND " + tlsUiOff + ")";

        XElement tlsDialog = WizardDialog(
            TlsDialogId,
            "Local HTTPS",
            "Choose whether the local listener uses HTTPS.",
            WithHide(TlsRadioGroup(), settingsProtected),
            WithShow(ProtectedTlsRadioGroup(), settingsProtected),
            WithShow(
                Control("TlsCertNextNote", "Text", 20, 132, 330, 56,
                    "Enter the certificate file or Windows certificate store details on the next page. End-to-end tunnels also use this certificate.",
                    ("Transparent", "yes"), ("NoPrefix", "yes")),
                certificateSelected),
            WithShow(
                Control("SansLabel", "Text", 20, 132, 50, 12, "SANs:", ("Transparent", "yes"), ("NoPrefix", "yes")),
                showAutoFields),
            WithShow(
                Control("SansEdit", "Edit", 62, 130, 288, 15, null, ("Property", "VESTIGO_TLS_SANS"), ("Text", "{260}")),
                showAutoFields),
            WithShow(
                Control(
                    "TlsOffNote",
                    "Text",
                    20,
                    132,
                    330,
                    70,
                    "Plain HTTP. Use vestigo-connect with a pin after enabling HTTPS, or keep a TLS-terminating proxy.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                "(" + showOffNote + ") AND " + noTunnelChoice),
            WithShow(
                Control("TunnelTlsOffNote", "Text", 20, 132, 330, 56,
                    "Local traffic uses plain HTTP. If the tunnel is end-to-end encrypted, Vestigo still uses an automatic certificate for remote traffic.",
                    ("Transparent", "yes"), ("NoPrefix", "yes")),
                "(" + showOffNote + ") AND " + tunnel),
            WithShow(
                Control(
                    "TlsAutoNote",
                    "Text",
                    20,
                    150,
                    330,
                    48,
                    "A self-signed certificate is stored under ProgramData. Copy the SPKI pin from /config into vestigo-connect. Extra DNS names or IPs are comma-separated.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                showAutoFields),
            WithShow(
                Control(
                    "TlsKeepNote",
                    "Text",
                    20,
                    132,
                    330,
                    70,
                    "Machine settings are protected until elevation. Existing TLS settings are kept.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                settingsProtected + " AND " + tlsUiKeep));
        WireTlsNavigation(tlsDialog, certificateSelected, showAutoFields);

        XElement tlsCertDialog = WizardDialog(
            TlsCertDialogId,
            "HTTPS certificate",
            "Enter details for an existing certificate file or Windows store certificate.",
            Control("CertPathLabel", "Text", 20, 56, 70, 12, "Cert:", ("Transparent", "yes"), ("NoPrefix", "yes")),
            Control("CertPathEdit", "Edit", 90, 54, 204, 15, null, ("Property", SettingsHandoff.TlsCertPathProperty), ("Text", "{260}")),
            Browse("CertPathBrowse", SettingsHandoff.TlsCertPathProperty, 298, 54),
            Control("KeyPathLabel", "Text", 20, 74, 70, 12, "Key:", ("Transparent", "yes"), ("NoPrefix", "yes")),
            Control("KeyPathEdit", "Edit", 90, 72, 204, 15, null, ("Property", SettingsHandoff.TlsKeyPathProperty), ("Text", "{260}")),
            Browse("KeyPathBrowse", SettingsHandoff.TlsKeyPathProperty, 298, 72),
            Control("CertPasswordLabel", "Text", 20, 92, 70, 12, "Password:", ("Transparent", "yes"), ("NoPrefix", "yes")),
            Control("CertPasswordEdit", "Edit", 90, 90, 260, 15, null,
                ("Property", SettingsHandoff.TlsCertPasswordProperty), ("Password", "yes"), ("Text", "{200}")),
            Control("PasswordFileLabel", "Text", 20, 110, 70, 12, "Pw file:", ("Transparent", "yes"), ("NoPrefix", "yes")),
            Control("PasswordFileEdit", "Edit", 90, 108, 204, 15, null, ("Property", SettingsHandoff.TlsCertPasswordFileProperty), ("Text", "{260}")),
            Browse("PasswordFileBrowse", SettingsHandoff.TlsCertPasswordFileProperty, 298, 108),
            Control("StoreThumbLabel", "Text", 20, 128, 70, 12, "Store:", ("Transparent", "yes"), ("NoPrefix", "yes")),
            Control("StoreThumbEdit", "Edit", 90, 126, 260, 15, null, ("Property", SettingsHandoff.TlsStoreThumbprintProperty), ("Text", "{80}")),
            Control("StoreLocationLabel", "Text", 20, 146, 70, 12, "Location:", ("Transparent", "yes"), ("NoPrefix", "yes")),
            Control("StoreLocationEdit", "Edit", 90, 144, 260, 15, null, ("Property", SettingsHandoff.TlsStoreLocationProperty), ("Text", "{40}")),
            Control("TlsCertNote", "Text", 20, 166, 330, 62,
                "Absolute PFX or PEM path, or a Windows store thumbprint (LocalMachine or CurrentUser). Leave the password blank to keep a saved password for the same path. Enter - to clear it for an unencrypted PFX.",
                ("Transparent", "yes"), ("NoPrefix", "yes")));
        WireNavigation(tlsCertDialog, TlsDialogId, RootsDialogId, validateToken: false);

        (XElement tunnelDialog, XElement tunnelPairDialog, XElement tunnelManualDialog) = BuildTunnelDialogs();

        const string customRoots = "VESTIGO_ROOTS_MODE=\"" + RootSettings.ModeCustom + "\"";
        const string liveRoots = "VESTIGO_ROOTS_MODE=\"" + RootSettings.ModeLive + "\"";
        const string volumeRoots = "NOT (" + customRoots + ")";
        const string writeOrExecute = "VESTIGO_ROOTS_ACCESS <> \"" + RootSettings.AccessRead + "\"";

        XElement rootsDialog = WizardDialog(
            RootsDialogId,
            "File system access",
            "Choose which volumes clients may access as named roots.",
            RootsRadioGroup(),
            WithShow(
                Control(
                    "VolumeNote",
                    "Text",
                    20,
                    154,
                    330,
                    48,
                    "These volumes become named roots (drive-c, drive-d, ...) and are merged with any Vestigo:Roots already in appsettings.json.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                volumeRoots + " AND NOT (" + liveRoots + ")",
                startHidden: false),
            WithShow(
                Control(
                    "LiveNote",
                    "Text",
                    20,
                    154,
                    330,
                    48,
                    "Includes volumes that appear after the service starts. Merged with any Vestigo:Roots already in appsettings.json.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                liveRoots),
            WithShow(
                Control(
                    "CustomNote",
                    "Text",
                    20,
                    154,
                    330,
                    60,
                    "Leave this empty here. Add Vestigo:Roots in %ProgramData%\\Nefarius Software Solutions\\Vestigo\\appsettings.json.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                customRoots));
        WireRootsNavigation(rootsDialog, certificateSelected);

        XElement rootsAccessDialog = WizardDialog(
            RootsAccessDialogId,
            "Volume access",
            "Choose the access granted to every volume root.",
            RootsAccessRadioGroup(),
            WithShow(
                Control(
                    "AccessWarning",
                    "Text",
                    20,
                    130,
                    330,
                    70,
                    "Write or execute on whole volumes lets clients replace drivers, services and scripts. Use API tokens on shared machines.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                writeOrExecute,
                startHidden: false),
            WithShow(
                Control(
                    "ReadNote",
                    "Text",
                    20,
                    130,
                    330,
                    48,
                    "Clients can list and read files on those volumes. Write and execute still need a custom Vestigo:Roots entry.",
                    ("Transparent", "yes"),
                    ("NoPrefix", "yes")),
                "NOT (" + writeOrExecute + ")"));
        WireNavigation(rootsAccessDialog, RootsDialogId, "CustomizeDlg");

        XElement errorDialog = new(
            Wix + "Dialog",
            new XAttribute("Id", ErrorDialogId),
            new XAttribute("Width", "260"),
            new XAttribute("Height", "85"),
            new XAttribute("Title", "Vestigo settings"),
            Control("Message", "Text", 48, 15, 195, 40, "[VESTIGO_INPUT_ERROR]", ("NoPrefix", "yes")),
            Control("Ok", "PushButton", 102, 62, 56, 17, "!(loc.WixUIOK)", ("Default", "yes"), ("Cancel", "yes")));
        errorDialog.Elements(Wix + "Control").First(c => (string?)c.Attribute("Id") == "Ok").Add(Publish("EndDialog", "Return", 1, null));

        // License continues through tunnel, access, authentication, TLS, roots and features.
        // Order 10 overrides the stock WixUI publish events for the same controls.
        return new XElement(
            Wix + "UI",
            tunnelDialog,
            tunnelPairDialog,
            tunnelManualDialog,
            accessDialog,
            authDialog,
            tlsDialog,
            tlsCertDialog,
            rootsDialog,
            rootsAccessDialog,
            errorDialog,
            new XElement(Wix + "DialogRef", new XAttribute("Id", "CancelDlg")),
            PublishOn("LicenseAgreementDlg", "Next", "NewDialog", TunnelDialogId, 10, "LicenseAccepted = \"1\""),
            PublishOn(
                "CustomizeDlg",
                "Back",
                "NewDialog",
                RootsAccessDialogId,
                10,
                "NOT Installed AND VESTIGO_ROOTS_MODE <> \"" + RootSettings.ModeCustom + "\""),
            PublishOn(
                "CustomizeDlg",
                "Back",
                "NewDialog",
                RootsDialogId,
                11,
                "NOT Installed AND VESTIGO_ROOTS_MODE = \"" + RootSettings.ModeCustom + "\""));
    }

    static XElement WizardDialog(string id, string title, string description, params XElement[] body)
    {
        XElement dialog = new(
            Wix + "Dialog",
            new XAttribute("Id", id),
            new XAttribute("Width", "370"),
            new XAttribute("Height", "270"),
            new XAttribute("Title", "[ProductName] Setup"),
            Control("BannerBitmap", "Bitmap", 0, 0, 370, 44, "!(loc.LicenseAgreementDlgBannerBitmap)", ("TabSkip", "no")),
            Control("BannerLine", "Line", 0, 44, 370, 0, null),
            Control("BottomLine", "Line", 0, 234, 370, 0, null),
            Control("Title", "Text", 15, 6, 340, 15, "{\\WixUI_Font_Title}" + title, ("Transparent", "yes"), ("NoPrefix", "yes")),
            Control("Description", "Text", 25, 23, 340, 15, description, ("Transparent", "yes"), ("NoPrefix", "yes")));
        foreach (XElement control in body)
        {
            dialog.Add(control);
        }

        dialog.Add(
            Control("Back", "PushButton", 180, 243, 56, 17, "!(loc.WixUIBack)"),
            Control("Next", "PushButton", 236, 243, 56, 17, "!(loc.WixUINext)", ("Default", "yes")),
            Control("Cancel", "PushButton", 304, 243, 56, 17, "!(loc.WixUICancel)", ("Cancel", "yes")));
        return dialog;
    }

    static XElement DialogControl(XElement dialog, string id) =>
        dialog.Elements(Wix + "Control").First(c => (string?)c.Attribute("Id") == id);

    static void WireNavigation(
        XElement dialog, string backDialog, string nextDialog, bool validateToken = true, bool validateTls = true,
        string? backCondition = null)
    {
        DialogControl(dialog, "Next").Add(
            PublishProperty("VESTIGO_VALIDATE_TOKEN", validateToken ? "1" : "0", 1),
            PublishProperty(SettingsHandoff.ValidateTlsProperty, validateTls ? "1" : "0", 2),
            PublishProperty(SettingsHandoff.ValidateTunnelProperty, "0", 3),
            Publish("DoAction", "VestigoApplyUiChoice", 4, null),
            Publish("SpawnDialog", ErrorDialogId, 5, "VESTIGO_INPUT_ERROR <> \"\""),
            Publish("NewDialog", nextDialog, 6, "VESTIGO_INPUT_ERROR = \"\""));
        WireBackAndCancel(dialog, backDialog, backCondition);
    }

    static void WireBackAndCancel(XElement dialog, string backDialog, string? backCondition = null)
    {
        DialogControl(dialog, "Back").Add(
            Publish("NewDialog", backDialog, 1, backCondition));
        DialogControl(dialog, "Cancel").Add(
            Publish("SpawnDialog", "CancelDlg", 1, null));
    }

    static void WireTlsNavigation(XElement dialog, string certificateSelected, string autoSelected)
    {
        const string noError = "VESTIGO_INPUT_ERROR = \"\"";
        string notCertificate = "NOT (" + certificateSelected + ")";
        XElement next = DialogControl(dialog, "Next");
        next.Add(
            PublishProperty("VESTIGO_VALIDATE_TOKEN", "0", 1),
            PublishProperty(SettingsHandoff.ValidateTlsProperty, "0", 2, certificateSelected),
            PublishProperty(SettingsHandoff.ValidateTlsProperty, "1", 3, notCertificate),
            PublishProperty(SettingsHandoff.TlsSansProperty, "{}", 4, "NOT (" + autoSelected + ")"),
            PublishProperty(SettingsHandoff.ValidateTunnelProperty, "0", 5));

        // Clear inputs for modes skipped by this route so they cannot affect validation or persistence.
        int order = 6;
        foreach (string property in new[]
        {
            SettingsHandoff.TlsCertPathProperty,
            SettingsHandoff.TlsKeyPathProperty,
            SettingsHandoff.TlsCertPasswordProperty,
            SettingsHandoff.TlsCertPasswordFileProperty,
            SettingsHandoff.TlsStoreThumbprintProperty,
            SettingsHandoff.TlsStoreLocationProperty
        })
        {
            next.Add(PublishProperty(property, "{}", order++, notCertificate));
        }

        next.Add(
            Publish("DoAction", "VestigoApplyUiChoice", order++, null),
            Publish("SpawnDialog", ErrorDialogId, order++, "VESTIGO_INPUT_ERROR <> \"\""),
            Publish("NewDialog", TlsCertDialogId, order++, noError + " AND (" + certificateSelected + ")"),
            Publish("NewDialog", RootsDialogId, order, noError + " AND " + notCertificate));
        WireBackAndCancel(dialog, AuthDialogId);
    }

    static void WireRootsNavigation(XElement dialog, string certificateSelected)
    {
        const string noError = "VESTIGO_INPUT_ERROR = \"\"";
        const string custom = "VESTIGO_ROOTS_MODE=\"" + RootSettings.ModeCustom + "\"";
        DialogControl(dialog, "Next").Add(
            PublishProperty("VESTIGO_VALIDATE_TOKEN", "1", 1),
            PublishProperty(SettingsHandoff.ValidateTlsProperty, "1", 2),
            PublishProperty(SettingsHandoff.ValidateTunnelProperty, "1", 3),
            Publish("DoAction", "VestigoApplyUiChoice", 4, null),
            Publish("SpawnDialog", ErrorDialogId, 5, "VESTIGO_INPUT_ERROR <> \"\""),
            Publish("NewDialog", RootsAccessDialogId, 6, noError + " AND NOT (" + custom + ")"),
            Publish("NewDialog", "CustomizeDlg", 7, noError + " AND " + custom));
        WireBackAndCancel(dialog, TlsDialogId, $"NOT ({certificateSelected})");
        DialogControl(dialog, "Back").Add(
            Publish("NewDialog", TlsCertDialogId, 2, certificateSelected));
    }

    static string TunnelModeIs(string mode) => $"{SettingsHandoff.TunnelUiModeProperty}=\"{mode}\"";

    static string ManualTunnelCondition() => TunnelModeIs(TunnelSettings.EndToEnd) + " OR " + TunnelModeIs(TunnelSettings.Direct);

    static (XElement Mode, XElement Pairing, XElement Manual) BuildTunnelDialogs()
    {
        string pair = TunnelModeIs(SettingsHandoff.TunnelUiPair);
        string manual = ManualTunnelCondition();
        string noDetails = $"NOT ({pair} OR {manual})";
        const string noError = "VESTIGO_INPUT_ERROR = \"\"";
        const string hasError = "VESTIGO_INPUT_ERROR <> \"\"";
        XElement choices = Control("TunnelMode", "RadioButtonGroup", 20, 54, 330, 98, null,
            ("Property", SettingsHandoff.TunnelUiModeProperty));
        choices.Add(new XElement(Wix + "RadioButtonGroup", new XAttribute("Property", SettingsHandoff.TunnelUiModeProperty),
            Radio(TunnelSettings.Off, 0, "Off (LAN / localhost only)"),
            Radio(SettingsHandoff.TunnelUiPair, 19, "Set up using a relay pairing code (recommended)"),
            Radio(TunnelSettings.EndToEnd, 38, "End-to-end encrypted tunnel (manual settings)"),
            Radio(TunnelSettings.Direct, 57, "Direct HTTPS via self-hosted relay (manual settings)"),
            Radio(TunnelSettings.Keep, 76, "Keep existing tunnel settings (recommended on upgrade)")));
        XElement mode = WizardDialog(TunnelDialogId, "Remote tunnel",
            "Reach Vestigo through an outbound connection to your relay.", choices,
            Control("Requirements", "Text", 20, 158, 332, 68,
                "A remote tunnel requires Localhost only and API token authentication. No inbound firewall rule is created for Localhost only. " +
                "Direct HTTPS lets the relay see plaintext requests; use it only with a trusted self-hosted relay.", ("NoPrefix", "yes")));
        WireBackAndCancel(mode, "LicenseAgreementDlg");
        DialogControl(mode, "Next").Add(
            PublishProperty(SettingsHandoff.TunnelUiAppliedProperty, "1", 1),
            PublishProperty(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.PrefillTunnelDetails, 2, manual),
            Publish("DoAction", "VestigoApplyUiChoice", 3, manual),
            PublishProperty(SettingsHandoff.ValidateTunnelProperty, "0", 4, manual),
            Publish("NewDialog", TunnelPairDialogId, 5, pair),
            Publish("NewDialog", TunnelManualDialogId, 6, manual),
            Publish("NewDialog", AccessDialogId, 7, noDetails));

        XElement pairing = WizardDialog(TunnelPairDialogId, "Pair with the relay",
            "Paste a code from your relay or select a local UTF-8 code file.",
            Control("PairingLabel", "Text", 20, 53, 330, 15, "Pairing code (contains the agent secret)"),
            Control("PairingEdit", "Edit", 20, 69, 330, 15, null,
                ("Property", TunnelSettings.PairingCode), ("Password", "yes"), ("Text", "{8192}")),
            Control("PairingFileLabel", "Text", 20, 94, 330, 15, "Pairing-code file (absolute local path)"),
            Control("PairingFileEdit", "Edit", 20, 110, 274, 15, null,
                ("Property", TunnelSettings.PairingCodeFile), ("Text", "{260}")),
            Browse("PairingFileBrowse", TunnelSettings.PairingCodeFile, 298, 110),
            Control("PairingHint", "Text", 20, 137, 330, 50,
                "Setup imports the code into protected settings without changing your file. Use a pairing code from a relay you trust."));

        (string Property, string Label, string Limit)[] inputs =
        [
            (TunnelSettings.RelayUrl, "Relay HTTPS URL", "2048"),
            (TunnelSettings.NodeId, "Node ID", "64"),
            (TunnelSettings.Secret, "Agent secret", "256"),
            (TunnelSettings.SecretFile, "Agent secret file", "260"),
            (TunnelSettings.RelayPin, "Relay SPKI pin", "51"),
            (TunnelSettings.RelayCaCertPath, "Relay CA cert file", "260"),
            (TunnelSettings.PublicOrigin, "Direct HTTPS public origin", "2048"),
            (TunnelSettings.ReconnectMinDelay, "Reconnect minimum delay", "32"),
            (TunnelSettings.ReconnectMaxDelay, "Reconnect maximum delay", "32"),
            (TunnelSettings.HeartbeatInterval, "Heartbeat interval", "32"),
            (TunnelSettings.MaxConcurrentStreams, "Max concurrent streams", "10"),
            (TunnelSettings.ConnectTimeout, "Connect timeout", "32")
        ];
        List<XElement> controls = [];
        for (int i = 0; i < inputs.Length; i++)
        {
            (string property, string label, string limit) = inputs[i];
            int y = 47 + i * 14;
            XElement caption = Control("Label" + i, "Text", 20, y, 108, 13, label);
            bool browse = FileBrowseSpec.For(property) is not null;
            XElement edit = Control("Edit" + i, "Edit", 130, y, browse ? 164 : 221, 14, null, ("Property", property),
                ("Text", "{" + limit + "}"), ("Password", property == TunnelSettings.Secret ? "yes" : "no"));
            bool directOnly = property == TunnelSettings.PublicOrigin;
            string direct = TunnelModeIs(TunnelSettings.Direct);
            controls.Add(directOnly ? WithShow(caption, direct) : caption);
            controls.Add(directOnly ? WithShow(edit, direct) : edit);
            if (browse) controls.Add(Browse("Browse" + i, property, 298, y));
        }
        controls.Add(Control("ManualHint", "Text", 20, 216, 332, 17,
            "Selected files are copied into protected settings storage. Blank keeps saved values; - clears optional text."));
        XElement details = WizardDialog(TunnelManualDialogId, "Remote tunnel settings",
            "Configure the relay, credentials, and optional transport settings.", controls.ToArray());
        foreach (XElement dialog in new[] { pairing, details })
        {
            WireBackAndCancel(dialog, TunnelDialogId);
            DialogControl(dialog, "Next").Add(
                PublishProperty(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.ValidateTunnelDetails, 1),
                Publish("DoAction", "VestigoApplyUiChoice", 2, null),
                Publish("DoAction", "VestigoCaptureTunnelFiles", 3, noError),
                Publish("SpawnDialog", ErrorDialogId, 4, hasError),
                Publish("NewDialog", AccessDialogId, 5, noError));
        }
        return (mode, pairing, details);
    }

    static XElement Browse(string id, string property, int x, int y)
    {
        XElement button = Control(id, "PushButton", x, y, 52, 14, "Browse...");
        button.Add(
            PublishProperty(FileBrowseSpec.Target, property, 1),
            Publish("DoAction", "VestigoBrowseFile", 2, null),
            PublishProperty(property, "[" + FileBrowseSpec.Selection + "]", 3, FileBrowseSpec.Selection),
            PublishProperty(FileBrowseSpec.Selection, "{}", 4),
            PublishProperty(FileBrowseSpec.Target, "{}", 5));
        return button;
    }

    static XElement ListenRadioGroup()
    {
        XElement group = new(
            Wix + "RadioButtonGroup",
            new XAttribute("Property", "VESTIGO_LISTEN_MODE"),
            Radio(ListenSettings.ListenAny, 0, "Any network address (recommended)"),
            Radio(ListenSettings.ListenLocalhost, 17, "Localhost only"));
        XElement control = Control("ListenChoice", "RadioButtonGroup", 20, 58, 330, 40, null, ("Property", "VESTIGO_LISTEN_MODE"));
        control.Add(group);
        return control;
    }

    static XElement ProtectedListenRadioGroup()
    {
        XElement group = new(
            Wix + "RadioButtonGroup",
            new XAttribute("Property", "VESTIGO_LISTEN_UI_MODE"),
            Radio(ListenSettings.UiListenKeep, 0, "Keep existing listen address (recommended)"),
            Radio(ListenSettings.UiListenAny, 17, "Any network address"),
            Radio(ListenSettings.UiListenLocalhost, 34, "Localhost only"));
        XElement control = Control("ProtectedListenChoice", "RadioButtonGroup", 20, 58, 330, 56, null, ("Property", "VESTIGO_LISTEN_UI_MODE"));
        control.Add(group);
        return control;
    }

    static XElement AuthRadioGroup()
    {
        XElement group = new(
            Wix + "RadioButtonGroup",
            new XAttribute("Property", "VESTIGO_AUTH_MODE"),
            Radio(ListenSettings.AuthToken, 0, "Require an API token (recommended)"),
            Radio(ListenSettings.AuthNone, 17, "No API token"));
        XElement control = Control("AuthChoice", "RadioButtonGroup", 20, 58, 330, 40, null, ("Property", "VESTIGO_AUTH_MODE"));
        control.Add(group);
        return control;
    }

    static XElement ProtectedAuthRadioGroup()
    {
        XElement group = new(
            Wix + "RadioButtonGroup",
            new XAttribute("Property", "VESTIGO_AUTH_UI_MODE"),
            Radio(ListenSettings.UiAuthKeep, 0, "Keep existing API token (recommended)"),
            Radio(ListenSettings.UiAuthReplace, 17, "Set a new API token"),
            Radio(ListenSettings.UiAuthNone, 34, "No API token"));
        XElement control = Control("ProtectedAuthChoice", "RadioButtonGroup", 20, 58, 330, 56, null, ("Property", "VESTIGO_AUTH_UI_MODE"));
        control.Add(group);
        return control;
    }

    static XElement ProtectedTunnelAuthRadioGroup()
    {
        const string property = SettingsHandoff.TunnelAuthUiModeProperty;
        XElement control = Control("ProtectedTunnelAuthChoice", "RadioButtonGroup", 20, 79, 330, 36, null, ("Property", property));
        control.Add(new XElement(Wix + "RadioButtonGroup", new XAttribute("Property", property),
            Radio(ListenSettings.UiAuthKeep, 0, "Keep existing API token (recommended)"),
            Radio(ListenSettings.UiAuthReplace, 17, "Set a new API token")));
        return control;
    }

    static XElement TlsRadioGroup()
    {
        XElement group = new(
            Wix + "RadioButtonGroup",
            new XAttribute("Property", "VESTIGO_TLS_MODE"),
            Radio(TlsSettings.ModeOff, 0, "Plain HTTP (default)"),
            Radio(TlsSettings.ModeAuto, 17, "HTTPS with automatic self-signed certificate"),
            Radio(TlsSettings.ModeCertificate, 34, "HTTPS with existing certificate file"));
        XElement control = Control("TlsChoice", "RadioButtonGroup", 20, 58, 330, 56, null, ("Property", "VESTIGO_TLS_MODE"));
        control.Add(group);
        return control;
    }

    static XElement ProtectedTlsRadioGroup()
    {
        XElement group = new(
            Wix + "RadioButtonGroup",
            new XAttribute("Property", "VESTIGO_TLS_UI_MODE"),
            Radio(TlsSettings.UiKeep, 0, "Keep existing TLS settings (recommended)"),
            Radio(TlsSettings.UiOff, 17, "Plain HTTP"),
            Radio(TlsSettings.UiAuto, 34, "HTTPS with automatic self-signed certificate"),
            Radio(TlsSettings.UiCertificate, 51, "HTTPS with existing certificate file"));
        XElement control = Control("ProtectedTlsChoice", "RadioButtonGroup", 20, 58, 330, 70, null, ("Property", "VESTIGO_TLS_UI_MODE"));
        control.Add(group);
        return control;
    }

    static XElement RootsRadioGroup()
    {
        XElement group = new(
            Wix + "RadioButtonGroup",
            new XAttribute("Property", "VESTIGO_ROOTS_MODE"),
            Radio(RootSettings.ModeSystem, 0, "System drive only"),
            Radio(RootSettings.ModeFixed, 17, "Local fixed disks (recommended)"),
            Radio(RootSettings.ModeAll, 34, "All current volumes"),
            Radio(RootSettings.ModeLive, 51, "All volumes, including later plug-and-play"),
            Radio(RootSettings.ModeCustom, 68, "Custom paths (edit appsettings.json)"));
        XElement control = Control("RootsChoice", "RadioButtonGroup", 20, 58, 330, 90, null, ("Property", "VESTIGO_ROOTS_MODE"));
        control.Add(group);
        return control;
    }

    static XElement RootsAccessRadioGroup()
    {
        XElement group = new(
            Wix + "RadioButtonGroup",
            new XAttribute("Property", "VESTIGO_ROOTS_ACCESS"),
            Radio(RootSettings.AccessRead, 0, "Read only"),
            Radio(RootSettings.AccessReadWrite, 17, "Read and write"),
            Radio(RootSettings.AccessReadWriteExecute, 34, "Read, write and execute (recommended)"));
        XElement control = Control("AccessChoice", "RadioButtonGroup", 20, 58, 330, 56, null, ("Property", "VESTIGO_ROOTS_ACCESS"));
        control.Add(group);
        return control;
    }

    static XElement Radio(string value, int y, string text) =>
        new(
            Wix + "RadioButton",
            new XAttribute("Value", value),
            new XAttribute("X", 0),
            new XAttribute("Y", y),
            new XAttribute("Width", 330),
            new XAttribute("Height", 17),
            new XAttribute("Text", text));

    static XElement SecureProperty(string name, string? value)
    {
        XElement property = new(Wix + "Property", new XAttribute("Id", name), new XAttribute("Secure", "yes"));
        if (value is not null)
        {
            property.Add(new XAttribute("Value", value));
        }

        return property;
    }

    static XElement Control(
        string id,
        string type,
        int x,
        int y,
        int width,
        int height,
        string? text,
        params (string Name, string Value)[] extra)
    {
        XElement control = new(
            Wix + "Control",
            new XAttribute("Id", id),
            new XAttribute("Type", type),
            new XAttribute("X", x),
            new XAttribute("Y", y),
            new XAttribute("Width", width),
            new XAttribute("Height", height));
        if (text is not null)
        {
            control.Add(new XAttribute("Text", text));
        }

        foreach ((string name, string value) in extra)
        {
            control.Add(new XAttribute(name, value));
        }

        return control;
    }

    static XElement WithHide(XElement control, string condition)
    {
        control.Add(new XAttribute("HideCondition", condition));
        control.Add(new XAttribute("ShowCondition", "NOT (" + condition + ")"));
        return control;
    }

    static XElement WithShow(XElement control, string condition, bool startHidden = true)
    {
        if (startHidden)
        {
            control.Add(new XAttribute("Hidden", "yes"));
        }

        control.Add(new XAttribute("ShowCondition", condition));
        control.Add(new XAttribute("HideCondition", "NOT (" + condition + ")"));
        return control;
    }

    static XElement Publish(string eventName, string value, int order, string? condition)
    {
        XElement publish = new(
            Wix + "Publish",
            new XAttribute("Event", eventName),
            new XAttribute("Value", value),
            new XAttribute("Order", order));
        if (condition is not null)
        {
            publish.Add(new XAttribute("Condition", condition));
        }

        return publish;
    }

    static XElement PublishProperty(string name, string value, int order, string? condition = null)
    {
        XElement publish = new(
            Wix + "Publish",
            new XAttribute("Property", name),
            new XAttribute("Value", value),
            new XAttribute("Order", order));
        if (condition is not null)
        {
            publish.Add(new XAttribute("Condition", condition));
        }

        return publish;
    }

    static XElement PublishOn(string dialog, string control, string eventName, string value, int order, string condition) =>
        new(
            Wix + "Publish",
            new XAttribute("Dialog", dialog),
            new XAttribute("Control", control),
            new XAttribute("Event", eventName),
            new XAttribute("Value", value),
            new XAttribute("Order", order),
            new XAttribute("Condition", condition));
}