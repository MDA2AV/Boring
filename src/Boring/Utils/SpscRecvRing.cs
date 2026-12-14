namespace Boring.Utils;

/// <summary>
/// What a connection received and its handler hasn't taken yet: one <see cref="Item"/> per recv, each in a pooled
/// buffer the handler gives back with <see cref="TcpConnection.ReturnBuffer"/>. One side receives, the reader or the pool
/// thread finishing a read it parked, and one side takes, the handler; the connection's read state keeps them in turn.
/// </summary>
public sealed unsafe class SpscRecvRing
{
    public struct Item
    {
        public byte* Ptr;
        public int Bid;
        public int Len;
        public bool HasBuffer;

        public ReadOnlySpan<byte> AsSpan() => new(Ptr, Len);

        public UnmanagedMemoryManager AsMemoryManager() => new(Ptr, Len, Bid);
    }

    private readonly Item[] _items;
    private readonly int _mask;
    private long _head;
    private long _tail;

    internal SpscRecvRing(int capacityPow2)
    {
        if (capacityPow2 <= 0 || (capacityPow2 & (capacityPow2 - 1)) != 0)
        {
            throw new ArgumentException("capacity must be a power of two", nameof(capacityPow2));
        }

        _items = new Item[capacityPow2];
        _mask = capacityPow2 - 1;
    }

    internal long Tail => Volatile.Read(ref _tail);

    internal bool IsEmpty => Volatile.Read(ref _head) == Volatile.Read(ref _tail);

    internal bool IsFull => Volatile.Read(ref _tail) - Volatile.Read(ref _head) >= _items.Length;

    internal bool TryEnqueue(in Item item)
    {
        long tail = _tail;
        if (tail - Volatile.Read(ref _head) >= _items.Length)
        {
            return false;
        }

        _items[(int)(tail & _mask)] = item;
        Volatile.Write(ref _tail, tail + 1);
        return true;
    }

    internal bool TryDequeue(long upTo, out Item item)
    {
        long head = _head;
        if (head >= upTo || head >= Volatile.Read(ref _tail))
        {
            item = default;
            return false;
        }

        item = _items[(int)(head & _mask)];
        Volatile.Write(ref _head, head + 1);
        return true;
    }
}
