using System.Net.WebSockets;

namespace Vestigo.Tunnel;

/// <summary>Exposes opaque binary WebSocket messages as a byte stream; owns the socket.</summary>
public sealed class TunnelWebSocketStream(WebSocket socket) : Stream
{
    private readonly SemaphoreSlim _write = new(1);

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

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return 0;
            if (result.MessageType != WebSocketMessageType.Binary)
                throw new IOException("Tunnel streams accept only binary messages.");
            if (result.Count > 0)
                return result.Count;
        }
        return 0;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return;
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (!buffer.IsEmpty)
            {
                int count = Math.Min(buffer.Length, TunnelMultiplexer.MaxPayload);
                await socket.SendAsync(buffer[..count], WebSocketMessageType.Binary, true, cancellationToken)
                    .ConfigureAwait(false);
                buffer = buffer[count..];
            }
        }
        finally { _write.Release(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            socket.Dispose();
        base.Dispose(disposing);
    }
}
