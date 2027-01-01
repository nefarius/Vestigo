using System.Net.WebSockets;
using Vestigo.Tunnel;

namespace Vestigo.Relay;

internal sealed class ClientBridgeEndpoint(NodeRegistry registry, AgentHub hub)
{
    public async Task HandleAsync(HttpContext context, string id)
    {
        string? secret = RelayHttp.Bearer(context.Request);
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!TunnelPairingCode.IsNodeId(id) || !TunnelPairingCode.IsSecret(secret) ||
            !registry.Read().Nodes.TryGetValue(id, out NodeRecord? node) || !node.MatchesClient(secret))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        AgentSession? session = hub.Find(id, node, "e2ee");
        if (session is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, session.Stopped);
        Stream upstream;
        try
        {
            using CancellationTokenSource open = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            open.CancelAfter(TimeSpan.FromSeconds(15));
            upstream = await session.Multiplexer.OpenAsync(open.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or WebSocketException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        await using (upstream)
        {
            WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            using TunnelWebSocketStream client = new(socket);
            Task upload = client.CopyToAsync(upstream, 16 * 1024, stop.Token);
            Task download = upstream.CopyToAsync(client, 16 * 1024, stop.Token);
            await Task.WhenAny(upload, download);
            await stop.CancelAsync();
            try
            {
                await Task.WhenAll(upload, download);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or WebSocketException)
            {
                // Session shutdown or loss of one side ends the byte splice.
            }
        }
    }
}
