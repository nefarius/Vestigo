using System.Globalization;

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

            throw new ConnectUsageException($"Unknown argument '{arg}'.");
        }

        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) ||
            parsed.Scheme is not ("https" or "http"))
        {
            throw new ConnectUsageException("--url or VESTIGO_URL must be an absolute http or https MCP endpoint.");
        }

        if (!string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(tokenFile))
        {
            throw new ConnectUsageException("--token and --token-file cannot both be set.");
        }

        if (!string.IsNullOrWhiteSpace(tokenFile))
        {
            try
            {
                token = File.ReadAllText(tokenFile).TrimEnd('\r', '\n');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ConnectUsageException($"--token-file could not be read: {ex.GetType().Name}.");
            }
        }

        if (!string.IsNullOrWhiteSpace(ca) && !Path.IsPathFullyQualified(ca))
        {
            throw new ConnectUsageException("--ca-cert must be an absolute path.");
        }

        bool requiresHttps = pins.Count > 0 ||
                             !string.IsNullOrWhiteSpace(ca) ||
                             !string.IsNullOrWhiteSpace(token) ||
                             localProxy;
        if (parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && requiresHttps)
        {
            throw new ConnectUsageException(
                "HTTP URLs cannot be used with --pin, --ca-cert, --local-proxy, or a bearer token. Use https://.");
        }

        return new ConnectOptions
        {
            Url = parsed,
            Pins = pins,
            CaCertPath = string.IsNullOrWhiteSpace(ca) ? null : ca,
            Token = string.IsNullOrWhiteSpace(token) ? null : token,
            SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
            LocalProxy = localProxy,
            LocalProxyPort = localProxyPort
        };
    }

    internal const string HelpText =
        """
        vestigo-connect — stdio MCP bridge to a Vestigo HTTPS listener.

          --url <https://host:5098/mcp>   VESTIGO_URL (HTTP only without pin, CA, proxy, or token)
          --pin sha256:<base64>           VESTIGO_TLS_PIN (repeatable)
          --ca-cert <path>                VESTIGO_CA_CERT
          --token <secret>                VESTIGO_TOKEN
          --token-file <path>             VESTIGO_TOKEN_FILE
          --session-id <id>               VESTIGO_SESSION_ID
          --local-proxy                   bind 127.0.0.1 for file/share/consent links (requires https://)
          --local-proxy-port <n>          default 0 (ephemeral)
        """;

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

        if (!trimmed.StartsWith("sha256:", StringComparison.Ordinal) || trimmed.Length < 16)
        {
            throw new ConnectUsageException("TLS pins must look like sha256:<base64>.");
        }

        return trimmed;
    }
}

internal sealed class ConnectUsageException(string message) : Exception(message);
