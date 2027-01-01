using System.Threading.Channels;

using Vestigo.Configuration;
using Vestigo.Tunnel;
using Xunit;

namespace Vestigo.Tunnel.Tests;

public sealed class TunnelConnectionListenerTests
{
    [Fact]
    public async Task UnbindDrainsConcurrentlyAndCancellationDoesNotCancelSharedCleanup()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        TunnelRuntimeStatus status = new(null);
        TunnelConnectionListener listener = new(new TunnelOptions { MaxConcurrentStreams = 2 }, status);
        GatedDisposalStream first = new();
        GatedDisposalStream second = new();
        await listener.QueueAsync(first, token);
        await listener.QueueAsync(second, token);

        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task unbind = listener.UnbindAsync(cancel.Token).AsTask();
        Task dispose = listener.DisposeAsync().AsTask();
        try
        {
            await Task.WhenAll(first.Entered.Task, second.Entered.Task).WaitAsync(TimeSpan.FromSeconds(4), token);
            Assert.False(dispose.IsCompleted);
            Assert.Null(await listener.AcceptAsync(token));

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unbind);

            GatedDisposalStream rejected = new();
            rejected.Release.TrySetResult();
            await Assert.ThrowsAsync<ChannelClosedException>(() => listener.QueueAsync(rejected, token).AsTask());
            Assert.Equal(1, rejected.DisposeCount);
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(4), token);
        }
        Assert.Equal(0, status.Current.ActiveStreamCount);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
    }

    [Fact]
    public async Task DisposeStopsWaitingForAStreamThatDoesNotFinishDisposal()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        TunnelConnectionListener listener = new(new(), new(null));
        GatedDisposalStream blocked = new();
        await listener.QueueAsync(blocked, token);

        try
        {
            Task dispose = listener.DisposeAsync().AsTask();
            await blocked.Entered.Task.WaitAsync(token);
            await dispose.WaitAsync(TimeSpan.FromSeconds(4), token);
            Assert.Null(await listener.AcceptAsync(token));
            Assert.Equal(1, blocked.DisposeCount);
        }
        finally
        {
            blocked.Release.TrySetResult();
        }
    }

    private sealed class GatedDisposalStream : MemoryStream
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            Entered.TrySetResult();
            await Release.Task;
            await base.DisposeAsync();
        }
    }
}
