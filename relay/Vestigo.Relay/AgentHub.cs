using System.Net;
using System.Net.WebSockets;
using Vestigo.Tunnel;

namespace Vestigo.Relay;

internal sealed class AgentHub(RelayOptions options, NodeRegistry registry)
{
    private readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _upgrading = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly object _registryGate = new();

    public async Task HandleAsync(HttpContext context)
    {
        string? id = RelayHttp.SingleHeader(context.Request, "X-Vestigo-Node-Id");
        string? mode = RelayHttp.SingleHeader(context.Request, "X-Vestigo-Tunnel-Mode");
        string? secret = RelayHttp.Bearer(context.Request);
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!TunnelPairingCode.IsNodeId(id) || !TunnelPairingCode.IsSecret(secret) ||
            !registry.Read().Nodes.TryGetValue(id!, out NodeRecord? node) ||
            !NodeRegistry.Matches(secret, node.AgentHash))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (mode is not ("e2ee" or "direct") ||
            (mode == "direct" && (!options.AllowDirectHttp || !node.AllowDirectHttp)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        string nodeId = id!;
        lock (_gate)
        {
            if (_upgrading.Contains(nodeId) ||
                (!_sessions.ContainsKey(nodeId) && _sessions.Count + _upgrading.Count >= options.MaxNodes &&
                    _sessions.Count + _upgrading.Count(key => !_sessions.ContainsKey(key)) >= options.MaxNodes))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            _upgrading.Add(nodeId);
        }
        await RunReservedSessionAsync(context, nodeId, node, mode);
    }

    private async Task RunReservedSessionAsync(HttpContext context, string nodeId, NodeRecord node, string mode)
    {
        bool reserved = true;
        try
        {
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            await using TunnelMultiplexer mux = new(socket, options.MaxConcurrentStreams);
            using AgentSession session = new(mux, node.AgentHash, mode);
            AgentSession? previous;
            // Serialize authoritative reads with the watcher, without blocking Find on disk I/O.
            lock (_registryGate)
            {
                if (!registry.Read().Nodes.TryGetValue(nodeId, out NodeRecord? current) ||
                    !session.IsAuthorized(current, options))
                    return;
                lock (_gate)
                {
                    _sessions.TryGetValue(nodeId, out previous);
                    _sessions[nodeId] = session;
                }
            }
            ReleaseReservation();
            previous?.Stop();
            await RunSessionAsync(context, nodeId, session);
        }
        finally
        {
            ReleaseReservation();
        }

        void ReleaseReservation()
        {
            if (!reserved)
                return;
            lock (_gate)
                _upgrading.Remove(nodeId);
            reserved = false;
        }
    }

    private async Task RunSessionAsync(HttpContext context, string nodeId, AgentSession session)
    {
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, session.Stopped, context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        try
        {
            await session.Multiplexer.RunAsync(lifetime.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
            // No peer-controlled exception text or request target in logs.
        }
        finally
        {
            lock (_gate)
            {
                if (_sessions.TryGetValue(nodeId, out AgentSession? current) && ReferenceEquals(current, session))
                    _sessions.Remove(nodeId);
            }
            session.Stop();
        }
    }

    public AgentSession? Find(string id, NodeRecord node, string mode)
    {
        lock (_gate)
            return _sessions.TryGetValue(id, out AgentSession? session) &&
                session.Mode == mode && !session.Stopped.IsCancellationRequested && session.IsAuthorized(node, options)
                ? session : null;
    }

    public bool Recheck()
    {
        // A failed read revokes the same snapshot being checked; it cannot race with a
        // freshly installed session that read a repaired registry. Cancel outside locks.
        List<AgentSession> revoked = [];
        RegistryState? state;
        lock (_registryGate)
        {
            try { state = registry.Read(); }
            catch (Exception ex) when (NodeRegistry.IsReadFailure(ex)) { state = null; }
            lock (_gate)
            {
                foreach ((string id, AgentSession session) in _sessions)
                {
                    if (state is null || !state.Nodes.TryGetValue(id, out NodeRecord? node) ||
                        !session.IsAuthorized(node, options))
                        revoked.Add(session);
                }
            }
        }
        foreach (AgentSession session in revoked)
            session.Stop();
        return state is not null;
    }
}

internal sealed class AgentSession : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly string _agentHash;

    public AgentSession(TunnelMultiplexer mux, string agentHash, string mode)
    {
        Multiplexer = mux;
        _agentHash = agentHash;
        Mode = mode;
        Stopped = _stop.Token;
        if (mode == "direct")
        {
            HttpClient = new(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionIdleTimeout = TimeSpan.Zero,
                ConnectCallback = (_, ct) => mux.OpenAsync(ct),
                AutomaticDecompression = DecompressionMethods.None
            })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }
    }

    public TunnelMultiplexer Multiplexer { get; }
    public string Mode { get; }
    public CancellationToken Stopped { get; }
    public HttpClient? HttpClient { get; }

    public bool IsAuthorized(NodeRecord node, RelayOptions options) =>
        string.Equals(node.AgentHash, _agentHash, StringComparison.Ordinal) &&
        (Mode != "direct" || (node.AllowDirectHttp && options.AllowDirectHttp));

    public void Stop() => _stop.Cancel();

    public void Dispose()
    {
        Stop();
        HttpClient?.Dispose();
        // A recheck or reconnect may still hold this session reference and
        // call Stop(). No wait handle is allocated by this private source.
    }
}

internal sealed class RegistryWatcher(AgentHub hub) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        bool reported = false;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            bool failed = !hub.Recheck();
            if (failed && !reported)
                Console.Error.WriteLine("Unable to read the relay registry; active tunnel sessions were revoked.");
            reported = failed;
        }
    }
}
