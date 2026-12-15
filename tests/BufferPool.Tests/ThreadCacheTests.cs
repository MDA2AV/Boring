namespace BufferPool.Tests;

/// <summary>Each thread's own cache: a rent after a return takes no list, a live thread's is left to it, an exited one's comes back.</summary>
internal static class ThreadCacheTests
{
    public static void Register(Runner runner)
    {
        runner.Test("cache: a thread rents back the buffer it returned, without touching the lists", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 16, CoreLists = 1 });
            int id = pool.Rent();
            int core = pool.CoreFreeCount(0), shared = pool.SharedFreeCount;
            pool.Return(id);
            Check.Equal(core, pool.CoreFreeCount(0), "in the core list after the return");
            Check.Equal(shared, pool.SharedFreeCount, "in the shared list after the return");
            Check.Equal(pool.Capacity, pool.FreeCount, "free buffers, the cached one counted");
            Check.Equal(id, pool.Rent(), "rented after the return");
            Check.Equal(core, pool.CoreFreeCount(0), "in the core list after the rent");
        });

        runner.Test("cache: it keeps up to its size, last returned first rented, and the rest go to the lists", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 16, CoreLists = 1, ThreadCacheSize = 2 });
            int[] ids = [pool.Rent(), pool.Rent(), pool.Rent(), pool.Rent(), pool.Rent()];
            int core = pool.CoreFreeCount(0);
            foreach (int id in ids)
            {
                pool.Return(id);
            }
            Check.Equal(core + 3, pool.CoreFreeCount(0), "in the core list after five returns, two of them cached");
            Check.Equal(ids[1], pool.Rent(), "the first rent: the last buffer cached");
            Check.Equal(ids[0], pool.Rent(), "the second rent: the first buffer cached");
            Check.Equal(ids[4], pool.Rent(), "the third rent: from the core list, the last buffer returned to it");
        });

        runner.Test("cache: size 0 sends every return to the lists", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 16, CoreLists = 1, ThreadCacheSize = 0 });
            int id = pool.Rent();
            int core = pool.CoreFreeCount(0);
            pool.Return(id);
            Check.Equal(core + 1, pool.CoreFreeCount(0), "in the core list after the return");
            Check.Equal(0, pool.ThreadCacheCount, "thread caches made");
        });

        runner.Test("cache: what an exited thread left in its cache is rented again before the pool grows", () =>
        {
            // One buffer a slab: a second slab would mean the exited thread's buffer was lost with it.
            using var pool = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = 1 });
            int cached = OnThread.Run(() =>
            {
                int id = pool.Rent();
                pool.Return(id);   // into that thread's cache, which it never empties
                return id;
            });
            Check.Equal(cached, pool.Rent(), "rented once the thread that cached it had exited");
            Check.Equal(1, pool.SlabCount, "slabs");
        });

        runner.Test("cache: a live thread's cached buffer is left to it", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = 1 });
            using var cached = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            int first = -1, again = -1;
            var thread = new Thread(() =>
            {
                first = pool.Rent();
                pool.Return(first);
                cached.Set();
                release.Wait();
                again = pool.Rent();
            }) { IsBackground = true };
            thread.Start();
            cached.Wait();

            // The thread is let go however the checks end, so a failure can't leave it waiting forever.
            try
            {
                int mine = pool.Rent();
                Check.True(mine != first, "a buffer taken out of a live thread's cache");
                Check.Equal(2, pool.SlabCount, "slabs, with the live thread's buffer not free to others");
            }
            finally
            {
                release.Set();
                thread.Join();
            }
            Check.Equal(first, again, "the thread's rent after its return");
        });

        runner.Test("cache: the caches of exited threads don't pile up", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 16 });
            for (int i = 0; i < 500; i++)
            {
                OnThread.Run(() =>
                {
                    pool.Return(pool.Rent());
                    return 0;
                });
            }
            Check.True(pool.ThreadCacheCount <= 1, $"{pool.ThreadCacheCount} thread caches kept after 500 threads came and went");
            Check.Equal(1, pool.SlabCount, "slabs");
            Check.Equal(pool.Capacity, pool.FreeCount, "free buffers");
        });

        runner.Test("cache: two pools used in turn from one thread keep their buffers apart", () =>
        {
            using var a = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = 8 });
            using var b = new NativeBufferPool(new() { BufferSize = 16, BuffersPerSlab = 8 });
            int fromA = a.Rent(), fromB = b.Rent();
            for (int i = 0; i < 10_000; i++)
            {
                a.Return(fromA);
                b.Return(fromB);
                Check.Equal(fromA, a.Rent(), "rented again from the first pool");
                Check.Equal(fromB, b.Rent(), "rented again from the second pool");
            }
            a.Return(fromA);
            b.Return(fromB);
            Check.Equal(1, a.SlabCount, "slabs of the first pool");
            Check.Equal(1, b.SlabCount, "slabs of the second pool");
            Check.Equal(a.Capacity, a.FreeCount, "free buffers of the first pool");
            Check.Equal(b.Capacity, b.FreeCount, "free buffers of the second pool");
        });

        runner.Test("cache: after dispose nothing is cached", () =>
        {
            var pool = new NativeBufferPool(new() { BufferSize = 16 });
            pool.Return(pool.Rent());
            Check.Equal(1, pool.ThreadCacheCount, "thread caches before dispose");
            pool.Dispose();
            Check.Equal(0, pool.ThreadCacheCount, "thread caches after dispose");
            Check.Equal(0, pool.FreeCount, "free buffers after dispose");
        });
    }
}
