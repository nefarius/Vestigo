using Vestigo.Tunnel;

namespace Vestigo.Configuration;

public enum TunnelMode
{
    Off,
    EndToEndTls,
    DirectHttps
}

/// <summary>Outbound reverse tunnel settings. Changes take effect when the host restarts.</summary>
public sealed class TunnelOptions
{
    public TunnelMode Mode { get; set; }
    public string? RelayUrl { get; set; }
    public string? NodeId { get; set; }
    public string? AgentSecret { get; set; }
    public string? AgentSecretFile { get; set; }
    public string? RelaySpkiPin { get; set; }
    public string? RelayCaCertPath { get; set; }
    public string? PublicOrigin { get; set; }
    public TimeSpan ReconnectMinDelay { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan ReconnectMaxDelay { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(20);
    public int MaxConcurrentStreams { get; set; } = 32;
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public bool IsEnabled => Mode is TunnelMode.EndToEndTls or TunnelMode.DirectHttps;

    internal Uri AgentUri
    {
        get
        {
            UriBuilder url = new(RelayUrl!) { Scheme = "wss" };
            url.Path = url.Path.TrimEnd('/') + "/tunnel/agent";
            return url.Uri;
        }
    }

    internal void Validate()
    {
        if (!Enum.IsDefined(Mode))
            throw Invalid("Mode is not valid.");
        if (!IsEnabled)
            return;

        if (!TunnelPairingCode.IsRelayUrl(RelayUrl))
            throw Invalid("RelayUrl must be an absolute HTTPS URL without credentials, a query, or a fragment.");
        if (!TunnelPairingCode.IsNodeId(NodeId))
            throw Invalid("NodeId must be a lowercase node ID.");
        if (string.IsNullOrEmpty(AgentSecret) == string.IsNullOrWhiteSpace(AgentSecretFile))
            throw Invalid("set exactly one of AgentSecret or AgentSecretFile.");
        if (!string.IsNullOrEmpty(AgentSecret) && !TunnelPairingCode.IsSecret(AgentSecret))
            throw Invalid("AgentSecret is not a valid relay secret.");
        RequireAbsolute(AgentSecretFile, nameof(AgentSecretFile));
        RequireAbsolute(RelayCaCertPath, nameof(RelayCaCertPath));
        if (!string.IsNullOrEmpty(RelaySpkiPin) && !TunnelPairingCode.IsPin(RelaySpkiPin))
            throw Invalid("RelaySpkiPin must be a sha256: SPKI pin.");
        if (!string.IsNullOrWhiteSpace(PublicOrigin) && (Mode != TunnelMode.DirectHttps ||
            !TunnelPublicOrigin.TryNormalize(PublicOrigin, out _)))
            throw Invalid("PublicOrigin is only available in DirectHttps and must be an absolute HTTPS origin, without a path, credentials, query, or fragment.");

        // Bound timer arithmetic and the memory reserved by live streams.
        if (ReconnectMinDelay <= TimeSpan.Zero || ReconnectMaxDelay < ReconnectMinDelay ||
            ReconnectMaxDelay > TimeSpan.FromHours(1))
            throw Invalid("reconnect delays must be positive, ordered, and at most one hour.");
        if (HeartbeatInterval < TimeSpan.FromSeconds(1) || HeartbeatInterval > TimeSpan.FromMinutes(5))
            throw Invalid("HeartbeatInterval must be between one second and five minutes.");
        if (MaxConcurrentStreams is < 1 or > 256)
            throw Invalid("MaxConcurrentStreams must be between 1 and 256.");
        if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > TimeSpan.FromMinutes(10))
            throw Invalid("ConnectTimeout must be positive and at most ten minutes.");
    }

    internal async Task<string> ReadAgentSecretAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(AgentSecret))
            return AgentSecret;

        // Only a short base64url secret and an optional final newline are valid.
        using StreamReader reader = new(AgentSecretFile!);
        char[] chars = new char[259];
        int length = await reader.ReadBlockAsync(chars.AsMemory(), cancellationToken).ConfigureAwait(false);
        string value = new string(chars, 0, length).TrimEnd('\r', '\n');
        if (length == chars.Length || !TunnelPairingCode.IsSecret(value))
            throw Invalid("AgentSecretFile does not contain a valid relay secret.");
        return value;
    }

    private static void RequireAbsolute(string? path, string field)
    {
        if (!string.IsNullOrWhiteSpace(path) && !Path.IsPathFullyQualified(path))
            throw Invalid($"{field} must be an absolute path.");
    }

    private static InvalidOperationException Invalid(string message) => new($"Vestigo:Tunnel: {message}");
}
