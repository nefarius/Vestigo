using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Vestigo.Configuration;
using Xunit;

namespace Vestigo.Tunnel.Tests;

public sealed class TunnelProfileTests
{
    private const string Secret = "agent_TestSecret_0123456789abcdefghijk";
    private const string Token = "vestigo_api_token_0123456789";
    private const string Relay = "https://relay.example.test";
    private static readonly string Pin = "sha256:" + Convert.ToBase64String(Enumerable.Repeat((byte)0xFB, 32).ToArray());
    private static readonly X509Certificate2 Ca = CreateCertificate();

    [Fact]
    public void FullProfileRoundTrips()
    {
        TunnelProfileTransport transport = new(TimeSpan.FromMilliseconds(1500), TimeSpan.FromMinutes(2),
            TimeSpan.FromSeconds(30), 64, TimeSpan.FromSeconds(10));
        TunnelProfile profile = new(TunnelProfile.DirectHttps, Relay + ":8443/base", "lab-pc", Secret, Pin,
            Ca.ExportCertificatePem(), "https://public.example.test", Token, 6042, transport);

        string json = profile.ToJson();
        Assert.Contains(Pin, json, StringComparison.Ordinal);
        JsonObject document = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("vestigo-tunnel-profile", (string?)document["schema"]);
        Assert.Equal(1, (int?)document["version"]);

        foreach (TunnelProfile parsed in new[] { TunnelProfile.Parse(json), TunnelProfile.Parse(profile.ToUtf8Json()) })
        {
            Assert.Equal(json, parsed.ToJson());
            Assert.Equal(transport, parsed.Transport);
            Assert.Equal(Ca.RawData, parsed.DecodeRelayCaDer());
            Assert.Equal(Token, parsed.ApiToken);
            Assert.Equal(6042, parsed.ListenPort);
        }
    }

    [Fact]
    public void MinimalProfileOmitsOptionalFieldsAndAcceptsBom()
    {
        TunnelProfile profile = new(TunnelProfile.EndToEndTls, Relay, "lab-pc", Secret);
        Assert.Equal(["schema", "version", "mode", "relayUrl", "nodeId", "agentSecret"],
            JsonNode.Parse(profile.ToJson())!.AsObject().Select(entry => entry.Key));
        Assert.Null(profile.DecodeRelayCaDer());
        Assert.Null(profile.Transport);
        byte[] withBom = [0xEF, 0xBB, 0xBF, .. profile.ToUtf8Json()];
        Assert.Equal("lab-pc", TunnelProfile.Parse(withBom).NodeId);
    }

