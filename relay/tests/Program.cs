using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vestigo.Tunnel;

if (args.Length != 1)
    throw new ArgumentException("Supply the path to the published vestigo-relay executable or vestigo-relay.dll.");

using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(75));
CancellationToken ct = deadline.Token;
string executable = Path.GetFullPath(args[0]);
string registry = Path.Combine(Path.GetTempPath(), "vestigo-relay-" + Guid.NewGuid().ToString("N"), "nodes.json");
TcpListener listener = new(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
listener.Stop();
string origin = $"https://127.0.0.1:{port}";
string directory = Path.GetDirectoryName(registry)!;
using TemporaryDirectory temporary = new(directory);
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
Task<string> serverOutput = relay.StandardOutput.ReadToEndAsync();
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
    using (FileStream held = new(registry + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        Check(await Enroll(inviteToken) == HttpStatusCode.ServiceUnavailable,
            "Enrollment did not report registry lock contention as retryable.");
    }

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

    JsonNode withMetadata = JsonNode.Parse(stored)!;
    withMetadata["nodes"]!["blind-node"]!["metadata"] = new JsonObject { ["label"] = "smoke-test node" };
    await ReplaceRegistry(withMetadata.ToJsonString());
    using JsonDocument rotated = await Command("node", "rotate", "blind-node");
    Check(Pairing(rotated).AgentSecret != blind.AgentSecret, "Rotation did not replace the credential.");
    await ExpectDisconnected(blindRun);
    string validRegistry = await File.ReadAllTextAsync(registry, ct);
    using (JsonDocument persisted = JsonDocument.Parse(validRegistry))
        Check(persisted.RootElement.GetProperty("nodes").GetProperty("blind-node").GetProperty("metadata")
            .GetProperty("label").GetString() == "smoke-test node", "Rotation discarded node metadata.");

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

    await CheckDirect("/n/direct-node/files/root/sample?ticket=redacted", null, "https://relay.example.test", "/n/direct-node",
        paced: true);
    await CheckDirect("/files/root/sample?ticket=redacted", "direct-node.wild.example.test",
        "https://direct-node.wild.example.test", null);

    using (HttpRequestMessage request = new(HttpMethod.Put, "/n/direct-node/files/root/sample"))
    {
        request.Content = new ByteArrayContent(new byte[opaque.Length + 1]);
        using HttpResponseMessage response = await http.SendAsync(request, ct);
        Check(response.StatusCode == HttpStatusCode.RequestEntityTooLarge, "Oversized Direct upload was accepted.");
    }

    Task<HttpResponseMessage> redirectRequest = http.GetAsync("/n/direct-node/mcp", ct);
    await using (Stream stream = await directMux.AcceptAsync(ct))
    {
        _ = await ReadHeaders(stream);
        await stream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: http://unreachable.invalid/mcp\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
        using HttpResponseMessage redirect = await redirectRequest;
        Check(redirect.StatusCode == HttpStatusCode.Redirect, "Relay followed the upstream redirect.");
    }

    using (HttpRequestMessage request = new(HttpMethod.Put, "/n/direct-node/files/root/sample"))
    {
        request.Headers.TransferEncodingChunked = true;
        request.Content = new ByteArrayContent(new byte[opaque.Length + 1]);
        Task<HttpResponseMessage> requestTask = http.SendAsync(request, ct);
        await using Stream stream = await directMux.AcceptAsync(ct);
        Task drain = stream.CopyToAsync(Stream.Null, ct);
        using HttpResponseMessage response = await requestTask;
        Check(response.StatusCode == HttpStatusCode.RequestEntityTooLarge,
            $"Over-limit chunked Direct upload returned {(int)response.StatusCode}, expected 413.");
        try { await drain.WaitAsync(TimeSpan.FromSeconds(5), ct); }
        catch (IOException) { }
    }

    Task<HttpResponseMessage> slowHeaders = http.GetAsync("/n/direct-node/mcp", ct);
    await using (Stream stream = await directMux.AcceptAsync(ct))
    {
        _ = await ReadHeaders(stream);
        using HttpResponseMessage response = await slowHeaders.WaitAsync(TimeSpan.FromSeconds(7), ct);
        Check(response.StatusCode == HttpStatusCode.GatewayTimeout, "Direct response header deadline did not return 504.");
    }

    Task<HttpResponseMessage> slowBody = http.GetAsync("/n/direct-node/mcp", HttpCompletionOption.ResponseHeadersRead, ct);
    await using (Stream stream = await directMux.AcceptAsync(ct))
    {
        _ = await ReadHeaders(stream);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nx"u8.ToArray(), ct);
        using HttpResponseMessage response = await slowBody;
        Check(response.IsSuccessStatusCode, "Direct slow response did not start.");
        await using Stream body = await response.Content.ReadAsStreamAsync(ct);
        byte[] firstByte = new byte[1];
        await body.ReadExactlyAsync(firstByte, ct);
        Check(firstByte[0] == (byte)'x', "Direct response body did not stream the first byte.");
        try
        {
            await body.ReadExactlyAsync(firstByte, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            throw new InvalidOperationException("Direct response body remained open after the idle deadline.");
        }
        catch (IOException) { }
    }

    using JsonDocument revoke = await Command("node", "revoke", "direct-node");
    await ExpectDisconnected(directRun);
    using HttpResponseMessage revoked = await http.GetAsync("/n/direct-node/mcp", ct);
    Check(revoked.StatusCode == HttpStatusCode.NotFound, "Revoked node remained reachable.");
    TunnelPairingCode replacement = Pairing(rotated);
    string restoredRegistry = await File.ReadAllTextAsync(registry, ct);
    using (ClientWebSocket agent = await Connect("/tunnel/agent", replacement.AgentSecret, replacement))
    await using (TunnelMultiplexer mux = new(agent))
    {
        Task run = mux.RunAsync(ct);
        await ReplaceRegistry("""{"nodes":{"blind-node":null},"invites":{}}""");
        await ExpectDisconnected(run);
        var invalidRegistry = await Run("node", "list");
        Check(invalidRegistry.ExitCode == 1 && invalidRegistry.Output.Length == 0 &&
            invalidRegistry.Error.Contains("check registry access", StringComparison.OrdinalIgnoreCase),
            "CLI accepted a malformed registry or produced an unexpected diagnostic.");
        var invalidStartup = await Run("serve", "--urls", origin);
        Check(invalidStartup.ExitCode == 1 && invalidStartup.Error.Contains("Unable to read the relay registry"),
            "Startup did not reject the malformed registry before binding.");
        var invalidPath = await Run("serve", "--Relay:RegistryPath", directory);
        Check(invalidPath.ExitCode == 1 && invalidPath.Error.Contains("Invalid Relay:RegistryPath"),
            "Startup accepted a directory as the registry file path.");
        await ReplaceRegistry(restoredRegistry);
    }
    using ClientWebSocket recovered = await Connect("/tunnel/agent", replacement.AgentSecret, replacement);
    await using TunnelMultiplexer recoveredMux = new(recovered);
    Task recoveredRun = recoveredMux.RunAsync(ct);
    using ClientWebSocket reconnect = await Connect("/tunnel/agent", replacement.AgentSecret, replacement);
    await ExpectDisconnected(recoveredRun);
    Console.WriteLine("Relay smoke passed: registry recovery, enrollment, blind streams, rotation and metadata, Direct routing, streaming and limits, and live revocation.");

    async Task CheckDirect(string path, string? host, string publicOrigin, string? basePath, bool paced = false)
    {
        using HttpRequestMessage request = Authorized(HttpMethod.Put, path, "host-bearer-secret");
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("X-Vestigo-Public-Origin", "https://spoof.invalid");
        request.Headers.TryAddWithoutValidation("X-Vestigo-Tunnel-Base-Path", "/spoof");
        request.Headers.TryAddWithoutValidation("Forwarded", "host=spoof.invalid");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "spoof.invalid");
        request.Headers.Connection.Add("X-Connection-Only");
        request.Headers.TryAddWithoutValidation("X-Connection-Only", "spoof.invalid");
        request.Content = paced ? new PacedContent(opaque, ct) : new ByteArrayContent(opaque);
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
        Task write = paced ? PacedContent.WriteAsync(upstream, opaque, ct) : upstream.WriteAsync(opaque, ct).AsTask();
        Check((await response.Content.ReadAsByteArrayAsync(ct)).AsSpan().SequenceEqual(opaque), "Direct response body changed.");
        await write;
    }
}
finally
{
    await StopAsync(relay, serverOutput, serverErrors);
}

await CheckProfiles();

async Task CheckProfiles()
{
    string caFile = Path.Combine(directory, "relay-ca.der");
    string profileFile = Path.Combine(directory, "profile.json");
    await File.WriteAllBytesAsync(caFile, tlsCertificate.RawData, ct);
    TunnelProfile ReadProfile() => TunnelProfile.Parse(File.ReadAllBytes(profileFile));
    async Task Refused(params string[] command)
    {
        var result = await Run(command);
        Check(result.ExitCode == 1 && result.Output.Length == 0 && result.Error.Length > 0,
            $"Relay command '{command[0]} {command[1]}' was not refused cleanly.");
    }

    await Refused("node", "add", "profile-node", "--generate-api-token");
    await Refused("node", "add", "profile-node", "--profile-out", profileFile, "--public-origin", "https://public.example.test");
    await Refused("node", "add", "profile-node", "--profile-out", registry);
    await Refused("node", "add", "profile-node", "--profile-out", profileFile, "--ca-cert", certificateFile);
    Check(!File.Exists(profileFile) && !(await File.ReadAllTextAsync(registry, ct)).Contains("profile-node"),
        "A refused profile left a file or a registered node.");

    using JsonDocument issued = await Command("node", "add", "profile-node", "--profile-out", profileFile,
        "--ca-cert", caFile, "--generate-api-token", "--port", "6042");
    TunnelPairingCode code = Pairing(issued);
    TunnelProfile written = ReadProfile();
    byte[] raw = await File.ReadAllBytesAsync(profileFile, ct);
    Check(raw[0] == (byte)'{', "Profile does not start with UTF-8 JSON.");
    Check(written.AgentSecret == code.AgentSecret && written.NodeId == "profile-node" &&
        written.Mode == TunnelProfile.EndToEndTls && written.RelayUrl == code.RelayUrl &&
        written.RelaySpkiPin == code.RelaySpkiPin && written.ListenPort == 6042 &&
        written.ApiToken is { Length: 43 } && written.DecodeRelayCaDer()!.AsSpan().SequenceEqual(tlsCertificate.RawData),
        "node add --profile-out wrote an unexpected profile.");
    Check(!Encoding.UTF8.GetString(raw).Contains(issued.RootElement.GetProperty("clientSecret").GetString()!),
        "Profile contains the relay client secret.");
    if (!OperatingSystem.IsWindows())
        Check(File.GetUnixFileMode(profileFile) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
            "Profile file is not owner-only.");
    else
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileInfo(profileFile).GetAccessControl();
        var allowed = new[] { identity.User!.Value, "S-1-5-18", "S-1-5-32-544" };
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        Check(security.AreAccessRulesProtected && rules.Length > 0, "Profile file ACL is inherited or empty.");
        foreach (var rule in rules)
            Check(Array.IndexOf(allowed, rule.IdentityReference.Value) >= 0, "Profile file ACL is too broad.");
    }

    using JsonDocument rotated = await Command("node", "rotate", "profile-node", "--profile-out", profileFile,
        "--api-token", written.ApiToken!);
    TunnelProfile replaced = ReadProfile();
    Check(replaced.AgentSecret == Pairing(rotated).AgentSecret && replaced.ApiToken == written.ApiToken &&
        replaced.RelayCaCertPem is null, "node rotate --profile-out did not replace the profile.");

    string pin = "sha256:" + Convert.ToBase64String(new byte[32]);
    var created = await Run("profile", "create", "--relay-url", "https://relay.example.test", "--node", "made-node",
        "--secret", code.AgentSecret, "--mode", "direct", "--relay-pin", pin,
        "--public-origin", "https://public.example.test", "--port", "7000");
    Check(created.ExitCode == 0, $"profile create failed: {created.Error}");
    TunnelProfile manual = TunnelProfile.Parse(created.Output);
    Check(manual.Mode == TunnelProfile.DirectHttps && manual.RelaySpkiPin == pin && manual.ListenPort == 7000 &&
        manual.PublicOrigin == "https://public.example.test" && manual.ApiToken is null,
        "profile create produced an unexpected profile.");
    string secretFile = Path.Combine(directory, "secret.txt");
    string tokenFile = Path.Combine(directory, "token.txt");
    await File.WriteAllTextAsync(secretFile, code.AgentSecret + "\r\n", new UTF8Encoding(true), ct);
    await File.WriteAllTextAsync(tokenFile, written.ApiToken + "\n", ct);
    string[] target = ["profile", "create", "--relay-url", "https://relay.example.test", "--node", "made-node"];
    using (JsonDocument fromFiles = await Command([.. target, "--secret-file", secretFile, "--api-token-file", tokenFile]))
    {
        TunnelProfile filed = TunnelProfile.Parse(fromFiles.RootElement.GetRawText());
        Check(filed.AgentSecret == code.AgentSecret && filed.ApiToken == written.ApiToken,
            "profile create did not read credentials from files.");
    }
    await Refused([.. target, "--secret-file", secretFile, "--secret", code.AgentSecret]);
    await Refused([.. target, "--secret-file", secretFile, "--api-token-file", tokenFile, "--generate-api-token"]);
    await Refused([.. target, "--secret-file", secretFile + ".missing"]);
    await File.WriteAllTextAsync(secretFile, "", ct);
    await Refused([.. target, "--secret-file", secretFile]);
    await Refused("profile", "create", "--relay-url", "https://relay.example.test");
    await Refused("profile", "create", "--relay-url", "http://relay.example.test", "--node", "made-node", "--secret", code.AgentSecret);
    await Refused("profile", "from-pairing", code.Encode(), "--api-token", written.ApiToken!, "--generate-api-token");

    var inline = await Run("profile", "from-pairing", code.Encode());
    Check(inline.ExitCode == 0 && TunnelProfile.Parse(inline.Output).AgentSecret == code.AgentSecret,
        "profile from-pairing rejected an inline code.");
    string saved = Path.Combine(directory, "issued.json");
    await File.WriteAllTextAsync(saved, issued.RootElement.GetRawText(), ct);
    string pemFile = Path.Combine(directory, "relay-ca.pem");
    await File.WriteAllTextAsync(pemFile, tlsCertificate.ExportCertificatePem(), ct);
    (await Command("profile", "from-pairing", saved, "--ca-cert", pemFile, "--out", profileFile)).Dispose();
    TunnelProfile imported = ReadProfile();
    Check(imported.AgentSecret == code.AgentSecret &&
        imported.DecodeRelayCaDer()!.AsSpan().SequenceEqual(tlsCertificate.RawData),
        "profile from-pairing did not read saved issuance output.");
    Check(Directory.GetFiles(directory, ".vestigo-profile-*").Length == 0, "Profile output left a temporary file.");
}

