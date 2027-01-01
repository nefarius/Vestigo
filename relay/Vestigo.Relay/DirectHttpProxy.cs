using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Vestigo.Tunnel;

namespace Vestigo.Relay;

internal sealed class DirectHttpProxy(RelayOptions options, NodeRegistry registry, AgentHub hub)
{
    private const string OriginHeader = "X-Vestigo-Public-Origin";
    private const string BasePathHeader = "X-Vestigo-Tunnel-Base-Path";

    public async Task HandleAsync(HttpContext context)
    {
        HttpRequest request = context.Request;
        if (!options.AllowDirectHttp || GetRoute(request) is not { } route)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!TunnelPathGuard.IsAllowed(route.Path.Value ?? "") ||
            !TunnelPathGuard.IsAllowed(route.Path.ToUriComponent()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (HttpMethods.IsConnect(request.Method) || HttpMethods.IsTrace(request.Method) || context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (request.ContentLength > options.DirectMaxRequestBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        if (!registry.Read().Nodes.TryGetValue(route.NodeId, out NodeRecord? node))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!node.AllowDirectHttp)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // The Vestigo host authenticates the incoming HTTP request. Never pass a
        // relay credential in place of its bearer token, even if supplied by mistake.
        if (request.Headers.Authorization.Count > 1)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        string? bearer = RelayHttp.Bearer(request);
        if (TunnelPairingCode.IsSecret(bearer) && (NodeRegistry.Matches(bearer, node.AgentHash) || node.MatchesClient(bearer)))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (hub.Find(route.NodeId, node, "direct") is not { HttpClient: { } http } session)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, session.Stopped);
        using CancellationTokenSource sendDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        // A fixed synthetic authority keeps both the request URI and the upstream
        // Host independent of the caller. ConnectCallback only opens this node's stream.
        Uri target = new("http://vestigo.internal" + route.Path.ToUriComponent() + request.QueryString.ToUriComponent());
        if (!TunnelPathGuard.IsAllowed(target.AbsolutePath))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        using HttpRequestMessage upstream = new(new HttpMethod(request.Method), target)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        IHttpMaxRequestBodySizeFeature? bodySize = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySize is { IsReadOnly: false })
            bodySize.MaxRequestBodySize = options.DirectMaxRequestBodyBytes;
        bool hasBody = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true;
        if (hasBody)
            upstream.Content = new UploadContent(request.Body, sendDeadline, options);
        else if (request.ContentLength == 0 || request.ContentType is not null)
            upstream.Content = new ByteArrayContent([]);

        HashSet<string> skipped = HopByHopHeaders(request.Headers.Connection);
        foreach (var header in request.Headers)
        {
            if (skipped.Contains(header.Key) || IsCallerRoutingHeader(header.Key))
                continue;
            if (!upstream.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                upstream.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }
        upstream.Headers.TryAddWithoutValidation(OriginHeader, route.Origin);
        if (route.BasePath.Length != 0)
            upstream.Headers.TryAddWithoutValidation(BasePathHeader, route.BasePath);

        try
        {
            // The header deadline starts after a streamed upload, so a large but
            // progressing upload does not use up the node's response budget.
            sendDeadline.CancelAfter(hasBody ? options.DirectBodyIdleTimeout : options.DirectResponseHeadersTimeout);
            using HttpResponseMessage response = await http.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead,
                sendDeadline.Token);
            sendDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            context.Response.StatusCode = (int)response.StatusCode;
            skipped = HopByHopHeaders(response.Headers.TryGetValues("Connection", out var connections) ? connections : []);
            CopyResponseHeaders(response.Headers, context.Response.Headers, skipped);
            CopyResponseHeaders(response.Content.Headers, context.Response.Headers, skipped);
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            using CancellationTokenSource downloadDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            downloadDeadline.CancelAfter(options.DirectBodyIdleTimeout);
            await context.Response.StartAsync(downloadDeadline.Token);
            await context.Response.Body.FlushAsync(downloadDeadline.Token);
            if (!HttpMethods.IsHead(request.Method) && (int)response.StatusCode >= 200 &&
                response.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotModified))
            {
                downloadDeadline.CancelAfter(options.DirectBodyIdleTimeout);
                await using Stream body = await response.Content.ReadAsStreamAsync(downloadDeadline.Token);
                await CopyWithIdleTimeoutAsync(body, context.Response.Body, downloadDeadline,
                    options.DirectBodyIdleTimeout, downloadDeadline.Token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or
            ObjectDisposedException or BadHttpRequestException)
        {
            if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested)
                context.Abort();
            else
            {
                context.Response.Clear();
                context.Response.StatusCode = session.Stopped.IsCancellationRequested ? StatusCodes.Status503ServiceUnavailable :
                    RequestBodyError(ex) ?? (sendDeadline.IsCancellationRequested ? StatusCodes.Status504GatewayTimeout :
                        StatusCodes.Status502BadGateway);
            }
        }
    }

