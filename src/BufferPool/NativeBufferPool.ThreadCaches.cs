using System.Runtime.CompilerServices;

namespace BufferPool;

// Each thread's own few free buffers, in front of the lists: the common rent-then-return on one thread takes no lock.
public sealed partial class NativeBufferPool
{
    private readonly int _threadCacheSize;
    private readonly ThreadLocal<ThreadCache>? _caches;      // null when ThreadCacheSize is 0
    private readonly List<ThreadCache> _threadCaches = [];   // every thread's cache, under the grow lock

    // One thread's free buffers. Only that thread touches them while it runs; once it has exited, the holder of the grow
    // lock takes them back.
    private sealed class ThreadCache(int size)
    {
        public readonly Thread Owner = Thread.CurrentThread;
        public readonly int[] Ids = new int[size];
        public int Count;
    }

    // A buffer this thread returned before, taken with no lock.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryRentCached(out int id)
    {
        if (_caches is not null)
        {
            ThreadCache cache = _caches.Value!;
            if (cache.Count > 0)
            {
                id = cache.Ids[--cache.Count];
                return true;
            }
        }
        id = default;
        return false;
    }

    // Keeps a returned buffer for this thread's next rent, if its cache has room.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReturnCached(int id)
    {
        if (_caches is not null)
        {
            ThreadCache cache = _caches.Value!;
            if (cache.Count < cache.Ids.Length)
            {
                cache.Ids[cache.Count++] = id;
                return true;
            }
        }
        return false;
    }

    // A thread's first rent or return here: makes its cache and registers it, so it can be taken back later.
    private ThreadCache NewThreadCache()
    {
        var cache = new ThreadCache(_threadCacheSize);
        lock (_growLock)
        {
            ReclaimExitedThreads();   // threads come and go together: a new one is a good time to clear out the old
            _threadCaches.Add(cache);
        }
        return cache;
    }

    // Under the grow lock: what exited threads left in their caches goes to the shared list, and their caches go.
    private void ReclaimExitedThreads()
    {
        for (int i = _threadCaches.Count - 1; i >= 0; i--)
        {
            ThreadCache cache = _threadCaches[i];

            // Join(0) is true only once the thread has ended, and makes everything it wrote visible here.
            if (cache.Owner == Thread.CurrentThread || !cache.Owner.Join(0))
            {
                continue;
            }

            if (cache.Count > 0)
            {
                lock (_shared.Lock)
                {
                    for (int j = 0; j < cache.Count; j++)
                    {
                        _shared.Push(cache.Ids[j]);
                    }
                }
                cache.Count = 0;
            }
            _threadCaches[i] = _threadCaches[^1];
            _threadCaches.RemoveAt(_threadCaches.Count - 1);
        }
    }

    // For tests: the thread caches kept, those of exited threads not yet taken back among them.
    internal int ThreadCacheCount
    {
        get
        {
            lock (_growLock)
            {
                return _threadCaches.Count;
            }
        }
    }

    // The buffers waiting in thread caches. A snapshot: live threads change theirs meanwhile.
    private int CachedCount()
    {
        lock (_growLock)
        {
            int cached = 0;
            foreach (ThreadCache cache in _threadCaches)
            {
                cached += Volatile.Read(ref cache.Count);
            }
            return cached;
        }
    }
}
