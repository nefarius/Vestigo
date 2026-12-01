using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Vestigo.Connect.Tests;

public class ConnectOptionsTests
{
    [Fact]
    public void ParseReadsUrlPinsTokenAndProxy()
    {
        ConnectOptions options = ConnectOptions.Parse(
            [
                "--url", "https://lab:5098/mcp",
                "--pin", "sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                "--pin", "sha256:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
                "--local-proxy", "--session-id", "s1"
            ],
            new Dictionary<string, string?> { ["VESTIGO_TOKEN"] = "tok" });
        Assert.Equal("https://lab:5098/mcp", options.Url.ToString());
        Assert.Equal(
            ["sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", "sha256:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB="],
            options.Pins);
        Assert.Equal("tok", options.Token);
        Assert.Equal("s1", options.SessionId);
        Assert.True(options.LocalProxy);
    }

    [Fact]
    public void ParseRejectsMissingUrl() =>
        Assert.Throws<ConnectUsageException>(() => ConnectOptions.Parse([], new Dictionary<string, string?>()));

    [Fact]
    public void ParseRejectsHttpWithPinTokenOrCa()
    {
        ConnectUsageException pin = Assert.Throws<ConnectUsageException>(() =>
            ConnectOptions.Parse(
                ["--url", "http://127.0.0.1:5098/mcp", "--pin", "sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="],
                new Dictionary<string, string?>()));
        Assert.Contains("https://", pin.Message, StringComparison.Ordinal);

        ConnectUsageException token = Assert.Throws<ConnectUsageException>(() =>
            ConnectOptions.Parse(
                ["--url", "http://127.0.0.1:5098/mcp", "--token", "secret-token"],
                new Dictionary<string, string?>()));
        Assert.Contains("bearer", token.Message, StringComparison.OrdinalIgnoreCase);

        string ca = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "vestigo-ca.pem"));
        ConnectUsageException cert = Assert.Throws<ConnectUsageException>(() =>
            ConnectOptions.Parse(
                ["--url", "http://127.0.0.1:5098/mcp", "--ca-cert", ca],
                new Dictionary<string, string?>()));
        Assert.Contains("ca-cert", cert.Message, StringComparison.Ordinal);

        ConnectUsageException proxy = Assert.Throws<ConnectUsageException>(() =>
            ConnectOptions.Parse(
                ["--url", "http://127.0.0.1:5098/mcp", "--local-proxy"],
                new Dictionary<string, string?>()));
        Assert.Contains("--local-proxy", proxy.Message, StringComparison.Ordinal);

        ConnectUsageException proxyPort = Assert.Throws<ConnectUsageException>(() =>
            ConnectOptions.Parse(
                ["--url", "http://127.0.0.1:5098/mcp", "--local-proxy-port", "5099"],
                new Dictionary<string, string?>()));
        Assert.Contains("https://", proxyPort.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseAllowsCredentialFreeHttp()
    {
        ConnectOptions options = ConnectOptions.Parse(
            ["--url", "http://127.0.0.1:5098/mcp"],
            new Dictionary<string, string?>());
        Assert.Equal("http", options.Url.Scheme);
        Assert.Empty(options.Pins);
        Assert.Null(options.Token);
    }
}

public class TlsPinningTests
{
    [Fact]
    public void CreateHandlerDisablesAutomaticRedirects()
    {
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        using HttpMessageHandler handler = TlsPinning.CreateHandler(options, new PinProbe());
        Assert.False(((SocketsHttpHandler)handler).AllowAutoRedirect);
    }

