namespace Vestigo.Tunnel;

public enum TunnelConnectionState
{
    Disabled,
    Connecting,
    Connected,
    Reconnecting
}

public sealed record TunnelStatusSnapshot(
    TunnelConnectionState State,
    DateTimeOffset LastTransitionUtc,
    string? LastError,
    int ActiveStreamCount,
    string? HostSpkiPin);

/// <summary>Local administration status; no relay address, node identifier, or credentials.</summary>
public interface ITunnelRuntimeStatus
{
    TunnelStatusSnapshot Current { get; }
}

internal sealed class TunnelRuntimeStatus(string? hostSpkiPin) : ITunnelRuntimeStatus
{
    private TunnelStatusSnapshot snapshot = new(TunnelConnectionState.Disabled, DateTimeOffset.UtcNow, null, 0, hostSpkiPin);
    private int streams;

    public TunnelStatusSnapshot Current => Volatile.Read(ref snapshot) with
    {
        ActiveStreamCount = Volatile.Read(ref streams)
    };

    internal void Transition(TunnelConnectionState state, string? error = null)
    {
        TunnelStatusSnapshot previous = Volatile.Read(ref snapshot);
        Volatile.Write(ref snapshot, new TunnelStatusSnapshot(state,
            previous.State == state ? previous.LastTransitionUtc : DateTimeOffset.UtcNow, error, 0, hostSpkiPin));
    }

    internal void StreamAccepted() => Interlocked.Increment(ref streams);
    internal void StreamClosed() => Interlocked.Decrement(ref streams);
}
