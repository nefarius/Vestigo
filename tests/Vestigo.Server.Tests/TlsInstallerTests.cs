using Vestigo.Installer.Actions.Logic;

namespace Vestigo.Server.Tests;

public class TlsInstallerTests
{
    [Fact]
    public void FreshInstallWritesOffAndUpgradeKeepsExisting()
    {
        ResolvedTlsSettings fresh = TlsSettings.Resolve(null, null, null, null, null, null, null, null, null);
        Assert.False(fresh.Keep);
        Assert.Equal(TlsSettings.ModeOff, fresh.Mode);

        const string existing = """
            { "Vestigo": { "Tls": { "Mode": "AutoSelfSigned", "AdditionalSubjectAlternativeNames": ["lab.example.test"] } } }
            """;
        ResolvedTlsSettings keep = TlsSettings.Resolve(
            null, null, null, null, null, null, null, null, TlsSettings.ReadExisting(existing), isUpgrade: true);
        Assert.True(keep.Keep);

        string merged = ListenSettings.Merge(
            existing,
            ListenSettings.Resolve("localhost", "none", "5098", null, null),
            tls: keep);
        Assert.Contains("AutoSelfSigned", merged, StringComparison.Ordinal);
        Assert.Contains("lab.example.test", merged, StringComparison.Ordinal);
    }

