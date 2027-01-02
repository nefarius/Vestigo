using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Vestigo.Configuration;
using Vestigo.Security;

namespace Vestigo.Tunnel;

internal sealed class TunnelClientService(
    TunnelOptions options,
    TunnelConnectionListener listener,
    TunnelRuntimeStatus status,
    ILogger<TunnelClientService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan delay = options.ReconnectMinDelay;
        status.Transition(TunnelConnectionState.Connecting);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                string error;
                long connectedAt = 0;
                try
                {
                    using ClientWebSocket socket = new();
                    using X509Certificate2? ca = string.IsNullOrWhiteSpace(options.RelayCaCertPath) ? null :
                        X509CertificateLoader.LoadCertificateFromFile(options.RelayCaCertPath);
                    using HttpMessageInvoker transport = new(CreateHandler(ca));
                    using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                    {
                        timeout.CancelAfter(options.ConnectTimeout);
                        string secret = await options.ReadAgentSecretAsync(timeout.Token).ConfigureAwait(false);
                        socket.Options.SetRequestHeader("Authorization", new AuthenticationHeaderValue("Bearer", secret).ToString());
                        socket.Options.SetRequestHeader("X-Vestigo-Node-Id", options.NodeId!);
                        socket.Options.SetRequestHeader("X-Vestigo-Tunnel-Mode", options.Mode == TunnelMode.DirectHttps ? "direct" : "e2ee");
                        socket.Options.CollectHttpResponseDetails = true;
                        try
                        {
                            await socket.ConnectAsync(options.AgentUri, transport, timeout.Token).ConfigureAwait(false);
                        }
                        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        {
                            throw new RelayAuthenticationException();
                        }
                    }

                    connectedAt = Stopwatch.GetTimestamp();
                    status.Transition(TunnelConnectionState.Connected);
                    await RunSessionAsync(socket, stoppingToken).ConfigureAwait(false);
                    error = "The relay connection closed.";
                }
                catch (Exception ex) when (stoppingToken.IsCancellationRequested &&
                    ex is OperationCanceledException or IOException or WebSocketException or InvalidOperationException)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Outbound errors and HTTP handshake responses can contain relay-controlled strings,
                    // credentials or paths. Use fixed messages, not exception messages or exception objects.
                    error = ex switch
                    {
                        RelayAuthenticationException => "The relay refused tunnel authentication or permission.",
                        OperationCanceledException => "The relay connection attempt timed out or the session expired.",
                        CryptographicException => "The configured relay CA certificate could not be loaded.",
                        IOException or UnauthorizedAccessException or InvalidOperationException when connectedAt == 0 =>
                            "Tunnel credentials or relay trust settings could not be loaded.",
                        _ => "The tunnel connection failed. Check relay availability and TLS settings."
                    };
                }

                if (stoppingToken.IsCancellationRequested)
                    break;
                if (connectedAt != 0 && Stopwatch.GetElapsedTime(connectedAt) >= options.HeartbeatInterval * 2)
                    delay = options.ReconnectMinDelay;

                status.Transition(TunnelConnectionState.Reconnecting, error);
                logger.LogWarning("Vestigo reverse tunnel reconnecting: {TunnelError}", error);
                double jitter = Math.Min(options.ReconnectMaxDelay.TotalMilliseconds,
                    delay.TotalMilliseconds * (0.8 + Random.Shared.NextDouble() * 0.4));
                await Task.Delay(TimeSpan.FromMilliseconds(jitter), stoppingToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(options.ReconnectMaxDelay.Ticks, delay.Ticks * 2));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            status.Transition(TunnelConnectionState.Disabled);
        }
    }

    private async Task RunSessionAsync(ClientWebSocket socket, CancellationToken stoppingToken)
    {
        using CancellationTokenSource session = new();
        TunnelMultiplexer mux = new(socket, options.MaxConcurrentStreams, options.HeartbeatInterval);
        Task run = mux.RunAsync(session.Token);
        Task accept = AcceptAsync(mux, session.Token);
        TaskCompletionSource shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration stopping = stoppingToken.Register(() => shutdown.TrySetResult());
        try
        {
            Task finished = await Task.WhenAny(run, accept, shutdown.Task).ConfigureAwait(false);
            await finished.ConfigureAwait(false);
        }
        finally
        {
            // Dispose the protocol while its outbound loop is still alive so it can signal GoAway.
            try
            {
                await mux.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await session.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(run, accept).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    private async Task AcceptAsync(TunnelMultiplexer mux, CancellationToken cancellationToken)
    {
        while (true)
        {
            Stream stream = await mux.AcceptAsync(cancellationToken).ConfigureAwait(false);
            await listener.QueueAsync(stream, cancellationToken).ConfigureAwait(false);
        }
    }

    internal SocketsHttpHandler CreateHandler(X509Certificate2? ca)
    {
        SslClientAuthenticationOptions tls = new()
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        };
        if (ca is not null)
        {
            tls.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            tls.CertificateChainPolicy.CustomTrustStore.Add(ca);
            tls.CertificateChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        }
        if (!string.IsNullOrEmpty(options.RelaySpkiPin))
            tls.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                ValidatePinnedRelay(options.RelaySpkiPin, ca is not null, certificate, errors);

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            Proxy = HttpClient.DefaultProxy,
            SslOptions = tls
        };
    }

    internal static bool ValidatePinnedRelay(string pin, bool customCa, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0 ||
            (customCa && errors != SslPolicyErrors.None))
            return false;

        using X509Certificate2 leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        DateTime now = DateTime.UtcNow;
        return now >= leaf.NotBefore.ToUniversalTime() && now <= leaf.NotAfter.ToUniversalTime() &&
            TlsPin.EqualsFixed(pin, TlsPin.SpkiSha256(leaf));
    }

    private sealed class RelayAuthenticationException : Exception;
}
