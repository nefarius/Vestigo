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
}

public class TlsPinningTests
{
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
    public async Task AllowListForbidsConfigAndDoesNotInjectTheToken()
    {
        int backendPort = ReservePort();
        WebApplicationBuilder backendBuilder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        backendBuilder.Services.AddRouting();
        backendBuilder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, backendPort));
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
                Url = new Uri($"http://127.0.0.1:{backendPort}/mcp"),
                Token = "must-not-appear",
                LocalProxy = true,
                LocalProxyPort = 0
            };
            await using LocalProxy proxy = await LocalProxy.StartAsync(options, new HttpClientHandler(), CancellationToken.None);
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
