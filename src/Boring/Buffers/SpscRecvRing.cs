namespace Boring;

/// <summary>
/// What a connection received and its handler hasn't taken yet, one item per recv. One side receives (the reader, or the
/// pool thread finishing a read it parked) and one takes (the handler); the connection's read state keeps them in turn.
/// </summary>
internal sealed class SpscRecvRing
{
    private readonly RecvItem[] _items;
    private readonly int _mask;
    private long _head;
    private long _tail;

    internal SpscRecvRing(int capacityPow2)
    {
        if (capacityPow2 <= 0 || (capacityPow2 & (capacityPow2 - 1)) != 0)
        {
            throw new ArgumentException("capacity must be a power of two", nameof(capacityPow2));
        }

        _items = new RecvItem[capacityPow2];
        _mask = capacityPow2 - 1;
    }

    internal long Tail => Volatile.Read(ref _tail);

    internal bool IsEmpty => Volatile.Read(ref _head) == Volatile.Read(ref _tail);

    internal bool IsFull => Volatile.Read(ref _tail) - Volatile.Read(ref _head) >= _items.Length;

    internal bool TryEnqueue(in RecvItem item)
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

    internal bool TryDequeue(long upTo, out RecvItem item)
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
