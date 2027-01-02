using System.Net;
using System.Net.Http.Headers;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Vestigo.Tunnel;

namespace Vestigo.Connect;

internal sealed class LocalProxy : IAsyncDisposable
{
    internal const long MaxRequestBodyBytes = 4L * 1024 * 1024 * 1024;

    private readonly WebApplication _app;
    private readonly HttpClient _upstream;

    private LocalProxy(WebApplication app, HttpClient upstream, Uri origin)
    {
        _app = app;
        _upstream = upstream;
        Origin = origin;
    }

    public Uri Origin { get; }

    public static async Task<LocalProxy> StartAsync(
        ConnectOptions options,
        HttpMessageHandler handler,
        CancellationToken cancellation,
        long maxRequestBodyBytes = MaxRequestBodyBytes)
    {
        if (!options.Url.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("LocalProxy requires an https:// upstream URL.");
        }

        IPEndPoint endpoint = options.Listen ?? new IPEndPoint(IPAddress.Loopback, options.LocalProxyPort);
        if (!IPAddress.IsLoopback(endpoint.Address))
        {
            throw new InvalidOperationException("The listener must bind to loopback.");
        }

        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.PreferHostingUrls(false);
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = maxRequestBodyBytes;
            kestrel.Listen(endpoint);
        });

        WebApplication app = builder.Build();
        HttpClient upstream = new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestHeaders = { ExpectContinue = false }
        };

        app.Run(context => Forward(context, options, upstream,
            LocalOrigin(endpoint.Address, context.Connection.LocalPort), maxRequestBodyBytes));
        try
        {
            await app.StartAsync(cancellation).ConfigureAwait(false);
            string origin = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new LocalProxy(app, upstream, new Uri(origin, UriKind.Absolute));
        }
        catch
        {
            upstream.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task WaitForShutdownAsync(CancellationToken cancellation) => _app.WaitForShutdownAsync(cancellation);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _app.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _upstream.Dispose();
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task Forward(
        HttpContext context, ConnectOptions options, HttpClient upstream, Uri origin, long maxRequestBodyBytes)
    {
        string path = context.Request.Path.HasValue ? context.Request.Path.Value! : "/";
        bool strict = options.Listen is not null || options.Relay is not null;
        bool isMcp = path.Equals("/mcp", StringComparison.OrdinalIgnoreCase);
        if (strict && !HasLocalHostAndOrigin(context.Request, origin))
        {
            Reject(context, StatusCodes.Status403Forbidden);
            return;
        }

        if (!Allowed(path, options, strict))
        {
            Reject(context, StatusCodes.Status403Forbidden);
            return;
        }

        AuthenticationHeaderValue? authorization = null;
        if (isMcp)
        {
            if (context.Request.Headers.Authorization.Count != 1 ||
                !AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization[0], out authorization) ||
                !authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                authorization.Parameter is null || options.Token is null ||
                !TlsPinning.EqualsFixed(options.Token, authorization.Parameter))
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
                Reject(context, StatusCodes.Status401Unauthorized);
                return;
            }
        }

        UriBuilder target = new(options.Url);
        if (!isMcp)
        {
            target.Path = path;
            target.Query = context.Request.QueryString.Value;
        }
        else if (context.Request.QueryString.HasValue)
        {
            // Preserve a configured MCP query as well as parameters supplied by the local client.
            target.Query = target.Query.Length > 0
                ? target.Query + "&" + context.Request.QueryString.Value![1..]
                : context.Request.QueryString.Value;
        }

        Uri targetUri = target.Uri;
        if (!isMcp && (!Allowed(targetUri.AbsolutePath, options, strict) ||
            strict && targetUri.AbsolutePath.Equals("/mcp", StringComparison.OrdinalIgnoreCase)))
        {
            Reject(context, StatusCodes.Status403Forbidden);
            return;
        }

        if (context.Request.ContentLength > maxRequestBodyBytes)
        {
            Reject(context, StatusCodes.Status413PayloadTooLarge);
            return;
        }

        using HttpRequestMessage request = new(new HttpMethod(context.Request.Method), targetUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        if (strict ? context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true : HasBody(context.Request.Method))
        {
            request.Content = new StreamContent(context.Request.Body);
            if (context.Request.ContentType is { } type)
            {
                request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
            }

            if (context.Request.ContentLength is { } length)
            {
                request.Content.Headers.ContentLength = length;
            }
        }

        string[] connectionHeaders = strict ? context.Request.Headers.GetCommaSeparatedValues("Connection") : [];
        foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> header in context.Request.Headers)
        {
            if (IsHopByHop(header.Key) ||
                header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) ||
                (strict && (connectionHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase) ||
                            IsLocalOnlyHeader(header.Key, isMcp))))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }

        if (isMcp)
        {
            request.Headers.Authorization = authorization;
            if (options.SessionId is not null && !request.Headers.Contains("X-Vestigo-Session-Id"))
            {
                request.Headers.TryAddWithoutValidation("X-Vestigo-Session-Id", options.SessionId);
            }
        }

        try
        {
            using HttpResponseMessage response = await upstream.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                context.RequestAborted).ConfigureAwait(false);
            await CopyResponse(context, response, options, origin, isMcp, strict).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsBodyTooLarge(ex))
        {
            FailForwarding(context, StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception ex) when (CertificateValidationException.Find(ex) is { } certificate)
        {
            await Console.Error.WriteLineAsync(certificate.Message).ConfigureAwait(false);
            FailForwarding(context, StatusCodes.Status502BadGateway);
        }
        catch (Exception ex) when (strict && ex is HttpRequestException or IOException)
        {
            FailForwarding(context, StatusCodes.Status502BadGateway);
        }
    }

    private static bool IsBodyTooLarge(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
            {
                return true;
            }
        }

        return false;
    }

    private static void FailForwarding(HttpContext context, int statusCode)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
        }
        else
        {
            context.Response.Clear();
            Reject(context, statusCode);
        }
    }

    private static async Task CopyResponse(HttpContext context, HttpResponseMessage response,
        ConnectOptions options, Uri origin, bool isMcp, bool strict)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        bool sse = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
        bool rewriteBody = isMcp && !HttpMethods.IsHead(context.Request.Method) &&
            response.Content.Headers.ContentEncoding.All(encoding =>
                encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)) &&
            (sse || string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase));
        string[] connectionHeaders = strict ? [.. response.Headers.Connection] : [];
        bool Skip(string name) =>
            IsHopByHop(name) || connectionHeaders.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            (isMcp && name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)) ||
            (rewriteBody && (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("ETag", StringComparison.OrdinalIgnoreCase)));

        context.Response.StatusCode = (int)response.StatusCode;
        foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
        {
            if (!Skip(header.Key))
            {
                context.Response.Headers[header.Key] = strict && header.Key.Equals("Location", StringComparison.OrdinalIgnoreCase)
                    ? header.Value.Select(value => UrlRewriter.RewriteText(value, options.Url, origin, strict: true)).ToArray()
                    : header.Value.ToArray();
            }
        }

        foreach (KeyValuePair<string, IEnumerable<string>> header in response.Content.Headers)
        {
            if (!Skip(header.Key))
            {
                context.Response.Headers[header.Key] = header.Value.ToArray();
            }
        }

        context.Response.Headers.Remove("transfer-encoding");
        if (rewriteBody)
        {
            if (sse)
            {
                await context.Response.StartAsync(context.RequestAborted).ConfigureAwait(false);
            }

            await LocalMcpResponse.CopyAsync(response.Content, context.Response, options.Url, origin,
                sse, context.RequestAborted).ConfigureAwait(false);
        }
        else
        {
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static bool Allowed(string path, ConnectOptions options, bool strict) =>
        strict
            ? TunnelPathGuard.IsAllowed(path) && (options.Listen is not null || !path.Equals("/mcp", StringComparison.OrdinalIgnoreCase))
            : !UrlRewriter.IsForbiddenProxyPath(path);

    private static Uri LocalOrigin(IPAddress address, int port) => new UriBuilder("http", address.ToString(), port).Uri;

    private static bool HasLocalHostAndOrigin(HttpRequest request, Uri expected)
    {
        if (!string.Equals(request.Host.Value, expected.Authority, StringComparison.OrdinalIgnoreCase) &&
            !(expected.IsDefaultPort && string.Equals(request.Host.Value, $"{expected.Host}:{expected.Port}", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var origins = request.Headers.Origin;
        return origins.Count == 0 || (origins.Count == 1 &&
            string.Equals(origins[0], expected.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLocalOnlyHeader(string name, bool isMcp) =>
        name.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("X-Vestigo-Tunnel-", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-Vestigo-Public-Origin", StringComparison.OrdinalIgnoreCase) ||
        (isMcp && (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)));

    private static void Reject(HttpContext context, int statusCode)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers.CacheControl = "no-store";
    }

    private static bool HasBody(string method) =>
        !HttpMethods.IsGet(method) &&
        !HttpMethods.IsHead(method) &&
        !HttpMethods.IsDelete(method) &&
        !HttpMethods.IsTrace(method);

    private static bool IsHopByHop(string name) =>
        name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("TE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Trailers", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Expect", StringComparison.OrdinalIgnoreCase);
}
