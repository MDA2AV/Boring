using System.Numerics;
using System.Runtime.InteropServices;

namespace BufferPool;

/// <summary>
/// Fixed-size buffers in native memory, handed out by id. Memory is allocated a slab of buffers at a time and freed only by
/// <see cref="Dispose"/>; it never moves, so a buffer needs no pinning. Rent, return and look up buffers from any thread.
/// </summary>
/// <remarks>
/// Free ids wait first in a small cache of each thread's own, taken with no lock, then in one list per core, and beyond
/// those in a shared list. Past its cache a thread uses the list of the core it runs on and reaches the shared list only a
/// batch at a time, so threads rarely wait on each other. A thread's cache is taken back once it has exited, and a slab is
/// added only when no buffer is free in any list or exited thread's cache.
/// </remarks>
public sealed unsafe partial class NativeBufferPool : IDisposable
{
    // Locks nest only in this order: the grow lock, then core lists' in list order, then the shared list's.
    private readonly int _slabShift;           // id >> _slabShift: the slab
    private readonly int _slabMask;            // id & _slabMask: the buffer's place in its slab
    private readonly int _maxSlabs;            // the most slabs whose ids all fit in an int
    private readonly nuint _slabBytes;
    private readonly nuint _slabAlignment;
    private readonly int _coreListCapacity;
    private readonly int _transferBatch;
    private readonly FreeList[] _coreLists;
    private readonly FreeList _shared;
    private readonly Lock _growLock = new();   // adding a slab, and Dispose
    private nint[] _slabs = [];                // each slab's address, replaced whole when one is added
    private volatile bool _disposed;

