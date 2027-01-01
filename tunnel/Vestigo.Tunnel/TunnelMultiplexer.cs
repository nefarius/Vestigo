using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace Vestigo.Tunnel;

/// <summary>One relay-opened, host-accepted stream session over a WebSocket.</summary>
public sealed class TunnelMultiplexer : IAsyncDisposable
{
    public const int MaxPayload = 16 * 1024;
    internal const int Window = 256 * 1024;
    private readonly WebSocket _socket;
    private readonly TimeSpan _heartbeat;
    private readonly int _limit;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _send = new(1);
    private readonly byte[] _wire = new byte[TunnelFrame.BufferSize];
    private readonly Channel<TunnelStream> _incoming;
    private readonly Dictionary<uint, TunnelStream> _streams = [];
    private readonly object _gate = new();
    private uint _lastId;
    private int _role; // 0 until first open; 1 relay, 2 host
    private bool _closed;
    private long _lastReceive = Stopwatch.GetTimestamp();
    private int _running;

    public TunnelMultiplexer(WebSocket socket, int maxConcurrentStreams = 32, TimeSpan? heartbeatInterval = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentStreams, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxConcurrentStreams, 256);
        _socket = socket;
        _limit = maxConcurrentStreams;
        _heartbeat = heartbeatInterval ?? TimeSpan.FromSeconds(20);
        if (_heartbeat < TimeSpan.FromSeconds(1) || _heartbeat > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(heartbeatInterval));
        _incoming = Channel.CreateBounded<TunnelStream>(maxConcurrentStreams);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("The tunnel receive loop is already started.");
        using CancellationTokenRegistration registration = cancellationToken.Register(Stop);
        Task heartbeat = HeartbeatAsync();
        try
        {
            byte[] buffer = new byte[TunnelFrame.BufferSize];
            while (await TunnelFrame.ReceiveAsync(_socket, buffer, _stop.Token).ConfigureAwait(false) is { } frame)
            {
                Interlocked.Exchange(ref _lastReceive, Stopwatch.GetTimestamp());
                if (!await DispatchAsync(frame).ConfigureAwait(false))
                    break;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (WebSocketException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
        finally
        {
            Stop();
            await heartbeat.ConfigureAwait(false);
        }
    }

    public async ValueTask<Stream> OpenAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        // Allocate the next ID only once we own the wire. Cancellation while queued must
        // not leave a gap in the sequence seen by the host.
        await _send.WaitAsync(linked.Token).ConfigureAwait(false);
        TunnelStream stream;
        try
        {
            lock (_gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (_closed || _role == 2 || _streams.Count >= _limit || _lastId == uint.MaxValue)
                    throw new IOException("Tunnel stream is unavailable.");
                _role = 1;
                stream = new TunnelStream(this, ++_lastId, accepted: false);
                _streams.Add(stream.Id, stream);
            }
            try
            {
                await SendLockedAsync(FrameType.Open, stream.Id, default, linked.Token).ConfigureAwait(false);
            }
            catch
            {
                stream.Abort();
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _send.Release(); }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await stream.WaitForOpenAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return stream;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Close locally before returning, but don't extend the caller's deadline to
            // wait for a best-effort reset. Disposal initiates the reset synchronously.
            _ = stream.DisposeAsync();
            throw;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<Stream> AcceptAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TunnelStream stream = await _incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!stream.IsAborted)
                return stream;
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> DispatchAsync(TunnelFrame frame)
    {
        if (frame.Type == FrameType.GoAway) return false;
        if (frame.Type == FrameType.Ping)
        {
            await SendAsync(FrameType.Pong, 0, default, _stop.Token).ConfigureAwait(false);
            return true;
        }
        if (frame.Type == FrameType.Pong) return true;

        if (frame.Type == FrameType.Open)
        {
            TunnelStream? accepted = null;
            lock (_gate)
            {
                if (_closed) return false;
                if (_role == 1 || frame.Id != _lastId + 1)
                    throw TunnelFrame.Invalid();
                _role = 2;
                _lastId = frame.Id;
                // Reset streams can still occupy the accept backlog until it is drained.
                // Only this receive loop adds entries, so capacity cannot shrink before enqueue.
                if (_streams.Count < _limit && _incoming.Reader.Count < _limit)
                {
                    accepted = new TunnelStream(this, frame.Id, accepted: true);
                    _streams.Add(frame.Id, accepted);
                }
            }
            if (accepted is null)
                await SendAsync(FrameType.OpenReject, frame.Id, default, _stop.Token).ConfigureAwait(false);
            else
            {
                await SendAsync(FrameType.OpenAck, frame.Id, default, _stop.Token).ConfigureAwait(false);
                if (!_incoming.Writer.TryWrite(accepted))
                    await accepted.DisposeAsync().ConfigureAwait(false);
            }
            return true;
        }

        TunnelStream? stream;
        lock (_gate)
        {
            if (frame.Id > _lastId)
                throw TunnelFrame.Invalid();
            _streams.TryGetValue(frame.Id, out stream);
        }
        if (stream is null) return true; // An in-flight frame can follow a local reset.
        switch (frame.Type)
        {
            case FrameType.OpenAck: stream.Acknowledge(); break;
            case FrameType.OpenReject:
            case FrameType.Reset: stream.Abort(); break;
            case FrameType.Data: stream.Receive(frame.Payload.Span); break;
            case FrameType.WindowUpdate: stream.AddCredit(BinaryPrimitives.ReadInt32BigEndian(frame.Payload.Span)); break;
            case FrameType.HalfClose: stream.EndReceive(); break;
            default: throw TunnelFrame.Invalid();
        }
        return true;
    }

    internal void Remove(uint id)
    {
        lock (_gate) _streams.Remove(id);
    }

    internal async ValueTask SendAsync(FrameType type, uint id, ReadOnlyMemory<byte> payload, CancellationToken token,
        bool interruptWire = false)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        try
        {
            await _send.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!interruptWire && token.IsCancellationRequested)
        {
            // Distinguish cancellation before sending from failure on the wire.
            throw new OperationCanceledException(token);
        }
        try
        {
            // Ordinary data writes only cancel while queued. A control-frame deadline can
            // also cancel the wire send, which makes the shared WebSocket unusable.
            await SendLockedAsync(type, id, payload, interruptWire ? linked.Token : _stop.Token).ConfigureAwait(false);
        }
        finally { _send.Release(); }
    }

    private async ValueTask SendLockedAsync(FrameType type, uint id, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        try
        {
            await _socket.SendAsync(TunnelFrame.Encode(_wire, type, id, payload),
                WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private async Task HeartbeatAsync()
    {
        try
        {
            using PeriodicTimer timer = new(_heartbeat);
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastReceive)) >= _heartbeat * 3)
                {
                    Stop();
                    return;
                }
                using CancellationTokenSource deadline = new(_heartbeat);
                await SendAsync(FrameType.Ping, 0, default, deadline.Token, interruptWire: true).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            Stop();
        }
    }

    internal void Stop()
    {
        TunnelStream[] streams;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            streams = _streams.Values.ToArray();
            _streams.Clear();
        }
        _stop.Cancel();
        _socket.Abort();
        _incoming.Writer.TryComplete(new IOException("Tunnel session closed."));
        foreach (TunnelStream stream in streams) stream.Abort();
        while (_incoming.Reader.TryRead(out TunnelStream? stream)) _ = stream.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_stop.IsCancellationRequested)
            {
                using CancellationTokenSource deadline = new(TimeSpan.FromMilliseconds(250));
                await SendAsync(FrameType.GoAway, 0, default, deadline.Token, interruptWire: true).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsTransportFailure(ex)) { }
        finally
        {
            Stop();
            _socket.Dispose();
        }
    }

    internal static bool IsTransportFailure(Exception ex) =>
        ex is IOException or OperationCanceledException or WebSocketException or InvalidOperationException;
}
