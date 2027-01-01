using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

using Vestigo.Tunnel;

namespace Vestigo.Connect;

internal static class RelayTransport
{
    public static async ValueTask<Stream> ConnectAsync(
        ConnectOptions options, SocketsHttpConnectionContext context, CancellationToken cancellation)
    {
        if (!context.DnsEndPoint.Host.Equals(options.Url.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            context.DnsEndPoint.Port != options.Url.Port)
        {
            throw new InvalidOperationException("The tunnel can connect only to the configured Vestigo endpoint.");
        }

        RelayOptions relay = options.Relay!;
        ClientWebSocket socket = new();
        try
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + relay.Token);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(40);

            using X509Certificate2? relayCa = LoadRelayCa(relay);
            IReadOnlyList<string> relayPins = relay.Pin is { } pin ? [pin] : [];
            using SocketsHttpHandler outerHandler = new()
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                SslOptions =
                {
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                        TlsPinning.RequireTrusted("Relay", relayPins, relayCa, certificate, chain, errors)
                }
            };

            // The upgraded stream remains active after the handshake invoker is disposed.
            using HttpMessageInvoker invoker = new(outerHandler, disposeHandler: false);
            await socket.ConnectAsync(relay.SocketUri, invoker, cancellation).ConfigureAwait(false);
            return new TunnelWebSocketStream(socket);
        }
        catch (Exception ex) when (CertificateValidationException.Find(ex) is { } certificate)
        {
            socket.Dispose();
            // Only propagate the locally generated certificate diagnostic, not WebSocket exception details.
            throw new CertificateValidationException(certificate.Message);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or
                                   IOException or AuthenticationException or System.Security.Cryptography.CryptographicException)
        {
            socket.Dispose();
            throw new IOException("Could not establish the authenticated WebSocket connection to the relay.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static X509Certificate2? LoadRelayCa(RelayOptions relay)
    {
        if (relay.Pin is not null || relay.CaCertPath is null)
        {
            return null;
        }

        try
        {
            return X509CertificateLoader.LoadCertificateFromFile(relay.CaCertPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                   System.Security.Cryptography.CryptographicException)
        {
            throw new CertificateValidationException("Could not load the configured relay CA certificate.");
        }
    }
}
