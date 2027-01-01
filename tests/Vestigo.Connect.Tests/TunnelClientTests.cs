using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

using Vestigo.Tunnel;

namespace Vestigo.Connect.Tests;

public class TunnelClientTests
{
    private const string WrongPin = "sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private const string HostToken = "test-host-token";
    private const string RelayToken = "test-relay-token";

    [Fact]
    public void ReadsRelaySettingsAndKeepsCredentialsSeparate()
    {
        ConnectOptions options = ConnectOptions.Parse(["--listen", "[::1]:0"],
            new Dictionary<string, string?>
            {
                ["VESTIGO_URL"] = "https://vestigo.invalid:5098/mcp",
                ["VESTIGO_TLS_PIN"] = WrongPin,
                ["VESTIGO_TOKEN"] = HostToken,
                ["VESTIGO_RELAY_URL"] = "https://relay.invalid:4443/",
                ["VESTIGO_RELAY_NODE"] = "node-01",
                ["VESTIGO_RELAY_TOKEN"] = RelayToken,
                ["VESTIGO_RELAY_TLS_PIN"] = WrongPin
            });

        Assert.Equal("wss://relay.invalid:4443/tunnel/client/node-01", options.Relay!.SocketUri.AbsoluteUri);
        Assert.Equal(RelayToken, options.Relay.Token);
        Assert.Equal(HostToken, options.Token);
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 0), options.Listen);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RejectsRelativeHostCaPaths(bool useEnvironment, bool useRelay)
    {
        string hostCa = Path.Combine("certs", "vestigo-test-host-ca.pem");
        Dictionary<string, string?> env = new() { ["VESTIGO_URL"] = "https://vestigo.invalid/mcp" };
        if (useRelay)
        {
            env["VESTIGO_RELAY_URL"] = "https://relay.invalid";
            env["VESTIGO_RELAY_NODE"] = "node-01";
            env["VESTIGO_RELAY_TOKEN"] = RelayToken;
            env["VESTIGO_TOKEN"] = HostToken;
        }

        if (useEnvironment)
        {
            env["VESTIGO_CA_CERT"] = hostCa;
        }

        var error = Assert.Throws<ConnectUsageException>(() =>
            ConnectOptions.Parse(useEnvironment ? [] : ["--ca-cert", hostCa], env));
        Assert.Contains("--ca-cert must be an absolute path", error.Message);
    }

    [Theory]
    [InlineData("VESTIGO_TLS_PIN", null)]
    [InlineData("VESTIGO_TOKEN", null)]
    [InlineData("VESTIGO_TOKEN", RelayToken)]
    [InlineData("VESTIGO_TOKEN", "test-token\nheader-injection")]
    [InlineData("VESTIGO_RELAY_TOKEN", null)]
    [InlineData("VESTIGO_RELAY_TOKEN_FILE", "/test/both-sources")]
    [InlineData("VESTIGO_RELAY_URL", "http://relay.invalid")]
    [InlineData("VESTIGO_RELAY_URL", "https://credentials@relay.invalid")]
    [InlineData("VESTIGO_RELAY_URL", "https://relay.invalid/path")]
    [InlineData("VESTIGO_RELAY_NODE", "node-01/extra")]
    [InlineData("VESTIGO_RELAY_TLS_PIN", "sha256:not-a-pin")]
    [InlineData("VESTIGO_URL", "https://vestigo.invalid/config")]
    public void InvalidRelaySettingsFailWithoutLeakingCredentials(string setting, string? value)
    {
        Dictionary<string, string?> env = new()
        {
            ["VESTIGO_URL"] = "https://vestigo.invalid/mcp",
            ["VESTIGO_TLS_PIN"] = WrongPin,
            ["VESTIGO_TOKEN"] = HostToken,
            ["VESTIGO_RELAY_URL"] = "https://relay.invalid",
            ["VESTIGO_RELAY_NODE"] = "node-01",
            ["VESTIGO_RELAY_TOKEN"] = RelayToken
        };
        env[setting] = value;
        ConnectUsageException error = Assert.Throws<ConnectUsageException>(() => ConnectOptions.Parse([], env));
        Assert.DoesNotContain(HostToken, error.Message);
        Assert.DoesNotContain(RelayToken, error.Message);
    }

    [Theory]
    [InlineData("0.0.0.0:5098")]
    [InlineData("[::]:5098")]
    [InlineData("localhost:5098")]
    [InlineData("127.0.0.1:65536")]
    [InlineData("127.0.0.1")]
    public void ListenerRejectsNonLoopbackOrInvalidEndpoints(string value) =>
        Assert.Throws<ConnectUsageException>(() => ConnectOptions.Parse(
            ["--listen", value, "--url", "https://vestigo.invalid/mcp", "--token", HostToken],
            new Dictionary<string, string?>()));

    [Fact]
    public void RejectsCombinedRelayPinAndCa()
    {
        var error = Assert.Throws<ConnectUsageException>(() => ConnectOptions.Parse([
            "--url", "https://vestigo.invalid/mcp", "--token", HostToken, "--pin", WrongPin,
            "--relay", "https://relay.invalid", "--node", "node-01", "--relay-token", RelayToken,
            "--relay-pin", WrongPin, "--relay-ca-cert", Path.Combine(Path.GetTempPath(), "relay-ca.pem")
        ], new Dictionary<string, string?>()));
        Assert.Contains("not both", error.Message);
    }

    [Fact]
    public void ReadsRelayTokenFileAndKeepsCaSettingsSeparate()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, RelayToken + "\r\n");
            string hostCa = Path.Combine(Path.GetTempPath(), "vestigo-test-host-ca.pem");
            string relayCa = Path.Combine(Path.GetTempPath(), "vestigo-test-relay-ca.pem");
            ConnectOptions options = ConnectOptions.Parse([
                "--url", "https://vestigo.invalid/mcp", "--token", HostToken, "--ca-cert", hostCa,
                "--relay", "https://relay.invalid", "--node", "node-01", "--relay-token-file", file,
                "--relay-ca-cert", relayCa
            ], new Dictionary<string, string?>());
            Assert.Equal(RelayToken, options.Relay!.Token);
            Assert.Equal(relayCa, options.Relay.CaCertPath);
            Assert.Equal(hostCa, options.CaCertPath);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("", null, null, "/mcp", HttpStatusCode.Unauthorized)]
    [InlineData("wrong", null, null, "/mcp", HttpStatusCode.Unauthorized)]
    [InlineData(HostToken, "http://attacker.invalid", null, "/mcp", HttpStatusCode.Forbidden)]
    [InlineData(HostToken, "null", null, "/mcp", HttpStatusCode.Forbidden)]
    [InlineData(HostToken, null, "attacker.invalid", "/mcp", HttpStatusCode.Forbidden)]
    [InlineData(HostToken, null, null, "/config", HttpStatusCode.Forbidden)]
    [InlineData(HostToken, null, null, "/_framework/app.js", HttpStatusCode.Forbidden)]
    [InlineData(HostToken, null, null, "/_blazor", HttpStatusCode.Forbidden)]
    [InlineData(HostToken, null, null, "/_content/MudBlazor/MudBlazor.min.js", HttpStatusCode.Forbidden)]
    [InlineData(HostToken, null, null, "/files/%252e%252e/config", HttpStatusCode.Forbidden)]
    [InlineData(HostToken, null, null, "/mcp/extra", HttpStatusCode.Forbidden)]
    public async Task DeniedLocalRequestsNeverReachTheTunnel(
        string token, string? origin, string? host, string path, HttpStatusCode status)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using RecordingHandler upstream = new(_ => throw new InvalidOperationException("Request was unexpectedly forwarded."));
        await using LocalProxy proxy = await LocalProxy.StartAsync(ListenerOptions(), upstream, cancellation);
        using HttpClient client = new();
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(proxy.Origin, path));
        request.Headers.Host = host;
        if (token.Length != 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        using HttpResponseMessage response = await client.SendAsync(request, cancellation);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(0, upstream.Calls);
    }

    [Fact]
    public async Task ListenerForwardsMcpMethodsAndRewritesJsonAndSseWithoutAuthorizingBrowserRoutes()
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        ConnectOptions options = ListenerOptions();
        string links = """
            {"url":"https://vestigo.invalid/files/a?ticket=1","consent":"https://vestigo.invalid/system/logon/consent/id?ticket=2","share":"https://vestigo.invalid/desktop/shares/id?ticket=3","config":"https://vestigo.invalid/config"}
            """;
        using RecordingHandler upstream = new(request =>
        {
            if (request.RequestUri!.AbsolutePath != "/mcp")
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal("antiforgery=test", Assert.Single(request.Headers.GetValues("Cookie")));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ticket-route") };
            }

            Assert.Equal(HostToken, request.Headers.Authorization?.Parameter);
            Assert.Equal("mcp-session", Assert.Single(request.Headers.GetValues("Mcp-Session-Id")));
            Assert.False(request.Headers.Contains("Origin"));
            Assert.False(request.Headers.Contains("X-Forwarded-Host"));
            HttpResponseMessage response = new(request.Method == HttpMethod.Delete ? HttpStatusCode.NoContent : HttpStatusCode.OK)
            {
                Content = request.Method == HttpMethod.Get
                    ? new StringContent($": keepalive\r\n\r\nid: 42\r\nevent: message\r\ndata: {links}\r\n\r\n", Encoding.UTF8, "text/event-stream")
                    : request.Method == HttpMethod.Post ? new StringContent(links, Encoding.UTF8, "application/json") : null
            };
            if (request.Method == HttpMethod.Get)
                response.Content!.Headers.ContentEncoding.Add("identity");
            return response;
        });
        await using LocalProxy proxy = await LocalProxy.StartAsync(options, upstream, cancellation);
        using HttpClient client = new();
        foreach (HttpMethod method in new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Delete })
        {
            using HttpRequestMessage request = new(method, new Uri(proxy.Origin, "/mcp"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);
            request.Headers.Add("Mcp-Session-Id", "mcp-session");
            request.Headers.Add("X-Forwarded-Host", "attacker.invalid");
            request.Headers.Add("Origin", proxy.Origin.GetLeftPart(UriPartial.Authority));
            if (method == HttpMethod.Post)
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using HttpResponseMessage response = await client.SendAsync(request, cancellation);
            Assert.Equal(method == HttpMethod.Delete ? HttpStatusCode.NoContent : HttpStatusCode.OK, response.StatusCode);
            if (method == HttpMethod.Delete)
            {
                continue;
            }

            string body = await response.Content.ReadAsStringAsync(cancellation);
            Assert.Contains(new Uri(proxy.Origin, "/files/a?ticket=1").AbsoluteUri, body);
            Assert.Contains(new Uri(proxy.Origin, "/system/logon/consent/id?ticket=2").AbsoluteUri, body);
            Assert.Contains(new Uri(proxy.Origin, "/desktop/shares/id?ticket=3").AbsoluteUri, body);
            Assert.Contains("https://vestigo.invalid/config", body);
            if (method == HttpMethod.Get)
            {
                Assert.Contains(": keepalive\n\nid: 42\nevent: message\ndata: ", body);
            }
        }

        using HttpRequestMessage browser = new(HttpMethod.Post, new Uri(proxy.Origin, "/system/logon/consent/id?ticket=2"));
        browser.Headers.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);
        browser.Headers.Add("Cookie", "antiforgery=test");
        browser.Content = new StringContent("ticket=test");
        using HttpResponseMessage browserResponse = await client.SendAsync(browser, cancellation);
        Assert.Equal("ticket-route", await browserResponse.Content.ReadAsStringAsync(cancellation));
        Assert.Equal(4, upstream.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoopbackProxyRejectsOversizedFileLengthBeforeForwarding(bool useRelay)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        ConnectOptions options = useRelay
            ? ConnectOptions.Parse([
                "--url", "https://vestigo.invalid/mcp", "--token", HostToken, "--pin", WrongPin,
                "--relay", "https://relay.invalid", "--node", "node-01", "--relay-token", RelayToken, "--local-proxy"
            ], new Dictionary<string, string?>())
            : ListenerOptions();
        using RecordingHandler upstream = new(_ => throw new InvalidOperationException("Request was unexpectedly forwarded."));
        await using LocalProxy proxy = await LocalProxy.StartAsync(options, upstream, cancellation);
        using TcpClient local = new();
        await local.ConnectAsync(IPAddress.Loopback, proxy.Origin.Port, cancellation);
        await using NetworkStream wire = local.GetStream();
        await wire.WriteAsync(Encoding.ASCII.GetBytes(
            $"PUT /files/test?ticket=test HTTP/1.1\r\nHost: {proxy.Origin.Authority}\r\n" +
            $"Content-Length: {LocalProxy.MaxRequestBodyBytes + 1}\r\nExpect: 100-continue\r\n\r\n"), cancellation);
        using StreamReader reader = new(wire, Encoding.ASCII);
        Assert.StartsWith("HTTP/1.1 413 ", await reader.ReadLineAsync(cancellation));
        Assert.Equal(0, upstream.Calls);
        Assert.Equal(4L * 1024 * 1024 * 1024, LocalProxy.MaxRequestBodyBytes);
    }

    [Theory]
    [InlineData(64, false, HttpStatusCode.OK)]
    [InlineData(32, true, HttpStatusCode.OK)]
    [InlineData(65, true, HttpStatusCode.RequestEntityTooLarge)]
    public async Task FileUploadStreamsUpToTheLimit(int length, bool chunked, HttpStatusCode expected)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using UploadHandler upstream = new();
        await using LocalProxy proxy = await LocalProxy.StartAsync(ListenerOptions(), upstream, cancellation, maxRequestBodyBytes: 64);
        using HttpClient client = new();
        using HttpRequestMessage request = new(HttpMethod.Put, new Uri(proxy.Origin, "/files/test?ticket=test"))
        {
            Content = new ByteArrayContent(new byte[length])
        };
        request.Headers.TransferEncodingChunked = chunked;
        using HttpResponseMessage response = await client.SendAsync(request, cancellation);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? length : 0, upstream.CompletedBytes);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("host-pin")]
    [InlineData("relay-pin")]
    [InlineData("relay-system-trust")]
    [InlineData("relay-ca-load")]
    [InlineData("relay-token")]
    [InlineData("relay-redirect")]
    public async Task RelayCarriesInnerTlsAndEnforcesBothTrustBoundaries(string variant)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using X509Certificate2 hostCert = TlsPinningTests.CreateCert();
        using X509Certificate2 relayCert = TlsPinningTests.CreateCert();
        await using WebApplication backend = HttpsApp(hostCert);
        int hostRequests = 0;
        backend.Run(async context =>
        {
            Interlocked.Increment(ref hostRequests);
            Assert.Equal("Bearer " + HostToken, context.Request.Headers.Authorization.ToString());
            Assert.Equal("vestigo.invalid:5098", context.Request.Host.Value);
            await context.Response.WriteAsync("pinned host MCP response", context.RequestAborted);
        });
        await backend.StartAsync(cancellation);
        int backendPort = new Uri(Assert.Single(backend.Urls)).Port;

        await using WebApplication relay = HttpsApp(relayCert);
        relay.UseWebSockets();
        int relayRequests = 0;
        bool tlsRecordObserved = false;
        relay.Run(async context =>
        {
            Interlocked.Increment(ref relayRequests);
            if (variant == "relay-redirect")
            {
                context.Response.Redirect("/redirected");
                return;
            }

            Assert.Equal("/tunnel/client/node-01", context.Request.Path.Value);
            if (context.Request.Headers.Authorization != "Bearer " + RelayToken)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            await using TunnelWebSocketStream wire = new(socket);
            using TcpClient tcp = new();
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            await tcp.ConnectAsync(IPAddress.Loopback, backendPort, stop.Token);
            await using NetworkStream tcpStream = tcp.GetStream();
            byte[] prefix = new byte[3];
            await wire.ReadExactlyAsync(prefix, stop.Token);
            tlsRecordObserved = prefix[0] == 0x16 && prefix[1] == 0x03;
            await tcpStream.WriteAsync(prefix, stop.Token);
            Task upload = wire.CopyToAsync(tcpStream, stop.Token);
            Task download = tcpStream.CopyToAsync(wire, stop.Token);
            await Task.WhenAny(upload, download);
            await stop.CancelAsync();
            try
            {
                await Task.WhenAll(upload, download);
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException)
            {
                // The client aborts the upgraded stream when the HTTP connection is disposed or the inner TLS check fails.
            }
        });
        await relay.StartAsync(cancellation);

        List<string> args = [
            "--url", "https://vestigo.invalid:5098/mcp", "--token", HostToken,
            "--pin", variant == "host-pin" ? WrongPin : TlsPinning.SpkiSha256(hostCert),
            "--relay", Assert.Single(relay.Urls), "--node", "node-01",
            "--relay-token", variant == "relay-token" ? "wrong-relay-token" : RelayToken
        ];
        if (variant == "relay-ca-load")
        {
            args.AddRange(["--relay-ca-cert", Path.Combine(Path.GetTempPath(), $"test-path-{Guid.NewGuid():N}.pem")]);
        }
        else if (variant != "relay-system-trust")
        {
            args.AddRange(["--relay-pin", variant == "relay-pin" ? WrongPin : TlsPinning.SpkiSha256(relayCert)]);
        }

        ConnectOptions options = ConnectOptions.Parse(args.ToArray(), new Dictionary<string, string?>());
        using HttpClient client = new(TlsPinning.CreateHandler(options)) { Timeout = TimeSpan.FromSeconds(10) };
        using HttpRequestMessage request = new(HttpMethod.Post, options.Url)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);
        if (variant == "success")
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancellation);
            Assert.Equal("pinned host MCP response", await response.Content.ReadAsStringAsync(cancellation));
            Assert.True(tlsRecordObserved);
            Assert.Equal(1, hostRequests);
        }
        else
        {
            HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, cancellation));
            Assert.DoesNotContain(HostToken, error.ToString());
            Assert.DoesNotContain(RelayToken, error.ToString());
            Assert.Equal(0, hostRequests);
            string? diagnostic = CertificateValidationException.Find(error)?.Message;
            switch (variant)
            {
                case "host-pin":
                    Assert.True(tlsRecordObserved);
                    Assert.Equal($"Vestigo host certificate rejected: TLS pin mismatch. Observed SPKI pin {TlsPinning.SpkiSha256(hostCert)}.", diagnostic);
                    break;
                case "relay-pin":
                    Assert.Equal($"Relay certificate rejected: TLS pin mismatch. Observed SPKI pin {TlsPinning.SpkiSha256(relayCert)}.", diagnostic);
                    break;
                case "relay-system-trust":
                    Assert.StartsWith("Relay certificate rejected: TLS validation failed (", diagnostic);
                    break;
                case "relay-ca-load":
                    Assert.Equal("Could not load the configured relay CA certificate.", diagnostic);
                    Assert.DoesNotContain("test-path-", error.ToString());
                    break;
                default:
                    Assert.Null(diagnostic);
                    Assert.Contains("Could not establish the authenticated WebSocket connection to the relay.", error.Message);
                    break;
            }
        }

        Assert.Equal(variant is "relay-pin" or "relay-system-trust" or "relay-ca-load" ? 0 : 1, relayRequests);
    }

    [Fact]
    public async Task ConcurrentConnectionsKeepCertificateDiagnosticsOnTheirOwnRequests()
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using X509Certificate2 good = TlsPinningTests.CreateCert();
        using X509Certificate2 wrongA = TlsPinningTests.CreateCert();
        using X509Certificate2 wrongB = TlsPinningTests.CreateCert();
        await using WebApplication goodApp = HttpsApp(good);
        await using WebApplication wrongAppA = HttpsApp(wrongA);
        await using WebApplication wrongAppB = HttpsApp(wrongB);
        foreach (WebApplication app in new[] { goodApp, wrongAppA, wrongAppB })
        {
            app.Run(context => context.Response.WriteAsync("ok", context.RequestAborted));
            await app.StartAsync(cancellation);
        }

        ConnectOptions options = new()
        {
            Url = new Uri(Assert.Single(goodApp.Urls)),
            Pins = [TlsPinning.SpkiSha256(good)]
        };
        using HttpClient client = new(TlsPinning.CreateHandler(options));
        Task<string> success = client.GetStringAsync(options.Url, cancellation);
        Task<string?> failureA = Diagnose(Assert.Single(wrongAppA.Urls));
        Task<string?> failureB = Diagnose(Assert.Single(wrongAppB.Urls));
        await Task.WhenAll((Task)success, failureA, failureB);
        Assert.Equal("ok", await success);
        Assert.Contains(TlsPinning.SpkiSha256(wrongA), await failureA);
        Assert.DoesNotContain(TlsPinning.SpkiSha256(wrongB), await failureA);
        Assert.Contains(TlsPinning.SpkiSha256(wrongB), await failureB);
        Assert.DoesNotContain(TlsPinning.SpkiSha256(wrongA), await failureB);

        async Task<string?> Diagnose(string url)
        {
            HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(
                () => client.GetStringAsync(url, cancellation));
            return CertificateValidationException.Find(error)?.Message;
        }
    }

    private static ConnectOptions ListenerOptions() => ConnectOptions.Parse([
        "--url", "https://vestigo.invalid/mcp", "--token", HostToken,
        "--listen", "127.0.0.1:0"
    ], new Dictionary<string, string?>());

    private static WebApplication HttpsApp(X509Certificate2 certificate)
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        return builder.Build();
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class UploadHandler : HttpMessageHandler
    {
        public long CompletedBytes { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using MemoryStream received = new();
            await request.Content!.CopyToAsync(received, cancellationToken);
            CompletedBytes = received.Length;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
