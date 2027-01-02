using Vestigo.Configuration;

namespace Vestigo.Tunnel;

/// <summary>Resolves URLs issued to clients without using origin metadata from ordinary requests.</summary>
internal static class RequestOriginResolver
{
    internal static string Resolve(HttpRequest? request, VestigoOptions options)
    {
        if (request?.HttpContext.Features.Get<TunnelPublicOrigin>() is { } tunnel)
            return tunnel.Origin + tunnel.PathBase.ToUriComponent();

        return request is not null && request.Host.HasValue
            ? $"{request.Scheme}://{request.Host.Value}"
            : options.PublicOrigin;
    }
}

internal sealed record TunnelPublicOrigin(string Origin, PathString PathBase)
{
    internal const string OriginHeader = "X-Vestigo-Public-Origin";
    internal const string PathBaseHeader = "X-Vestigo-Tunnel-Base-Path";

    internal static bool TryNormalize(string? value, out string origin)
    {
        origin = string.Empty;
        if (string.IsNullOrEmpty(value) || value.Length > 2048 ||
            value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or ',' or '%' or '@' or '?' or '#') ||
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 ||
            value.AsSpan("https://".Length).TrimEnd('/').Contains('/') ||
            value.EndsWith("//", StringComparison.Ordinal))
            return false;

        origin = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return true;
    }
}

internal sealed class TunnelRequestAccess(RequestDelegate next, VestigoOptions options)
{
    public Task InvokeAsync(HttpContext context)
    {
        HttpRequest request = context.Request;
        var pathBase = request.Headers[TunnelPublicOrigin.PathBaseHeader];
        var publicOrigin = request.Headers[TunnelPublicOrigin.OriginHeader];
        request.Headers.Remove(TunnelPublicOrigin.PathBaseHeader);
        request.Headers.Remove(TunnelPublicOrigin.OriginHeader);

        if (context.Features.Get<ITunnelConnectionFeature>() is not { } tunnel)
            return next(context);

        if (!TunnelPathGuard.IsAllowed(request.Path.Value ?? string.Empty))
            return Reject(context, StatusCodes.Status403Forbidden);

        if (tunnel.Mode == TunnelMode.DirectHttps)
        {
            string expectedBase = $"/n/{options.Tunnel.NodeId}";
            if (pathBase.Count > 1 || (pathBase.Count == 1 && pathBase[0] != "" && pathBase[0] != expectedBase) ||
                publicOrigin.Count > 1 ||
                (publicOrigin.Count == 1 && !TunnelPublicOrigin.TryNormalize(publicOrigin[0], out _)))
                return Reject(context, StatusCodes.Status400BadRequest);

            if (!TunnelPublicOrigin.TryNormalize(
                    string.IsNullOrWhiteSpace(options.Tunnel.PublicOrigin)
                        ? (publicOrigin.Count == 0 ? null : publicOrigin[0])
                        : options.Tunnel.PublicOrigin,
                    out string origin))
                return Reject(context, StatusCodes.Status400BadRequest);

            // The relay stripped this prefix before proxying. Restore only PathBase; the actual request path
            // remains suitable for route matching. Host/forwarding headers never affect the admin boundary.
            request.PathBase = new PathString(pathBase.Count == 0 ? null : pathBase[0]);
            request.Scheme = Uri.UriSchemeHttps;
            context.Features.Set(new TunnelPublicOrigin(origin, request.PathBase));
        }

        return next(context);
    }

    private static Task Reject(HttpContext context, int status)
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }
}
