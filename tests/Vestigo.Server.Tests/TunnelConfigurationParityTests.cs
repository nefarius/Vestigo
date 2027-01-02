using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MudBlazor.Services;
using Vestigo.Configuration;
using Vestigo.Hosting;
using Vestigo.Hosting.Components;
using Vestigo.Installer.Actions.Logic;
using Vestigo.Modules;
using Vestigo.Security;
using Vestigo.Tunnel;
using InstallerProfile = Vestigo.Installer.Actions.Logic.TunnelProfile;
using TunnelProfile = Vestigo.Tunnel.TunnelProfile;

namespace Vestigo.Server.Tests;

[Collection("VestigoHost")]
public sealed class TunnelConfigurationParityTests : IDisposable
{
    private const string AgentSecret = "agent_TestSecret_0123456789abcdefghijk";
    private const string ApiToken = "vestigo_api_token_0123456789";
    private const string RelayUrl = "https://relay.example.test";
    private const string Node = "test-node";
    private static readonly string Pin = "sha256:" + Convert.ToBase64String(new byte[32]);
    private readonly string _directory = Directory.CreateTempSubdirectory("vestigo-tunnel-config-").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable("VESTIGO_SETTINGS_DIR");

    public TunnelConfigurationParityTests() => Environment.SetEnvironmentVariable("VESTIGO_SETTINGS_DIR", _directory);

    [Fact]
    public void FreshInstallerDefaultsOff()
    {
        string json = Write(Properties(), null);
        Assert.Equal("Off", TunnelSettings.ReadExisting(json)!["Mode"]!.GetValue<string>());
        Assert.Equal(TunnelMode.Off, Bind(json).Tunnel.Mode);
    }

    [Fact]
    public void SilentOptionsBindAllHostFieldsAndPreserveUnknownSettings()
    {
        string agentFile = Path.Combine(_directory, "agent.txt");
        string caFile = Path.Combine(_directory, "relay-ca.pem");
        // The installer validates Windows paths even when these pure logic tests run on Linux.
        string installerAgentFile = OperatingSystem.IsWindows() ? agentFile : @"C:\certs\agent.txt";
        string installerCaFile = OperatingSystem.IsWindows() ? caFile : @"C:\certs\relay-ca.pem";
        const string existing = """{"Vestigo":{"Tunnel":{"FutureOption":true},"ThirdParty":{"PluginValue":17}},"Other":{"Keep":5}}""";
        string json = Write(Properties(
            (TunnelSettings.Mode, TunnelSettings.Direct),
            (TunnelSettings.RelayUrl, RelayUrl),
            (TunnelSettings.NodeId, Node),
            (TunnelSettings.SecretFile, installerAgentFile),
            (TunnelSettings.RelayPin, Pin),
            (TunnelSettings.RelayCaCertPath, installerCaFile),
            (TunnelSettings.PublicOrigin, "https://public.example.test"),
            (TunnelSettings.ReconnectMinDelay, "00:00:03"),
            (TunnelSettings.ReconnectMaxDelay, "00:00:45"),
            (TunnelSettings.HeartbeatInterval, "00:00:25"),
            (TunnelSettings.MaxConcurrentStreams, "24"),
            (TunnelSettings.ConnectTimeout, "00:00:12")), existing, upgrade: true);

        JsonObject document = JsonNode.Parse(json)!.AsObject();
        Assert.True(document["Vestigo"]!["Tunnel"]!["FutureOption"]!.GetValue<bool>());
        Assert.Equal(17, document["Vestigo"]!["ThirdParty"]!["PluginValue"]!.GetValue<int>());
        Assert.Equal(5, document["Other"]!["Keep"]!.GetValue<int>());
        TunnelOptions options = Bind(json).Tunnel;
        Assert.Equal(TunnelMode.DirectHttps, options.Mode);
        Assert.Equal(RelayUrl, options.RelayUrl);
        Assert.Equal(Node, options.NodeId);
        Assert.Null(options.AgentSecret);
        Assert.Equal(installerAgentFile, options.AgentSecretFile);
        Assert.Equal(Pin, options.RelaySpkiPin);
        Assert.Equal(installerCaFile, options.RelayCaCertPath);
        Assert.Equal("https://public.example.test", options.PublicOrigin);
        Assert.Equal(TimeSpan.FromSeconds(3), options.ReconnectMinDelay);
        Assert.Equal(TimeSpan.FromSeconds(45), options.ReconnectMaxDelay);
        Assert.Equal(TimeSpan.FromSeconds(25), options.HeartbeatInterval);
        Assert.Equal(24, options.MaxConcurrentStreams);
        Assert.Equal(TimeSpan.FromSeconds(12), options.ConnectTimeout);
        // Host validation uses the executing OS's own absolute-path recognition.
        options.AgentSecretFile = agentFile;
        options.RelayCaCertPath = caFile;
        options.Validate();
    }

