using System.IO.Pipelines;
using System.Net;
using System.Threading.Channels;

using Microsoft.AspNetCore.Connections;

using Vestigo.Configuration;

namespace Vestigo.Tunnel;

/// <summary>Connection-level marker assigned by the transport, never from request headers.</summary>
internal interface ITunnelConnectionFeature
{
    TunnelMode Mode { get; }
}

internal sealed record TunnelConnectionFeature(TunnelMode Mode) : ITunnelConnectionFeature;

internal sealed class TunnelEndPoint : EndPoint
{
    public override string ToString() => "vestigo-tunnel";
}

internal sealed class TunnelConnectionListenerFactory(TunnelConnectionListener listener)
    : IConnectionListenerFactory, IConnectionListenerFactorySelector
{
    public bool CanBind(EndPoint endpoint) => ReferenceEquals(endpoint, listener.EndPoint);

    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanBind(endpoint))
            throw new NotSupportedException("The listener only supports its local tunnel endpoint.");
        return ValueTask.FromResult<IConnectionListener>(listener);
    }
}

internal sealed class TunnelConnectionListener(TunnelOptions options, TunnelRuntimeStatus status)
    : IConnectionListener
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);
    private readonly Channel<TunnelConnectionContext> pending =
        Channel.CreateBounded<TunnelConnectionContext>(options.MaxConcurrentStreams);
    private readonly object gate = new();
    private Task? shutdown;

    public EndPoint EndPoint { get; } = new TunnelEndPoint();

    internal async ValueTask QueueAsync(Stream stream, CancellationToken cancellationToken)
    {
        TunnelConnectionContext context = new(stream, options.Mode, status);
        try
        {
            await pending.Writer.WriteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await context.DisposeUnacceptedAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        while (await pending.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            lock (gate)
            {
                if (shutdown is not null)
                    return null;
                if (pending.Reader.TryRead(out TunnelConnectionContext? connection))
                    return connection;
            }
        }
        return null;
    }

    public async ValueTask UnbindAsync(CancellationToken cancellationToken = default)
    {
        Task completion;
        lock (gate)
            completion = shutdown ??= DrainAsync();

        // The caller can stop waiting, but an overlapping DisposeAsync still joins
        // the same cleanup and no pending connections are left for Kestrel to accept.
        await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => UnbindAsync();

    private async Task DrainAsync()
    {
        pending.Writer.TryComplete();
        List<Task> disposals = [];
        while (pending.Reader.TryRead(out TunnelConnectionContext? connection))
            disposals.Add(Task.Run(async () => await connection.DisposeUnacceptedAsync().ConfigureAwait(false)));

        Task all = Task.WhenAll(disposals);
        using CancellationTokenSource deadline = new(ShutdownTimeout);
        try
        {
            await all.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // A stream that doesn't finish disposal must not hold up the listener.
            // Keep the pending work alive and observe any eventual failures.
            _ = ObserveCompletionAsync(all);
        }
    }

    private static async Task ObserveCompletionAsync(Task cleanup)
    {
        try { await cleanup.ConfigureAwait(false); }
        catch (Exception) { }
    }
}

internal sealed class TunnelConnectionContext : DefaultConnectionContext
{
    private readonly CancellationTokenSource closed = new();
    private readonly Stream stream;
    private readonly TunnelRuntimeStatus status;
    private int disposed;
    private int aborted;

    public TunnelConnectionContext(Stream stream, TunnelMode mode, TunnelRuntimeStatus status)
        : base(Guid.NewGuid().ToString("N"))
    {
        this.stream = stream;
        this.status = status;
        Transport = new StreamDuplexPipe(
            PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true)),
            PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)));
        ConnectionClosed = closed.Token;
        Features.Set<ITunnelConnectionFeature>(new TunnelConnectionFeature(mode));
        // No TCP endpoints exist; in particular this must never acquire a loopback RemoteEndPoint.
        status.StreamAccepted();
    }

    public override void Abort(ConnectionAbortedException abortReason)
    {
        Interlocked.Exchange(ref aborted, 1);
        SignalClosed();
        if (Volatile.Read(ref disposed) != 0)
            return;
        Transport.Input.CancelPendingRead();
        Transport.Output.CancelPendingFlush();
    }

    internal ValueTask DisposeUnacceptedAsync()
    {
        // No HTTP application received this connection, so there is no response to drain.
        Interlocked.Exchange(ref aborted, 1);
        return DisposeAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        try
        {
            try
            {
                SignalClosed();
                await Transport.Input.CompleteAsync().ConfigureAwait(false);
                await Transport.Output.CompleteAsync().ConfigureAwait(false);
                if (Volatile.Read(ref aborted) == 0 && stream is TunnelStream tunnel)
                    await CloseWritesAsync(tunnel).ConfigureAwait(false);
            }
            finally
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            status.StreamClosed();
            closed.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void SignalClosed()
    {
        try { closed.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static async Task CloseWritesAsync(TunnelStream tunnel)
    {
        // A reset can discard response bytes already in the peer's receive window. Signal EOF
        // on the write side first and give the peer a bounded opportunity to finish reading.
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(1));
        try
        {
            await tunnel.CompleteWritesAsync(deadline.Token).ConfigureAwait(false);
            byte[] drain = new byte[4096];
            for (int i = 0; i < 16; i++)
            {
                if (await tunnel.ReadAsync(drain, deadline.Token).ConfigureAwait(false) == 0)
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
            // The peer or session is already gone, or the close deadline elapsed.
        }
    }

    private sealed record StreamDuplexPipe(PipeReader Input, PipeWriter Output) : IDuplexPipe;
}
