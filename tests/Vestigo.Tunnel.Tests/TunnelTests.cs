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
        TunnelMultiplexer relay, TunnelMultiplexer host) : IAsyncDisposable
    {
        public TunnelMultiplexer Relay => relay;
        public TunnelMultiplexer Host => host;
        public CancellationToken Token => deadline.Token;
        private readonly Task _relayLoop = relay.RunAsync(deadline.Token);
        private readonly Task _hostLoop = host.RunAsync(deadline.Token);

        public static async Task<Pair> StartAsync(int relayLimit = 32, int hostLimit = 32)
        {
            CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            TcpClient left = new() { NoDelay = true };
            await left.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
            TcpClient right = await listener.AcceptTcpClientAsync(deadline.Token);
            right.NoDelay = true;
            return new(left, right, deadline,
                new(WebSocket.CreateFromStream(left.GetStream(), false, null, Timeout.InfiniteTimeSpan), relayLimit),
                new(WebSocket.CreateFromStream(right.GetStream(), true, null, Timeout.InfiniteTimeSpan), hostLimit));
        }

        public async ValueTask DisposeAsync()
        {
            await relay.DisposeAsync();
            await host.DisposeAsync();
            await Task.WhenAll(_relayLoop, _hostLoop);
            left.Dispose();
            right.Dispose();
            deadline.Dispose();
        }
    }
}
