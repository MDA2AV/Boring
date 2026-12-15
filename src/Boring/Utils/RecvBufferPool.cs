using System.Runtime.InteropServices;

namespace Boring.Utils;

/// <summary>
/// Fixed-size native receive buffers, rented by whichever thread receives and returned by whichever thread is done with
/// them. Each thread keeps a few of its own, so the common case, a pool thread that receives and then runs the handler
/// that returns the buffer, takes no lock; the rest wait in a shared depot. A connection holds buffers only while its
/// handler holds what was received in them, so an idle connection holds none.
/// </summary>
internal sealed unsafe class RecvBufferPool : IDisposable
{
    private const int SlabShift = 6;           // 64 buffers per slab
    private const int SlabBuffers = 1 << SlabShift;
    private const int CacheSize = 32, Batch = 16;

    public readonly int BufferSize;

    private nint[] _slabs = new nint[16];
    private int _slabCount;
    private int[] _depot = new int[256];
    private int _depotCount;
    private readonly Lock _lock = new();       // the depot and growth
    private bool _disposed;

    [ThreadStatic] private static ThreadCache? t_cache;

    private sealed class ThreadCache
    {
        public RecvBufferPool? Pool;
        public readonly int[] Ids = new int[CacheSize];
        public int Count;
    }

    public RecvBufferPool(int bufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, 1);
        BufferSize = bufferSize;
    }

    public byte* Address(int id) => (byte*)Volatile.Read(ref _slabs)[id >> SlabShift] + (long)(id & (SlabBuffers - 1)) * BufferSize;

    /// <summary>Slabs allocated so far, 64 buffers each: the pool's high-water mark, since it never gives one back.</summary>
    internal int SlabCount => Volatile.Read(ref _slabCount);

    public int Rent()
    {
        ThreadCache cache = Cache();
        if (cache.Count == 0)
        {
            Refill(cache);
        }
        return cache.Ids[--cache.Count];
    }

    public void Return(int id)
    {
        ThreadCache cache = Cache();
        if (cache.Count == CacheSize)
        {
            Spill(cache);
        }
        cache.Ids[cache.Count++] = id;
    }

    /// <summary>Frees every buffer. Only once nothing can hold one: the server's connections have all ended.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            for (int i = 0; i < _slabCount; i++)
            {
                NativeMemory.AlignedFree((void*)_slabs[i]);
            }
            _slabCount = 0;
            _depotCount = 0;
        }
    }

    private ThreadCache Cache()
    {
        ThreadCache cache = t_cache ??= new ThreadCache();
        if (cache.Pool != this)
        {
            cache.Pool?.TakeBack(cache);   // a thread that served another server's connections before
            cache.Pool = this;
        }
        return cache;
    }

    private void Refill(ThreadCache cache)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_depotCount == 0)
            {
                Grow();
            }

            int take = Math.Min(Batch, _depotCount);
            _depotCount -= take;
            Array.Copy(_depot, _depotCount, cache.Ids, cache.Count, take);
            cache.Count += take;
        }
    }

    private void Spill(ThreadCache cache)
    {
        lock (_lock)
        {
            cache.Count -= Batch;
            Deposit(cache.Ids.AsSpan(cache.Count, Batch));
        }
    }

    private void TakeBack(ThreadCache cache)
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                Deposit(cache.Ids.AsSpan(0, cache.Count));
            }
        }
        cache.Count = 0;
    }

    private void Deposit(ReadOnlySpan<int> ids)
    {
        if (_depot.Length - _depotCount < ids.Length)
        {
            Array.Resize(ref _depot, Math.Max(_depot.Length * 2, _depotCount + ids.Length));
        }
        ids.CopyTo(_depot.AsSpan(_depotCount));
        _depotCount += ids.Length;
    }

    // Under the lock: one more slab, all of it into the depot.
    private void Grow()
    {
        if (_slabCount == _slabs.Length)
        {
            nint[] larger = new nint[_slabs.Length * 2];
            _slabs.AsSpan(0, _slabCount).CopyTo(larger);
            Volatile.Write(ref _slabs, larger);   // an id of an older slab is in the new array too
        }

        _slabs[_slabCount] = (nint)NativeMemory.AlignedAlloc((nuint)((long)SlabBuffers * BufferSize), 4096);
        int first = _slabCount << SlabShift;
        _slabCount++;

        Span<int> ids = stackalloc int[SlabBuffers];
        for (int i = 0; i < SlabBuffers; i++)
        {
            ids[i] = first + SlabBuffers - 1 - i;   // lowest id on top
        }
        Deposit(ids);
    }
}
