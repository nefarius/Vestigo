using System.Buffers.Binary;
using System.Net.WebSockets;

namespace Vestigo.Tunnel;

internal enum FrameType : byte
{
    Open = 1, OpenAck, OpenReject, Data, WindowUpdate, HalfClose, Reset, Ping, Pong, GoAway
}

internal readonly record struct TunnelFrame(FrameType Type, uint Id, ReadOnlyMemory<byte> Payload)
{
    private const int HeaderSize = 9;
    internal const int BufferSize = HeaderSize + TunnelMultiplexer.MaxPayload;

    internal static async Task<TunnelFrame?> ReceiveAsync(WebSocket socket, Memory<byte> buffer, CancellationToken token)
    {
        int length = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            if (length == buffer.Length)
                throw Invalid();
            result = await socket.ReceiveAsync(buffer[length..], token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (result.MessageType != WebSocketMessageType.Binary)
                throw Invalid();
            length += result.Count;
        } while (!result.EndOfMessage);

        if (length < HeaderSize)
            throw Invalid();
        FrameType type = (FrameType)buffer.Span[0];
        uint id = BinaryPrimitives.ReadUInt32BigEndian(buffer.Span[1..]);
        int size = length - HeaderSize;
        if (BinaryPrimitives.ReadUInt32BigEndian(buffer.Span[5..]) != size)
            throw Invalid();
        bool valid = type switch
        {
            FrameType.Ping or FrameType.Pong or FrameType.GoAway => id == 0 && size == 0,
            FrameType.Data => id != 0 && size > 0,
            FrameType.WindowUpdate => id != 0 && size == 4,
            FrameType.Open or FrameType.OpenAck or FrameType.OpenReject or FrameType.HalfClose or FrameType.Reset =>
                id != 0 && size == 0,
            _ => false
        };
        if (!valid)
            throw Invalid();
        return new(type, id, buffer.Slice(HeaderSize, size));
    }

    internal static ReadOnlyMemory<byte> Encode(Memory<byte> buffer, FrameType type, uint id, ReadOnlyMemory<byte> payload)
    {
        buffer.Span[0] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.Span[1..], id);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.Span[5..], (uint)payload.Length);
        payload.CopyTo(buffer[HeaderSize..]);
        return buffer[..(HeaderSize + payload.Length)];
    }

    internal static IOException Invalid() => new("Invalid Vestigo tunnel frame.");
}
