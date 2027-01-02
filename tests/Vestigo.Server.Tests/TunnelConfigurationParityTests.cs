using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Bunit;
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

    [Fact]
    public void WizardPairingRequiresInputAndCarriesOnlyTheSelectedSource()
    {
        var properties = Properties();
        SettingsHandoff.Load(properties, null, false, false, false, null);
        properties.Set(SettingsHandoff.TunnelUiAppliedProperty, "1");
        properties.Set(SettingsHandoff.TunnelUiModeProperty, SettingsHandoff.TunnelUiPair);
        properties.Set(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.ValidateTunnelDetails);
        properties.Set(TunnelSettings.Secret, "discarded-manual-draft");
        SettingsHandoff.Apply(properties, null, false, false, false);
        Assert.Contains("pairing code", properties.Get(SettingsHandoff.ErrorProperty), StringComparison.OrdinalIgnoreCase);

        properties.Set(TunnelSettings.PairingCode, new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee").Encode());
        SettingsHandoff.Apply(properties, null, false, false, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        Assert.Equal(AgentSecret, Bind(Write(properties, null)).Tunnel.AgentSecret);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WizardPairingFileUsesTunnelAccessWithoutReadingFileUntilElevatedWrite(bool protectedSettings)
    {
        var properties = Properties((TunnelSettings.PairingCodeFile, @"C:\protected\pairing.txt"),
            (SettingsHandoff.ListenModeProperty, "any"),
            (SettingsHandoff.AuthModeProperty, "none"),
            (SettingsHandoff.TokenProperty, ""));
        SettingsHandoff.Load(properties, null, protectedSettings, protectedSettings, false, null);
        properties.Set(SettingsHandoff.TunnelUiAppliedProperty, "1");
        properties.Set(SettingsHandoff.TunnelUiModeProperty, SettingsHandoff.TunnelUiPair);
        properties.Set(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.ValidateTunnelDetails);

        SettingsHandoff.Apply(properties, null, protectedSettings, protectedSettings, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        Assert.Equal("any", properties.Get(SettingsHandoff.ListenModeProperty));
        Assert.Equal("none", properties.Get(SettingsHandoff.AuthModeProperty));

        properties.Set(SettingsHandoff.ValidateTunnelProperty, "1");
        properties.Set(SettingsHandoff.ValidateTokenProperty, "1");
        SettingsHandoff.Apply(properties, null, protectedSettings, protectedSettings, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        Dictionary<string, string> data = SettingsHandoff.Prepare(properties, protectedSettings, false, null);
        ResolvedSettings listen = SettingsHandoff.ResolveWrite(data, null);
        Assert.False(listen.BindsAny);
        Assert.Equal("token", listen.AuthMode);
        Assert.NotEmpty(listen.Token);
        Assert.Throws<ArgumentException>(() => SettingsHandoff.ResolveTunnelWrite(data, null, listen));
        string code = new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee").Encode();
        JsonObject tunnel = SettingsHandoff.ResolveTunnelWrite(data, null, listen, path =>
        {
            Assert.Equal(@"C:\protected\pairing.txt", path);
            return code;
        });
        Assert.Equal("EndToEndTls", tunnel["Mode"]!.GetValue<string>());
    }

    [Fact]
    public void WizardManualModeSwitchDropsDirectOriginButKeepsPortAndCertificate()
    {
        var properties = new DictionaryInstallerProperties();
        SettingsHandoff.Load(properties, null, false, false, false, null);
        Assert.Equal("any", properties.Get(SettingsHandoff.ListenModeProperty));
        Assert.Equal("off", properties.Get(SettingsHandoff.TlsModeProperty));
        properties.Set(SettingsHandoff.TunnelUiAppliedProperty, "1");
        properties.Set(SettingsHandoff.TunnelUiModeProperty, TunnelSettings.Direct);
        properties.Set(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.ValidateTunnelDetails);
        properties.Set(TunnelSettings.RelayUrl, RelayUrl);
        properties.Set(TunnelSettings.NodeId, Node);
        properties.Set(TunnelSettings.Secret, AgentSecret);
        properties.Set(TunnelSettings.PublicOrigin, "https://public.example.test");
        SettingsHandoff.Apply(properties, null, false, false, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        string direct = Write(properties, null);
        Assert.Equal("https://public.example.test", Bind(direct).Tunnel.PublicOrigin);

        properties.Set(SettingsHandoff.TunnelUiModeProperty, TunnelSettings.EndToEnd);
        properties.Set(TunnelSettings.PairingCode, "discarded-pairing-draft");
        SettingsHandoff.Apply(properties, null, false, false, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        properties.Set(SettingsHandoff.PortProperty, "6042");
        properties.Set(SettingsHandoff.TlsModeProperty, TlsSettings.ModeCertificate);
        properties.Set(SettingsHandoff.TlsCertPathProperty, @"C:\certs\server.pfx");
        properties.Set(SettingsHandoff.ValidateTunnelProperty, "1");
        properties.Set(SettingsHandoff.ValidateTokenProperty, "1");
        properties.Set(SettingsHandoff.ValidateTlsProperty, "1");
        SettingsHandoff.Apply(properties, null, false, false, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));

        Dictionary<string, string> data = SettingsHandoff.Prepare(properties, false, false, null);
        Assert.Empty(data[TunnelSettings.PublicOrigin]);
        Assert.Empty(data[TunnelSettings.PairingCode]);
        string updated = Write(properties, direct, upgrade: true);
        VestigoOptions options = Bind(updated);
        Assert.Equal(TunnelMode.EndToEndTls, options.Tunnel.Mode);
        Assert.Null(options.Tunnel.PublicOrigin);
        Assert.Equal("127.0.0.1", options.ListenAddress);
        Assert.Equal(6042, options.ListenPort);
        Assert.Equal(@"C:\certs\server.pfx", options.Tls.CertificatePath);

        properties.Set(TunnelSettings.RelayUrl, "invalid-relay-url");
        SettingsHandoff.Apply(properties, null, false, false, false);
        Assert.Contains("absolute HTTPS URL", properties.Get(SettingsHandoff.ErrorProperty));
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
        SettingsHandoff.Load(properties, null, true, true, false, null);
        properties.Set(SettingsHandoff.TunnelUiAppliedProperty, "1");
        properties.Set(SettingsHandoff.TunnelUiModeProperty, SettingsHandoff.TunnelUiPair);
        properties.Set(TunnelSettings.PairingCode, new TunnelPairingCode(RelayUrl, Node, AgentSecret, "e2ee").Encode());
        properties.Set(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.ValidateTunnelDetails);
        SettingsHandoff.Apply(properties, null, true, true, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));

        properties.Set(SettingsHandoff.ValidateTunnelProperty, "1");
        properties.Set(SettingsHandoff.ValidateTokenProperty, "1");
        SettingsHandoff.Apply(properties, null, true, true, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        VestigoOptions keptToken = Bind(Write(properties, saved, upgrade: true));
        Assert.Equal("127.0.0.1", keptToken.ListenAddress);
        Assert.Equal(6012, keptToken.ListenPort);
        Assert.Equal(["existing_token_1234567890", "second_existing_token_1234"], keptToken.ApiTokens);

        properties.Set(SettingsHandoff.TunnelAuthUiModeProperty, ListenSettings.UiAuthReplace);
        SettingsHandoff.Apply(properties, null, true, true, false);
        Assert.Contains("Enter an API token", properties.Get(SettingsHandoff.ErrorProperty));
        properties.Set(SettingsHandoff.TunnelTokenProperty, replacement);
        SettingsHandoff.Apply(properties, null, true, true, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
        Assert.Equal([replacement], Bind(Write(properties, saved, upgrade: true)).ApiTokens);

        foreach (string mode in new[] { TunnelSettings.Off, TunnelSettings.Keep })
        {
            properties.Set(SettingsHandoff.TunnelUiModeProperty, mode);
            SettingsHandoff.Apply(properties, null, true, true, false);
            Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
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
    public void FreshManualWizardShowsHostDefaultsWithoutAddingOverrides()
    {
        var properties = Properties();
        PrefillManual(properties, null, false, false);
        var host = new TunnelOptions();
        Assert.Equal(host.ReconnectMinDelay.ToString("c", CultureInfo.InvariantCulture), properties.Get(TunnelSettings.ReconnectMinDelay));
        Assert.Equal(host.ReconnectMaxDelay.ToString("c", CultureInfo.InvariantCulture), properties.Get(TunnelSettings.ReconnectMaxDelay));
        Assert.Equal(host.HeartbeatInterval.ToString("c", CultureInfo.InvariantCulture), properties.Get(TunnelSettings.HeartbeatInterval));
        Assert.Equal(host.MaxConcurrentStreams.ToString(CultureInfo.InvariantCulture), properties.Get(TunnelSettings.MaxConcurrentStreams));
        Assert.Equal(host.ConnectTimeout.ToString("c", CultureInfo.InvariantCulture), properties.Get(TunnelSettings.ConnectTimeout));
        Assert.Empty(SettingsHandoff.Prepare(properties, false, false, null)[TunnelSettings.ConnectTimeout]);
        Assert.Empty(properties.Get(TunnelSettings.Secret));
    }

    [Theory]
    [InlineData(false, "12", "00:00:27")]
    [InlineData(true, "32", "00:00:15")]
    public void UntouchedManualPrefillPreservesSavedSettingsButEditsWin(bool protectedSettings,
        string shownStreams, string shownTimeout)
    {
        const string saved = """
            {"Vestigo":{"ListenAddress":"127.0.0.1","ApiTokens":["old_test_token_12345"],
              "Tunnel":{"Mode":"EndToEndTls","RelayUrl":"https://relay.example.test","NodeId":"test-node",
                "AgentSecret":"agent_TestSecret_0123456789abcdefghijk","MaxConcurrentStreams":12,"ConnectTimeout":"00:00:27"}}}
            """;
        var properties = Properties();
        PrefillManual(properties, protectedSettings ? null : saved, protectedSettings, true);
        Assert.Equal(shownStreams, properties.Get(TunnelSettings.MaxConcurrentStreams));
        Assert.Equal(shownTimeout, properties.Get(TunnelSettings.ConnectTimeout));
        Assert.Empty(properties.Get(TunnelSettings.Secret));
        properties.Set(TunnelSettings.MaxConcurrentStreams, "64");
        PrefillManual(properties, protectedSettings ? null : saved, protectedSettings, true);
        var data = SettingsHandoff.Prepare(properties, true, false, null);
        var listen = SettingsHandoff.ResolveWrite(data, ListenSettings.ReadExisting(saved));
        var patch = SettingsHandoff.ResolveTunnelWrite(data, TunnelSettings.ReadExisting(saved), listen);
        Assert.Equal(64, patch["MaxConcurrentStreams"]!.GetValue<int>());
        Assert.False(patch.ContainsKey("ConnectTimeout"));
        Assert.Equal("00:00:27", TunnelSettings.ReadExisting(ListenSettings.Merge(saved, listen, tunnel: patch))!
            ["ConnectTimeout"]!.GetValue<string>());
    }

    [Fact]
    public void WizardImportsOnlyExplicitRuntimeFileChanges()
    {
        var patch = new JsonObject
        {
            ["Mode"] = "EndToEndTls", ["AgentSecretFile"] = @"C:\Users\alice\agent.txt",
            ["RelayCaCertPath"] = @"C:\Users\alice\ca.pem"
        };
        SettingsHandoff.ImportWizardTunnelFiles(patch, property => @"C:\ProgramData\tunnel\" + property);
        Assert.Equal(@"C:\ProgramData\tunnel\" + TunnelSettings.SecretFile, patch["AgentSecretFile"]!.GetValue<string>());
        Assert.Equal(@"C:\ProgramData\tunnel\" + TunnelSettings.RelayCaCertPath, patch["RelayCaCertPath"]!.GetValue<string>());
        patch.Remove("RelayCaCertPath");
        patch["AgentSecretFile"] = null;
        SettingsHandoff.ImportWizardTunnelFiles(patch, _ => throw new InvalidOperationException("Unexpected file import"));
    }

    [Fact]
    public void WizardSnapshotsDoNotFollowAnInactiveFileSource()
    {
        var properties = Properties((TunnelSettings.SecretFile, @"C:\Users\alice\agent.txt"));
        string snapshot = SettingsHandoff.FileSnapshotProperty(TunnelSettings.SecretFile);
        properties.Set(snapshot, Convert.ToBase64String(Encoding.UTF8.GetBytes(AgentSecret)));
        var silent = SettingsHandoff.Prepare(properties, false, false, null);
        Assert.Empty(silent[snapshot]);
        Assert.NotEmpty(silent[TunnelSettings.SecretFile]);

        PrefillManual(properties, null, false, false);
        var manual = SettingsHandoff.Prepare(properties, false, false, null);
        Assert.NotEmpty(manual[snapshot]);
        properties.Set(SettingsHandoff.TunnelUiModeProperty, SettingsHandoff.TunnelUiPair);
        var pairing = SettingsHandoff.Prepare(properties, false, false, null);
        Assert.Empty(pairing[snapshot]);
        Assert.Empty(pairing[TunnelSettings.SecretFile]);
    }

    private static void PrefillManual(DictionaryInstallerProperties properties, string? json, bool protectedSettings, bool upgrade)
    {
        SettingsHandoff.Load(properties, json, protectedSettings, upgrade, false, null);
        properties.Set(SettingsHandoff.TunnelUiModeProperty, TunnelSettings.EndToEnd);
        properties.Set(SettingsHandoff.TunnelUiAppliedProperty, "1");
        properties.Set(SettingsHandoff.ValidateTunnelProperty, SettingsHandoff.PrefillTunnelDetails);
        SettingsHandoff.Apply(properties, json, protectedSettings, upgrade, false);
        Assert.Empty(properties.Get(SettingsHandoff.ErrorProperty));
    }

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

        await using BunitContext context = new();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Services.AddSingleton(editor);
        context.Services.AddSingleton(running);
        context.Services.AddSingleton<ITlsRuntimeInfo>(TlsRuntimeInfo.Disabled);
        context.Services.AddSingleton<ITunnelRuntimeStatus>(status);
        context.Services.AddSingleton<IHostApplicationLifetime, TestLifetime>();
        context.Services.AddSingleton<ServiceRestart>();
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
        bool installed = false, Func<string, string>? readFile = null)
    {
        SettingsHandoff.Load(properties, json, settingsProtected: false, isUpgrade: upgrade, isInstalled: installed, log: null);
        IDictionary<string, string> data = SettingsHandoff.Prepare(properties, upgrade, installed, null);
        ResolvedSettings resolved = SettingsHandoff.ResolveWrite(data, ListenSettings.ReadExisting(json));
        JsonObject patch = SettingsHandoff.ResolveTunnelWrite(data, TunnelSettings.ReadExisting(json), resolved, readFile);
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
