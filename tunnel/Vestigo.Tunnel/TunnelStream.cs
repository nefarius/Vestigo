using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;

namespace Vestigo.Tunnel;

public sealed class TunnelStream : Stream
{
    private readonly TunnelMultiplexer _owner;
    private readonly Pipe _received = new(new PipeOptions(pauseWriterThreshold: 0, useSynchronizationContext: false));
    private readonly TaskCompletionSource<bool> _opened = NewSignal();
    private readonly SemaphoreSlim _read = new(1);
    private readonly SemaphoreSlim _write = new(1);
    private readonly object _gate = new();
    private TaskCompletionSource<bool> _creditChanged = NewSignal();
    private int _sendCredit = TunnelMultiplexer.Window;
    private int _receiveCredit = TunnelMultiplexer.Window;
    private bool _endReceived;
    private bool _endSent;
    private bool _aborted;
    private int _disposed;

    internal TunnelStream(TunnelMultiplexer owner, uint id, bool accepted)
    {
        _owner = owner;
        Id = id;
        if (accepted)
            _opened.SetResult(true);
    }

    internal uint Id { get; }
    internal bool IsAborted { get { lock (_gate) return _aborted; } }
    internal async Task WaitForOpenAsync(CancellationToken cancellationToken)
    {
        if (!await _opened.Task.WaitAsync(cancellationToken).ConfigureAwait(false))
            throw Closed();
    }

    internal void Acknowledge()
    {
        lock (_gate)
        {
            if (!_aborted && !_opened.TrySetResult(true))
                throw TunnelFrame.Invalid();
        }
    }

    internal void Receive(ReadOnlySpan<byte> payload)
    {
        lock (_gate)
        {
            if (_aborted) return;
            if (_endReceived || !_opened.Task.IsCompletedSuccessfully || payload.Length > _receiveCredit)
                throw TunnelFrame.Invalid();
            _receiveCredit -= payload.Length;
            payload.CopyTo(_received.Writer.GetSpan(payload.Length));
            _received.Writer.Advance(payload.Length);
            // The protocol window bounds buffering; never block the shared receive loop on a stream.
            _ = _received.Writer.FlushAsync();
        }
    }

    internal void EndReceive()
    {
        lock (_gate)
        {
            if (_aborted) return;
            if (_endReceived || !_opened.Task.IsCompletedSuccessfully)
                throw TunnelFrame.Invalid();
            _endReceived = true;
            _received.Writer.Complete();
        }
    }

    internal void AddCredit(int amount)
    {
        lock (_gate)
        {
            if (_aborted) return;
            if (amount <= 0 || amount > TunnelMultiplexer.Window - _sendCredit)
                throw TunnelFrame.Invalid();
            _sendCredit += amount;
            _creditChanged.TrySetResult(true);
            _creditChanged = NewSignal();
        }
    }

    internal void Abort()
    {
        lock (_gate)
        {
            if (_aborted) return;
            _aborted = true;
            _opened.TrySetResult(false);
            _creditChanged.TrySetResult(false);
            if (!_endReceived) _received.Writer.Complete(Closed());
            _received.Reader.CancelPendingRead();
        }
        _owner.Remove(Id);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        await _read.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate) if (_aborted) throw Closed();
            while (true)
            {
                ReadResult result = await _received.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                int count = (int)Math.Min(result.Buffer.Length, buffer.Length);
                if (!result.IsCanceled)
                    result.Buffer.Slice(0, count).CopyTo(buffer.Span);
                _received.Reader.AdvanceTo(result.Buffer.GetPosition(result.IsCanceled ? 0 : count));
                if (result.IsCanceled) throw Closed();
                if (count == 0)
                {
                    if (result.IsCompleted) return 0;
                    continue;
                }

                lock (_gate)
                {
                    if (_aborted) throw Closed();
                    if (_endReceived) return count;
                    _receiveCredit += count;
                }
                byte[] credit = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(credit, count);
                // Bytes have already been consumed; cancellation must not strand their credit.
                await _owner.SendAsync(FrameType.WindowUpdate, Id, credit, CancellationToken.None).ConfigureAwait(false);
                return count;
            }
        }
        finally { _read.Release(); }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (!buffer.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count;
                Task change;
                lock (_gate)
                {
                    if (_aborted || _endSent) throw Closed();
                    count = Math.Min(Math.Min(_sendCredit, TunnelMultiplexer.MaxPayload), buffer.Length);
                    _sendCredit -= count;
                    change = _creditChanged.Task;
                }
                if (count == 0)
                {
                    await change.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    await _owner.SendAsync(FrameType.Data, Id, buffer[..count], cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await ResetAsync().ConfigureAwait(false);
                    throw;
                }
                buffer = buffer[count..];
            }
        }
        finally { _write.Release(); }
    }

    public async ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
    {
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_aborted) throw Closed();
                if (_endSent) return;
            }
            await _owner.SendAsync(FrameType.HalfClose, Id, default, cancellationToken).ConfigureAwait(false);
            lock (_gate) _endSent = true;
        }
        catch
        {
            await ResetAsync().ConfigureAwait(false);
            throw;
        }
        finally { _write.Release(); }
    }

    private async ValueTask ResetAsync()
    {
        bool notify;
        lock (_gate) notify = !_aborted && !(_endSent && _endReceived);
        Abort();
        if (!notify) return;
        try
        {
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(1));
            await _owner.SendAsync(FrameType.Reset, Id, default, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.WebSockets.WebSocketException or ObjectDisposedException) { }
    }

    private async ValueTask DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await ResetAsync().ConfigureAwait(false);
        await _read.WaitAsync().ConfigureAwait(false);
        try { await _received.Reader.CompleteAsync().ConfigureAwait(false); }
        finally { _read.Release(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeCoreAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await DisposeCoreAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static IOException Closed() => new("Vestigo tunnel stream closed.");
}