    [Fact]
    public void PinsMatchAndMismatch()
    {
        using X509Certificate2 certificate = CreateCert();
        string pin = TlsPinning.SpkiSha256(certificate);
        ConnectOptions match = Options(pin);
        PinProbe probe = new();
        Assert.True(TlsPinning.Validate(match, probe, null, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Null(probe.Error);

        ConnectOptions miss = Options("sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
        Assert.False(TlsPinning.Validate(miss, probe, null, certificate, null, SslPolicyErrors.None));
        Assert.Contains(pin, probe.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiPinRotationAcceptsEither()
    {
        using X509Certificate2 certificate = CreateCert();
        string pin = TlsPinning.SpkiSha256(certificate);
        ConnectOptions options = Options("sha256:oldpinoldpinoldpinoldpinoldpinoldpinold=", pin);
        PinProbe probe = new();
        Assert.True(TlsPinning.Validate(options, probe, null, certificate, null, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void CustomCaRejectsNameMismatchAndExpiredLeaves()
    {
        using ECDsa caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest caRequest = new("CN=connect-test-ca", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        using X509Certificate2 ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(30));
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        PinProbe probe = new();

        using X509Certificate2 mismatch = Issue(ca, caKey, "CN=other.example.test", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(20));
        Assert.False(TlsPinning.Validate(options, probe, ca, mismatch, null, SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.Contains("name", probe.Error, StringComparison.OrdinalIgnoreCase);

        using X509Certificate2 valid = Issue(ca, caKey, "CN=lab", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(20));
        Assert.True(TlsPinning.Validate(options, probe, ca, valid, null, SslPolicyErrors.RemoteCertificateChainErrors));

        using X509Certificate2 expired = Issue(ca, caKey, "CN=lab", DateTimeOffset.UtcNow.AddDays(-40), DateTimeOffset.UtcNow.AddDays(-10));
        Assert.False(TlsPinning.Validate(options, probe, ca, expired, null, SslPolicyErrors.RemoteCertificateChainErrors));

        using X509Certificate2 clientOnly = Issue(ca, caKey, "CN=lab", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(20), ekuOid: "1.3.6.1.5.5.7.3.2");
        Assert.False(TlsPinning.Validate(options, probe, ca, clientOnly, null, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void CustomCaTrustsLeafThroughPresentedIntermediate()
    {
        using ECDsa rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest rootRequest = new("CN=connect-test-root", rootKey, HashAlgorithmName.SHA256);
        rootRequest.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(30));

        using ECDsa intermediateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest intermediateRequest = new("CN=connect-test-int", intermediateKey, HashAlgorithmName.SHA256);
        intermediateRequest.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        byte[] serial = RandomNumberGenerator.GetBytes(8);
        serial[0] &= 0x7F;
        using X509Certificate2 intermediateIssued = intermediateRequest.Create(
            root.SubjectName,
            X509SignatureGenerator.CreateForECDsa(rootKey),
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(20),
            serial);
        using X509Certificate2 intermediate = X509CertificateLoader.LoadCertificate(intermediateIssued.Export(X509ContentType.Cert));

        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        PinProbe probe = new();
        using X509Certificate2 leaf = Issue(
            intermediate,
            intermediateKey,
            "CN=lab",
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(20));

        using X509Chain presented = new();
        presented.ChainPolicy.ExtraStore.Add(intermediate);
        Assert.True(TlsPinning.Validate(options, probe, root, leaf, presented, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(TlsPinning.Validate(options, probe, root, leaf, chain: null, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    private static ConnectOptions Options(params string[] pins) =>
        new()
        {
            Url = new Uri("https://lab:5098/mcp"),
            Pins = pins
        };

    internal static X509Certificate2 CreateCert()
    {
        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=connect-test", ecdsa, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), password: null);
    }

    private static X509Certificate2 Issue(
        X509Certificate2 issuer,
        ECDsa issuerKey,
        string subject,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        string? ekuOid = "1.3.6.1.5.5.7.3.1")
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256);
        if (ekuOid is not null)
        {
            OidCollection usages = new();
            usages.Add(new Oid(ekuOid));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, critical: true));
        }

        byte[] serial = RandomNumberGenerator.GetBytes(8);
        serial[0] &= 0x7F;
        using X509Certificate2 issued = request.Create(
            issuer.SubjectName,
            X509SignatureGenerator.CreateForECDsa(issuerKey),
            notBefore,
            notAfter,
            serial);
        return X509CertificateLoader.LoadCertificate(issued.Export(X509ContentType.Cert));
    }
}

public class UrlRewriterTests
{
    [Fact]
    public void RewritesExactOriginAllowedPathsInsideJsonAndCommands()
    {
        Uri remote = new("https://lab:5098/mcp");
        Uri local = new("http://127.0.0.1:1234/");
        string json = """
            {"result":{"url":"https://lab:5098/files/work/a.bin?ticket=1","curl":"curl.exe -o x https://lab:5098/files/work/a.bin?ticket=1","other":"https://lab:5098/config"}}
            """;
        string rewritten = UrlRewriter.RewriteJson(json, remote, local);
        Assert.Contains("http://127.0.0.1:1234/files/work/a.bin?ticket=1", rewritten, StringComparison.Ordinal);
        Assert.Contains("https://lab:5098/config", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("https://lab:5098/files", rewritten, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/files/a", false)]
    [InlineData("/desktop/shares/x", false)]
    [InlineData("/system/logon/consent/id", false)]
    [InlineData("/_content/MudBlazor/MudBlazor.min.css", false)]
    [InlineData("/_content/MudBlazor/MudBlazor.min.js", true)]
    [InlineData("/config", true)]
    [InlineData("/mcp", true)]
    [InlineData("/", true)]
    public void ProxyAllowList(string path, bool forbidden) =>
        Assert.Equal(forbidden, UrlRewriter.IsForbiddenProxyPath(path));

    [Fact]
    public void CanonicalTargetPathIsReCheckedAgainstAllowList()
    {
        UriBuilder forbidden = new("http://lab:5098/mcp") { Path = "/files/../config" };
        Assert.Equal("/config", forbidden.Uri.AbsolutePath);
        Assert.True(UrlRewriter.IsForbiddenProxyPath(forbidden.Uri.AbsolutePath));

        UriBuilder allowed = new("http://lab:5098/mcp") { Path = "/files/a" };
        Assert.Equal("/files/a", allowed.Uri.AbsolutePath);
        Assert.False(UrlRewriter.IsForbiddenProxyPath(allowed.Uri.AbsolutePath));
    }
}

public class McpStdioBridgeTests
{
    [Fact]
    public async Task ForwardsJsonAndSseAndRewritesUrls()
    {
        StubHandler handler = new(async (request, cancellation) =>
        {
            string body = await request.Content!.ReadAsStringAsync(cancellation);
            if (body.Contains("sse", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"url\":\"https://lab:5098/files/a\"}}\n\n")
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") }
                    }
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""", Encoding.UTF8, "application/json")
            };
        });
        using HttpClient client = new(handler);
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp"), Token = "tok" };
        McpStdioBridge bridge = new(client, options.Url, options, new PinProbe(), new Uri("http://127.0.0.1:9/"));
        using StringReader input = new("""
            {"jsonrpc":"2.0","id":1,"method":"ping"}
            {"jsonrpc":"2.0","id":2,"method":"sse"}

            """);
        using StringWriter output = new();
        await bridge.RunAsync(input, output, CancellationToken.None);
        string text = output.ToString();
        Assert.Contains("\"ok\":true", text, StringComparison.Ordinal);
        Assert.Contains("http://127.0.0.1:9/files/a", text, StringComparison.Ordinal);
        Assert.Equal("tok", handler.LastAuthorization);
    }

    [Fact]
    public async Task CompactsJsonAndEmitsSeparateSseEvents()
    {
        StubHandler handler = new(async (request, cancellation) =>
        {
            string body = await request.Content!.ReadAsStringAsync(cancellation);
            if (body.Contains("sse", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"a\":1}}\n\n" +
                        "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"b\":2}}\n\n")
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") }
                    }
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\n  \"jsonrpc\": \"2.0\",\n  \"id\": 1,\n  \"result\": { \"ok\": true }\n}\n",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        using HttpClient client = new(handler);
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        McpStdioBridge bridge = new(client, options.Url, options, new PinProbe(), rewriteOrigin: null);
        using StringReader input = new("""
            {"jsonrpc":"2.0","id":1,"method":"ping"}
            {"jsonrpc":"2.0","id":2,"method":"sse"}

            """);
        using StringWriter output = new();
        await bridge.RunAsync(input, output, CancellationToken.None);
        string[] lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.DoesNotContain('\n', lines[0]);
        Assert.Contains("\"ok\":true", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"a\":1", lines[1], StringComparison.Ordinal);
        Assert.Contains("\"b\":2", lines[2], StringComparison.Ordinal);
        Assert.DoesNotContain("}{", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SseRejectsOversizedLine()
    {
        string huge = "data: " + new string('a', McpStdioBridge.MaxSseLineChars) + "\n\n";
        StubHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(huge)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") }
            }
        }));
        using HttpClient client = new(handler);
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        using StringWriter output = new();
        await new McpStdioBridge(client, options.Url, options, new PinProbe(), null)
            .RunAsync(new StringReader("""{"jsonrpc":"2.0","id":3,"method":"sse"}""" + "\n"), output, CancellationToken.None);
        Assert.Contains("SSE line exceeds limit", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"id\":3", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SsePreservesMultilineEventsWithinLimits()
    {
        StubHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\ndata: \"result\":{\"ok\":true}}\n\n")
            {
                Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") }
            }
        }));
        using HttpClient client = new(handler);
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        using StringWriter output = new();
        await new McpStdioBridge(client, options.Url, options, new PinProbe(), null)
            .RunAsync(new StringReader("""{"jsonrpc":"2.0","id":1,"method":"sse"}""" + "\n"), output, CancellationToken.None);
        Assert.Contains("\"ok\":true", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"id\":1", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SseRejectsOversizedEvent()
    {
        StringBuilder sse = new();
        string chunk = "data: " + new string('a', McpStdioBridge.MaxSseLineChars - 16) + "\n";
        for (int i = 0; i < 5; i++)
        {
            sse.Append(chunk);
        }

        sse.Append('\n');
        StubHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse.ToString())
            {
                Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") }
            }
        }));
        using HttpClient client = new(handler);
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        using StringWriter output = new();
        await new McpStdioBridge(client, options.Url, options, new PinProbe(), null)
            .RunAsync(new StringReader("""{"jsonrpc":"2.0","id":4,"method":"sse"}""" + "\n"), output, CancellationToken.None);
        Assert.Contains("SSE event exceeds limit", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"id\":4", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SseSkipsLeadingBomAndAcceptsCrSeparators()
    {
        byte[] bomEvent = Encoding.UTF8.GetPreamble()
            .Concat(Encoding.UTF8.GetBytes("data: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"ok\":true}}\n\n"))
            .ToArray();
        using StringWriter bomOut = new();
        await RunSse(bomEvent, """{"jsonrpc":"2.0","id":1,"method":"sse"}""", bomOut);
        Assert.Contains("\"ok\":true", bomOut.ToString(), StringComparison.Ordinal);

        byte[] crEvent = Encoding.UTF8.GetBytes(
            "event: message\rdata: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"ok\":true}}\r\r");
        using StringWriter crOut = new();
        await RunSse(crEvent, """{"jsonrpc":"2.0","id":2,"method":"sse"}""", crOut);
        Assert.Contains("\"ok\":true", crOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"id\":2", crOut.ToString(), StringComparison.Ordinal);
    }

    private static async Task RunSse(byte[] body, string request, StringWriter output)
    {
        StubHandler handler = new((_, _) =>
        {
            ByteArrayContent content = new(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using HttpClient client = new(handler);
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        await new McpStdioBridge(client, options.Url, options, new PinProbe(), null)
            .RunAsync(new StringReader(request + "\n"), output, CancellationToken.None);
    }

    [Fact]
    public async Task HttpErrorForwardsJsonRpcAndOtherwiseWritesStatus()
    {
        StubHandler json = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"error":{"code":-32000,"message":"nope"}}""", Encoding.UTF8, "application/json")
        }));
        using HttpClient jsonClient = new(json);
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        using StringWriter jsonOut = new();
        await new McpStdioBridge(jsonClient, options.Url, options, new PinProbe(), null)
            .RunAsync(new StringReader("""{"jsonrpc":"2.0","id":1,"method":"ping"}""" + "\n"), jsonOut, CancellationToken.None);
        Assert.Contains("\"nope\"", jsonOut.ToString(), StringComparison.Ordinal);

        StubHandler html = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            ReasonPhrase = "Bad Gateway",
            Content = new StringContent("<html>fail</html>", Encoding.UTF8, "text/html")
        }));
        using HttpClient htmlClient = new(html);
        using StringWriter htmlOut = new();
        await new McpStdioBridge(htmlClient, options.Url, options, new PinProbe(), null)
            .RunAsync(new StringReader("""{"jsonrpc":"2.0","id":7,"method":"ping"}""" + "\n"), htmlOut, CancellationToken.None);
        Assert.Contains("Upstream HTTP 502", htmlOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"id\":7", htmlOut.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("<html>", htmlOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotificationsWith202DoNotWriteStdout()
    {
        StubHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)));
        using HttpClient client = new(handler);
        ConnectOptions options = new() { Url = new Uri("https://lab:5098/mcp") };
        McpStdioBridge bridge = new(client, options.Url, options, new PinProbe(), rewriteOrigin: null);
        using StringReader input = new("""{"jsonrpc":"2.0","method":"notify"}""" + "\n");
        using StringWriter output = new();
        await bridge.RunAsync(input, output, CancellationToken.None);
        Assert.Equal("", output.ToString());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public string? LastAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorization = request.Headers.Authorization?.Parameter;
            return send(request, cancellationToken);
        }
    }
}

[Collection("ConnectProxy")]
public class LocalProxyTests
{
    [Fact]
    public async Task StartAsyncRejectsHttpUpstream()
    {
        ConnectOptions http = new()
        {
            Url = new Uri("http://127.0.0.1:5098/mcp"),
            LocalProxy = true
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalProxy.StartAsync(http, new HttpClientHandler(), CancellationToken.None));
    }

    [Fact]
    public async Task AllowListForbidsConfigAndDoesNotInjectTheToken()
    {
        using X509Certificate2 certificate = TlsPinningTests.CreateCert();
        string pin = TlsPinning.SpkiSha256(certificate);
        int backendPort = ReservePort();
        WebApplicationBuilder backendBuilder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        backendBuilder.Services.AddRouting();
        backendBuilder.WebHost.UseKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, backendPort, listen => listen.UseHttps(certificate)));
        WebApplication backend = backendBuilder.Build();
        string? authorization = "unset";
        backend.MapGet("/files/a", async context =>
        {
            authorization = context.Request.Headers.Authorization.ToString();
            await context.Response.WriteAsync("file-bytes");
        });
        backend.MapPut("/files/a", async context =>
        {
            authorization = context.Request.Headers.Authorization.ToString();
            using StreamReader reader = new(context.Request.Body);
            string body = await reader.ReadToEndAsync();
            await context.Response.WriteAsync("got:" + body);
        });
        await backend.StartAsync();
        try
        {
            ConnectOptions options = new()
            {
                Url = new Uri($"https://127.0.0.1:{backendPort}/mcp"),
                Pins = [pin],
                Token = "must-not-appear",
                LocalProxy = true,
                LocalProxyPort = 0
            };
            using HttpMessageHandler upstreamHandler = TlsPinning.CreateHandler(options, new PinProbe());
            await using LocalProxy proxy = await LocalProxy.StartAsync(options, upstreamHandler, CancellationToken.None);
            using HttpClient client = new();
            using HttpResponseMessage file = await client.GetAsync(new Uri(proxy.Origin, "/files/a"));
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal("file-bytes", await file.Content.ReadAsStringAsync());
            Assert.Equal("", authorization);

            using HttpResponseMessage upload = await client.PutAsync(new Uri(proxy.Origin, "/files/a"), new StringContent("chunk"));
            Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
            Assert.Equal("got:chunk", await upload.Content.ReadAsStringAsync());
            Assert.Equal("", authorization);

            using HttpResponseMessage config = await client.GetAsync(new Uri(proxy.Origin, "/config"));
            Assert.Equal(HttpStatusCode.Forbidden, config.StatusCode);
            using HttpResponseMessage mcp = await client.GetAsync(new Uri(proxy.Origin, "/mcp"));
            Assert.Equal(HttpStatusCode.Forbidden, mcp.StatusCode);
        }
        finally
        {
            await backend.StopAsync();
            await backend.DisposeAsync();
        }
    }

    [Fact]
    public async Task PinnedHttpsBackendRejectsTheWrongPin()
    {
        using X509Certificate2 certificate = TlsPinningTests.CreateCert();
        string pin = TlsPinning.SpkiSha256(certificate);
        int port = ReservePort();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.ListenLocalhost(port, listen => listen.UseHttps(certificate)));
        WebApplication app = builder.Build();
        app.MapPost("/mcp", () => Results.Json(new { jsonrpc = "2.0", id = 1, result = new { ok = true } }));
        await app.StartAsync();
        try
        {
            ConnectOptions wrong = new()
            {
                Url = new Uri($"https://127.0.0.1:{port}/mcp"),
                Pins = ["sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="]
            };
            PinProbe probe = new();
            using HttpClient client = new(TlsPinning.CreateHandler(wrong, probe));
            await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(wrong.Url, new StringContent("{}", Encoding.UTF8, "application/json")));
            Assert.Contains("TLS pin mismatch", probe.Error, StringComparison.Ordinal);
            Assert.Equal(pin, probe.ObservedPin);

            ConnectOptions right = new() { Url = wrong.Url, Pins = [pin] };
            PinProbe ok = new();
            using HttpClient pinned = new(TlsPinning.CreateHandler(right, ok));
            using HttpResponseMessage response = await pinned.PostAsync(right.Url, new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.True(response.IsSuccessStatusCode);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private static int ReservePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

[CollectionDefinition("ConnectProxy", DisableParallelization = true)]
public sealed class ConnectProxyCollection;
