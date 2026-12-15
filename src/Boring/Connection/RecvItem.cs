namespace Boring;

/// <summary>
/// What one recv read, in a pooled receive buffer: take its bytes with <see cref="AsSpan"/>, then give the buffer back with
/// <see cref="TcpConnection.ReturnBuffer"/>.
/// </summary>
public unsafe struct RecvItem
{
    internal byte* Ptr;
    internal int Bid;
    internal int Len;

    public readonly int Length => Len;

    public readonly ReadOnlySpan<byte> AsSpan() => new(Ptr, Len);
}