    private static int? RequestBodyError(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is BadHttpRequestException badRequest)
                return badRequest.StatusCode;
        }
        return null;
    }

    private static async Task CopyWithIdleTimeoutAsync(Stream source, Stream destination, CancellationTokenSource deadline,
        TimeSpan idleTimeout, CancellationToken cancellationToken)
    {
        const int bufferSize = 64 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (true)
            {
                deadline.CancelAfter(idleTimeout);
                int count = await source.ReadAsync(buffer.AsMemory(0, bufferSize), cancellationToken);
                if (count == 0)
                    return;
                deadline.CancelAfter(idleTimeout);
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private sealed class UploadContent(Stream body, CancellationTokenSource deadline, RelayOptions options) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, deadline.Token);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            await CopyWithIdleTimeoutAsync(body, stream, deadline, options.DirectBodyIdleTimeout, cancellationToken);
            deadline.CancelAfter(options.DirectResponseHeadersTimeout);
        }
    }

    private Route? GetRoute(HttpRequest request)
    {
        // Use the host only to select a validated node under a configured domain;
        // do not include the raw Host (or client-selected port) in the public origin.
        if (options.WildcardDomain is { } domain && request.Host.Port is null or 443)
        {
            string host = request.Host.Host;
            string suffix = "." + domain;
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                string id = host[..^suffix.Length].ToLowerInvariant();
                if (TunnelPairingCode.IsNodeId(id))
                    return new Route(id, request.Path, $"https://{id}.{domain}", "");
            }
        }
        if (options.EnablePathRouting && options.PublicOrigin is { } origin &&
            request.Path.StartsWithSegments("/n", StringComparison.Ordinal, out PathString remainder))
        {
            string value = remainder.Value ?? "";
            int slash = value.Length > 1 ? value.IndexOf('/', 1) : -1;
            if (slash > 0 && TunnelPairingCode.IsNodeId(value[1..slash]))
            {
                string id = value[1..slash];
                return new Route(id, new PathString(value[slash..]), origin, "/n/" + id);
            }
        }
        return null;
    }

    private static HashSet<string> HopByHopHeaders(IEnumerable<string?> connectionValues)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase)
        {
            "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
            "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade"
        };
        foreach (string? value in connectionValues)
        {
            foreach (string token in (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                result.Add(token);
        }
        return result;
    }

    private static bool IsCallerRoutingHeader(string name) =>
        name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(OriginHeader, StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-Vestigo-Node-Id", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("X-Vestigo-Tunnel-", StringComparison.OrdinalIgnoreCase);

    private static void CopyResponseHeaders(HttpHeaders source, IHeaderDictionary target, HashSet<string> skipped)
    {
        foreach (var header in source)
        {
            if (!skipped.Contains(header.Key))
                target[header.Key] = header.Value.ToArray();
        }
    }

    private sealed record Route(string NodeId, PathString Path, string Origin, string BasePath);
}
