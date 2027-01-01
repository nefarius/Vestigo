using System.Globalization;
using System.Net;

using Vestigo.Tunnel;

namespace Vestigo.Connect;

internal sealed class ConnectOptions
{
    public required Uri Url { get; init; }

    public IReadOnlyList<string> Pins { get; init; } = [];

    public string? CaCertPath { get; init; }

    public string? Token { get; init; }

    public string? SessionId { get; init; }

    public bool LocalProxy { get; init; }

    public int LocalProxyPort { get; init; }

    public IPEndPoint? Listen { get; init; }

    public RelayOptions? Relay { get; init; }

    public static ConnectOptions Parse(string[] args, IReadOnlyDictionary<string, string?> environment)
    {
        List<string> pins = [];
        string? url = environment.GetValueOrDefault("VESTIGO_URL");
        string? ca = environment.GetValueOrDefault("VESTIGO_CA_CERT");
        string? token = environment.GetValueOrDefault("VESTIGO_TOKEN");
        string? tokenFile = environment.GetValueOrDefault("VESTIGO_TOKEN_FILE");
        string? sessionId = environment.GetValueOrDefault("VESTIGO_SESSION_ID");
        bool localProxy = false;
        int localProxyPort = 0;
        IPEndPoint? listen = null;
        string? relay = environment.GetValueOrDefault("VESTIGO_RELAY_URL");
        string? node = environment.GetValueOrDefault("VESTIGO_RELAY_NODE");
        string? relayToken = environment.GetValueOrDefault("VESTIGO_RELAY_TOKEN");
        string? relayTokenFile = environment.GetValueOrDefault("VESTIGO_RELAY_TOKEN_FILE");
        string? relayPin = environment.GetValueOrDefault("VESTIGO_RELAY_TLS_PIN");
        string? relayCa = environment.GetValueOrDefault("VESTIGO_RELAY_CA_CERT");

        if (environment.GetValueOrDefault("VESTIGO_TLS_PIN") is string envPins && !string.IsNullOrWhiteSpace(envPins))
        {
            foreach (string part in envPins.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                pins.Add(NormalizePin(part));
            }
        }

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "--help")
            {
                throw new ConnectUsageException(HelpText);
            }

            if (arg is "--url")
            {
                url = RequireValue(args, ref i, arg);
                continue;
            }

            if (arg is "--pin")
            {
                pins.Add(NormalizePin(RequireValue(args, ref i, arg)));
                continue;
            }

            if (arg is "--ca-cert")
            {
                ca = RequireValue(args, ref i, arg);
                continue;
            }

            if (arg is "--token")
            {
                token = RequireValue(args, ref i, arg);
                continue;
            }

            if (arg is "--token-file")
            {
                tokenFile = RequireValue(args, ref i, arg);
                continue;
            }

            if (arg is "--session-id")
            {
                sessionId = RequireValue(args, ref i, arg);
                continue;
            }

            if (arg is "--local-proxy")
            {
                localProxy = true;
                continue;
            }