async Task ReplaceRegistry(string content)
{
    string replacement = registry + ".smoke-tmp";
    await File.WriteAllTextAsync(replacement, content, ct);
    File.Move(replacement, registry, overwrite: true);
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
    info.Environment["Relay__DirectMaxRequestBodyBytes"] = (1024 * 1024).ToString();
    info.Environment["Relay__DirectResponseHeadersTimeoutSeconds"] = "3";
    info.Environment["Relay__DirectBodyIdleTimeoutSeconds"] = "2";
    if (commands is ["profile", ..])
        info.Environment["Relay__MaxNodes"] = "invalid"; // Offline commands must not read relay settings.
    if (commands is ["serve", ..])
    {
        info.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certificateFile;
        info.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"] = certificatePassword;
    }
    return Process.Start(info) ?? throw new InvalidOperationException("Could not start relay process.");
}

async Task<JsonDocument> Command(params string[] command)
{
    var result = await Run(command);
    Check(result.ExitCode == 0, $"Relay command failed: {result.Error}");
    return JsonDocument.Parse(result.Output.Length == 0 ? "{}" : result.Output);
}

async Task<(int ExitCode, string Output, string Error)> Run(params string[] command)
{
    using Process process = Start(command);
    Task<string> output = process.StandardOutput.ReadToEndAsync();
    Task<string> error = process.StandardError.ReadToEndAsync();
    try
    {
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output.WaitAsync(ct), await error.WaitAsync(ct));
    }
    finally
    {
        await StopAsync(process, output, error);
    }
}

static async Task StopAsync(Process process, Task<string> output, Task<string> error)
{
    try
    {
        if (!process.HasExited)
            process.Kill(entireProcessTree: true);
    }
    catch (InvalidOperationException) when (process.HasExited) { }
    // Cleanup has an independent deadline even if the smoke-test deadline elapsed.
    await Task.WhenAll(process.WaitForExitAsync(), output, error).WaitAsync(TimeSpan.FromSeconds(5));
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

sealed class TemporaryDirectory : IDisposable
{
    private readonly string _path;

    public TemporaryDirectory(string path)
    {
        _path = path;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => Directory.Delete(_path, recursive: true);
}

sealed class PacedContent(byte[] bytes, CancellationToken cancellationToken) : HttpContent
{
    protected override bool TryComputeLength(out long length)
    {
        length = bytes.Length;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        WriteAsync(stream, bytes, cancellationToken);

    public static async Task WriteAsync(Stream destination, byte[] bytes, CancellationToken cancellationToken)
    {
        int chunkSize = bytes.Length / 4;
        for (int offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(900), cancellationToken);
            await destination.WriteAsync(bytes.AsMemory(offset, chunkSize), cancellationToken);
        }
    }
}