    [Fact]
    public void CertificateModeWritesPathAndOmitsPasswordFromDescribe()
    {
        ResolvedTlsSettings tls = TlsSettings.Resolve(
            "certificate",
            @"C:\certs\server.pfx",
            null,
            "super-secret-password",
            null,
            null,
            null,
            null,
            null);
        string json = ListenSettings.Merge(
            null,
            ListenSettings.Resolve("any", "token", "5098", "0123456789abcdefghij", null),
            tls: tls);
        Assert.Contains("Certificate", json, StringComparison.Ordinal);
        Assert.Contains(@"C:\\certs\\server.pfx", json, StringComparison.Ordinal);
        Assert.Contains("super-secret-password", json, StringComparison.Ordinal);

        DictionaryInstallerProperties properties = new();
        properties.Set(SettingsHandoff.TlsModeProperty, "certificate");
        properties.Set(SettingsHandoff.TlsCertPasswordProperty, "super-secret-password");
        properties.Set(SettingsHandoff.ListenModeExplicitProperty, "1");
        properties.Set(SettingsHandoff.ListenModeProperty, "any");
        string described = SettingsHandoff.Describe(properties);
        Assert.Contains("tls=certificate", described, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-password", described, StringComparison.Ordinal);
    }

    [Fact]
    public void SilentAutoWritesSansAndOffClearsMaterial()
    {
        const string existing = """
            { "Vestigo": { "Tls": { "Mode": "Certificate", "CertificatePath": "C:\\\\old.pfx", "CertificatePassword": "old" } } }
            """;
        ResolvedTlsSettings off = TlsSettings.Resolve("off", null, null, null, null, null, null, null, TlsSettings.ReadExisting(existing));
        string cleared = ListenSettings.Merge(existing, ListenSettings.Resolve("localhost", "none", "5098", null, null), tls: off);
        Assert.Contains("\"Mode\": \"Off\"", cleared, StringComparison.Ordinal);
        Assert.DoesNotContain("CertificatePath", cleared, StringComparison.Ordinal);
        Assert.DoesNotContain("old", cleared, StringComparison.Ordinal);

        ResolvedTlsSettings auto = TlsSettings.Resolve(
            "auto", null, null, null, null, null, null, "lab.example.test,192.0.2.8", null);
        string written = ListenSettings.Merge(null, ListenSettings.Resolve("any", "none", "5098", null, null), tls: auto);
        Assert.Contains("AutoSelfSigned", written, StringComparison.Ordinal);
        Assert.Contains("lab.example.test", written, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
            TlsSettings.Resolve("auto", null, null, null, null, null, null, "lab.éxample.test", null));
    }

    [Fact]
    public void CertificatePasswordKeepsExactTextAndMaterialOmitsKeep()
    {
        ResolvedTlsSettings tls = TlsSettings.Resolve(
            "certificate",
            @"C:\certs\server.pfx",
            null,
            " secret ",
            null,
            null,
            null,
            null,
            null);
        Assert.Equal(" secret ", tls.CertificatePassword);
        string spaced = ListenSettings.Merge(
            null,
            ListenSettings.Resolve("any", "token", "5098", "0123456789abcdefghij", null),
            tls: TlsSettings.Resolve(
                "certificate",
                @"C:\certs\server.pfx",
                null,
                " ",
                null,
                null,
                null,
                null,
                null));
        Assert.Contains("\"CertificatePassword\": \" \"", spaced, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() =>
            TlsSettings.Resolve("certificate", @"C:\certs\server.pfx", null, " ", @"C:\certs\pw.txt", null, null, null, null));

        const string existing = """
            { "Vestigo": { "Tls": { "Mode": "AutoSelfSigned" } } }
            """;
        ResolvedTlsSettings fromPath = TlsSettings.Resolve(
            null,
            @"C:\certs\server.pfx",
            null,
            null,
            null,
            null,
            null,
            null,
            TlsSettings.ReadExisting(existing),
            isUpgrade: true);
        Assert.False(fromPath.Keep);
        Assert.Equal(TlsSettings.ModeCertificate, fromPath.Mode);
    }

    [Fact]
    public void ReloadDoesNotMarkPrefillTlsModeExplicit()
    {
        const string existing = """
            { "Vestigo": { "Tls": { "Mode": "AutoSelfSigned" } } }
            """;
        DictionaryInstallerProperties properties = new();
        SettingsHandoff.Load(properties, existing, settingsProtected: false, isUpgrade: true, isInstalled: true, log: null);
        Assert.Equal("0", properties.Get(SettingsHandoff.TlsModeExplicitProperty));
        Assert.Equal(TlsSettings.ModeAuto, properties.Get(SettingsHandoff.TlsModeProperty));

        SettingsHandoff.Load(properties, existing, settingsProtected: false, isUpgrade: true, isInstalled: true, log: null);
        Assert.Equal("0", properties.Get(SettingsHandoff.TlsModeExplicitProperty));
        Dictionary<string, string> data = SettingsHandoff.Prepare(properties, isUpgrade: true, isInstalled: true, string.Empty);
        Assert.Equal("1", data[SettingsHandoff.DataTlsKeep]);
    }

    [Fact]
    public void NonExplicitPrefillWithCertPathInfersCertificateOnWrite()
    {
        const string existing = """
            { "Vestigo": { "Tls": { "Mode": "AutoSelfSigned" } } }
            """;
        DictionaryInstallerProperties properties = new();
        SettingsHandoff.Load(properties, existing, settingsProtected: false, isUpgrade: true, isInstalled: true, log: null);
        properties.Set(SettingsHandoff.TlsCertPathProperty, @"C:\certs\server.pfx");
        Dictionary<string, string> data = SettingsHandoff.Prepare(properties, isUpgrade: true, isInstalled: true, string.Empty);
        Assert.Equal("0", data[SettingsHandoff.DataTlsKeep]);
        Assert.Equal(string.Empty, data[SettingsHandoff.DataTlsMode]);
        ResolvedTlsSettings tls = SettingsHandoff.ResolveTlsWrite(data, TlsSettings.ReadExisting(existing));
        Assert.False(tls.Keep);
        Assert.Equal(TlsSettings.ModeCertificate, tls.Mode);
        Assert.Equal(@"C:\certs\server.pfx", tls.CertificatePath);
    }

    [Fact]
    public void UpgradeSamePathKeepsSavedPasswordWhenOmitted()
    {
        const string existing = """
            { "Vestigo": { "Tls": { "Mode": "Certificate", "CertificatePath": "C:\\certs\\server.pfx", "CertificatePassword": "saved-secret" } } }
            """;
        ExistingTlsSettings? saved = TlsSettings.ReadExisting(existing);
        ResolvedTlsSettings kept = TlsSettings.Resolve(
            "certificate",
            @"C:\certs\server.pfx",
            null,
            null,
            null,
            null,
            null,
            null,
            saved,
            isUpgrade: true);
        Assert.Equal("saved-secret", kept.CertificatePassword);
        string merged = ListenSettings.Merge(
            existing,
            ListenSettings.Resolve("any", "token", "5098", "0123456789abcdefghij", null),
            tls: kept);
        Assert.Contains("saved-secret", merged, StringComparison.Ordinal);

        ResolvedTlsSettings changedPath = TlsSettings.Resolve(
            "certificate",
            @"C:\certs\other.pfx",
            null,
            null,
            null,
            null,
            null,
            null,
            saved,
            isUpgrade: true);
        Assert.Null(changedPath.CertificatePassword);

        ResolvedTlsSettings replaced = TlsSettings.Resolve(
            "certificate",
            @"C:\certs\server.pfx",
            null,
            "new-secret",
            null,
            null,
            null,
            null,
            saved,
            isUpgrade: true);
        Assert.Equal("new-secret", replaced.CertificatePassword);

        ResolvedTlsSettings cleared = TlsSettings.Resolve(
            "certificate",
            @"C:\certs\server.pfx",
            null,
            TlsSettings.ClearPasswordSentinel,
            null,
            null,
            null,
            null,
            saved,
            isUpgrade: true);
        Assert.Null(cleared.CertificatePassword);
        string clearedJson = ListenSettings.Merge(
            existing,
            ListenSettings.Resolve("any", "token", "5098", "0123456789abcdefghij", null),
            tls: cleared);
        Assert.DoesNotContain("saved-secret", clearedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("CertificatePassword", clearedJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ProtectedKeepIsTheDefaultAndPasswordStaysOutOfHandoffLogs()
    {
        DictionaryInstallerProperties properties = new();
        List<string> log = [];
        SettingsHandoff.Load(properties, settingsJson: null, settingsProtected: true, isUpgrade: true, isInstalled: false, log.Add);
        Assert.Equal(TlsSettings.UiKeep, properties.Get(SettingsHandoff.TlsUiModeProperty));
        Dictionary<string, string> data = SettingsHandoff.Prepare(properties, isUpgrade: true, isInstalled: false, string.Empty);
        Assert.Equal("1", data[SettingsHandoff.DataTlsKeep]);
        ResolvedTlsSettings tls = SettingsHandoff.ResolveTlsWrite(data, TlsSettings.ReadExisting("""{ "Vestigo": { "Tls": { "Mode": "AutoSelfSigned" } } }"""));
        Assert.True(tls.Keep);
        properties.Set(SettingsHandoff.TlsCertPasswordProperty, "hidden-tls-password");
        Assert.DoesNotContain(log, line => line.Contains("hidden-tls-password", StringComparison.Ordinal));
        Assert.DoesNotContain("hidden-tls-password", SettingsHandoff.Describe(properties));
        Assert.Equal("0", SettingsHandoff.Prepare(properties, isUpgrade: true, isInstalled: false, string.Empty)[SettingsHandoff.DataTlsKeep]);
    }

    [Fact]
    public void MissingValidationFlagStillRequiresCertificateDetails()
    {
        DictionaryInstallerProperties properties = new();
        SettingsHandoff.Load(properties, null, false, false, false, null);
        properties.Set(SettingsHandoff.TlsModeProperty, TlsSettings.ModeCertificate);

        SettingsHandoff.Apply(properties, null, false, false, false);

        Assert.Contains(SettingsHandoff.TlsCertPathProperty, properties.Get(SettingsHandoff.ErrorProperty));
    }

    [Theory]
    [InlineData(false, TlsSettings.ModeOff)]
    [InlineData(false, TlsSettings.ModeAuto)]
    [InlineData(true, TlsSettings.UiOff)]
    [InlineData(true, TlsSettings.UiAuto)]
    [InlineData(true, TlsSettings.UiKeep)]
    public void UpgradeWizard_ValidatesCertificateDetailsOnTheFollowupPage(bool settingsProtected, string alternateMode)
    {
        const string existing = """{ "Vestigo": { "Tls": { "Mode": "Off" } } }""";
        string? visibleJson = settingsProtected ? null : existing;
        DictionaryInstallerProperties properties = new();
        SettingsHandoff.Load(properties, visibleJson, settingsProtected, true, false, null);
        string choice = settingsProtected ? SettingsHandoff.TlsUiModeProperty : SettingsHandoff.TlsModeProperty;
        properties.Set(choice, TlsSettings.ModeCertificate);
        properties.Set(SettingsHandoff.ValidateTlsProperty, "0");

        SettingsHandoff.Apply(properties, visibleJson, settingsProtected, true, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        Assert.Equal("1", properties.Get(SettingsHandoff.TlsModeExplicitProperty));

        properties.Set(SettingsHandoff.ValidateTlsProperty, "1");
        SettingsHandoff.Apply(properties, visibleJson, settingsProtected, true, false);
        Assert.Contains(SettingsHandoff.TlsCertPathProperty, properties.Get(SettingsHandoff.ErrorProperty));

        const string certPath = @"C:\certs\server.pfx";
        properties.Set(SettingsHandoff.TlsCertPathProperty, certPath);
        SettingsHandoff.Apply(properties, visibleJson, settingsProtected, true, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        ResolvedTlsSettings cert = SettingsHandoff.ResolveTlsWrite(
            SettingsHandoff.Prepare(properties, true, false, null), TlsSettings.ReadExisting(existing));
        Assert.Equal(certPath, cert.CertificatePath);

        // The TLS mode page clears inputs for the skipped certificate page before applying the new choice.
        properties.Set(choice, alternateMode);
        properties.Set(SettingsHandoff.TlsCertPathProperty, string.Empty);
        SettingsHandoff.Apply(properties, visibleJson, settingsProtected, true, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        ResolvedTlsSettings alternate = SettingsHandoff.ResolveTlsWrite(
            SettingsHandoff.Prepare(properties, true, false, null), TlsSettings.ReadExisting(existing));
        Assert.Equal(alternateMode, alternate.Mode);
        Assert.Null(alternate.CertificatePath);
    }

    [Fact]
    public void InstallerSource_WiresTlsDialogAndHiddenPassword()
    {
        string root = RepositoryRoot();
        string listen = File.ReadAllText(Path.Combine(root, "installer", "ListenPage.cs"));
        string actions = File.ReadAllText(Path.Combine(root, "installer", "Vestigo.Installer.Actions", "CustomActions.cs"));
        string windowsService = File.ReadAllText(Path.Combine(root, "docs", "windows-service.md"));
        Assert.Contains("VestigoTlsDlg", listen, StringComparison.Ordinal);
        Assert.Contains("VestigoTlsCertDlg", listen, StringComparison.Ordinal);
        Assert.Contains("SecureProperty(SettingsHandoff.ValidateTlsProperty, null)", listen, StringComparison.Ordinal);
        Assert.Contains("WireTlsNavigation(tlsDialog, certificateSelected, showAutoFields)", listen, StringComparison.Ordinal);
        Assert.Contains("WireNavigation(tlsCertDialog, TlsDialogId, TunnelDialogId", listen, StringComparison.Ordinal);
        Assert.Contains("Publish(\"NewDialog\", TlsCertDialogId, 2, certificateSelected)", listen, StringComparison.Ordinal);
        Assert.Contains("PublishProperty(property, \"{}\", order++, notCertificate)", listen, StringComparison.Ordinal);
        Assert.Contains("new XAttribute(\"Height\", \"270\")", listen, StringComparison.Ordinal);
        Assert.DoesNotContain("int bottomLineY", listen, StringComparison.Ordinal);
        Assert.Contains("Plain HTTP (default)", listen, StringComparison.Ordinal);
        Assert.Contains("Keep existing TLS settings (recommended)", listen, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_TLS_CERT_PASSWORD", listen, StringComparison.Ordinal);
        Assert.Contains("Enter - to clear it for an unencrypted PFX", listen, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_TLS_KEY_PATH", listen, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_TLS_CERT_PASSWORD_FILE", listen, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_TLS_STORE_THUMBPRINT", listen, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_TLS_STORE_LOCATION", listen, StringComparison.Ordinal);
        Assert.Contains("VESTIGO_TLS_SANS", listen, StringComparison.Ordinal);
        Assert.Contains("Hidden", listen, StringComparison.Ordinal);
        Assert.Contains("Path.Combine(product, \"tls\")", actions, StringComparison.Ordinal);
        Assert.Contains("tls=" , actions, StringComparison.Ordinal);
        Assert.Contains(
            "VESTIGO_TLS_MODE=certificate VESTIGO_TLS_CERT_PATH=C:\\certs\\server.pfx VESTIGO_TLS_CERT_PASSWORD=-",
            windowsService,
            StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vestigo.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }
}
