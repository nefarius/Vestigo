using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net.WebSockets;

namespace Vestigo.Tunnel;

public sealed class TunnelStream : Stream
{
    private static readonly TimeSpan ControlSendTimeout = TimeSpan.FromSeconds(1);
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

    internal void Abort() => AbortLocal();

    private bool AbortLocal()
    {
        bool notify;
        lock (_gate)
        {
            if (_aborted) return false;
            notify = !(_endSent && _endReceived);
            _aborted = true;
            _opened.TrySetResult(false);
            _creditChanged.TrySetResult(false);
            if (!_endReceived) _received.Writer.Complete(Closed());
            _received.Reader.CancelPendingRead();
        }
        _owner.Remove(Id);
        return notify;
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
                    if (_aborted || _endReceived) return count;
                    _receiveCredit += count;
                }
                byte[] credit = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(credit, count);
                // Once bytes are copied, the caller owns them. Settle the credit with its
                // own bounded deadline, and run future reads against the closed stream
                // if the credit could not be delivered.
                try
                {
                    using CancellationTokenSource deadline = new(ControlSendTimeout);
                    await _owner.SendAsync(FrameType.WindowUpdate, Id, credit, deadline.Token, interruptWire: true)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (IsTransportFailure(ex))
                {
                    await ResetAsync().ConfigureAwait(false);
                }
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
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested
                    && ex.CancellationToken == cancellationToken)
                {
                    // The cancelled frame never acquired the wire; the peer cannot refund it.
                    lock (_gate)
                    {
                        if (!_aborted) _sendCredit += count;
                    }
                    throw;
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
            await _owner.SendAsync(FrameType.HalfClose, Id, default, cancellationToken, interruptWire: true)
                .ConfigureAwait(false);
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
        if (!AbortLocal()) return;
        try
        {
            using CancellationTokenSource deadline = new(ControlSendTimeout);
            await _owner.SendAsync(FrameType.Reset, Id, default, deadline.Token, interruptWire: true)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            // Even if cancellation happened before the reset reached the wire, the
            // peer must not retain an orphaned stream and its slot indefinitely.
            _owner.Stop();
        }
    }

    private static bool IsTransportFailure(Exception ex) =>
        ex is IOException or OperationCanceledException or WebSocketException or InvalidOperationException;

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
