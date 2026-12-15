namespace BufferPool.Tests;

/// <summary>Many threads: none takes buffers with it, none holds a buffer another holds, and the pool grows only as needed.</summary>
internal static unsafe class ThreadTests
{
    public static void Register(Runner runner)
    {
        runner.Test("threads: a thread that exits leaves its buffers to the pool", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64 });
            for (int i = 0; i < 200; i++)
            {
                OnThread.Run(() =>
                {
                    pool.Return(pool.Rent());
                    return 0;
                });
            }
            Check.Equal(1, pool.SlabCount, "slabs after 200 threads each rented and returned a buffer");
            Check.Equal(pool.Capacity, pool.FreeCount, "free buffers");
        });

        runner.Test("threads: buffers returned on another thread are rented again without a new slab", () =>
        {
            using var pool = new NativeBufferPool(new() { BufferSize = 64 });
            int[] ids = OnThread.Run(() => RentAll(pool, 64));
            Check.Equal(1, pool.SlabCount, "slabs for 64 buffers");
            OnThread.Run(() =>
            {
                foreach (int id in ids)
                {
                    pool.Return(id);
                }
                return 0;
            });
            OnThread.Run(() => RentAll(pool, 64));
            Check.Equal(1, pool.SlabCount, "slabs once the same 64 came back on another thread and were rented again");
        });

        runner.Test("threads: threads renting together from an empty pool share one slab", () =>
        {
            // Threads already running and spinning, so their first rents really meet: all but one find no buffer free and
            // queue up to add a slab, and must find the first one's instead.
            int count = Math.Clamp(Environment.ProcessorCount, 2, 16);
            for (int round = 0; round < 100; round++)
            {
                using var pool = new NativeBufferPool(new() { BufferSize = 64 });
                var ids = new int[count];
                int ready = 0;
                bool go = false;
                Thread[] threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
                {
                    Interlocked.Increment(ref ready);
                    while (!Volatile.Read(ref go))
                    {
                    }
                    ids[i] = pool.Rent();
                }) { IsBackground = true }).ToArray();
                foreach (Thread thread in threads)
                {
                    thread.Start();
                }
                while (Volatile.Read(ref ready) < count)
                {
                    Thread.Yield();
                }
                Volatile.Write(ref go, true);
                foreach (Thread thread in threads)
                {
                    thread.Join();
                }
                Check.Equal(1, pool.SlabCount, $"slabs for {count} buffers rented at once, in round {round}");
                Check.Equal(count, ids.Distinct().Count(), "different ids");
            }
        });

        runner.Test("threads: under load from many threads no buffer is ever held by two at once", () =>
        {
            Stress(new() { BufferSize = 64, BuffersPerSlab = 16, CoreListCapacity = 8, TransferBatch = 4 });
        }, timeoutMs: 120_000);

        runner.Test("threads: the same with a single list for all cores", () =>
        {
            Stress(new() { BufferSize = 64, BuffersPerSlab = 16, CoreLists = 1, CoreListCapacity = 8, TransferBatch = 4 });
        }, timeoutMs: 120_000);

        runner.Test("threads: the same with four lists a core, and a batch the size of a list", () =>
        {
            Stress(new() { BufferSize = 64, BuffersPerSlab = 16, CoreLists = 4 * Environment.ProcessorCount, CoreListCapacity = 4, TransferBatch = 4 });
        }, timeoutMs: 120_000);

        runner.Test("threads: the same with thread caches of four", () =>
        {
            Stress(new() { BufferSize = 64, BuffersPerSlab = 16, ThreadCacheSize = 4, CoreListCapacity = 8, TransferBatch = 4 });
        }, timeoutMs: 120_000);

        runner.Test("threads: the same without thread caches", () =>
        {
            Stress(new() { BufferSize = 64, BuffersPerSlab = 16, ThreadCacheSize = 0, CoreListCapacity = 8, TransferBatch = 4 });
        }, timeoutMs: 120_000);

        runner.Test("threads: the same with the default options", () =>
        {
            Stress(new() { BufferSize = 64 });
        }, timeoutMs: 120_000);

        runner.Test("threads: threads coming and going under load leave nothing behind", () =>
        {
            Stress(new() { BufferSize = 64, BuffersPerSlab = 16, ThreadCacheSize = 4, CoreListCapacity = 8, TransferBatch = 4 }, waves: 50, operations: 5_000);
        }, timeoutMs: 120_000);
    }

    // Waves of threads rent and return at random, each holding up to MaxHeld at once; a wave ends, its threads exit, and the
    // next starts. A table of owners catches a buffer handed to two threads at once, and a mark written into each buffer
    // catches one written by another thread meanwhile.
    private static void Stress(NativeBufferPoolOptions options, int waves = 1, int operations = 300_000)
    {
        const int Threads = 8, MaxHeld = 20;
        using var pool = new NativeBufferPool(options);

        // A slab is added only when nothing is free but in live threads' caches, so the pool can't pass every buffer held
        // or cached at once by the threads of a wave, plus the slab that ran out.
        int bound = Threads * (MaxHeld + options.ThreadCacheSize) + options.BuffersPerSlab;
        var owners = new int[bound];
        Exception? failure = null;

        for (int wave = 0; wave < waves && failure is null; wave++)
        {
            Thread[] threads = Enumerable.Range(wave * Threads, Threads).Select(t => new Thread(() =>
            {
                var random = new Random(t);
                var held = new List<(int Id, long Mark)>(MaxHeld);
                try
                {
                    for (int op = 0; op < operations && Volatile.Read(ref failure) is null; op++)
                    {
                        if (held.Count < MaxHeld && (held.Count == 0 || random.Next(2) == 0))
                        {
                            int id = pool.Rent();
                            if ((uint)id >= (uint)bound)
                            {
                                throw new Exception($"buffer {id}: the pool grew past {bound} buffers");
                            }
                            int owner = Interlocked.Exchange(ref owners[id], t + 1);
                            if (owner != 0)
                            {
                                throw new Exception($"buffer {id} rented by thread {t} while thread {owner - 1} held it");
                            }
                            long mark = ((long)t << 32) | (uint)op;
                            *(long*)pool.Address(id) = mark;
                            *(long*)(pool.Address(id) + pool.BufferSize - sizeof(long)) = mark;
                            held.Add((id, mark));
                        }
                        else
                        {
                            int at = random.Next(held.Count);
                            (int id, long mark) = held[at];
                            held[at] = held[^1];
                            held.RemoveAt(held.Count - 1);
                            Release(pool, owners, id, mark);
                        }
                    }
                    foreach ((int id, long mark) in held)
                    {
                        Release(pool, owners, id, mark);
                    }
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref failure, e, null);
                }
            }) { IsBackground = true }).ToArray();

            foreach (Thread thread in threads)
            {
                thread.Start();
            }
            foreach (Thread thread in threads)
            {
                thread.Join();
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
        Check.Equal(pool.Capacity, pool.FreeCount, "free buffers once every thread gave back all it held");
        Check.True(pool.Capacity <= bound, $"{pool.Capacity} buffers allocated, more than the {bound} a wave can hold or cache");
    }

    // Checks the buffer still has the mark its holder wrote, then gives it back.
    private static void Release(NativeBufferPool pool, int[] owners, int id, long mark)
    {
        if (*(long*)pool.Address(id) != mark || *(long*)(pool.Address(id) + pool.BufferSize - sizeof(long)) != mark)
        {
            throw new Exception($"buffer {id} was written by another thread while held");
        }
        Volatile.Write(ref owners[id], 0);
        pool.Return(id);
    }

    private static int[] RentAll(NativeBufferPool pool, int count)
    {
        var ids = new int[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = pool.Rent();
        }
        return ids;
    }
}
