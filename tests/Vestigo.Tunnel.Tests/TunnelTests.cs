using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Vestigo.Tunnel;
using Xunit;

namespace Vestigo.Tunnel.Tests;

public sealed class TunnelTests
{
    [Fact]
    public async Task BackpressureOnOneStreamDoesNotBlockAnother()
    {
        await using Pair pair = await Pair.StartAsync();
        await using TunnelStream large = (TunnelStream)await pair.Relay.OpenAsync(pair.Token);
        await using Stream reader = await pair.Host.AcceptAsync(pair.Token);
        byte[] expected = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
        Task send = large.WriteAsync(expected.AsMemory(), pair.Token).AsTask();

        await using Stream small = await pair.Relay.OpenAsync(pair.Token);
        await using Stream smallReader = await pair.Host.AcceptAsync(pair.Token);
        await small.WriteAsync(new byte[] { 42 }, pair.Token);
        byte[] buffer = new byte[1];
        await smallReader.ReadExactlyAsync(buffer, pair.Token);
        Assert.Equal(42, buffer[0]);
        Assert.False(send.IsCompleted);

        byte[] actual = new byte[expected.Length];
        await reader.ReadExactlyAsync(actual, pair.Token);
        await send;
        await large.CompleteWritesAsync(pair.Token);
        Assert.Equal(0, await reader.ReadAsync(buffer, pair.Token));
        Assert.Equal(expected, actual);

        await reader.WriteAsync(new byte[] { 31 }, pair.Token);
        await large.ReadExactlyAsync(buffer, pair.Token);
        Assert.Equal(31, buffer[0]);
    }