    /// <summary>Checks <paramref name="options"/> and sets the pool up. Nothing is allocated before the first rent.</summary>
    public NativeBufferPool(NativeBufferPoolOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BufferSize, 1, nameof(options.BufferSize));
        ThrowIfNotPowerOfTwo(options.BuffersPerSlab, nameof(options.BuffersPerSlab));
        ThrowIfNotPowerOfTwo(options.SlabAlignment, nameof(options.SlabAlignment));
        ArgumentOutOfRangeException.ThrowIfNegative(options.ThreadCacheSize, nameof(options.ThreadCacheSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CoreLists, 1, nameof(options.CoreLists));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CoreListCapacity, 1, nameof(options.CoreListCapacity));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.TransferBatch, 1, nameof(options.TransferBatch));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.TransferBatch, options.CoreListCapacity, nameof(options.TransferBatch));

        BufferSize = options.BufferSize;
        BuffersPerSlab = options.BuffersPerSlab;
        _slabShift = BitOperations.Log2((uint)options.BuffersPerSlab);
        _slabMask = options.BuffersPerSlab - 1;
        _maxSlabs = int.MaxValue >> _slabShift;
        _slabBytes = checked((nuint)((long)options.BufferSize * options.BuffersPerSlab));
        _slabAlignment = (nuint)options.SlabAlignment;
        _coreListCapacity = options.CoreListCapacity;
        _transferBatch = options.TransferBatch;
        _threadCacheSize = options.ThreadCacheSize;
        _caches = options.ThreadCacheSize > 0 ? new ThreadLocal<ThreadCache>(NewThreadCache) : null;

        _coreLists = new FreeList[options.CoreLists];
        for (int i = 0; i < _coreLists.Length; i++)
        {
            _coreLists[i] = new FreeList(options.CoreListCapacity);
        }
        _shared = new FreeList(options.BuffersPerSlab);
    }

    /// <summary>Bytes in each buffer.</summary>
    public int BufferSize { get; }

    /// <summary>Buffers in each slab.</summary>
    public int BuffersPerSlab { get; }

    /// <summary>Slabs allocated so far. None is freed before <see cref="Dispose"/>.</summary>
    public int SlabCount => Volatile.Read(ref _slabs).Length;

    /// <summary>Buffers allocated so far, rented or free.</summary>
    public int Capacity => SlabCount << _slabShift;

    /// <summary>Buffers free now. A snapshot: other threads may be renting and returning meanwhile.</summary>
    public int FreeCount
    {
        get
        {
            int free = _shared.Count + CachedCount();
            foreach (FreeList list in _coreLists)
            {
                free += list.Count;
            }
            return free;
        }
    }

    // For tests: the free ids in the shared list, and in one core list.
    internal int SharedFreeCount => _shared.Count;

    internal int CoreFreeCount(int list) => _coreLists[list].Count;

    /// <summary>Takes a free buffer and returns its id, adding a slab if none is free.</summary>
    public int Rent()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TryRentCached(out int cached))
        {
            return cached;
        }

        int home = HomeList();
        FreeList list = _coreLists[home];
        lock (list.Lock)
        {
            if (list.TryPop(out int id))
            {
                return id;
            }

            // Empty: a batch from the shared list, for this rent and the next ones on this core.
            if (_shared.Count > 0)
            {
                lock (_shared.Lock)
                {
                    _shared.MoveTo(list, _transferBatch);
                }
                if (list.TryPop(out id))
                {
                    return id;
                }
            }
        }

        return TryTakeAny(home, out int other) ? other : Grow();
    }

    /// <summary>Gives buffer <paramref name="id"/> back for another rent. Ignored once the pool is disposed.</summary>
    public void Return(int id)
    {
        if ((uint)id >= (uint)Capacity)
        {
            if (_disposed)
            {
                return;   // its memory went with the pool
            }
            throw new ArgumentOutOfRangeException(nameof(id), id, "Not a buffer of this pool.");
        }
        if (TryReturnCached(id))
        {
            return;
        }

        FreeList list = _coreLists[HomeList()];
        lock (list.Lock)
        {
            // Full: a batch to the shared list, making room for this return and the next ones on this core.
            if (list.Count == _coreListCapacity)
            {
                lock (_shared.Lock)
                {
                    list.MoveTo(_shared, _transferBatch);
                }
            }
            list.Push(id);
        }
    }

    /// <summary>Where buffer <paramref name="id"/> starts: <see cref="BufferSize"/> bytes, at this address until <see cref="Dispose"/>.</summary>
    public byte* Address(int id) => (byte*)Volatile.Read(ref _slabs)[id >> _slabShift] + (nint)(id & _slabMask) * BufferSize;

    /// <summary>
    /// Frees every slab. Only once no buffer is in use: an address handed out before points at freed memory after. Later
    /// rents throw <see cref="ObjectDisposedException"/>, and later returns are ignored.
    /// </summary>
    public void Dispose()
    {
        lock (_growLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            nint[] slabs = _slabs;
            Volatile.Write(ref _slabs, []);
            foreach (nint slab in slabs)
            {
                NativeMemory.AlignedFree((void*)slab);
            }
            _threadCaches.Clear();
        }

        _caches?.Dispose();
        foreach (FreeList list in _coreLists)
        {
            lock (list.Lock)
            {
                list.Clear();
            }
        }
        lock (_shared.Lock)
        {
            _shared.Clear();
        }
    }

    // The list of the core this thread runs on. Only a hint: the thread can move to another core at any time.
    private int HomeList() => (int)((uint)Thread.GetCurrentProcessorId() % (uint)_coreLists.Length);

    // One free buffer from the shared list, else from another core list, the ones after home first. A list that looks
    // empty is passed over without its lock: cheap, but a batch on its way between two lists can be missed.
    private bool TryTakeAny(int home, out int id)
    {
        if (TryPop(_shared, out id))
        {
            return true;
        }
        for (int i = 1; i < _coreLists.Length; i++)
        {
            if (TryPop(_coreLists[(home + i) % _coreLists.Length], out id))
            {
                return true;
            }
        }
        return false;
    }

    // One free buffer from a list that looks non-empty, under its lock.
    private static bool TryPop(FreeList list, out int id)
    {
        if (list.Count == 0)
        {
            id = default;
            return false;
        }
        lock (list.Lock)
        {
            return list.TryPop(out id);
        }
    }

    // One free buffer from any list, with all of them locked at once: nothing moves between lists meanwhile, so a buffer
    // free anywhere is found.
    private bool TryTakeWithAllLocked(out int id)
    {
        int locked = 0;
        try
        {
            for (; locked < _coreLists.Length; locked++)
            {
                _coreLists[locked].Lock.Enter();
            }
            lock (_shared.Lock)
            {
                if (_shared.TryPop(out id))
                {
                    return true;
                }
                foreach (FreeList list in _coreLists)
                {
                    if (list.TryPop(out id))
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        finally
        {
            for (int i = 0; i < locked; i++)
            {
                _coreLists[i].Lock.Exit();
            }
        }
    }

    // Nothing free in a quick look: adds a slab, keeps its first buffer for this rent and puts the rest in the shared list.
    private int Grow()
    {
        lock (_growLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Buffers may have come back, or another thread added a slab, since the quick look: a slab only if none is free,
            // counting what exited threads left in their caches.
            ReclaimExitedThreads();
            if (TryTakeWithAllLocked(out int id))
            {
                return id;
            }

            nint[] slabs = _slabs;
            if (slabs.Length == _maxSlabs)
            {
                throw new InvalidOperationException("The pool already has as many buffers as int ids can number.");
            }

            nint slab = (nint)NativeMemory.AlignedAlloc(_slabBytes, _slabAlignment);
            nint[] grown = [.. slabs, slab];
            Volatile.Write(ref _slabs, grown);   // a lock-free Address finds every older slab in either array

            int first = slabs.Length << _slabShift;
            lock (_shared.Lock)
            {
                _shared.PushRange(first + 1, BuffersPerSlab - 1);
            }
            return first;
        }
    }

    private static void ThrowIfNotPowerOfTwo(int value, string name)
    {
        if (!BitOperations.IsPow2(value))
        {
            throw new ArgumentOutOfRangeException(name, value, "Must be a power of two.");
        }
    }
}
