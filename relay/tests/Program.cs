using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Vestigo.Tunnel;

if (args.Length != 1)
    throw new ArgumentException("Supply the path to the published vestigo-relay executable or vestigo-relay.dll.");

using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(45));
CancellationToken ct = deadline.Token;
string executable = Path.GetFullPath(args[0]);
string registry = Path.Combine(Path.GetTempPath(), "vestigo-relay-" + Guid.NewGuid().ToString("N"), "nodes.json");
TcpListener listener = new(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
listener.Stop();
string origin = $"https://127.0.0.1:{port}";
string directory = Path.GetDirectoryName(registry)!;
Directory.CreateDirectory(directory);
string certificateFile = Path.Combine(directory, "relay.pfx");
string certificatePassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
CertificateRequest certificateRequest = new("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
SubjectAlternativeNameBuilder san = new();
san.AddIpAddress(IPAddress.Loopback);
certificateRequest.CertificateExtensions.Add(san.Build());
using X509Certificate2 tlsCertificate = certificateRequest.CreateSelfSigned(
    DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
byte[] expectedCertificate = tlsCertificate.GetCertHash(HashAlgorithmName.SHA256);
await File.WriteAllBytesAsync(certificateFile, tlsCertificate.Export(X509ContentType.Pfx, certificatePassword), ct);
using HttpClient http = new(new HttpClientHandler
{
    AllowAutoRedirect = false,
    ServerCertificateCustomValidationCallback = (_, peer, _, _) => IsRelayCertificate(peer)
}) { BaseAddress = new Uri(origin) };
using Process relay = Start("serve", "--urls", origin);
Task<string> serverErrors = relay.StandardError.ReadToEndAsync();
try
{
    for (int attempts = 0; ; attempts++)
    {
        try
        {
            using HttpResponseMessage response = await http.GetAsync("/", ct);
            Check(response.StatusCode == HttpStatusCode.NotFound, "Relay startup failed.");
            break;
        }
        catch (HttpRequestException) when (attempts < 100 && !relay.HasExited)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
    }

    using JsonDocument e2ee = await Command("node", "add", "blind-node");
    TunnelPairingCode blind = Pairing(e2ee);
    string blindClient = e2ee.RootElement.GetProperty("clientSecret").GetString()!;
    using JsonDocument invite = await Command("invite", "create", "direct-node", "--direct-http");
    string inviteToken = invite.RootElement.GetProperty("inviteToken").GetString()!;
    Check(await Enroll(null) == HttpStatusCode.Unauthorized, "Anonymous enrollment succeeded.");
    using HttpRequestMessage enroll = Authorized(HttpMethod.Post, "/api/v1/enroll", inviteToken);
    using HttpResponseMessage enrolled = await http.SendAsync(enroll, ct);
    Check(enrolled.IsSuccessStatusCode && enrolled.Headers.CacheControl?.NoStore == true, "Invitation enrollment failed.");
    using JsonDocument directJson = JsonDocument.Parse(await enrolled.Content.ReadAsStringAsync(ct));
    TunnelPairingCode direct = Pairing(directJson);
    Check(await Enroll(inviteToken) == HttpStatusCode.Unauthorized, "Invitation was reusable.");
    string stored = await File.ReadAllTextAsync(registry, ct);
    Check(new[] { blind.AgentSecret, blindClient, direct.AgentSecret, inviteToken }.All(secret => !stored.Contains(secret)),
        "Registry stored plaintext credentials.");

    using ClientWebSocket blindAgent = await Connect("/tunnel/agent", blind.AgentSecret, blind);
    await using TunnelMultiplexer blindMux = new(blindAgent);
    Task blindRun = blindMux.RunAsync(ct);
    using (ClientWebSocket badClient = Socket("not-the-client-secret"))
    {
        try
        {
            await badClient.ConnectAsync(WsUri("/tunnel/client/blind-node"), ct);
            throw new InvalidOperationException("Bad client credential received a WebSocket.");
        }
        catch (WebSocketException) { }
        Check(badClient.HttpStatusCode == HttpStatusCode.Unauthorized, "Bad client credential did not return 401.");
    }
    using ClientWebSocket client = await Connect("/tunnel/client/blind-node", blindClient);
    using TunnelWebSocketStream clientStream = new(client);
    await using Stream hostStream = await blindMux.AcceptAsync(ct);
    byte[] opaque = new byte[1024 * 1024];
    new Random(161).NextBytes(opaque);
    Task sending = clientStream.WriteAsync(opaque, ct).AsTask();
    byte[] received = new byte[opaque.Length];
    await hostStream.ReadExactlyAsync(received, ct);
    await sending;
    Check(received.AsSpan().SequenceEqual(opaque), "Blind route changed the bytes.");
    byte[] reply = [0xff, 0x00, 0x34, 0x22];
    await hostStream.WriteAsync(reply, ct);
    byte[] responseBytes = new byte[reply.Length];
    await clientStream.ReadExactlyAsync(responseBytes, ct);
    Check(responseBytes.AsSpan().SequenceEqual(reply), "Blind route changed the reply bytes.");

    using JsonDocument rotated = await Command("node", "rotate", "blind-node");
    Check(Pairing(rotated).AgentSecret != blind.AgentSecret, "Rotation did not replace the credential.");
    await ExpectDisconnected(blindRun);

    using ClientWebSocket directAgent = await Connect("/tunnel/agent", direct.AgentSecret, direct);
    await using TunnelMultiplexer directMux = new(directAgent);
    Task directRun = directMux.RunAsync(ct);
    foreach (string forbidden in new[] { "config", "_blazor", "_framework/foo", "_content/MudBlazor/MudBlazor.min.js", "files/%252e%252e/config" })
    {
        using HttpRequestMessage blocked = new(HttpMethod.Get, "/n/direct-node/" + forbidden);
        blocked.Headers.Host = "127.0.0.1:5098";
        using HttpResponseMessage result = await http.SendAsync(blocked, ct);
        Check(result.StatusCode == HttpStatusCode.Forbidden, "A forbidden path was not blocked.");
    }
    using (HttpRequestMessage relaySecret = Authorized(HttpMethod.Get, "/n/direct-node/mcp", direct.AgentSecret))
    using (HttpResponseMessage result = await http.SendAsync(relaySecret, ct))
        Check(result.StatusCode == HttpStatusCode.Unauthorized, "Direct mode forwarded a relay credential.");

    await CheckDirect("/n/direct-node/files/root/sample?ticket=redacted", null, "https://relay.example.test", "/n/direct-node");
    await CheckDirect("/files/root/sample?ticket=redacted", "direct-node.wild.example.test",
        "https://direct-node.wild.example.test", null);

    Task<HttpResponseMessage> redirectRequest = http.GetAsync("/n/direct-node/mcp", ct);
    await using (Stream stream = await directMux.AcceptAsync(ct))
    {
        _ = await ReadHeaders(stream);
        await stream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: http://unreachable.invalid/mcp\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
        using HttpResponseMessage redirect = await redirectRequest;
        Check(redirect.StatusCode == HttpStatusCode.Redirect, "Relay followed the upstream redirect.");
    }

    using JsonDocument revoke = await Command("node", "revoke", "direct-node");
    await ExpectDisconnected(directRun);
    using HttpResponseMessage revoked = await http.GetAsync("/n/direct-node/mcp", ct);
    Check(revoked.StatusCode == HttpStatusCode.NotFound, "Revoked node remained reachable.");
    Console.WriteLine("Relay smoke passed: hashed registry, one-time enrollment, blind streams, rotation, both Direct routes, path guard, header sanitization, streaming, redirects and live revocation.");

    async Task CheckDirect(string path, string? host, string publicOrigin, string? basePath)
    {
        using HttpRequestMessage request = Authorized(HttpMethod.Put, path, "host-bearer-secret");
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("X-Vestigo-Public-Origin", "https://spoof.invalid");
        request.Headers.TryAddWithoutValidation("X-Vestigo-Tunnel-Base-Path", "/spoof");
        request.Headers.TryAddWithoutValidation("Forwarded", "host=spoof.invalid");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "spoof.invalid");
        request.Headers.Connection.Add("X-Connection-Only");
        request.Headers.TryAddWithoutValidation("X-Connection-Only", "spoof.invalid");
        request.Content = new ByteArrayContent(opaque);
        Task<HttpResponseMessage> requestTask = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await using Stream upstream = await directMux.AcceptAsync(ct);
        string headers = await ReadHeaders(upstream);
        Check(headers.StartsWith("PUT /files/root/sample?ticket=redacted HTTP/1.1\r\n"), "Direct path or query was not preserved.");
        Check(headers.Contains($"X-Vestigo-Public-Origin: {publicOrigin}\r\n", StringComparison.OrdinalIgnoreCase),
            "Direct public origin was not trusted.");
        Check(basePath is null ? !headers.Contains("X-Vestigo-Tunnel-Base-Path:", StringComparison.OrdinalIgnoreCase) :
            headers.Contains($"X-Vestigo-Tunnel-Base-Path: {basePath}\r\n", StringComparison.OrdinalIgnoreCase),
            "Direct base path was incorrect.");
        Check(!headers.Contains("spoof.invalid") && !headers.Contains("/spoof") &&
            headers.Contains("Host: vestigo.internal\r\n", StringComparison.OrdinalIgnoreCase) &&
            headers.Contains("Authorization: Bearer host-bearer-secret\r\n", StringComparison.OrdinalIgnoreCase),
            "Direct routing headers or host bearer were not sanitized correctly.");
        byte[] body = new byte[opaque.Length];
        await upstream.ReadExactlyAsync(body, ct);
        Check(body.AsSpan().SequenceEqual(opaque), "Direct request body changed.");
        await upstream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {opaque.Length}\r\nConnection: close, X-Remove\r\nX-Remove: yes\r\n\r\n"), ct);
        using HttpResponseMessage response = await requestTask.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Check(response.IsSuccessStatusCode && !response.Headers.Contains("X-Remove"), "Response headers were not streamed or sanitized.");
        Task write = upstream.WriteAsync(opaque, ct).AsTask();
        Check((await response.Content.ReadAsByteArrayAsync(ct)).AsSpan().SequenceEqual(opaque), "Direct response body changed.");
        await write;
    }
}
finally
{
    if (!relay.HasExited)
        relay.Kill(entireProcessTree: true);
    await relay.WaitForExitAsync();
    _ = await serverErrors;
    Directory.Delete(directory, recursive: true);
}

Process Start(params string[] commands)
{
    bool dll = executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    ProcessStartInfo info = new(dll ? "dotnet" : executable) { RedirectStandardOutput = true, RedirectStandardError = true };
    if (dll)
        info.ArgumentList.Add(executable);
    foreach (string command in commands)
        info.ArgumentList.Add(command);
    info.Environment["Relay__RegistryPath"] = registry;
    info.Environment["Relay__PublicOrigin"] = "https://relay.example.test";
    info.Environment["Relay__WildcardDomain"] = "wild.example.test";
    info.Environment["Relay__AllowDirectHttp"] = "true";
    info.Environment["Relay__AllowEnrollment"] = "true";
    info.Environment["Relay__AllowInsecureLoopback"] = "false";
    info.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certificateFile;
    info.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"] = certificatePassword;
    return Process.Start(info) ?? throw new InvalidOperationException("Could not start relay process.");
}

async Task<JsonDocument> Command(params string[] command)
{
    using Process process = Start(command);
    string output = await process.StandardOutput.ReadToEndAsync(ct);
    string error = await process.StandardError.ReadToEndAsync(ct);
    await process.WaitForExitAsync(ct);
    Check(process.ExitCode == 0, $"Relay command failed: {error}");
    return JsonDocument.Parse(output.Length == 0 ? "{}" : output);
}

async Task<HttpStatusCode> Enroll(string? token)
{
    using HttpRequestMessage request = Authorized(HttpMethod.Post, "/api/v1/enroll", token);
    using HttpResponseMessage response = await http.SendAsync(request, ct);
    return response.StatusCode;
}

async Task<ClientWebSocket> Connect(string path, string secret, TunnelPairingCode? pairing = null)
{
    ClientWebSocket socket = Socket(secret);
    try
    {
        if (pairing is not null)
        {
            socket.Options.SetRequestHeader("X-Vestigo-Node-Id", pairing.NodeId);
            socket.Options.SetRequestHeader("X-Vestigo-Tunnel-Mode", pairing.Mode);
        }
        await socket.ConnectAsync(WsUri(path), ct);
        return socket;
    }
    catch
    {
        socket.Dispose();
        throw;
    }
}

Uri WsUri(string path) => new($"wss://127.0.0.1:{port}{path}");

ClientWebSocket Socket(string secret)
{
    ClientWebSocket socket = new();
    socket.Options.CollectHttpResponseDetails = true;
    socket.Options.RemoteCertificateValidationCallback = (_, peer, _, _) => IsRelayCertificate(peer);
    socket.Options.SetRequestHeader("Authorization", "Bearer " + secret);
    return socket;
}

bool IsRelayCertificate(X509Certificate? peer) => peer is not null &&
    CryptographicOperations.FixedTimeEquals(peer.GetCertHash(HashAlgorithmName.SHA256), expectedCertificate);

static HttpRequestMessage Authorized(HttpMethod method, string path, string? secret)
{
    HttpRequestMessage request = new(method, path);
    if (secret is not null)
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
    return request;
}

async Task<string> ReadHeaders(Stream stream)
{
    byte[] one = new byte[1];
    StringBuilder headers = new();
    while (headers.Length < 8192)
    {
        await stream.ReadExactlyAsync(one, ct);
        headers.Append((char)one[0]);
        if (headers.Length >= 4 && headers[^1] == '\n' && headers[^2] == '\r' && headers[^3] == '\n' && headers[^4] == '\r')
            return headers.ToString();
    }
    throw new InvalidOperationException("Upstream headers exceeded the smoke-test limit.");
}

async Task ExpectDisconnected(Task run)
{
    try { await run.WaitAsync(TimeSpan.FromSeconds(4), ct); }
    catch (WebSocketException) { }
}

static TunnelPairingCode Pairing(JsonDocument issued) =>
    TunnelPairingCode.Parse(issued.RootElement.GetProperty("pairingCode").GetString()!);

static void Check(bool success, string message)
{
    if (!success)
        throw new InvalidOperationException(message);
}