    [Theory]
    [InlineData("HeartbeatInterval", "00:00:00.9999999", false)]
    [InlineData("HeartbeatInterval", "00:00:01", true)]
    [InlineData("HeartbeatInterval", "00:05:00", true)]
    [InlineData("HeartbeatInterval", "00:05:00.0000001", false)]
    [InlineData("MaxConcurrentStreams", "0", false)]
    [InlineData("MaxConcurrentStreams", "1", true)]
    [InlineData("MaxConcurrentStreams", "256", true)]
    [InlineData("MaxConcurrentStreams", "257", false)]
    public void InstallerAndHostAgreeOnEnabledTunnelLimits(string field, string input, bool accepted)
    {
        var host = new TunnelOptions { Mode = TunnelMode.EndToEndTls, RelayUrl = RelayUrl, NodeId = Node, AgentSecret = AgentSecret };
        if (field == nameof(TunnelOptions.HeartbeatInterval))
            host.HeartbeatInterval = TimeSpan.ParseExact(input, "c", CultureInfo.InvariantCulture);
        else
            host.MaxConcurrentStreams = int.Parse(input, CultureInfo.InvariantCulture);

        var installer = Properties((TunnelSettings.Mode, TunnelSettings.EndToEnd), (TunnelSettings.RelayUrl, RelayUrl),
            (TunnelSettings.NodeId, Node), (TunnelSettings.Secret, AgentSecret),
            (field == nameof(TunnelOptions.HeartbeatInterval) ? TunnelSettings.HeartbeatInterval : TunnelSettings.MaxConcurrentStreams, input));
        if (accepted)
        {
            host.Validate();
            TunnelOptions written = Bind(Write(installer, null)).Tunnel;
            Assert.Equal(host.HeartbeatInterval, written.HeartbeatInterval);
            Assert.Equal(host.MaxConcurrentStreams, written.MaxConcurrentStreams);
            written.Validate();
        }
        else
        {
            Assert.Contains(field, Assert.Throws<InvalidOperationException>(host.Validate).Message);
            Assert.Contains(field, Assert.Throws<ArgumentException>(() => Write(installer, null)).Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PairingCodeMatchesSharedCodecAndDoesNotExposeSecretInDiagnostics(bool useFile)
    {
        string code = new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee", Pin).Encode();
        DictionaryInstallerProperties properties = useFile
            ? Properties((TunnelSettings.PairingCodeFile, @"C:\protected\pairing.txt"))
            : Properties((TunnelSettings.PairingCode, code));
        string json = Write(properties, null, readFile: _ => code);
        VestigoOptions options = Bind(json);
        options.Validate();
        Assert.Equal(TunnelMode.EndToEndTls, options.Tunnel.Mode);
        Assert.Equal(AgentSecret, options.Tunnel.AgentSecret);
        Assert.Equal(Pin, options.Tunnel.RelaySpkiPin);
        Assert.Null(options.Tunnel.AgentSecretFile);
        Assert.DoesNotContain(code, SettingsHandoff.Describe(properties), StringComparison.Ordinal);
        Assert.DoesNotContain(AgentSecret, SettingsHandoff.Describe(properties), StringComparison.Ordinal);

        properties.Set(TunnelSettings.NodeId, Node);
        Assert.Contains("not both", Assert.Throws<ArgumentException>(() => Write(properties, null, readFile: _ => code)).Message);
        string error = Assert.Throws<ArgumentException>(() =>
            Write(Properties((TunnelSettings.PairingCode, "vestigo-tunnel://v1#" + AgentSecret)), null)).Message;
        Assert.Equal("Invalid Vestigo tunnel pairing code.", error);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ProtectedMaintenanceKeepsTunnelSectionAndClearsSecretOnlyOnRequest(bool upgrade, bool installed)
    {
        string json = Write(Properties((TunnelSettings.PairingCode,
            new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee").Encode())), null);
        JsonObject existing = JsonNode.Parse(json)!.AsObject();
        existing["Vestigo"]!["Tunnel"]!["FutureOption"] = new JsonArray(4, "keep");
        existing["Other"] = 17;
        json = existing.ToJsonString();

        DictionaryInstallerProperties properties = new();
        SettingsHandoff.Load(properties, null, settingsProtected: true, isUpgrade: upgrade, isInstalled: installed, log: null);
        Assert.Equal(TunnelSettings.Keep, properties.Get(SettingsHandoff.TunnelUiModeProperty));
        Assert.Empty(properties.Get(TunnelSettings.Secret));
        string updated = Write(properties, json, upgrade, installed);
        Assert.True(JsonNode.DeepEquals(TunnelSettings.ReadExisting(json), TunnelSettings.ReadExisting(updated)));
        Assert.Equal(17, JsonNode.Parse(updated)!["Other"]!.GetValue<int>());

        var replace = Properties((TunnelSettings.Secret, "-"), (TunnelSettings.SecretFile, @"C:\protected\agent.txt"));
        JsonObject replaced = TunnelSettings.ReadExisting(Write(replace, updated, upgrade, installed))!;
        Assert.Null(replaced["AgentSecret"]);
        Assert.Equal(@"C:\protected\agent.txt", replaced["AgentSecretFile"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(existing["Vestigo"]!["Tunnel"]!["FutureOption"], replaced["FutureOption"]));
        Assert.Throws<ArgumentException>(() => Write(Properties((TunnelSettings.Secret, "-")), updated, upgrade, installed));
    }

    [Theory]
    [InlineData("any", "token")]
    [InlineData("localhost", "none")]
    public void InstallerRefusesAnEnabledTunnelWithoutLoopbackAndToken(string listenMode, string authMode)
    {
        var settings = Properties((TunnelSettings.PairingCode, new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee").Encode()));
        settings.Set(SettingsHandoff.ListenModeProperty, listenMode);
        settings.Set(SettingsHandoff.AuthModeProperty, authMode);
        Assert.Contains("bearer API token", Assert.Throws<ArgumentException>(() => Write(settings, null)).Message);
    }

    public static TheoryData<string, bool> ProfileDocuments()
    {
        string valid = FullProfile().ToJson();
        string minimal = MinimalProfile().ToJson();
        string Edit(string key, JsonNode? value)
        {
            JsonObject document = JsonNode.Parse(minimal)!.AsObject();
            document[key] = value;
            return document.ToJsonString();
        }
        return new()
        {
            { valid, true },
            { minimal, true },
            { Edit("relayUrl", "https://[2001:db8::1]:8443/relay"), true },
            { Edit("transport", new JsonObject { ["connectTimeout"] = "00:00:00.5" }), true },
            { Edit("extra", 1), false },
            { Edit("version", 2), false },
            { Edit("mode", "direct"), false },
            { Edit("relayUrl", "http://relay.example.test"), false },
            { Edit("apiToken", "too-short"), false },
            { Edit("apiToken", new string('t', 201)), false },
            { Edit("listenPort", 65536), false },
            { Edit("publicOrigin", "https://public.example.test"), false },
            { Edit("relayCaCertPem", "-----BEGIN CERTIFICATE-----\nMAMCAQA=\n-----END CERTIFICATE-----"), false },
            { Edit("relayCaCertPem", "-----BEGIN CERTIFICATE-----\nMAMCAQA=\n-----END CERTIFICATE-----\n" + "x"), false },
            { Edit("relayCaCertPem", "-----BEGIN CERTIFICATE-----\nMAUwAwIBAA==\n-----END CERTIFICATE-----"), false },
            { Edit("transport", new JsonObject { ["heartbeatInterval"] = "00:06:00" }), false },
            { "not json", false }
        };
    }

    [Theory]
    [MemberData(nameof(ProfileDocuments))]
    public void InstallerAndHostAgreeOnProfileDocuments(string json, bool accepted)
    {
        if (!accepted)
        {
            string host = Assert.Throws<FormatException>(() => TunnelProfile.Parse(json)).Message;
            Assert.Equal(host, Assert.Throws<ArgumentException>(() => InstallerProfile.ParseText(json)).Message);
            return;
        }

        TunnelProfile profile = TunnelProfile.Parse(json);
        InstallerProfile installer = InstallerProfile.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(profile.ToJson(), TunnelProfile.Parse(installer.ToUtf8Json()).ToJson());
        Assert.Equal(profile.DecodeRelayCaDer(), installer.DecodeRelayCaDer());
        Assert.Equal(profile.ApiToken, installer.ApiToken);
        Assert.Equal(profile.ListenPort, installer.ListenPort);
        Assert.DoesNotContain(AgentSecret, installer.ToString(), StringComparison.Ordinal);

        // Both importers produce the same tunnel settings.
        string caPath = Path.Combine(_directory, "ca.cer");
        JsonObject values = new ConfigurationEditor(new VestigoOptions(), ModuleRegistry.All).Load().Values;
        TunnelProfileImport.Apply(values, profile);
        JsonObject patch = installer.ToSettingsPatch(caPath);
        if (patch["RelayCaCertPath"] is not null) values["Tunnel"]!["RelayCaCertPath"] = caPath;
        Assert.True(JsonNode.DeepEquals(patch, values["Tunnel"]), $"{patch} != {values["Tunnel"]}");
        Bind(new JsonObject { ["Vestigo"] = values }.ToJsonString()).Tunnel.Validate();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void WizardImportsProfile(bool upgrade, bool protectedSettings, bool full)
    {
        string? saved = upgrade ? StaleSettings() : null;
        TunnelProfile profile = full ? FullProfile() : MinimalProfile();
        var properties = new DictionaryInstallerProperties();
        OpenWizard(properties, saved, protectedSettings, upgrade);
        SelectProfile(properties, profile, saved, protectedSettings, upgrade);
        Assert.Equal(full ? "1" : "0", properties.Get(SettingsHandoff.TunnelProfileHasTokenProperty));
        FinishWizard(properties, saved, protectedSettings, upgrade);
        Assert.DoesNotContain(AgentSecret, SettingsHandoff.Describe(properties), StringComparison.Ordinal);
        Assert.DoesNotContain(ProfileToken, SettingsHandoff.Describe(properties), StringComparison.Ordinal);

        byte[]? storedCa = null;
        string json = Write(properties, saved, upgrade, storeCa: der => { storedCa = der; return CaPath; });
        VestigoOptions options = Bind(json);
        options.Validate();
        Assert.Equal("127.0.0.1", options.ListenAddress);
        Assert.Equal(full ? 6042 : upgrade ? 6012 : 5098, options.ListenPort);
        Assert.Equal(upgrade ? TlsMode.AutoSelfSigned : TlsMode.Off, options.Tls.Mode);
        string token = Assert.Single(options.ApiTokens);
        if (full) Assert.Equal(ProfileToken, token);
        else if (upgrade) Assert.Equal(ApiToken, token);
        else Assert.Equal(properties.Get(SettingsHandoff.TunnelTokenProperty), token);

        TunnelOptions defaults = new();
        Assert.Equal(full ? TunnelMode.DirectHttps : TunnelMode.EndToEndTls, options.Tunnel.Mode);
        Assert.Equal(Node, options.Tunnel.NodeId);
        Assert.Equal(AgentSecret, options.Tunnel.AgentSecret);
        Assert.Null(options.Tunnel.AgentSecretFile);
        Assert.Equal(profile.RelaySpkiPin, options.Tunnel.RelaySpkiPin);
        Assert.Equal(profile.PublicOrigin, options.Tunnel.PublicOrigin);
        Assert.Equal(full ? CaPath : null, options.Tunnel.RelayCaCertPath);
        Assert.Equal(profile.DecodeRelayCaDer(), storedCa);
        Assert.Equal(full ? 64 : defaults.MaxConcurrentStreams, options.Tunnel.MaxConcurrentStreams);
        Assert.Equal(defaults.ReconnectMinDelay, options.Tunnel.ReconnectMinDelay);
        Assert.Equal(defaults.ConnectTimeout, options.Tunnel.ConnectTimeout);
        if (upgrade) Assert.True(TunnelSettings.ReadExisting(json)!["FutureOption"]!.GetValue<bool>());
    }

    [Fact]
    public void WizardRequiresACapturedProfileAndIgnoresSkippedDrafts()
    {
        var properties = new DictionaryInstallerProperties();
        OpenWizard(properties, null, false, false);
        properties.Set(SettingsHandoff.TunnelUiModeProperty, SettingsHandoff.TunnelUiProfile);
        properties.Set(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.ValidateTunnelDetails);
        SettingsHandoff.Apply(properties, null, false, false, false);
        Assert.Contains("Choose a tunnel profile", properties.Get(SettingsHandoff.ErrorProperty));
        properties.Set(TunnelSettings.Profile, ProfilePath);
        SettingsHandoff.Apply(properties, null, false, false, false);
        Assert.Contains("Select the tunnel profile again", properties.Get(SettingsHandoff.ErrorProperty));
        Assert.Throws<ArgumentException>(() => Write(properties, null));

        // Drafts left on the skipped pages must not leak into the profile route.
        properties.Set(SettingsHandoff.PortProperty, "7000");
        properties.Set(SettingsHandoff.PortExplicitProperty, "1");
        properties.Set(SettingsHandoff.TlsModeProperty, TlsSettings.ModeCertificate);
        properties.Set(SettingsHandoff.TlsModeExplicitProperty, "1");
        SelectProfile(properties, MinimalProfile(), null, false, false);
        FinishWizard(properties, null, false, false);
        VestigoOptions options = Bind(Write(properties, null));
        Assert.Equal(5098, options.ListenPort);
        Assert.Equal(TlsMode.Off, options.Tls.Mode);

        properties.Set(SettingsHandoff.TunnelUiModeProperty, TunnelSettings.Off);
        var data = SettingsHandoff.Prepare(properties, false, false, null);
        Assert.Empty(data[TunnelSettings.Profile]);
        Assert.Empty(data[SettingsHandoff.TunnelProfileSnapshotProperty]);
    }

    [Fact]
    public void ProtectedWizardKeepsOrReplacesTokenAndBackingOutRestoresNormalAccess()
    {
        const string saved = """
            {"Vestigo":{"ListenAddress":"::","ListenPort":6012,"ApiTokens":["existing_token_1234567890","second_existing_token_1234"],
            "Tunnel":{"Mode":"Off","FutureOption":true}}}
            """;
        const string replacement = "replacement_token_1234567890";
        var properties = new DictionaryInstallerProperties();
        OpenWizard(properties, saved, true, true);
        SelectProfile(properties, MinimalProfile(), saved, true, true);
        FinishWizard(properties, saved, true, true);
        VestigoOptions keptToken = Bind(Write(properties, saved, upgrade: true));
        Assert.Equal("127.0.0.1", keptToken.ListenAddress);
        Assert.Equal(6012, keptToken.ListenPort);
        Assert.Equal(["existing_token_1234567890", "second_existing_token_1234"], keptToken.ApiTokens);

        properties.Set(SettingsHandoff.TunnelAuthUiModeProperty, ListenSettings.UiAuthReplace);
        SettingsHandoff.Apply(properties, null, true, true, false);
        Assert.Contains("Enter an API token", properties.Get(SettingsHandoff.ErrorProperty));
        // An abandoned empty draft does not matter once the profile supplies a token.
        SelectProfile(properties, FullProfile(), saved, true, true);
        FinishWizard(properties, saved, true, true);
        Assert.Equal([ProfileToken], Bind(Write(properties, saved, upgrade: true)).ApiTokens);

        SelectProfile(properties, MinimalProfile(), saved, true, true);
        properties.Set(SettingsHandoff.TunnelTokenProperty, replacement);
        FinishWizard(properties, saved, true, true);
        Assert.Equal([replacement], Bind(Write(properties, saved, upgrade: true)).ApiTokens);

        foreach (string mode in new[] { TunnelSettings.Off, TunnelSettings.Keep })
        {
            properties.Set(SettingsHandoff.TunnelUiModeProperty, mode);
            FinishWizard(properties, saved, true, true);
            string result = Write(properties, saved, upgrade: true);
            VestigoOptions normalAccess = Bind(result);
            Assert.Equal("::", normalAccess.ListenAddress);
            Assert.Equal(6012, normalAccess.ListenPort);
            Assert.Equal(keptToken.ApiTokens, normalAccess.ApiTokens);
            Assert.Equal(TunnelMode.Off, normalAccess.Tunnel.Mode);
            Assert.True(JsonNode.DeepEquals(TunnelSettings.ReadExisting(saved), TunnelSettings.ReadExisting(result)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WizardKeepRevalidatesAccessForAnExistingTunnel(bool protectedSettings)
    {
        string saved = Write(Properties((TunnelSettings.PairingCode,
            new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee").Encode())), null);
        string? visible = protectedSettings ? null : saved;
        var properties = new DictionaryInstallerProperties();
        SettingsHandoff.Load(properties, visible, protectedSettings, true, false, null);
        Assert.Equal(TunnelSettings.Keep, properties.Get(SettingsHandoff.TunnelUiModeProperty));
        properties.Set(SettingsHandoff.TunnelUiAppliedProperty, "1");
        properties.Set(SettingsHandoff.ValidateTunnelProperty, "1");
        properties.Set(SettingsHandoff.ValidateTokenProperty, "1");
        properties.Set(protectedSettings ? SettingsHandoff.AuthUiModeProperty : SettingsHandoff.AuthModeProperty, "none");

        SettingsHandoff.Apply(properties, visible, protectedSettings, true, false);
        if (protectedSettings)
            Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty)); // Existing tunnel is only visible after elevation.
        else
            Assert.Contains("bearer API token", properties.Get(SettingsHandoff.ErrorProperty));
        Assert.Contains("bearer API token", Assert.Throws<ArgumentException>(() => Write(properties, saved, upgrade: true)).Message);

        properties.Set(SettingsHandoff.TunnelUiModeProperty, TunnelSettings.Off);
        SettingsHandoff.Apply(properties, visible, protectedSettings, true, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        VestigoOptions disabled = Bind(Write(properties, saved, upgrade: true));
        Assert.Equal(TunnelMode.Off, disabled.Tunnel.Mode);
        Assert.Empty(disabled.ApiTokens);
    }

    [Fact]
    public void SilentProfileForcesLoopbackAndTokenAuth()
    {
        DictionaryInstallerProperties Silent(params (string, string)[] extra)
        {
            var properties = new DictionaryInstallerProperties();
            properties.Set(TunnelSettings.Profile, ProfilePath);
            foreach ((string key, string value) in extra) properties.Set(key, value);
            return properties;
        }

        VestigoOptions fresh = Bind(Write(Silent(), null, profile: MinimalProfile()));
        fresh.Validate();
        Assert.Equal("127.0.0.1", fresh.ListenAddress);
        Assert.Single(fresh.ApiTokens);
        Assert.Equal(TlsMode.Off, fresh.Tls.Mode);

        const string open = """{"Vestigo":{"ListenAddress":"::","ListenPort":6012,"ApiTokens":[]}}""";
        VestigoOptions upgraded = Bind(Write(Silent((SettingsHandoff.PortProperty, "6100")), open, upgrade: true, profile: MinimalProfile()));
        upgraded.Validate();
        Assert.Equal(6100, upgraded.ListenPort);

        VestigoOptions full = Bind(Write(Properties((TunnelSettings.Profile, ProfilePath), (SettingsHandoff.TokenProperty, ProfileToken)),
            StaleSettings(), installed: true, profile: FullProfile(), storeCa: _ => CaPath));
        full.Validate();
        Assert.Equal([ProfileToken], full.ApiTokens);
        Assert.Equal(6042, full.ListenPort);
        Assert.Equal(TlsMode.AutoSelfSigned, full.Tls.Mode);
        Assert.Equal(CaPath, full.Tunnel.RelayCaCertPath);

        foreach ((string key, string value) in new[]
        {
            (SettingsHandoff.ListenModeProperty, "any"), (SettingsHandoff.AuthModeProperty, "none"),
            (SettingsHandoff.PortProperty, "6100"), (SettingsHandoff.TokenProperty, ApiToken)
        })
        {
            string error = Assert.Throws<ArgumentException>(() => Write(Silent((key, value)), null, profile: FullProfile())).Message;
            Assert.Contains(key + " conflicts", error);
            Assert.DoesNotContain(ApiToken, error);
        }
        Assert.Contains("cannot be combined", Assert.Throws<ArgumentException>(() =>
            Write(Silent((TunnelSettings.Mode, "e2ee")), null, profile: FullProfile())).Message);
        Assert.Contains("absolute path", Assert.Throws<ArgumentException>(() =>
            Write(Silent((TunnelSettings.Profile, "profile.json")), null, profile: FullProfile())).Message);

        // A snapshot supplied on the command line is never trusted by a silent install.
        var forged = Silent((SettingsHandoff.TunnelProfileSnapshotProperty, Convert.ToBase64String(FullProfile().ToUtf8Json())));
        Assert.Equal(TunnelMode.EndToEndTls, Bind(Write(forged, null, profile: MinimalProfile())).Tunnel.Mode);
    }

    [Fact]
    public async Task ConfigPageImportsProfileAndWritesCaOnlyOnSave()
    {
        string stale = StaleSettings();
        File.WriteAllText(VestigoPaths.SettingsFilePath, stale);
        VestigoOptions running = Bind(stale);
        var editor = new ConfigurationEditor(running, ModuleRegistry.All);
        await using BunitContext context = ConfigContext(editor, running, new TunnelRuntimeStatus(null));
        IRenderedComponent<ConfigPage> cut = context.Render<ConfigPage>();
        Assert.Contains("Import tunnel profile (.json)", cut.Markup, StringComparison.Ordinal);

        Upload(cut, MinimalProfile().ToJson().Replace(AgentSecret, AgentSecret + "!"));
        cut.WaitForAssertion(() => Assert.Contains("Invalid tunnel profile", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain(AgentSecret, cut.Markup, StringComparison.Ordinal);

        Upload(cut, FullProfile().ToJson());
        cut.WaitForAssertion(() => Assert.Contains($"Tunnel profile for {Node} imported", cut.Markup, StringComparison.Ordinal));
        Assert.False(Directory.Exists(TunnelProfileImport.Directory));
        Click(cut, "Reload saved settings");
        Click(cut, "Save settings");
        Assert.False(Directory.Exists(TunnelProfileImport.Directory));
        Assert.Equal("old-node", Bind(File.ReadAllText(VestigoPaths.SettingsFilePath)).Tunnel.NodeId);

        // A pairing code applied before saving discards the certificate staged by the profile.
        Upload(cut, FullProfile().ToJson());
        cut.WaitForAssertion(() => Assert.Contains($"Tunnel profile for {Node} imported", cut.Markup, StringComparison.Ordinal));
        cut.FindComponent<ConfigTunnel>().Find("input[type=password]")
            .Input(new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee", Pin).Encode());
        Click(cut, "Use pairing code");
        Click(cut, "Save settings");
        Assert.Null(Bind(File.ReadAllText(VestigoPaths.SettingsFilePath)).Tunnel.RelayCaCertPath);
        Assert.False(Directory.Exists(TunnelProfileImport.Directory));

        Upload(cut, FullProfile().ToJson());
        cut.WaitForAssertion(() => Assert.Contains($"Tunnel profile for {Node} imported", cut.Markup, StringComparison.Ordinal));
        Click(cut, "Save settings");
        Assert.Contains("Saved. Restart Vestigo", cut.Markup, StringComparison.Ordinal);
        string savedJson = File.ReadAllText(VestigoPaths.SettingsFilePath);
        VestigoOptions saved = Bind(savedJson);
        saved.Validate();
        Assert.Equal("127.0.0.1", saved.ListenAddress);
        Assert.Equal(6042, saved.ListenPort);
        Assert.Equal([ProfileToken], saved.ApiTokens);
        Assert.Equal(TlsMode.AutoSelfSigned, saved.Tls.Mode);
        Assert.Equal(TunnelMode.DirectHttps, saved.Tunnel.Mode);
        Assert.Null(saved.Tunnel.AgentSecretFile);
        Assert.Equal(64, saved.Tunnel.MaxConcurrentStreams);
        string ca = saved.Tunnel.RelayCaCertPath!;
        Assert.Matches(@"relay-ca-[0-9a-f]{32}\.cer$", ca);
        Assert.Equal(CaDer, File.ReadAllBytes(ca));
        Assert.True(JsonNode.DeepEquals(TunnelSettings.ReadExisting(savedJson),
            TunnelSettings.ReadExisting(Write(new DictionaryInstallerProperties(), savedJson, installed: true))));

        Upload(cut, MinimalProfile().ToJson());
        cut.WaitForAssertion(() => Assert.Contains($"Tunnel profile for {Node} imported", cut.Markup, StringComparison.Ordinal));
        Click(cut, "Save settings");
        TunnelOptions replaced = Bind(File.ReadAllText(VestigoPaths.SettingsFilePath)).Tunnel;
        Assert.Null(replaced.RelayCaCertPath);
        Assert.Null(replaced.RelaySpkiPin);
        Assert.Null(replaced.PublicOrigin);
        Assert.Equal(32, replaced.MaxConcurrentStreams);
        Assert.False(File.Exists(ca));
    }

    [Fact]
    public void EditorKeepsTheRunningCaAndLeavesNoFileAfterAFailedSave()
    {
        var editor = new ConfigurationEditor(new VestigoOptions(), ModuleRegistry.All);
        ConfigurationSnapshot snapshot = editor.Load();
        PendingRelayCa pending = TunnelProfileImport.Apply(snapshot.Values, FullProfile())!;
        snapshot.Values["ListenPort"] = 0;
        Assert.Throws<InvalidOperationException>(() => editor.Save(snapshot, pending));
        Assert.False(File.Exists(pending.Path));
        snapshot.Values["ListenPort"] = 5098;
        editor.Save(snapshot, pending);
        Assert.True(File.Exists(pending.Path));

        var restarted = new ConfigurationEditor(Bind(File.ReadAllText(VestigoPaths.SettingsFilePath)), ModuleRegistry.All);
        snapshot = restarted.Load();
        Assert.Null(TunnelProfileImport.Apply(snapshot.Values, MinimalProfile()));
        restarted.Save(snapshot);
        Assert.True(File.Exists(pending.Path)); // The running tunnel reloads it on reconnect.

        var later = new ConfigurationEditor(Bind(File.ReadAllText(VestigoPaths.SettingsFilePath)), ModuleRegistry.All);
        later.Save(later.Load());
        Assert.False(File.Exists(pending.Path));
    }

    private const string ProfileToken = "profile_api_token_0123456789";
    private const string ProfilePath = @"C:\Secure\lab.vestigo-tunnel.json";
    private static readonly byte[] CaDer = CreateCa();
    private string CaPath => Path.Combine(_directory, "stored-ca.cer");

    private static byte[] CreateCa()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 certificate = new CertificateRequest("CN=Vestigo test CA", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.RawData;
    }

    private static TunnelProfile MinimalProfile() => new(TunnelProfile.EndToEndTls, RelayUrl, Node, AgentSecret);

    private static TunnelProfile FullProfile() => new(TunnelProfile.DirectHttps, RelayUrl, Node, AgentSecret, Pin,
        TunnelProfile.CertificateToPem(CaDer), "https://public.example.test", ProfileToken, 6042,
        new TunnelProfileTransport(HeartbeatInterval: TimeSpan.FromSeconds(30), MaxConcurrentStreams: 64));

    private string StaleSettings() => new JsonObject
    {
        ["Vestigo"] = new JsonObject
        {
            ["ListenAddress"] = "::",
            ["ListenPort"] = 6012,
            ["ApiTokens"] = new JsonArray(ApiToken),
            ["Tls"] = new JsonObject { ["Mode"] = "AutoSelfSigned" },
            ["Tunnel"] = new JsonObject
            {
                ["Mode"] = "DirectHttps", ["RelayUrl"] = "https://old.example.test", ["NodeId"] = "old-node",
                ["AgentSecretFile"] = Path.Combine(_directory, "old.txt"), ["RelaySpkiPin"] = Pin,
                ["RelayCaCertPath"] = Path.Combine(_directory, "old.cer"), ["PublicOrigin"] = "https://old.example.test",
                ["ReconnectMinDelay"] = "00:00:05", ["MaxConcurrentStreams"] = 8, ["ConnectTimeout"] = "00:00:40",
                ["FutureOption"] = true
            }
        }
    }.ToJsonString();

    private static void OpenWizard(DictionaryInstallerProperties properties, string? saved, bool protectedSettings, bool upgrade)
    {
        SettingsHandoff.Load(properties, protectedSettings ? null : saved, protectedSettings, upgrade, false, null);
        properties.Set(SettingsHandoff.TunnelUiAppliedProperty, "1");
    }

    private static void SelectProfile(DictionaryInstallerProperties properties, TunnelProfile profile, string? saved,
        bool protectedSettings, bool upgrade)
    {
        properties.Set(SettingsHandoff.TunnelUiModeProperty, SettingsHandoff.TunnelUiProfile);
        properties.Set(TunnelSettings.Profile, ProfilePath);
        properties.Set(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.ValidateTunnelDetails);
        SettingsHandoff.StoreProfileSnapshot(properties, InstallerProfile.Parse(profile.ToUtf8Json()));
        SettingsHandoff.Apply(properties, protectedSettings ? null : saved, protectedSettings, upgrade, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
    }

    private static void FinishWizard(DictionaryInstallerProperties properties, string? saved, bool protectedSettings, bool upgrade)
    {
        properties.Set(SettingsHandoff.ValidateTunnelProperty, "1");
        properties.Set(SettingsHandoff.ValidateTokenProperty, "1");
        properties.Set(SettingsHandoff.ValidateTlsProperty, "1");
        SettingsHandoff.Apply(properties, protectedSettings ? null : saved, protectedSettings, upgrade, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
    }

    private static BunitContext ConfigContext(ConfigurationEditor editor, VestigoOptions running, ITunnelRuntimeStatus status)
    {
        BunitContext context = new();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Services.AddSingleton(editor);
        context.Services.AddSingleton(running);
        context.Services.AddSingleton<ITlsRuntimeInfo>(TlsRuntimeInfo.Disabled);
        context.Services.AddSingleton(status);
        context.Services.AddSingleton<IHostApplicationLifetime, TestLifetime>();
        context.Services.AddSingleton<ServiceRestart>();
        return context;
    }

    private static void Upload(IRenderedComponent<ConfigPage> cut, string json) =>
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText(json, "profile.json"));

    private static void Click(IRenderedComponent<ConfigPage> cut, string label) =>
        cut.FindAll("button").Single(button => button.TextContent.Trim() == label).Click();

    [Fact]
    public async Task ConfigPageLoadsMsiSettingsAppliesPairingAndSavesWithoutLeakingClientCredentials()
    {
        // Pairing from the editor replaces the prior MSI-selected file source and updates the pending form.
        string code = new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee", Pin).Encode();
        string msiJson = Write(Properties((TunnelSettings.Mode, TunnelSettings.EndToEnd),
            (TunnelSettings.RelayUrl, RelayUrl), (TunnelSettings.NodeId, "old-node"),
            (TunnelSettings.SecretFile, @"C:\protected\agent.txt")), null);
        File.WriteAllText(VestigoPaths.SettingsFilePath, msiJson);
        VestigoOptions running = Bind(msiJson);
        var editor = new ConfigurationEditor(running, ModuleRegistry.All);
        var status = new TunnelRuntimeStatus(Pin);
        status.Transition(TunnelConnectionState.Connected);

        await using BunitContext context = ConfigContext(editor, running, status);
        IRenderedComponent<ConfigPage> cut = context.Render<ConfigPage>();

        Assert.Contains("Status: Connected", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Tunnel host SPKI SHA-256 pin", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Tunnel vestigo-connect mcp.json snippet", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("old-node", cut.Find("textarea").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentSecret, cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiToken, cut.Find("textarea").TextContent, StringComparison.Ordinal);

        cut.FindComponent<ConfigTunnel>().Find("input[type=password]").Input("invalid-" + AgentSecret);
        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Use pairing code").Click();
        Assert.Contains("Invalid Vestigo tunnel pairing code.", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentSecret, cut.Markup, StringComparison.Ordinal);

        cut.FindComponent<ConfigTunnel>().Find("input[type=password]").Input(code);
        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Use pairing code").Click();
        Assert.Contains("Pairing applied", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(code, cut.Markup, StringComparison.Ordinal);
        Assert.Null(editor.Load().Values["Tunnel"]!["AgentSecret"]);

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Save settings").Click();
        Assert.Contains("Saved. Restart Vestigo", cut.Markup, StringComparison.Ordinal);
        string savedJson = File.ReadAllText(VestigoPaths.SettingsFilePath);
        VestigoOptions saved = Bind(savedJson);
        saved.Validate();
        Assert.Equal(AgentSecret, saved.Tunnel.AgentSecret);
        Assert.Equal(Node, saved.Tunnel.NodeId);
        Assert.Null(saved.Tunnel.AgentSecretFile);
        Assert.Equal(Pin, saved.Tunnel.RelaySpkiPin);
        Assert.True(JsonNode.DeepEquals(TunnelSettings.ReadExisting(savedJson),
            TunnelSettings.ReadExisting(Write(new DictionaryInstallerProperties(), savedJson, installed: true))));
    }

    [Fact]
    public async Task AllTunnelSettingsHaveUsableEditorsAndSecretFileIsNotMasked()
    {
        await using BunitContext context = new();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Render<MudBlazor.MudPopoverProvider>();
        JsonObject values = new ConfigurationEditor(new VestigoOptions(), ModuleRegistry.All)
            .Load().Values["Tunnel"]!.AsObject();
        IRenderedComponent<ConfigFields> cut = context.Render<ConfigFields>(parameters => parameters
            .Add(field => field.Values, values).Add(field => field.Prefix, "Tunnel"));
        foreach (string key in values.Select(entry => entry.Key))
        {
            Assert.Contains("Tunnel:" + key, cut.Markup, StringComparison.Ordinal);
            Assert.Contains("restart", ConfigurationFieldMetadata.BundledExecutableHint("Tunnel:" + key), StringComparison.OrdinalIgnoreCase);
        }
        cut.Find("input[type=password]").Input(AgentSecret);
        Assert.Equal(AgentSecret, values["AgentSecret"]!.GetValue<string>());
        var secretFileLabel = cut.FindAll("label").Single(label => label.TextContent == "Tunnel:AgentSecretFile");
        var secretFileInput = cut.FindAll("input").Single(input => input.Id == secretFileLabel.GetAttribute("for"));
        Assert.Equal("text", secretFileInput.GetAttribute("type"));
        secretFileInput.Input(@"C:\protected\agent.txt");
        Assert.Equal(@"C:\protected\agent.txt", values["AgentSecretFile"]!.GetValue<string>());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VESTIGO_SETTINGS_DIR", _previous);
        Directory.Delete(_directory, recursive: true);
    }

    private static VestigoOptions Bind(string json) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build()
            .GetSection("Vestigo").Get<VestigoOptions>()!;

    private static DictionaryInstallerProperties Properties(params (string Property, string Value)[] input)
    {
        DictionaryInstallerProperties properties = new();
        properties.Set(SettingsHandoff.ListenModeProperty, "localhost");
        properties.Set(SettingsHandoff.AuthModeProperty, "token");
        properties.Set(SettingsHandoff.TokenProperty, ApiToken);
        foreach ((string property, string value) in input) properties.Set(property, value);
        return properties;
    }

    private static string Write(DictionaryInstallerProperties properties, string? json, bool upgrade = false,
        bool installed = false, Func<string, string>? readFile = null, TunnelProfile? profile = null,
        Func<byte[], string>? storeCa = null)
    {
        SettingsHandoff.Load(properties, json, settingsProtected: false, isUpgrade: upgrade, isInstalled: installed, log: null);
        IDictionary<string, string> data = SettingsHandoff.Prepare(properties, upgrade, installed, null);
        InstallerProfile? imported = SettingsHandoff.ReadProfileWrite(data, path =>
        {
            Assert.Equal(ProfilePath, path);
            return (profile ?? throw new InvalidOperationException("Unexpected profile read.")).ToUtf8Json();
        });
        ExistingSettings? existing = ListenSettings.ReadExisting(json);
        ResolvedSettings resolved = imported is null ? SettingsHandoff.ResolveWrite(data, existing) :
            SettingsHandoff.ResolveProfileWrite(data, existing, imported);
        JsonObject patch = imported is null
            ? SettingsHandoff.ResolveTunnelWrite(data, TunnelSettings.ReadExisting(json), resolved, readFile)
            : SettingsHandoff.ResolveProfileTunnelWrite(imported, resolved,
                storeCa ?? (_ => Path.Combine(Path.GetTempPath(), "stored-ca.cer")));
        return ListenSettings.Merge(json, resolved, tls: SettingsHandoff.ResolveTlsWrite(data, TlsSettings.ReadExisting(json)), tunnel: patch);
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