    [Fact]
    public async Task StreamLimitAndResetDoNotTakeDownSession()
    {
        await using Pair pair = await Pair.StartAsync(relayLimit: 2, hostLimit: 1);
        Stream relay = await pair.Relay.OpenAsync(pair.Token);
        await using Stream host = await pair.Host.AcceptAsync(pair.Token);
        await Assert.ThrowsAsync<IOException>(() => pair.Relay.OpenAsync(pair.Token).AsTask());
        await relay.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => host.ReadAsync(new byte[1], pair.Token).AsTask());
        await using Stream next = await pair.Relay.OpenAsync(pair.Token);
        await using Stream accepted = await pair.Host.AcceptAsync(pair.Token);
        await accepted.WriteAsync(new byte[] { 57 }, pair.Token);
        byte[] buffer = new byte[1];
        await next.ReadExactlyAsync(buffer, pair.Token);
        Assert.Equal(57, buffer[0]);
    }

    [Fact]
    public async Task WebSocketStreamSerializesOverlappingWrites()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient left = new();
        await left.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using TcpClient right = await listener.AcceptTcpClientAsync(deadline.Token);
        SendGate gate = new(FrameType.Data);
        await using TunnelWebSocketStream sender = new(gate.Wrap(
            WebSocket.CreateFromStream(left.GetStream(), false, null, Timeout.InfiniteTimeSpan)));
        await using TunnelWebSocketStream receiver = new(
            WebSocket.CreateFromStream(right.GetStream(), true, null, Timeout.InfiniteTimeSpan));

        Task first = sender.WriteAsync(new byte[] { (byte)FrameType.Data }, deadline.Token).AsTask();
        await gate.Entered.Task.WaitAsync(deadline.Token);
        Task second = sender.WriteAsync(new byte[] { 42 }, deadline.Token).AsTask();
        bool waited = !second.IsCompleted;
        gate.Release.TrySetResult();

        byte[] received = new byte[2];
        await receiver.ReadExactlyAsync(received, deadline.Token);
        await Task.WhenAll(first, second);
        Assert.True(waited);
        Assert.Equal(new byte[] { (byte)FrameType.Data, 42 }, received);
    }

    [Fact]
    public async Task DisposeToleratesTransportFailureSendingGoAway()
    {
        SendGate gate = new(FrameType.GoAway);
        await using Pair pair = await Pair.StartAsync(wrapRelay: gate.Wrap, expectAbort: true);
        Task closing = pair.Relay.DisposeAsync().AsTask();
        await gate.Entered.Task.WaitAsync(pair.Token);
        gate.Release.TrySetException(new IOException("Simulated closed transport."));
        await closing.WaitAsync(pair.Token);
    }

    [Fact]
    public async Task HeartbeatToleratesTransportFailureSendingPing()
    {
        SendGate gate = new(FrameType.Ping);
        await using Pair pair = await Pair.StartAsync(wrapRelay: gate.Wrap, expectAbort: true,
            heartbeat: TimeSpan.FromSeconds(1));
        await gate.Entered.Task.WaitAsync(pair.Token);
        gate.Release.TrySetException(new InvalidOperationException("Simulated closed socket."));
        await pair.RelayLoop.WaitAsync(pair.Token);
    }

    [Fact]
    public async Task CancellingPendingReadAllowsNextRead()
    {
        await using Pair pair = await Pair.StartAsync();
        await using Stream sender = await pair.Relay.OpenAsync(pair.Token);
        await using Stream receiver = await pair.Host.AcceptAsync(pair.Token);
        using CancellationTokenSource cancel = new();
        byte[] buffer = new byte[1];
        Task<int> pending = receiver.ReadAsync(buffer, cancel.Token).AsTask();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(pair.Token));
        await sender.WriteAsync(new byte[] { 42 }, pair.Token);
        await receiver.ReadExactlyAsync(buffer, pair.Token);
        Assert.Equal(42, buffer[0]);
    }

    [Fact]
    public async Task FullAcceptBacklogRejectsNewOpenBeforeAcknowledging()
    {
        await using Pair pair = await Pair.StartAsync(relayLimit: 2, hostLimit: 1);
        Stream queued = await pair.Relay.OpenAsync(pair.Token);
        await queued.DisposeAsync();

        // The reset removed the active stream, but the pending accept still holds a slot.
        await Assert.ThrowsAsync<IOException>(() => pair.Relay.OpenAsync(pair.Token).AsTask());
        Task<Stream> accept = pair.Host.AcceptAsync(pair.Token).AsTask();
        await using Stream sender = await pair.Relay.OpenAsync(pair.Token);
        await using Stream receiver = await accept;
        await sender.WriteAsync(new byte[] { 42 }, pair.Token);
        byte[] buffer = new byte[1];
        await receiver.ReadExactlyAsync(buffer, pair.Token);
        Assert.Equal(42, buffer[0]);
    }

    [Fact]
    public async Task CancellingBlockedWriterLeavesOtherStreamsUsable()
    {
        await using Pair pair = await Pair.StartAsync();
        await using Stream sender = await pair.Relay.OpenAsync(pair.Token);
        await using Stream receiver = await pair.Host.AcceptAsync(pair.Token);
        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(pair.Token);
        Task blocked = sender.WriteAsync(new byte[512 * 1024].AsMemory(), cancel.Token).AsTask();
        await receiver.ReadExactlyAsync(new byte[1], pair.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);

        await using Stream next = await pair.Relay.OpenAsync(pair.Token);
        await using Stream accepted = await pair.Host.AcceptAsync(pair.Token);
        await next.WriteAsync(new byte[] { 12 }, pair.Token);
        byte[] buffer = new byte[1];
        await accepted.ReadExactlyAsync(buffer, pair.Token);
        Assert.Equal(12, buffer[0]);
    }

    [Fact]
    public async Task CancellingQueuedWritePreservesStreamAndCredit()
    {
        SendGate gate = new(FrameType.Data);
        await using Pair pair = await Pair.StartAsync(wrapRelay: gate.Wrap);
        await using Stream first = await pair.Relay.OpenAsync(pair.Token);
        await using Stream firstPeer = await pair.Host.AcceptAsync(pair.Token);
        await using Stream sender = await pair.Relay.OpenAsync(pair.Token);
        await using Stream receiver = await pair.Host.AcceptAsync(pair.Token);
        Task firstSend = first.WriteAsync(new byte[] { 24 }, pair.Token).AsTask();
        await gate.Entered.Task.WaitAsync(pair.Token);

        using CancellationTokenSource cancel = new();
        Task queued = sender.WriteAsync(new byte[] { 99 }, cancel.Token).AsTask();
        try
        {
            await cancel.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(pair.Token));
            Assert.Equal(cancel.Token, error.CancellationToken);
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        await firstSend;
        byte[] firstByte = new byte[1];
        await firstPeer.ReadExactlyAsync(firstByte, pair.Token);
        Assert.Equal(24, firstByte[0]);

        // A whole window must fit before the peer reads and returns any credit.
        byte[] expected = RandomNumberGenerator.GetBytes(TunnelMultiplexer.Window);
        await sender.WriteAsync(expected, pair.Token);
        byte[] received = new byte[expected.Length];
        await receiver.ReadExactlyAsync(received, pair.Token);
        Assert.Equal(expected, received);
    }

    [Fact]
    public async Task CancellingQueuedOpenDoesNotLeaveAnIdGap()
    {
        SendGate gate = new(FrameType.Data);
        await using Pair pair = await Pair.StartAsync(wrapRelay: gate.Wrap);
        await using Stream firstRelay = await pair.Relay.OpenAsync(pair.Token);
        await using Stream firstHost = await pair.Host.AcceptAsync(pair.Token);
        Task send = firstRelay.WriteAsync(new byte[] { 24 }, pair.Token).AsTask();
        await gate.Entered.Task.WaitAsync(pair.Token);

        using CancellationTokenSource cancel = new();
        Task<Stream> queued = pair.Relay.OpenAsync(cancel.Token).AsTask();
        await cancel.CancelAsync();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                queued.WaitAsync(TimeSpan.FromSeconds(4), pair.Token));
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        await send;

        await using Stream next = await pair.Relay.OpenAsync(pair.Token);
        await using Stream nextHost = await pair.Host.AcceptAsync(pair.Token);
        await next.WriteAsync(new byte[] { 81 }, pair.Token);
        byte[] received = new byte[1];
        await nextHost.ReadExactlyAsync(received, pair.Token);
        Assert.Equal(81, received[0]);
    }

    [Fact]
    public async Task CancellingOpenOnWireStopsTheSession()
    {
        SendGate gate = new(FrameType.Open);
        await using Pair pair = await Pair.StartAsync(wrapRelay: gate.Wrap, expectAbort: true);
        using CancellationTokenSource cancel = new();
        Task<Stream> open = pair.Relay.OpenAsync(cancel.Token).AsTask();
        await gate.Entered.Task.WaitAsync(pair.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.WaitAsync(TimeSpan.FromSeconds(4), pair.Token));
        Assert.True(gate.Aborted);
    }

    [Fact]
    public async Task CancellingOpenAwaitingAckDoesNotWaitForResetOnWire()
    {
        SendGate ack = new(FrameType.OpenAck);
        SendGate reset = new(FrameType.Reset);
        await using Pair pair = await Pair.StartAsync(wrapRelay: reset.Wrap, wrapHost: ack.Wrap);
        using CancellationTokenSource cancel = new();
        Task<Stream> open = pair.Relay.OpenAsync(cancel.Token).AsTask();
        await ack.Entered.Task.WaitAsync(pair.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            open.WaitAsync(TimeSpan.FromMilliseconds(500), pair.Token));
        await reset.Entered.Task.WaitAsync(pair.Token);
        reset.Release.TrySetResult();
        ack.Release.TrySetResult();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedWindowUpdateReturnsCopiedBytes(bool stall)
    {
        SendGate window = new(FrameType.WindowUpdate);
        await using Pair pair = await Pair.StartAsync(wrapHost: window.Wrap, expectAbort: true);
        await using Stream sender = await pair.Relay.OpenAsync(pair.Token);
        await using Stream receiver = await pair.Host.AcceptAsync(pair.Token);
        await sender.WriteAsync(new byte[] { 19, 83 }, pair.Token);
        byte[] received = new byte[2];
        Task<int> read = receiver.ReadAsync(received, pair.Token).AsTask();
        await window.Entered.Task.WaitAsync(pair.Token);
        if (!stall)
            window.Release.TrySetException(new IOException("Simulated send failure."));

        Assert.Equal(2, await read.WaitAsync(TimeSpan.FromSeconds(4), pair.Token));
        Assert.Equal(new byte[] { 19, 83 }, received);
        await Assert.ThrowsAsync<IOException>(() => receiver.ReadAsync(received, pair.Token).AsTask());
    }

    [Fact]
    public async Task DisposingDuringStalledWindowUpdateIsBounded()
    {
        SendGate window = new(FrameType.WindowUpdate);
        await using Pair pair = await Pair.StartAsync(wrapHost: window.Wrap, expectAbort: true);
        await using Stream sender = await pair.Relay.OpenAsync(pair.Token);
        await using Stream receiver = await pair.Host.AcceptAsync(pair.Token);
        await sender.WriteAsync(new byte[] { 42 }, pair.Token);
        byte[] received = new byte[1];
        Task<int> read = receiver.ReadAsync(received, pair.Token).AsTask();
        await window.Entered.Task.WaitAsync(pair.Token);

        await receiver.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4), pair.Token);
        Assert.Equal(1, await read);
        Assert.Equal(42, received[0]);
        Assert.True(window.Aborted);
    }

    [Fact]
    public async Task DisposingDuringStalledResetIsBounded()
    {
        SendGate reset = new(FrameType.Reset);
        await using Pair pair = await Pair.StartAsync(wrapRelay: reset.Wrap, expectAbort: true);
        await using Stream sender = await pair.Relay.OpenAsync(pair.Token);
        await using Stream receiver = await pair.Host.AcceptAsync(pair.Token);
        Task dispose = sender.DisposeAsync().AsTask();
        await reset.Entered.Task.WaitAsync(pair.Token);

        await dispose.WaitAsync(TimeSpan.FromSeconds(4), pair.Token);
        Assert.True(reset.Aborted);
    }

    [Fact]
    public async Task NonBinaryFrameFailsClosed()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient left = new();
        await left.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using TcpClient right = await listener.AcceptTcpClientAsync(deadline.Token);
        using WebSocket peer = WebSocket.CreateFromStream(left.GetStream(), false, null, Timeout.InfiniteTimeSpan);
        await using TunnelMultiplexer receiver = new(
            WebSocket.CreateFromStream(right.GetStream(), true, null, Timeout.InfiniteTimeSpan));
        Task run = receiver.RunAsync(deadline.Token);
        await peer.SendAsync(new byte[] { 42 }.AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
        await Assert.ThrowsAsync<IOException>(() => run);
    }

    [Fact]
    public void PairingRoundTripAndRedaction()
    {
        TunnelPairingCode pair = new("https://relay.example", "branch-01", new string('a', 43), "e2ee");
        Assert.Equal(pair, TunnelPairingCode.Parse(pair.Encode()));
        Assert.DoesNotContain(pair.AgentSecret, pair.ToString(), StringComparison.Ordinal);
        FormatException failure = Assert.Throws<FormatException>(() =>
            (pair with { RelayUrl = "https://user:secret@relay.example" }).Encode());
        Assert.DoesNotContain("secret", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/mcp", true)]
    [InlineData("/files/logs/task%20output", true)]
    [InlineData("/_content/MudBlazor/MudBlazor.min.css", true)]
    [InlineData("/_content/MudBlazor/MudBlazor.min.js", false)]
    [InlineData("/config", false)]
    [InlineData("/_blazor/negotiate", false)]
    [InlineData("/_framework/blazor.web.js", false)]
    [InlineData("/files/logs/../../config", false)]
    [InlineData("/files/%252e%252e/config", false)]
    [InlineData("/files/logs%2fother", false)]
    [InlineData("/plugins/example/mcp", false)]
    public void RouteGuard(string path, bool allowed) => Assert.Equal(allowed, TunnelPathGuard.IsAllowed(path));

    private sealed class Pair(TcpClient left, TcpClient right, CancellationTokenSource deadline,
        TunnelMultiplexer relay, TunnelMultiplexer host, bool expectAbort) : IAsyncDisposable
    {
        public TunnelMultiplexer Relay => relay;
        public TunnelMultiplexer Host => host;
        public CancellationToken Token => deadline.Token;
        public Task RelayLoop => _relayLoop;
        private readonly Task _relayLoop = relay.RunAsync(deadline.Token);
        private readonly Task _hostLoop = host.RunAsync(deadline.Token);

        public static async Task<Pair> StartAsync(int relayLimit = 32, int hostLimit = 32,
            Func<WebSocket, WebSocket>? wrapRelay = null, Func<WebSocket, WebSocket>? wrapHost = null,
            bool expectAbort = false, TimeSpan? heartbeat = null)
        {
            CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            TcpClient left = new() { NoDelay = true };
            await left.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
            TcpClient right = await listener.AcceptTcpClientAsync(deadline.Token);
            right.NoDelay = true;
            WebSocket relaySocket = WebSocket.CreateFromStream(left.GetStream(), false, null, Timeout.InfiniteTimeSpan);
            WebSocket hostSocket = WebSocket.CreateFromStream(right.GetStream(), true, null, Timeout.InfiniteTimeSpan);
            return new(left, right, deadline,
                new(wrapRelay?.Invoke(relaySocket) ?? relaySocket, relayLimit, heartbeat),
                new(wrapHost?.Invoke(hostSocket) ?? hostSocket, hostLimit), expectAbort);
        }

        public async ValueTask DisposeAsync()
        {
            await relay.DisposeAsync();
            await host.DisposeAsync();
            try { await Task.WhenAll(_relayLoop, _hostLoop); }
            catch (WebSocketException ex) when (expectAbort && ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely) { }
            finally
            {
                left.Dispose();
                right.Dispose();
                deadline.Dispose();
            }
        }
    }

    private sealed class SendGate(FrameType frameType)
    {
        private readonly FrameType _frameType = frameType;
        private int _entered;
        private int _aborted;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Aborted => Volatile.Read(ref _aborted) != 0;
        public WebSocket Wrap(WebSocket inner) => new GatedWebSocket(inner, this);

        private sealed class GatedWebSocket(WebSocket inner, SendGate gate) : WebSocket
        {
            public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
            public override string? CloseStatusDescription => inner.CloseStatusDescription;
            public override WebSocketState State => inner.State;
            public override string? SubProtocol => inner.SubProtocol;
            public override void Abort()
            {
                Interlocked.Exchange(ref gate._aborted, 1);
                inner.Abort();
            }
            public override void Dispose() => inner.Dispose();
            public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
                CancellationToken cancellationToken) => inner.CloseAsync(closeStatus, statusDescription, cancellationToken);
            public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
                CancellationToken cancellationToken) => inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
            public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,
                CancellationToken cancellationToken) => inner.ReceiveAsync(buffer, cancellationToken);
            public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer,
                CancellationToken cancellationToken) => inner.ReceiveAsync(buffer, cancellationToken);
            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
                bool endOfMessage, CancellationToken cancellationToken) =>
                SendAsync(buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

            public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType,
                bool endOfMessage, CancellationToken cancellationToken)
            {
                if ((FrameType)buffer.Span[0] == gate._frameType && Interlocked.Exchange(ref gate._entered, 1) == 0)
                {
                    gate.Entered.TrySetResult();
                    await gate.Release.Task.WaitAsync(cancellationToken);
                }
                await inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
            }
        }
    }
}
