namespace Boring;

/// <summary>What a read found: its items, taken with <see cref="TcpConnection.TryGetItem"/>, and whether more will come after them.</summary>
public readonly struct RecvSnapshot
{
    internal readonly long Tail;

    /// <summary>
    /// Nothing more will be read: the peer closed, the connection did, or under kTLS receive the client's close_notify
    /// ended its input. Then <see cref="TcpConnection.IsClosed"/> can stay false, and the handler can still answer.
    /// </summary>
    public readonly bool IsClosed;

    internal RecvSnapshot(long tail, bool isClosed)
    {
        Tail = tail;
        IsClosed = isClosed;
    }
}
