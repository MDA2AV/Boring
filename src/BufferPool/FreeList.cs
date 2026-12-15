using System.Numerics;

namespace BufferPool;

/// <summary>A stack of free buffer ids. Callers hold <see cref="Lock"/> for everything but <see cref="Count"/>.</summary>
internal sealed class FreeList(int initialCapacity)
{
    public readonly Lock Lock = new();
    private int[] _ids = new int[initialCapacity];
    private int _count;

    /// <summary>The ids it holds. Read without the lock, only a hint: it may have changed already.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>Takes the id on top, if there is one.</summary>
    public bool TryPop(out int id)
    {
        if (_count == 0)
        {
            id = default;
            return false;
        }
        id = _ids[--_count];
        return true;
    }

    /// <summary>Puts an id on top.</summary>
    public void Push(int id)
    {
        EnsureRoom(1);
        _ids[_count++] = id;
    }

    /// <summary>Puts the <paramref name="count"/> ids from <paramref name="first"/> on, the lowest on top.</summary>
    public void PushRange(int first, int count)
    {
        EnsureRoom(count);
        for (int id = first + count - 1; id >= first; id--)
        {
            _ids[_count++] = id;
        }
    }

    /// <summary>
    /// Moves up to <paramref name="count"/> ids from the top of this list to the top of <paramref name="to"/>, keeping their
    /// order, and says how many it moved. The caller holds both locks.
    /// </summary>
    public int MoveTo(FreeList to, int count)
    {
        count = Math.Min(count, _count);
        to.EnsureRoom(count);
        _count -= count;
        Array.Copy(_ids, _count, to._ids, to._count, count);
        to._count += count;
        return count;
    }

    /// <summary>Drops every id.</summary>
    public void Clear() => _count = 0;

    // Grows the array to the next power of two that fits, so pushes take amortized constant time.
    private void EnsureRoom(int more)
    {
        int needed = _count + more;
        if (needed > _ids.Length)
        {
            Array.Resize(ref _ids, (int)Math.Min(BitOperations.RoundUpToPowerOf2((uint)needed), (uint)Array.MaxLength));
        }
    }
}