    [Fact]
    public void SecretsStayOutOfDiagnostics()
    {
        TunnelProfile profile = new(TunnelProfile.EndToEndTls, Relay, "lab-pc", Secret, apiToken: Token);
        Assert.DoesNotContain(Secret, profile.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, profile.ToString(), StringComparison.Ordinal);
        foreach (string json in new[]
        {
            With("agentSecret", Secret + "!"), With("apiToken", Token + " x"), With(Secret, "x"),
            With("listenPort", Secret), "{\"agentSecret\":\"" + Secret
        })
        {
            string message = Assert.Throws<FormatException>(() => TunnelProfile.Parse(json)).Message;
            Assert.DoesNotContain(Secret, message, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FromPairingCodeMapsModesAndKeepsPin()
    {
        TunnelProfile blind = TunnelProfile.FromPairingCode(new(Relay, "lab-pc", Secret, "e2ee", Pin), apiToken: Token);
        Assert.Equal(TunnelProfile.EndToEndTls, blind.Mode);
        Assert.Equal(Pin, blind.RelaySpkiPin);
        Assert.Equal(Secret, blind.AgentSecret);
        Assert.Equal(Token, blind.ApiToken);
        TunnelProfile direct = TunnelProfile.FromPairingCode(new(Relay, "lab-pc", Secret, "direct"),
            publicOrigin: "https://public.example.test", listenPort: 7000);
        Assert.Equal(TunnelProfile.DirectHttps, direct.Mode);
        Assert.Equal("https://public.example.test", direct.PublicOrigin);
        Assert.Throws<FormatException>(() => TunnelProfile.FromPairingCode(new(Relay, "lab-pc", Secret, "other")));
    }

    [Fact]
    public void GeneratedTokenIsValid()
    {
        string token = TunnelProfile.GenerateApiToken();
        Assert.Equal(43, token.Length);
        Assert.NotEqual(token, TunnelProfile.GenerateApiToken());
        Assert.Equal(token, new TunnelProfile(TunnelProfile.EndToEndTls, Relay, "lab-pc", Secret, apiToken: token).ApiToken);
    }

    [Fact]
    public void CertificateInputAcceptsOnlyOnePublicCertificate()
    {
        string pem = TunnelProfile.CertificateToPem(Ca.RawData);
        Assert.Equal(pem, TunnelProfile.CertificateToPem(Encoding.ASCII.GetBytes(pem.Replace("\n", "\r\n"))));
        Assert.Equal(Ca.RawData, TunnelProfile.Parse(With("relayCaCertPem", pem)).DecodeRelayCaDer());

        using ECDsa key = ECDsa.Create();
        string privateKey = key.ExportPkcs8PrivateKeyPem();
        string notACertificate = PemEncoding.WriteString("CERTIFICATE", [0x30, 0x03, 0x30, 0x01, 0x00]);
        foreach (string bad in new[] { "", "text", pem + pem, pem + privateKey, privateKey, notACertificate,
                     Convert.ToBase64String(Ca.RawData) })
        {
            Assert.Throws<FormatException>(() => TunnelProfile.Parse(With("relayCaCertPem", bad)));
            Assert.Throws<FormatException>(() => TunnelProfile.CertificateToPem(Encoding.ASCII.GetBytes(bad)));
        }
        Assert.Throws<FormatException>(() => TunnelProfile.CertificateToPem(Ca.Export(X509ContentType.Pkcs12)));
    }

    [Theory]
    [InlineData("schema", "other")]
    [InlineData("mode", "e2ee")]
    [InlineData("mode", "Off")]
    [InlineData("relayUrl", "http://relay.example.test")]
    [InlineData("relayUrl", "https://user@relay.example.test")]
    [InlineData("relayUrl", "https://relay.example.test/?a=1")]
    [InlineData("relayUrl", "https://relay.example.test/#a")]
    [InlineData("relayUrl", "https://relay.example.test:70000")]
    [InlineData("relayUrl", "https://relay .example.test")]
    [InlineData("nodeId", "Lab")]
    [InlineData("nodeId", "ab")]
    [InlineData("nodeId", "lab-")]
    [InlineData("agentSecret", "short")]
    [InlineData("relaySpkiPin", "sha256:abc")]
    [InlineData("publicOrigin", "https://public.example.test")]
    [InlineData("apiToken", "short")]
    [InlineData("apiToken", "has a space in the token")]
    [InlineData("listenPort", "5098")]
    [InlineData("unknown", "x")]
    [InlineData("Mode", "EndToEndTls")]
    public void InvalidTextIsRejected(string key, string value) =>
        Assert.Throws<FormatException>(() => TunnelProfile.Parse(With(key, value)));

    [Fact]
    public void InvalidDocumentsAreRejected()
    {
        string valid = With(null, null);
        string[] documents =
        [
            "", "[]", "{}", valid + "{}", valid.Replace("{", "{\"version\":1,"), valid.Replace("}", ",}"),
            With("version", 2), With("listenPort", 0), With("listenPort", 65536),
            With("listenPort", 5098).Replace("5098", "5098.5"), With("listenPort", 5098).Replace("5098", "5e3"),
            With("relaySpkiPin", null), With("apiToken", new string('a', 201)),
            With("relayUrl", Relay + "/" + new string('a', 2048)),
            valid.Replace(Secret, "\\uD800"),
            With("transport", new JsonObject { ["other"] = 1 }),
            With("transport", new JsonObject { ["connectTimeout"] = "15" }),
            With("transport", new JsonObject { ["connectTimeout"] = "00:00:00" }),
            With("transport", new JsonObject { ["connectTimeout"] = "00:10:01" }),
            With("transport", new JsonObject { ["heartbeatInterval"] = "00:05:01" }),
            With("transport", new JsonObject { ["maxConcurrentStreams"] = 257 }),
            With("transport", new JsonObject { ["reconnectMaxDelay"] = "01:00:01" }),
            With("transport", new JsonObject { ["reconnectMaxDelay"] = "00:00:01" }),
            With("transport", new JsonObject { ["reconnectMinDelay"] = "00:02:00" })
        ];
        foreach (string document in documents)
            Assert.Throws<FormatException>(() => TunnelProfile.Parse(document));
        Assert.Throws<FormatException>(() => TunnelProfile.Parse(new byte[TunnelProfile.MaxBytes + 1]));
        Assert.Throws<FormatException>(() => TunnelProfile.Parse([0x7B, 0xFF, 0x7D]));
        Assert.Throws<FormatException>(() => new TunnelProfile(TunnelProfile.DirectHttps, Relay, "lab-pc", Secret,
            publicOrigin: "https://public.example.test/path"));
    }

    [Fact]
    public void DefaultsAndAcceptedOriginsMatchTheHost()
    {
        TunnelOptions host = new();
        Assert.Equal(host.ReconnectMinDelay, TunnelProfileFields.DefaultReconnectMinDelay);
        Assert.Equal(host.ReconnectMaxDelay, TunnelProfileFields.DefaultReconnectMaxDelay);
        Assert.Equal(host.HeartbeatInterval, TunnelProfileFields.DefaultHeartbeatInterval);
        Assert.Equal(TunnelProfileFields.DefaultMaxConcurrentStreams, host.MaxConcurrentStreams);
        Assert.Equal(host.ConnectTimeout, TunnelProfileFields.DefaultConnectTimeout);
        foreach (string origin in new[] { Relay, Relay + "/", "HTTPS://Relay.Example.Test:8443", "https://10.0.0.1", "https://[::1]:443" })
        {
            Assert.True(TunnelProfileFields.IsPublicOrigin(origin), origin);
            Assert.True(TunnelPublicOrigin.TryNormalize(origin, out _), origin);
        }
    }

    private static string With(string? key, JsonNode? value)
    {
        JsonObject document = new()
        {
            ["schema"] = "vestigo-tunnel-profile", ["version"] = 1, ["mode"] = "EndToEndTls",
            ["relayUrl"] = Relay, ["nodeId"] = "lab-pc", ["agentSecret"] = Secret
        };
        if (key is not null) document[key] = value;
        return document.ToJsonString();
    }

    private static X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=Vestigo test CA", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
