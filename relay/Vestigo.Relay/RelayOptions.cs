using System.Net;
using Microsoft.AspNetCore.Connections.Features;
using Vestigo.Tunnel;

namespace Vestigo.Relay;

internal sealed class RelayOptions
{
    public RelayOptions(IConfiguration config)
    {
        IConfigurationSection settings = config.GetSection("Relay");
        RegistryPath = NormalizeRegistryPath(settings["RegistryPath"] ?? "/data/nodes.json");
        AllowDirectHttp = Flag(settings, "AllowDirectHttp", false);
        EnablePathRouting = Flag(settings, "EnablePathRouting", true);
        AllowEnrollment = Flag(settings, "AllowEnrollment", false);
        AllowInsecureLoopback = Flag(settings, "AllowInsecureLoopback", false);
        MaxNodes = Limit(settings, "MaxNodes", 100, 1, 10_000);
        MaxConcurrentStreams = Limit(settings, "MaxConcurrentStreams", 32, 1, 256);
        DirectMaxRequestBodyBytes = settings["DirectMaxRequestBodyBytes"] is not { } bodyLimit
            ? 4L * 1024 * 1024 * 1024
            : long.TryParse(bodyLimit, out long bytes) && bytes > 0
                ? bytes : throw Invalid("DirectMaxRequestBodyBytes");
        DirectResponseHeadersTimeout = TimeSpan.FromSeconds(Limit(settings, "DirectResponseHeadersTimeoutSeconds", 600, 1, 86_400));
        DirectBodyIdleTimeout = TimeSpan.FromSeconds(Limit(settings, "DirectBodyIdleTimeoutSeconds", 120, 1, 86_400));
        RelaySpkiPin = settings["RelaySpkiPin"];
        if (RelaySpkiPin is { } pin && !TunnelPairingCode.IsPin(pin))
            throw Invalid("RelaySpkiPin");

        if (settings["TrustedProxyAddress"] is { } address)
            TrustedProxyAddress = IPAddress.TryParse(address, out IPAddress? parsed)
                ? NormalizeIp(parsed) : throw Invalid("TrustedProxyAddress");
        if (settings["PublicOrigin"] is { } origin)
            PublicOrigin = NormalizeOrigin(origin);
        if (settings["WildcardDomain"] is { } domain)
            WildcardDomain = Uri.CheckHostName(domain) == UriHostNameType.Dns && !domain.EndsWith('.')
                ? domain.ToLowerInvariant() : throw Invalid("WildcardDomain");

        if (AllowDirectHttp && EnablePathRouting && PublicOrigin is null)
            throw Invalid("PublicOrigin (required for Direct HTTPS path routing)");
        if (AllowDirectHttp && !EnablePathRouting && WildcardDomain is null)
            throw Invalid("WildcardDomain (required when Direct HTTPS path routing is disabled)");
    }

    public string RegistryPath { get; }
    public bool AllowDirectHttp { get; }
    public bool EnablePathRouting { get; }
    public bool AllowEnrollment { get; }
    public bool AllowInsecureLoopback { get; }
    public int MaxNodes { get; }
    public int MaxConcurrentStreams { get; }
    public long DirectMaxRequestBodyBytes { get; }
    public TimeSpan DirectResponseHeadersTimeout { get; }
    public TimeSpan DirectBodyIdleTimeout { get; }
    public string? RelaySpkiPin { get; }
    public IPAddress? TrustedProxyAddress { get; }
    public string? PublicOrigin { get; }
    public string? WildcardDomain { get; }

    private static string NormalizeRegistryPath(string path)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (Path.GetFileName(fullPath).Length != 0 && !Directory.Exists(fullPath))
                return fullPath;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        throw Invalid("RegistryPath (expected a file path)");
    }

    public static string NormalizeOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == "https" && uri.Host.Length != 0 && uri.AbsolutePath == "/" &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : throw Invalid("PublicOrigin (expected an HTTPS origin without a path, query, or credentials)");

    public bool IsSecureIngress(HttpContext context)
    {
        if (context.Features.Get<ITlsHandshakeFeature>() is not null)
            return true;
        IPAddress? remote = context.Connection.RemoteIpAddress;
        if (remote is null)
            return false;
        IPAddress? trusted = TrustedProxyAddress;
        if (trusted is not null && NormalizeIp(remote).Equals(trusted))
            return context.Request.Headers.TryGetValue("X-Forwarded-Proto", out var proto) &&
                proto.Count == 1 && string.Equals(proto[0], "https", StringComparison.OrdinalIgnoreCase);
        return AllowInsecureLoopback && IPAddress.IsLoopback(NormalizeIp(remote));
    }

    private static IPAddress NormalizeIp(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool Flag(IConfiguration settings, string key, bool fallback) => settings[key] is not { } value
        ? fallback : bool.TryParse(value, out bool parsed) ? parsed : throw Invalid(key);

    private static int Limit(IConfiguration settings, string key, int fallback, int min, int max) => settings[key] is not { } value
        ? fallback : int.TryParse(value, out int parsed) && parsed >= min && parsed <= max ? parsed : throw Invalid(key);

    private static InvalidOperationException Invalid(string name) => new($"Invalid Relay:{name}.");
}