            if (arg is "--local-proxy-port")
            {
                string value = RequireValue(args, ref i, arg);
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out localProxyPort) ||
                    localProxyPort is < 0 or > 65535)
                {
                    throw new ConnectUsageException("--local-proxy-port must be between 0 and 65535.");
                }

                localProxy = true;
                continue;
            }

            switch (arg)
            {
                case "--relay": relay = RequireValue(args, ref i, arg); break;
                case "--node": node = RequireValue(args, ref i, arg); break;
                case "--relay-token": relayToken = RequireValue(args, ref i, arg); break;
                case "--relay-token-file": relayTokenFile = RequireValue(args, ref i, arg); break;
                case "--relay-pin": relayPin = RequireValue(args, ref i, arg); break;
                case "--relay-ca-cert": relayCa = RequireValue(args, ref i, arg); break;
                case "--listen": listen = ParseListen(RequireValue(args, ref i, arg)); break;
                default: throw new ConnectUsageException("Unknown argument. Use --help for supported options.");
            }
        }

        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) ||
            parsed.Scheme is not ("https" or "http"))
        {
            throw new ConnectUsageException("--url or VESTIGO_URL must be an absolute http or https MCP endpoint.");
        }

        token = ReadToken(token, tokenFile, "--token");
        ca = AbsolutePathOrNull(ca, "--ca-cert");
        RelayOptions? relayOptions = null;
        if (new[] { relay, node, relayToken, relayTokenFile, relayPin, relayCa }.Any(value => !string.IsNullOrWhiteSpace(value)))
        {
            if (!Uri.TryCreate(relay, UriKind.Absolute, out Uri? relayUrl) ||
                relayUrl.Scheme != "https" || relayUrl.UserInfo.Length != 0 ||
                relayUrl.AbsolutePath != "/" || relayUrl.Query.Length != 0 || relayUrl.Fragment.Length != 0)
            {
                throw new ConnectUsageException("--relay must specify an HTTPS origin without credentials, path, query, or fragment.");
            }

            if (!TunnelPairingCode.IsNodeId(node))
            {
                throw new ConnectUsageException("--node must be a lowercase node ID (3–64 characters).");
            }

            relayToken = ReadToken(relayToken, relayTokenFile, "--relay-token");
            RequireBearer(relayToken, "--relay-token");
            if (pins.Count == 0 && ca is null)
            {
                throw new ConnectUsageException("--relay requires --pin or --ca-cert for the Vestigo host.");
            }

            if (TlsPinning.EqualsFixed(token ?? "", relayToken!))
            {
                throw new ConnectUsageException("The relay and Vestigo host bearer tokens must be different.");
            }

            if (parsed.UserInfo.Length != 0 || parsed.Fragment.Length != 0 ||
                !parsed.AbsolutePath.Equals("/mcp", StringComparison.OrdinalIgnoreCase))
            {
                throw new ConnectUsageException("A tunneled --url must be the Vestigo HTTPS /mcp endpoint without credentials or fragment.");
            }

            string? relayCaPath = AbsolutePathOrNull(relayCa, "--relay-ca-cert");
            if (relayCaPath is not null && !string.IsNullOrWhiteSpace(relayPin))
                throw new ConnectUsageException("Use either --relay-pin or --relay-ca-cert, not both.");

            Uri socketUri = new UriBuilder(relayUrl) { Scheme = "wss", Port = relayUrl.Port, Path = $"/tunnel/client/{node}" }.Uri;
            relayOptions = new RelayOptions(socketUri, relayToken!,
                string.IsNullOrWhiteSpace(relayPin) ? null : NormalizePin(relayPin),
                relayCaPath);
        }

        if (listen is not null && localProxy)
        {
            throw new ConnectUsageException("--listen cannot be used with --local-proxy or --local-proxy-port.");
        }

        if (relayOptions is not null || listen is not null)
        {
            RequireBearer(token, "--token");
        }

        bool requiresHttps = pins.Count > 0 ||
                             !string.IsNullOrWhiteSpace(ca) ||
                             !string.IsNullOrWhiteSpace(token) ||
                             localProxy || listen is not null || relayOptions is not null;
        if (parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && requiresHttps)
        {
            throw new ConnectUsageException(
                "HTTP URLs cannot be used with --pin, --ca-cert, --local-proxy, --listen, --relay, or a bearer token. Use https://.");
        }

        return new ConnectOptions
        {
            Url = parsed,
            Pins = pins,
            CaCertPath = ca,
            Token = string.IsNullOrWhiteSpace(token) ? null : token,
            SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
            LocalProxy = localProxy,
            LocalProxyPort = localProxyPort,
            Listen = listen,
            Relay = relayOptions
        };
    }

    internal const string HelpText =
        """
        vestigo-connect — MCP bridge to Vestigo over HTTPS or an end-to-end TLS relay tunnel.

          --url <https://host:5098/mcp>   VESTIGO_URL (HTTP only without pin, CA, proxy, or token)
          --pin sha256:<base64>           VESTIGO_TLS_PIN (repeatable)
          --ca-cert <path>                VESTIGO_CA_CERT
          --token <secret>                VESTIGO_TOKEN
          --token-file <path>             VESTIGO_TOKEN_FILE
          --session-id <id>               VESTIGO_SESSION_ID
          --local-proxy                   bind 127.0.0.1 for file/share/consent links (requires https://)
          --local-proxy-port <n>          default 0 (ephemeral)
          --relay <https://relay>         VESTIGO_RELAY_URL
          --node <id>                     VESTIGO_RELAY_NODE
          --relay-token <secret>          VESTIGO_RELAY_TOKEN (separate from Vestigo token)
          --relay-token-file <path>       VESTIGO_RELAY_TOKEN_FILE
          --relay-pin sha256:<base64>     VESTIGO_RELAY_TLS_PIN
          --relay-ca-cert <path>          VESTIGO_RELAY_CA_CERT
          --listen <127.0.0.1:port>       serve HTTP MCP instead of stdio (also accepts [::1]:port)

        Relay mode requires --url, host --pin or --ca-cert, and a Vestigo bearer.
        HTTP clients using --listen must supply the Vestigo bearer to local /mcp.
        Loopback proxy request bodies are limited to 4 GiB.
        """;

    private static IPEndPoint ParseListen(string value)
    {
        string address = value.StartsWith("127.0.0.1:", StringComparison.Ordinal) ? "127.0.0.1:" :
            value.StartsWith("[::1]:", StringComparison.Ordinal) ? "[::1]:" : "";
        if (address.Length == 0 ||
            !int.TryParse(value.AsSpan(address.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 0 or > 65535)
        {
            throw new ConnectUsageException("--listen must be 127.0.0.1:port or [::1]:port.");
        }

        return new IPEndPoint(address[0] == '[' ? IPAddress.IPv6Loopback : IPAddress.Loopback, port);
    }

    private static string? ReadToken(string? token, string? file, string option)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return token;
        }

        if (!string.IsNullOrWhiteSpace(token))
        {
            throw new ConnectUsageException($"{option} and {option}-file cannot both be set.");
        }

        try
        {
            return File.ReadAllText(file).TrimEnd('\r', '\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ConnectUsageException($"{option}-file could not be read: {ex.GetType().Name}.");
        }
    }

    private static void RequireBearer(string? token, string option)
    {
        if (string.IsNullOrEmpty(token) ||
            token.TrimEnd('=').Length == 0 ||
            !token.TrimEnd('=').All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/'))
        {
            throw new ConnectUsageException($"{option} (or its file) must supply a valid bearer token.");
        }
    }

    private static string? AbsolutePathOrNull(string? path, string option)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return Path.IsPathFullyQualified(path) ? path : throw new ConnectUsageException($"{option} must be an absolute path.");
    }

    private static string RequireValue(string[] args, ref int index, string name)
    {
        if (index + 1 >= args.Length)
        {
            throw new ConnectUsageException($"{name} requires a value.");
        }

        return args[++index];
    }

    internal static string NormalizePin(string pin)
    {
        string trimmed = pin.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "sha256:" + trimmed["sha256:".Length..];
        }

        if (trimmed.StartsWith("spki-sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "sha256:" + trimmed["spki-sha256:".Length..];
        }

        Span<byte> digest = stackalloc byte[32];
        if (!trimmed.StartsWith("sha256:", StringComparison.Ordinal) ||
            !Convert.TryFromBase64Chars(trimmed.AsSpan("sha256:".Length), digest, out int length) || length != digest.Length)
        {
            throw new ConnectUsageException("TLS pins must look like sha256:<base64>.");
        }

        return "sha256:" + Convert.ToBase64String(digest);
    }
}

internal sealed class RelayOptions(Uri socketUri, string token, string? pin, string? caCertPath)
{
    public Uri SocketUri { get; } = socketUri;
    public string Token { get; } = token;
    public string? Pin { get; } = pin;
    public string? CaCertPath { get; } = caCertPath;
}

internal sealed class ConnectUsageException(string message) : Exception(message);
